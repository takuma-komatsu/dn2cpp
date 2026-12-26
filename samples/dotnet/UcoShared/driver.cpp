// dlopen host for the UcoShared gate: loads the transpiled shared library,
// initializes the runtime through the generated `main`, then calls the exported
// [UnmanagedCallersOnly] entry points from the main thread and from a foreign
// thread the collector has never seen.
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <chrono>
#include <cstring>
#include <thread>

#ifdef _WIN32
#include <io.h>     // _setmode / _fileno
#include <fcntl.h>  // _O_BINARY
// Windows has no dlfcn.h. Shimmed under the POSIX names so every call site
// below is untouched; this is the only platform-specific block in the file.
#include <windows.h>
namespace
{
constexpr int RTLD_NOW = 0;
constexpr int RTLD_LOCAL = 0;
void* dlopen(const char* path, int) { return static_cast<void*>(LoadLibraryA(path)); }
void* dlsym(void* handle, const char* name) { return reinterpret_cast<void*>(GetProcAddress(static_cast<HMODULE>(handle), name)); }
int dlclose(void* handle) { return FreeLibrary(static_cast<HMODULE>(handle)) ? 0 : -1; }
const char* dlerror()
{
    static char buf[256];
    DWORD n = FormatMessageA(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, nullptr,
                              GetLastError(), 0, buf, sizeof(buf), nullptr);
    if (n == 0)
        std::snprintf(buf, sizeof(buf), "error 0x%08lx", GetLastError());
    return buf;
}
}
#else
#include <dlfcn.h>
#endif

namespace
{
// Must mirror the managed UcoShared.Pair exactly.
struct Pair
{
    int32_t x;
    int32_t y;
};

void* g_lib = nullptr;

// POSIX hosts register this destructor before dlopen registers the library's
// destructors, so the delay widens their live-worker teardown race. Windows has
// no equivalent cross-module ordering guarantee; there this only checks that
// process exit is clean while the worker is live.
struct ExitRaceWindow
{
    bool armed = false;

    ~ExitRaceWindow()
    {
#ifndef _WIN32
        if (armed)
            std::this_thread::sleep_for(std::chrono::milliseconds(250));
#endif
    }
};

ExitRaceWindow g_exit_race_window;

void* sym(const char* name)
{
    void* p = dlsym(g_lib, name);
    if (p == nullptr)
    {
        std::fprintf(stderr, "dlsym %s: %s\n", name, dlerror());
        std::exit(2);
    }
    return p;
}

int32_t alloc_sum_expected(int32_t n)
{
    int32_t sum = 0;
    for (int32_t i = 0; i < n; i++)
        sum += i % 7;
    return sum;
}

void check(const char* what, int64_t actual, int64_t expected)
{
    if (actual != expected)
    {
        std::fprintf(stderr, "FAIL %s: got %lld, want %lld\n",
                     what, (long long)actual, (long long)expected);
        std::exit(1);
    }
    std::printf("%s=%lld\n", what, (long long)actual);
}
} // namespace

int main(int argc, char** argv)
{
#ifdef _WIN32
    // The MSVC CRT defaults to TEXT mode. This host is not dn2cpp-generated, so
    // it never reaches dn2cpp_runtime_init, which does the same for a transpiled
    // program; the gate diffs against an LF literal.
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);
#endif
    const bool exitWithWaitAny =
        argc == 3 && std::strcmp(argv[2], "--exit-with-waitany") == 0;
    const bool lazyInitializer =
        argc == 3 && std::strcmp(argv[2], "--lazy-initializer") == 0;
    if (argc < 2 || (argc > 2 && !exitWithWaitAny && !lazyInitializer))
    {
        std::fprintf(stderr, "usage: driver <shared-library> [--exit-with-waitany | --lazy-initializer]\n");
        return 2;
    }
    g_lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (g_lib == nullptr)
    {
        std::fprintf(stderr, "dlopen: %s\n", dlerror());
        return 2;
    }

    // Running the generated entry once initializes the runtime; the managed Main
    // is a no-op.
    auto lib_main = (int (*)())sym("main");
    check("init", lib_main(), 0);

    // Enable foreign-thread GC registration before any off-main-thread call.
    auto set_reg = (void (*)(int))sym("dn2cpp_set_native_callback_gc_registration");
    set_reg(1);

    // An export's type initializer runs at the first entry, after the export registered
    // the calling thread: a foreign thread whose first managed code is that initializer.
    if (lazyInitializer)
    {
        auto initializer_runs = (int32_t (*)())sym("uco_initializer_runs");
        auto initializer_sum = (int32_t (*)())sym("uco_initializer_sum");
        auto lazy_answer = (int32_t (*)())sym("uco_lazy_answer");
        check("lazy_runs_before", initializer_runs(), 0);
        int32_t t_answer = -1;
        std::thread th([&] { t_answer = lazy_answer(); });
        th.join();
        check("lazy_answer_thread", t_answer, 77);
        check("lazy_runs_after", initializer_runs(), 1);
        check("lazy_sum", initializer_sum(), alloc_sum_expected(400000));
        check("lazy_answer_again", lazy_answer(), 77);
        check("lazy_runs_again", initializer_runs(), 1);
        auto static_root = (int32_t (*)())sym("uco_static_root");
        check("static_root", static_root(), 1);
        return 0;
    }

    if (exitWithWaitAny)
    {
        auto start_waitany_worker =
            (int32_t (*)())sym("uco_start_waitany_worker");
        check("waitany_worker", start_waitany_worker(), 1);
        g_exit_race_window.armed = true;
        std::puts("exit_worker_live OK");
        return 0;
    }

    auto uco_add = (int32_t (*)(int32_t, int32_t))sym("uco_add");
    auto uco_pair_swap = (Pair (*)(Pair))sym("uco_pair_swap");
    auto uco_secret = (int32_t (*)())sym("uco_secret");
    auto uco_alloc_sum = (int32_t (*)(int32_t))sym("uco_alloc_sum");
    auto uco_get_mul = (intptr_t (*)())sym("uco_get_mul");
    auto uco_latch_delegate_registration =
        (int32_t (*)())sym("uco_latch_delegate_registration");

    check("add", uco_add(20, 22), 42);
    Pair p = uco_pair_swap(Pair{3, 4});
    check("swap.x", p.x, 4);
    check("swap.y", p.y, 3);
    check("secret", uco_secret(), 12345);
    check("alloc_main", uco_alloc_sum(100000), alloc_sum_expected(100000));

    // A non-exported [UnmanagedCallersOnly] method's address, handed out through
    // an exported entry point.
    auto mul = (int32_t (*)(int32_t, int32_t))uco_get_mul();
    check("mul", mul(6, 7), 42);

    // Delegate publication is irreversible even though the host's independent
    // registration opt-in is reversible.
    int32_t delegate_latch = uco_latch_delegate_registration();
    if (delegate_latch != 1)
    {
        std::fprintf(stderr, "FAIL delegate_latch: got %d, want 1\n", delegate_latch);
        std::exit(1);
    }
    set_reg(0);

    // The collector has never seen this thread; only the prologue's registration
    // makes an allocation loop this large safe here.
    int32_t t_alloc = -1;
    int32_t t_mul = -1;
    auto wait_for_callback_result =
        (int32_t (*)(int32_t))sym("uco_wait_for_callback_result");
    auto get_wait_thunk = (intptr_t (*)())sym("uco_get_wait_thunk");
    int32_t callback_result = 0;
    int32_t blocked_callback_result = 0;
    int32_t thunk_result = 0;
    std::thread th([&] {
        t_alloc = uco_alloc_sum(400000);
        t_mul = mul(t_alloc % 1000, 3);
        auto wait_thunk = (int32_t (*)(int32_t))get_wait_thunk();
        callback_result = wait_for_callback_result(1);
        blocked_callback_result = wait_for_callback_result(0);
        thunk_result = wait_thunk(1);
    });
    th.join();
    check("alloc_thread", t_alloc, alloc_sum_expected(400000));
    check("mul_thread", t_mul, (alloc_sum_expected(400000) % 1000) * 3);

    // The runtime has started no thread so far, so a positive count is the threads kept
    // for the loop. A loop that runs after a quiesce keeps none.
    auto quiesce = (int32_t (*)(int32_t))sym("dn2cpp_runtime_quiesce");
    auto parallel_sum = (int32_t (*)(int32_t))sym("uco_parallel_sum");
    int32_t looped = parallel_sum(100);
    bool loop_joined = quiesce(5000) > 0 || std::thread::hardware_concurrency() < 2;
    int32_t looped_again = parallel_sum(100);
    int32_t loop_left = quiesce(5000);

    // The pool threads Task.Run starts execute code the dlclose below unmaps, so
    // the quiesce must stop and join them all first; a positive count is how we
    // know the pool genuinely ran.
    auto uco_task_run_sum = (int32_t (*)(int32_t, int32_t))sym("uco_task_run_sum");
    check("task_run", uco_task_run_sum(40, 2), 42);
    auto timed_worker = (int32_t (*)())sym("uco_start_timed_worker");
    auto worker_state = (int32_t (*)())sym("uco_timed_worker_state");
    check("timed_worker_pending", timed_worker(), 0);
    int32_t quiesced = quiesce(5000);
    if (quiesced <= 0)
    {
        std::fprintf(stderr, "FAIL quiesce: got %d, want > 0\n", (int)quiesced);
        std::exit(1);
    }
    check("timed_worker_completed", worker_state(), 2);
    std::puts("quiesce OK");
    // The first wait starts a new deadline dispatcher after a clean shutdown.
    // The second leaves it holding a live near-infinite timer during unload.
    auto finite_sem = (int32_t (*)(int32_t))sym("uco_finite_semaphore");
    check("deadline_after_restart", finite_sem(20), 0);
    check("deadline_pending", finite_sem(INT32_MAX), 0);
    auto start_post = (int32_t (*)())sym("uco_start_deadline_post");
    auto post_state = (int32_t (*)())sym("uco_deadline_post_state");
    check("deadline_post_pending", start_post(), 0);
    check("deadline_joined", quiesce(5000) > 0 ? 1 : 0, 1);
    check("deadline_post_completed", post_state(), 1);
    check("deadline_idempotent", quiesce(5000), 0);
    auto reuse = (int32_t (*)())sym("uco_reuse_semaphore");
    int32_t reused = reuse();
    if (quiesce(5000) <= 0)
    {
        std::fprintf(stderr, "FAIL joining restarted deadline worker\n");
        std::exit(1);
    }
    if (dlclose(g_lib) != 0)
    {
        std::fprintf(stderr, "dlclose: %s\n", dlerror());
        std::exit(1);
    }
    std::puts("dlclose OK");

    std::puts("driver OK");
    check("delegate_latch", delegate_latch, 1);
    check("callback_result", callback_result, 7);
    check("blocked_callback_result", blocked_callback_result, -1);
    check("thunk_result", thunk_result, 7);
    check("deadline_reuse", reused, 1);
    check("parallel_sum", looped, 4950);
    check("parallel_joined", loop_joined ? 1 : 0, 1);
    check("parallel_after_quiesce", looped_again, 4950);
    check("parallel_left", loop_left, 0);
    return 0;
}
