#include "dn2cpp_metadata_native.h"
// dn2cpp_threading.cpp — threading primitives of the dn2cpp runtime:
// Parallel.For/ForEach/Invoke, SemaphoreSlim,
// ManualResetEvent(Slim) / AutoResetEvent, CountdownEvent / Barrier,
// ReaderWriterLockSlim, and System.Threading.Timer.

#include "dn2cpp_core.h"
#include "dn2cpp_wait_condition.h"
#include <algorithm>
#include <functional> // std::less orders unrelated event pointers
#include <optional>
#include <system_error> // a refused std::thread
#include <chrono>  // DateTime.Now/UtcNow wall clock
#include <ctime>   // localtime_r for DateTime.Now local components
#include <string>  // Path/File/Environment helpers
#include <vector>  // Path.GetFullPath segment stack
#ifndef _WIN32
#include <dlfcn.h> // dlsym for dn2cpp_native_library_get_symbol
#endif
#if defined(DN2CPP_USE_BOEHM_GC) && defined(__APPLE__)
#include <dlfcn.h>          // dladdr — locate the image holding the runtime
#include <mach-o/getsect.h> // getsegmentdata — its __DATA segment bounds
#include <mach-o/loader.h>  // mach_header_64
#endif
#include <cstdio>   // File read/write (fopen/fread/fwrite)
#include <cerrno>   // File.Delete errno/ENOENT
#include <cstdlib>  // Environment.GetEnvironmentVariable getenv
#include <cstring>  // Type.Assembly identity name compare (dn2cpp_assembly_equals)
#ifdef _MSC_VER
#include <malloc.h> // _aligned_malloc/_aligned_realloc/_aligned_free (no std::aligned_alloc on MSVC)
#endif
#ifdef _WIN32
// GetLastError() for dn2cpp_pinvoke_capture_last_error. NOMINMAX / WIN32_LEAN_AND_MEAN
// are project-wide compile definitions (runtime/CMakeLists.txt's MSVC arm), not
// repeated here — see platform/windows/dn2cpp_pal_windows.cpp's header comment.
#include <windows.h>
#include <io.h>     // _setmode / _fileno — put stdout/stderr in binary mode at init
#include <fcntl.h>  // _O_BINARY
#endif
#include <thread>              // real OS threads (Thread, worker pool)
#include <mutex>               // scheduler run-queue + task-completion + console locks
#include <condition_variable> // task_block sleeps until a cross-thread completion
#include <atomic>             // g_inflight_async_tasks, real Interlocked
#include <deque>             // Task.Run worker-pool work queue
#include <new>               // placement new (in-place ctor of a GC-allocated Timer)

// Allocation-size query for NativeMemory.AlignedRealloc routes through the PAL
// (malloc_size on macOS, malloc_usable_size on glibc/musl/BSD).
#include "platform/dn2cpp_pal.h"

#include "dn2cpp_runtime_internal.h" // cross-TU internals of the split runtime unit

// ===== Parallel.For / ForEach / Invoke (real fan-out, deterministic join barrier) ====
// A data-parallel loop runs its body across up to hardware_concurrency OS threads, each
// taking a contiguous chunk of the index space, and BLOCKS until every chunk finishes — a
// deterministic join barrier (the call returns only once all iterations are done, so a
// gate that reads results after the call is fully deterministic vs real .NET). Its threads
// are deliberately separate from the Task.Run worker pool so it cannot interact with the
// async bridge. The exceptions the iterations throw are collected and rethrown on the
// calling thread after the join, wrapped in one AggregateException.

// One-argument multicast-aware delegate invokes (Action<int>/<long>/<float>/<double>/<T>),
// mirroring dn2cpp_action_invoke but passing the per-element argument.
static void dn2cpp_action_invoke_i4(Dn2CppObject* del, int32_t arg)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_i4(dg->prev, arg);
    reinterpret_cast<void (*)(Dn2CppObject*, int32_t)>(dg->method)(dg->target, arg);
}
static void dn2cpp_action_invoke_i8(Dn2CppObject* del, int64_t arg)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_i8(dg->prev, arg);
    reinterpret_cast<void (*)(Dn2CppObject*, int64_t)>(dg->method)(dg->target, arg);
}
static void dn2cpp_action_invoke_r4(Dn2CppObject* del, float arg)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_r4(dg->prev, arg);
    reinterpret_cast<void (*)(Dn2CppObject*, float)>(dg->method)(dg->target, arg);
}
static void dn2cpp_action_invoke_r8(Dn2CppObject* del, double arg)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_r8(dg->prev, arg);
    reinterpret_cast<void (*)(Dn2CppObject*, double)>(dg->method)(dg->target, arg);
}
// (the reference-element form is dn2cpp_paramthread_invoke — same {target,method} shape)

// ---- ParallelLoopState (Break/Stop) ----
// One Dn2CppParallelLoopShared is allocated on the calling thread's stack for the
// whole duration of one Parallel.For/ForEach(..., Action<T, ParallelLoopState>) call
// (it outlives every iteration, since dn2cpp_parallel_run returns after the last one)
// and is shared by all of them. Each iteration gets its own short-lived
// Dn2CppParallelLoopState wrapping a pointer to that shared block plus its OWN
// iteration index — needed for ShouldExitCurrentIteration's "index greater than the
// break point" rule, confirmed against real .NET: Break() lets iterations with index
// <= the break point keep running, only later ones stop being scheduled; Stop() halts
// scheduling unconditionally, with no index rule.
struct Dn2CppParallelLoopShared
{
    std::atomic<int8_t> stopped{ 0 };
    std::atomic<int8_t> broken{ 0 };
    std::atomic<int8_t> exceptional{ 0 };
    std::atomic<int64_t> lowestBreak{ INT64_MAX }; // INT64_MAX sentinel = no Break() yet
};
struct Dn2CppParallelLoopState : Dn2CppObject
{
    Dn2CppParallelLoopShared* shared;
    int64_t iteration;
};
extern const Dn2CppType dn2cpp_parallel_loop_state_type_obj;
const Dn2CppTypeInfo dn2cpp_parallel_loop_state_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.Tasks.ParallelLoopState", nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppParallelLoopState), 0, 0, 0, 0, 0, nullptr }, &dn2cpp_parallel_loop_state_type_obj);
const Dn2CppType dn2cpp_parallel_loop_state_type_obj = { { &dn2cpp_type_type }, &dn2cpp_parallel_loop_state_type };

static Dn2CppObject* dn2cpp_parallel_loop_state_new(Dn2CppParallelLoopShared* shared, int64_t iteration)
{
    auto* s = static_cast<Dn2CppParallelLoopState*>(dn2cpp_alloc(sizeof(Dn2CppParallelLoopState)));
    s->type = &dn2cpp_parallel_loop_state_type;
    s->shared = shared;
    s->iteration = iteration;
    return s;
}

// Stop()-after-Break() / Break()-after-Stop() are mutually exclusive for the lifetime
// of one loop call (verified against real .NET: the SECOND call throws, with the
// exact wording below; calling the SAME method twice — Break-after-Break,
// Stop-after-Stop — is idempotent and does not throw).
void dn2cpp_parallel_loop_state_break(Dn2CppObject* state)
{
    auto* s = reinterpret_cast<Dn2CppParallelLoopState*>(state);
    auto* sh = s->shared;
    if (sh->stopped.load(std::memory_order_acquire))
    {
        const char* msg = "Break was called after Stop was called.";
        dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
            dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
    }
    sh->broken.store(1, std::memory_order_release);
    int64_t cur = sh->lowestBreak.load(std::memory_order_relaxed);
    while (s->iteration < cur
        && !sh->lowestBreak.compare_exchange_weak(cur, s->iteration, std::memory_order_acq_rel, std::memory_order_relaxed))
    {
    }
}

void dn2cpp_parallel_loop_state_stop(Dn2CppObject* state)
{
    auto* s = reinterpret_cast<Dn2CppParallelLoopState*>(state);
    auto* sh = s->shared;
    if (sh->broken.load(std::memory_order_acquire))
    {
        const char* msg = "Stop was called after Break was called.";
        dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
            dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
    }
    sh->stopped.store(1, std::memory_order_release);
}

// ShouldExitCurrentIteration: true once Stop() has been called by anyone (no index
// rule), once an unhandled exception escaped any iteration of this loop, or once
// Break() has been called and THIS iteration's index is greater than the lowest
// break point (an iteration at or before the break point keeps running).
int32_t dn2cpp_parallel_loop_state_should_exit_current_iteration(Dn2CppObject* state)
{
    auto* s = reinterpret_cast<Dn2CppParallelLoopState*>(state);
    auto* sh = s->shared;
    if (sh->stopped.load(std::memory_order_acquire))
        return 1;
    if (sh->exceptional.load(std::memory_order_acquire))
        return 1;
    if (sh->broken.load(std::memory_order_acquire) && s->iteration > sh->lowestBreak.load(std::memory_order_acquire))
        return 1;
    return 0;
}

int32_t dn2cpp_parallel_loop_state_is_stopped(Dn2CppObject* state)
{
    return reinterpret_cast<Dn2CppParallelLoopState*>(state)->shared->stopped.load(std::memory_order_acquire);
}

int32_t dn2cpp_parallel_loop_state_is_exceptional(Dn2CppObject* state)
{
    return reinterpret_cast<Dn2CppParallelLoopState*>(state)->shared->exceptional.load(std::memory_order_acquire);
}

int32_t dn2cpp_parallel_loop_state_lowest_break_has_value(Dn2CppObject* state)
{
    return reinterpret_cast<Dn2CppParallelLoopState*>(state)->shared->broken.load(std::memory_order_acquire);
}

int64_t dn2cpp_parallel_loop_state_lowest_break_value(Dn2CppObject* state)
{
    return reinterpret_cast<Dn2CppParallelLoopState*>(state)->shared->lowestBreak.load(std::memory_order_acquire);
}

static Dn2CppParallelLoopResult dn2cpp_parallel_loop_result_from_shared(const Dn2CppParallelLoopShared* sh)
{
    bool stopped = sh->stopped.load(std::memory_order_acquire);
    bool broken = sh->broken.load(std::memory_order_acquire);
    Dn2CppParallelLoopResult r;
    r.isCompleted = (!stopped && !broken) ? 1 : 0;
    r.hasLowestBreak = broken ? 1 : 0;
    r.lowestBreakIteration = broken ? sh->lowestBreak.load(std::memory_order_acquire) : -1;
    return r;
}

// Two-argument multicast-aware delegate invokes for the Action<int|long|float|double,
// ParallelLoopState> body overloads, mirroring the one-argument invokes above but
// passing the per-iteration ParallelLoopState as a trailing Dn2CppObject* argument.
static void dn2cpp_action_invoke_i4_state(Dn2CppObject* del, int32_t arg, Dn2CppObject* state)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_i4_state(dg->prev, arg, state);
    reinterpret_cast<void (*)(Dn2CppObject*, int32_t, Dn2CppObject*)>(dg->method)(dg->target, arg, state);
}
static void dn2cpp_action_invoke_i8_state(Dn2CppObject* del, int64_t arg, Dn2CppObject* state)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_i8_state(dg->prev, arg, state);
    reinterpret_cast<void (*)(Dn2CppObject*, int64_t, Dn2CppObject*)>(dg->method)(dg->target, arg, state);
}
static void dn2cpp_action_invoke_r4_state(Dn2CppObject* del, float arg, Dn2CppObject* state)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_r4_state(dg->prev, arg, state);
    reinterpret_cast<void (*)(Dn2CppObject*, float, Dn2CppObject*)>(dg->method)(dg->target, arg, state);
}
static void dn2cpp_action_invoke_r8_state(Dn2CppObject* del, double arg, Dn2CppObject* state)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_action_invoke_r8_state(dg->prev, arg, state);
    reinterpret_cast<void (*)(Dn2CppObject*, double, Dn2CppObject*)>(dg->method)(dg->target, arg, state);
}
// Reference-element ForEach<T> with state: T arrives as a Dn2CppObject*, mirroring
// dn2cpp_paramthread_invoke but with the trailing ParallelLoopState argument.
void dn2cpp_paramthread_invoke_state(Dn2CppObject* del, Dn2CppObject* arg, Dn2CppObject* state)
{
    if (del == nullptr) return;
    auto* dg = reinterpret_cast<Dn2CppDelegate*>(del);
    if (dg->prev != nullptr) dn2cpp_paramthread_invoke_state(dg->prev, arg, state);
    reinterpret_cast<void (*)(Dn2CppObject*, Dn2CppObject*, Dn2CppObject*)>(dg->method)(dg->target, arg, state);
}

// ---- Threads for Parallel loops ----
// Up to hardware_concurrency - 1 helpers are kept between loops, apart from the Task.Run
// pool, so a loop never waits behind queued tasks. A loop that finds none idle (a nested
// or a concurrent one) spawns threads for itself and joins them.
//
// An iteration may wait for another one, so every chunk needs a thread while the others
// run: as long as a chunk is unclaimed, a recruit is on its way. The caller claims chunks
// too once its own is done, so it waits only for chunks that are running.
struct Dn2CppParallelJob;
struct Dn2CppParallelHelper
{
    std::condition_variable wake;
    Dn2CppParallelJob* job = nullptr;     // from the recruiting until the arrival
    Dn2CppParallelHelper* next = nullptr; // in g_parallel_idle or in its job's recruits
    std::thread thread;
};

static std::mutex& g_parallel_mtx = dn2cpp_never_destroyed<std::mutex>();
static std::condition_variable& g_parallel_cv = dn2cpp_never_destroyed<std::condition_variable>(); // the quiescer waits here
// All guarded by g_parallel_mtx. The handles are retained for dn2cpp_runtime_quiesce.
static std::vector<Dn2CppParallelHelper*>& g_parallel_helpers =
    dn2cpp_never_destroyed<std::vector<Dn2CppParallelHelper*>>();
static Dn2CppParallelHelper* g_parallel_idle = nullptr;
static size_t g_parallel_live = 0;    // helpers still inside their loop
static bool g_parallel_stop = false;  // for good: helpers leave, and loops recruit none of them

static int64_t dn2cpp_parallel_width()
{
    static const unsigned hw = std::thread::hardware_concurrency();
    return hw == 0 ? 4 : static_cast<int64_t>(hw);
}

// One loop, on its caller's stack. g_parallel_mtx guards everything about its threads.
struct Dn2CppParallelJob
{
    // One node per iteration that threw, across all threads, kept in ascending
    // iteration order so the aggregated InnerExceptions are deterministic despite
    // the non-deterministic parallel completion order. The nodes are GC-allocated
    // and chained from `excHead`, which the caller's (GC-registered) stack roots
    // for the whole call — a malloc container would hide the exception objects from
    // the collector while later iterations (or the array allocation after the join)
    // can still trigger a collection.
    struct ExcNode
    {
        int64_t index;
        Dn2CppObject* exc;
        ExcNode* next;
    };

    void* ctx;
    void (*fn)(void*, int64_t);
    Dn2CppParallelLoopShared* loopShared;
    int64_t span;   // iterations per chunk; the first `rem` chunks have one more
    int64_t rem;
    int64_t shared; // chunks for any thread; the one after them is the caller's own
    int64_t claimed = 0;
    int64_t recruited = 0; // threads on their way
    int64_t working = 0;   // threads that have arrived and not left
    Dn2CppParallelHelper* recruits = nullptr;
    std::vector<std::thread> threads; // spawned for this loop
    Dn2CppWaitCondition finished;     // working is zero
    std::mutex excMtx;
    ExcNode* excHead = nullptr;
    int32_t excCount = 0;
};

// Each iteration runs under its own try so one throw never skips later iterations
// (matching Parallel.Invoke, which runs every action). Not inlined: the frame of an
// idle helper must not hold on to objects of a finished loop.
DN2CPP_NOINLINE static void dn2cpp_parallel_run_chunk(Dn2CppParallelJob* job, int64_t chunk)
{
    Dn2CppParallelLoopShared* loopShared = job->loopShared;
    int64_t lo = chunk * job->span + std::min(chunk, job->rem);
    int64_t hi = lo + job->span + (chunk < job->rem ? 1 : 0);
    for (int64_t i = lo; i < hi; i++)
    {
        // ParallelLoopState callers only: once Stop()/an unhandled exception has
        // been observed, stop starting further iterations outright; once Break()
        // has been observed, stop starting iterations past the lowest break point.
        // Both conditions are monotonic (stopped/exceptional only ever flip on,
        // lowestBreak only ever shrinks), so once true for index i it stays true
        // for every later i in this chunk — breaking out of the loop entirely is
        // safe, not just skipping this one iteration. The state-less entry points
        // (loopShared == nullptr) keep running every iteration, unchanged.
        if (loopShared != nullptr)
        {
            if (loopShared->stopped.load(std::memory_order_acquire)
                || loopShared->exceptional.load(std::memory_order_acquire))
                break;
            if (loopShared->broken.load(std::memory_order_acquire)
                && i > loopShared->lowestBreak.load(std::memory_order_acquire))
                break;
        }
        try
        {
            job->fn(job->ctx, i);
        }
        catch (const Dn2CppException& e)
        {
            // Copy the exception object out of the __cxa exception buffer (malloc,
            // never scanned) into this frame FIRST: the node allocation below can
            // itself trigger a collection, and at that point this local is the only
            // GC-visible reference.
            Dn2CppObject* excObj = e.obj;
            if (loopShared != nullptr)
                loopShared->exceptional.store(1, std::memory_order_release);
            auto* node = static_cast<Dn2CppParallelJob::ExcNode*>(dn2cpp_alloc(sizeof(Dn2CppParallelJob::ExcNode)));
            node->index = i;
            node->exc = excObj;
            dn2cpp_exc_inflight_pop(excObj); // rooted via the node chain from here
            std::lock_guard<std::mutex> lk(job->excMtx);
            // Insert in ascending index order (indices are unique across chunks).
            Dn2CppParallelJob::ExcNode** pp = &job->excHead;
            while (*pp != nullptr && (*pp)->index < i)
                pp = &(*pp)->next;
            dn2cpp_gc_store_ref(&node->next, *pp);
            *pp = node;
            dn2cpp_gc_write_barrier_if_heap(pp); // pp names a heap node or the stack head
            job->excCount++;
        }
    }
}

static void dn2cpp_parallel_helper_main(Dn2CppParallelHelper* self);
static void dn2cpp_parallel_thread_main(Dn2CppParallelJob* job);

// Empty when the system refuses a new thread.
template<class Arg>
static std::thread dn2cpp_parallel_spawn(void (*main)(Arg*), Arg* arg)
{
    try
    {
        return std::thread(main, arg);
    }
    catch (const std::system_error&)
    {
        return {};
    }
}

static bool dn2cpp_parallel_add_helper_locked()
{
    if (static_cast<int64_t>(g_parallel_helpers.size()) >= dn2cpp_parallel_width() - 1)
        return false;
    auto* helper = new Dn2CppParallelHelper();
    helper->thread = dn2cpp_parallel_spawn(dn2cpp_parallel_helper_main, helper);
    if (!helper->thread.joinable())
    {
        delete helper;
        return false;
    }
    g_parallel_helpers.push_back(helper);
    g_parallel_live++;
    helper->next = g_parallel_idle;
    g_parallel_idle = helper;
    return true;
}

// Brings threads until `enough` are on their way or every unclaimed chunk has one. When
// the system refuses a new thread, the rest is left to the threads that are there.
static void dn2cpp_parallel_recruit(Dn2CppParallelJob* job, std::unique_lock<std::mutex>& lock, int64_t enough)
{
    while (job->recruited < enough && job->recruited < job->shared - job->claimed)
    {
        // Counted from here on: an iteration that is running may already wait for a task
        // that one of the unclaimed chunks completes.
        dn2cpp_timer_principal_join();
        job->recruited++;
        if (!g_parallel_stop && (g_parallel_idle != nullptr || dn2cpp_parallel_add_helper_locked()))
        {
            Dn2CppParallelHelper* helper = g_parallel_idle;
            g_parallel_idle = helper->next;
            helper->job = job;
            helper->next = job->recruits;
            job->recruits = helper;
            helper->wake.notify_one();
            continue;
        }
        // Spawned outside the lock, which other loops need. The calling thread keeps the
        // job alive until the handle is stored.
        lock.unlock();
        std::thread thread = dn2cpp_parallel_spawn(dn2cpp_parallel_thread_main, job);
        lock.lock();
        if (!thread.joinable())
        {
            job->recruited--;
            dn2cpp_timer_principal_leave();
            return;
        }
        job->threads.push_back(std::move(thread));
    }
}

// Claims and runs chunks until none is left. The lock is held on entry and on return.
static void dn2cpp_parallel_work(Dn2CppParallelJob* job, std::unique_lock<std::mutex>& lock, bool caller)
{
    while (job->claimed < job->shared)
    {
        int64_t chunk = job->claimed++;
        dn2cpp_parallel_recruit(job, lock, caller ? 2 : job->recruited + 2);
        lock.unlock();
        dn2cpp_parallel_run_chunk(job, chunk);
        if (!caller)
        {
            // A context or an await that this chunk leaves behind must not reach the next
            // one. Thread statics stay, as they do on a pool thread.
            dn2cpp_thread_contexts_release();
            dn2cpp_sched_leave_thread();
        }
        lock.lock();
    }
}

// The part of a loop that a thread other than its caller runs.
static void dn2cpp_parallel_arrive(Dn2CppParallelJob* job, std::unique_lock<std::mutex>& lock)
{
    job->recruited--;
    job->working++;
    dn2cpp_parallel_work(job, lock, false);
    // Under the lock: the caller cannot return, and end the job, before it is released.
    if (--job->working == 0)
        job->finished.notify_all();
}

static void dn2cpp_parallel_thread_main(Dn2CppParallelJob* job)
{
    Dn2CppGCThread guard; // a spawned worker must register with the GC
    dn2cpp_timer_principal_mark_self();
    {
        std::unique_lock<std::mutex> lock(g_parallel_mtx);
        dn2cpp_parallel_arrive(job, lock);
    }
    dn2cpp_timer_principal_leave();
}

static void dn2cpp_parallel_helper_main(Dn2CppParallelHelper* self)
{
    Dn2CppGCThread guard;
    dn2cpp_timer_principal_mark_self();
    std::unique_lock<std::mutex> lock(g_parallel_mtx);
    for (;;)
    {
        if (Dn2CppParallelJob* job = self->job)
        {
            self->job = nullptr;
            auto** link = &job->recruits;
            while (*link != self)
                link = &(*link)->next;
            *link = self->next;
            dn2cpp_parallel_arrive(job, lock);
            // Idle before the lock is released, so the caller's next loop finds it.
            self->next = g_parallel_idle;
            g_parallel_idle = self;
            lock.unlock();
            dn2cpp_timer_principal_leave();
            lock.lock();
        }
        else if (g_parallel_stop)
            break;
        else
            self->wake.wait(lock);
    }
    if (--g_parallel_live == 0)
        g_parallel_cv.notify_all();
}

int32_t dn2cpp_parallel_quiesce(std::chrono::steady_clock::time_point deadline, bool infinite)
{
    std::vector<Dn2CppParallelHelper*> helpers;
    {
        std::unique_lock<std::mutex> lock(g_parallel_mtx);
        g_parallel_stop = true;
        for (Dn2CppParallelHelper* helper : g_parallel_helpers)
            helper->wake.notify_one();
        auto left = [] { return g_parallel_live == 0; };
        bool clean = true;
        if (infinite)
            g_parallel_cv.wait(lock, left);
        else
            clean = g_parallel_cv.wait_until(lock, deadline, left);
        if (!clean)
            return -1; // the records stay: a straggler reads its own, and a later call joins it
        helpers.swap(g_parallel_helpers);
        g_parallel_idle = nullptr;
    }
    int32_t joined = 0;
    for (Dn2CppParallelHelper* helper : helpers)
    {
        if (helper->thread.joinable())
        {
            helper->thread.join();
            joined++;
        }
        delete helper;
    }
    return joined;
}

// Run fn(ctx, i) for i in [0, count) across contiguous chunks on up to
// hardware_concurrency OS threads; block until all complete. The last chunk always runs
// on the (already GC-registered) calling thread.
static void dn2cpp_parallel_run(int64_t count, void* ctx, void (*fn)(void*, int64_t), int32_t maxDop,
    Dn2CppParallelLoopShared* loopShared)
{
    if (count <= 0)
        return;
    int64_t nthreads = std::min(dn2cpp_parallel_width(), count);
    if (maxDop > 0 && static_cast<int64_t>(maxDop) < nthreads)
        nthreads = static_cast<int64_t>(maxDop);

    Dn2CppParallelJob job{ ctx, fn, loopShared, count / nthreads, count % nthreads, nthreads - 1 };
    if (job.shared > 0)
    {
        std::unique_lock<std::mutex> lock(g_parallel_mtx);
        dn2cpp_parallel_recruit(&job, lock, 2);
    }
    dn2cpp_parallel_run_chunk(&job, job.shared);
    if (job.shared > 0)
    {
        std::unique_lock<std::mutex> lock(g_parallel_mtx);
        dn2cpp_parallel_work(&job, lock, true);
        // Helpers that have not arrived are not waited for.
        int absent = 0;
        while (Dn2CppParallelHelper* helper = job.recruits)
        {
            job.recruits = helper->next;
            helper->job = nullptr;
            helper->next = g_parallel_idle;
            g_parallel_idle = helper;
            absent++;
        }
        if (absent > 0)
        {
            // Before the wait: an iteration still running may be waiting in vain.
            lock.unlock();
            dn2cpp_timer_principal_leave(absent);
            lock.lock();
        }
        job.finished.wait(lock, [&] { return job.working == 0; });
        lock.unlock();
        for (std::thread& thread : job.threads)
            thread.join();
    }

    if (job.excHead != nullptr)
    {
        // The chain is already in iteration order; `excHead` stays live across the
        // array allocation (it is read below), keeping every exception rooted while
        // dn2cpp_newarr_ref may collect.
        Dn2CppArrayRef* inner = dn2cpp_newarr_ref(job.excCount);
        int32_t k = 0;
        for (auto* n = job.excHead; n != nullptr; n = n->next)
            dn2cpp_gc_store_ref(&inner->data[k++], n->exc);
        // Real .NET Parallel.* always wraps in an AggregateException — even a single
        // iteration's exception.
        dn2cpp_throw(dn2cpp_aggregate_exception_new(inner));
    }
}

void dn2cpp_parallel_for_i4(int32_t from, int32_t to, Dn2CppObject* body, int32_t maxDop)
{
    struct Ctx { Dn2CppObject* body; int32_t from; };
    Ctx c{ body, from };
    dn2cpp_parallel_run(static_cast<int64_t>(to) - static_cast<int64_t>(from), &c,
        [](void* p, int64_t k) {
            auto* c = static_cast<Ctx*>(p);
            dn2cpp_action_invoke_i4(c->body, c->from + static_cast<int32_t>(k));
        }, maxDop, nullptr);
}

void dn2cpp_parallel_for_i8(int64_t from, int64_t to, Dn2CppObject* body, int32_t maxDop)
{
    struct Ctx { Dn2CppObject* body; int64_t from; };
    Ctx c{ body, from };
    dn2cpp_parallel_run(to - from, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_action_invoke_i8(c->body, c->from + k);
    }, maxDop, nullptr);
}

// Every action is screened before the first one runs, as in .NET.
void dn2cpp_parallel_invoke(Dn2CppArrayRef* actions, int32_t maxDop)
{
    if (actions == nullptr)
        dn2cpp_throw_argument_null_param("actions");
    for (int32_t i = 0; i < actions->length; i++)
    {
        if (actions->data[i] == nullptr)
            dn2cpp_throw_sr0(&dn2cpp_argument_exception_type,
                DN2CPP_SR_PARALLEL_INVOKE_ACTION_NULL);
    }
    dn2cpp_parallel_run(actions->length, actions, [](void* p, int64_t k) {
        auto* a = static_cast<Dn2CppArrayRef*>(p);
        dn2cpp_action_invoke(a->data[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_ref_n(Dn2CppArrayRef* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    struct Ctx { Dn2CppArrayRef* src; Dn2CppObject* body; };
    Ctx c{ src, body };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_paramthread_invoke(c->body, c->src->data[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_ref(Dn2CppArrayRef* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    dn2cpp_parallel_foreach_ref_n(src, src->length, body, maxDop);
}

void dn2cpp_parallel_foreach_i4_n(Dn2CppArrayI4* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    struct Ctx { Dn2CppArrayI4* src; Dn2CppObject* body; };
    Ctx c{ src, body };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_action_invoke_i4(c->body, c->src->data[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_i4(Dn2CppArrayI4* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    dn2cpp_parallel_foreach_i4_n(src, src->length, body, maxDop);
}

void dn2cpp_parallel_foreach_i8_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; };
    Ctx c{ src, body };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_action_invoke_i8(c->body, reinterpret_cast<int64_t*>(c->src->data)[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_i8(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    dn2cpp_parallel_foreach_i8_n(src, src->length, body, maxDop);
}

void dn2cpp_parallel_foreach_r4_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; };
    Ctx c{ src, body };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_action_invoke_r4(c->body, reinterpret_cast<float*>(c->src->data)[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_r4(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    dn2cpp_parallel_foreach_r4_n(src, src->length, body, maxDop);
}

void dn2cpp_parallel_foreach_r8_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; };
    Ctx c{ src, body };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        dn2cpp_action_invoke_r8(c->body, reinterpret_cast<double*>(c->src->data)[k]);
    }, maxDop, nullptr);
}

void dn2cpp_parallel_foreach_r8(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
        return;
    dn2cpp_parallel_foreach_r8_n(src, src->length, body, maxDop);
}

// ---- Action<int|long|T, ParallelLoopState> body forms ----
// Like the state-less entry points above, but a Dn2CppParallelLoopShared lives on this
// (calling) thread's stack for the whole call — safe because dn2cpp_parallel_run
// returns only after the last iteration — and each iteration gets its
// own freshly allocated ParallelLoopState wrapping it plus that iteration's index. For
// ForEach, "iteration index" is the source array position (0-based), not the element
// value: real .NET's LowestBreakIteration after Parallel.ForEach(int[], ...) reports
// the array position the Break()-calling element was found at, not its value
// (confirmed against real .NET).
Dn2CppParallelLoopResult dn2cpp_parallel_for_i4_state(int32_t from, int32_t to, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    struct Ctx { Dn2CppObject* body; int32_t from; Dn2CppParallelLoopShared* shared; };
    Ctx c{ body, from, &shared };
    dn2cpp_parallel_run(static_cast<int64_t>(to) - static_cast<int64_t>(from), &c,
        [](void* p, int64_t k) {
            auto* c = static_cast<Ctx*>(p);
            int32_t i = c->from + static_cast<int32_t>(k);
            Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, i);
            dn2cpp_action_invoke_i4_state(c->body, i, state);
        }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_for_i8_state(int64_t from, int64_t to, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    struct Ctx { Dn2CppObject* body; int64_t from; Dn2CppParallelLoopShared* shared; };
    Ctx c{ body, from, &shared };
    dn2cpp_parallel_run(to - from, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        int64_t i = c->from + k;
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, i);
        dn2cpp_action_invoke_i8_state(c->body, i, state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_ref_state_n(Dn2CppArrayRef* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    if (src == nullptr)
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    struct Ctx { Dn2CppArrayRef* src; Dn2CppObject* body; Dn2CppParallelLoopShared* shared; };
    Ctx c{ src, body, &shared };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, k);
        dn2cpp_paramthread_invoke_state(c->body, c->src->data[k], state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_ref_state(Dn2CppArrayRef* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
    {
        Dn2CppParallelLoopShared shared;
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    }
    return dn2cpp_parallel_foreach_ref_state_n(src, src->length, body, maxDop);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_i4_state_n(Dn2CppArrayI4* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    if (src == nullptr)
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    struct Ctx { Dn2CppArrayI4* src; Dn2CppObject* body; Dn2CppParallelLoopShared* shared; };
    Ctx c{ src, body, &shared };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, k);
        dn2cpp_action_invoke_i4_state(c->body, c->src->data[k], state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_i4_state(Dn2CppArrayI4* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
    {
        Dn2CppParallelLoopShared shared;
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    }
    return dn2cpp_parallel_foreach_i4_state_n(src, src->length, body, maxDop);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_i8_state_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    if (src == nullptr)
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; Dn2CppParallelLoopShared* shared; };
    Ctx c{ src, body, &shared };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, k);
        dn2cpp_action_invoke_i8_state(c->body, reinterpret_cast<int64_t*>(c->src->data)[k], state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_i8_state(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
    {
        Dn2CppParallelLoopShared shared;
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    }
    return dn2cpp_parallel_foreach_i8_state_n(src, src->length, body, maxDop);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_r4_state_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    if (src == nullptr)
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; Dn2CppParallelLoopShared* shared; };
    Ctx c{ src, body, &shared };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, k);
        dn2cpp_action_invoke_r4_state(c->body, reinterpret_cast<float*>(c->src->data)[k], state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_r4_state(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
    {
        Dn2CppParallelLoopShared shared;
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    }
    return dn2cpp_parallel_foreach_r4_state_n(src, src->length, body, maxDop);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_r8_state_n(Dn2CppArrayN* src, int32_t n, Dn2CppObject* body, int32_t maxDop)
{
    Dn2CppParallelLoopShared shared;
    if (src == nullptr)
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    struct Ctx { Dn2CppArrayN* src; Dn2CppObject* body; Dn2CppParallelLoopShared* shared; };
    Ctx c{ src, body, &shared };
    dn2cpp_parallel_run(n, &c, [](void* p, int64_t k) {
        auto* c = static_cast<Ctx*>(p);
        Dn2CppObject* state = dn2cpp_parallel_loop_state_new(c->shared, k);
        dn2cpp_action_invoke_r8_state(c->body, reinterpret_cast<double*>(c->src->data)[k], state);
    }, maxDop, &shared);
    return dn2cpp_parallel_loop_result_from_shared(&shared);
}

Dn2CppParallelLoopResult dn2cpp_parallel_foreach_r8_state(Dn2CppArrayN* src, Dn2CppObject* body, int32_t maxDop)
{
    if (src == nullptr)
    {
        Dn2CppParallelLoopShared shared;
        return dn2cpp_parallel_loop_result_from_shared(&shared);
    }
    return dn2cpp_parallel_foreach_r8_state_n(src, src->length, body, maxDop);
}

// System.Threading.Tasks.ParallelOptions — a single int field, GC-allocated for a
// uniform managed object header (no mutex; never mutated concurrently with a
// Parallel.* call reading it).
extern const Dn2CppType dn2cpp_parallel_options_type_obj;
const Dn2CppTypeInfo dn2cpp_parallel_options_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.Tasks.ParallelOptions", nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppParallelOptions), 0, 0, 0, 0, 0, dn2cpp_default_ctor_reflection }, &dn2cpp_parallel_options_type_obj);
const Dn2CppType dn2cpp_parallel_options_type_obj = { { &dn2cpp_type_type }, &dn2cpp_parallel_options_type };

Dn2CppObject* dn2cpp_parallel_options_new()
{
    auto* o = static_cast<Dn2CppParallelOptions*>(dn2cpp_alloc(sizeof(Dn2CppParallelOptions)));
    o->type = &dn2cpp_parallel_options_type;
    o->maxDop = -1;
    return o;
}

// ===== SemaphoreSlim / ManualResetEvent(Slim) / AutoResetEvent ===============
// SemaphoreSlim uses scanned GC storage so its waiter queue has the semaphore lifetime.
extern const Dn2CppType dn2cpp_semaphore_type_obj;
// Dn2CppSemaphore embeds a mutex and condition variable. A shallow clone cannot
// copy synchronization primitives or their ownership.
Dn2CppTypeInfo dn2cpp_semaphore_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.SemaphoreSlim", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_cctor_only_reflection }, &dn2cpp_semaphore_type_obj);
const Dn2CppType dn2cpp_semaphore_type_obj = { { &dn2cpp_type_type }, &dn2cpp_semaphore_type };
// ManualResetEvent and AutoResetEvent are sealed EventWaitHandle siblings.
// ManualResetEventSlim derives from Object. Each wrapper keeps its CLR type
// even though all use the same native signal state.
// WaitHandle's one public field, real .NET's whole surface for it (the hand-writing
// argument is at dn2cpp_primflds_bool in dn2cpp_typeinfo.cpp). The other four handles
// declare none, so their absent tables are already right.
static Dn2CppObject* dn2cpp_ownfld_waithandle_WaitTimeout(Dn2CppObject*)
{ int32_t v = 258; return dn2cpp_box(&dn2cpp_int32_type, &v, sizeof(v)); }
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_waithandle,
    { "WaitTimeout", &dn2cpp_waithandle_type, &dn2cpp_int32_type,
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_LITERAL,
      dn2cpp_ownfld_waithandle_WaitTimeout, nullptr, nullptr, 0, 0x8056, 0 },
);
extern const Dn2CppType dn2cpp_waithandle_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION(dn2cpp_waithandle_type_reflection, dn2cpp_ownflds_waithandle, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_OMITTED_NONPUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
Dn2CppTypeInfo dn2cpp_waithandle_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.WaitHandle", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, sizeof(Dn2CppWaitHandle), 0, DN2CPP_TF_ABSTRACT | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_waithandle_type_reflection }, &dn2cpp_waithandle_type_obj);
const Dn2CppType dn2cpp_waithandle_type_obj = { { &dn2cpp_type_type }, &dn2cpp_waithandle_type };
extern const Dn2CppType dn2cpp_event_type_obj;
const Dn2CppTypeInfo dn2cpp_event_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.EventWaitHandle", &dn2cpp_waithandle_type, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, sizeof(Dn2CppWaitHandle), 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, nullptr }, &dn2cpp_event_type_obj);
const Dn2CppType dn2cpp_event_type_obj = { { &dn2cpp_type_type }, &dn2cpp_event_type };
extern const Dn2CppType dn2cpp_manualresetevent_type_obj;
const Dn2CppTypeInfo dn2cpp_manualresetevent_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.ManualResetEvent", &dn2cpp_event_type, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_SEALED | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, nullptr }, &dn2cpp_manualresetevent_type_obj);
const Dn2CppType dn2cpp_manualresetevent_type_obj = { { &dn2cpp_type_type }, &dn2cpp_manualresetevent_type };
extern const Dn2CppType dn2cpp_autoresetevent_type_obj;
const Dn2CppTypeInfo dn2cpp_autoresetevent_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.AutoResetEvent", &dn2cpp_event_type, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_SEALED | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, nullptr }, &dn2cpp_autoresetevent_type_obj);
const Dn2CppType dn2cpp_autoresetevent_type_obj = { { &dn2cpp_type_type }, &dn2cpp_autoresetevent_type };
// Base nullptr — i.e. System.Object. ManualResetEventSlim is a lightweight
// non-WaitHandle type in real .NET, and stamping it under the event chain is exactly the
// over-accept this arrangement exists to avoid.
extern const Dn2CppType dn2cpp_manualreseteventslim_type_obj;
Dn2CppTypeInfo dn2cpp_manualreseteventslim_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.ManualResetEventSlim", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_default_ctor_with_cctor_reflection }, &dn2cpp_manualreseteventslim_type_obj);
const Dn2CppType dn2cpp_manualreseteventslim_type_obj = { { &dn2cpp_type_type }, &dn2cpp_manualreseteventslim_type };
extern const Dn2CppType dn2cpp_safewaithandle_type_obj;
Dn2CppTypeInfo dn2cpp_safewaithandle_type =
    dn2cpp_ti_with_typeobject({ "Microsoft.Win32.SafeHandles.SafeWaitHandle", &dn2cpp_safehandle_zero_or_minus_one_type, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_SEALED | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_default_ctor_reflection }, &dn2cpp_safewaithandle_type_obj);
const Dn2CppType dn2cpp_safewaithandle_type_obj = { { &dn2cpp_type_type }, &dn2cpp_safewaithandle_type };

struct Dn2CppSemaphore : Dn2CppObject
{
    std::mutex m;
    Dn2CppWaitCondition cv;
    int count;
    int maxCount;
    int waiters = 0;
    Dn2CppTask* asyncHead = nullptr;
    Dn2CppTask* asyncTail = nullptr;
    size_t previousOffset = 0;
    size_t nextOffset = 0;
};

// Only synchronization state lives here. An alias must not retain its donor
// WaitHandle or the different SafeWaitHandle that donor can subsequently adopt.
struct Dn2CppEvent
{
    std::mutex m;
    Dn2CppWaitCondition cv;
    bool signaled;
    bool manualReset;
    bool closed;
    bool pumpsTaskScheduler;
};

struct Dn2CppSafeWaitHandle : Dn2CppObject
{
    Dn2CppEvent* event;
    // DangerousGetHandle preserves the raw value after release. Its bits must
    // not keep a released event alive through a conservative heap scan.
    intptr_t hiddenHandle;
    bool ownsHandle;
    bool managedEvent;
    bool closed;
    uint32_t dangerousRefs;

    intptr_t handle() const { return ~hiddenHandle; }
};

// A task signals its original completion event even if a caller replaces its
// AsyncWaitHandle's public SafeWaitHandle.
struct Dn2CppTaskEventHandle : Dn2CppWaitHandle
{
    Dn2CppEvent* completion;
};

static std::mutex& g_wait_handle_mutex = dn2cpp_never_destroyed<std::mutex>();

Dn2CppObject* dn2cpp_semaphore_new(int32_t initial, int32_t maxCount)
{
    auto* s = new (dn2cpp_alloc(sizeof(Dn2CppSemaphore))) Dn2CppSemaphore();
    s->type = &dn2cpp_semaphore_type;
    s->count = initial;
    s->maxCount = maxCount;
    return s;
}

void dn2cpp_semaphore_wait(Dn2CppObject* o)
{
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    std::unique_lock<std::mutex> lk(s->m);
    ++s->waiters;
    s->cv.wait(lk, [s] { return s->count > 0; });
    --s->waiters;
    s->count--;
}

// ArgumentOutOfRangeException("timeout", timeout, sentence): a BCL TimeSpan overload
// passes the span itself as the ActualValue.
[[noreturn]] static void dn2cpp_throw_timeout_span(const char* sentence, int64_t ticks)
{
    Dn2CppTimeSpan span = { ticks };
    dn2cpp_throw_argument_out_of_range_actual(sentence, "timeout",
        dn2cpp_box(&dn2cpp_timespan_type, &span, sizeof(span)), dn2cpp_timespan_to_string(span));
}

int32_t dn2cpp_semaphore_timeout_ms(int32_t ms)
{
    if (ms < -1)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_SEMAPHORE_TIMEOUT, "millisecondsTimeout", ms);
    return ms;
}

int32_t dn2cpp_semaphore_timeout_ms_from_ticks(int64_t ticks)
{
    int64_t ms = static_cast<int64_t>(dn2cpp_timespan_total(Dn2CppTimeSpan{ticks}, 10000LL));
    if (ms < -1)
        dn2cpp_throw_timeout_span(dn2cpp_sr_text(DN2CPP_SR_SEMAPHORE_TIMESPAN_TIMEOUT), ticks);
    return ms > INT32_MAX ? INT32_MAX : static_cast<int32_t>(ms);
}

// SemaphoreSlim.Wait(int)/Wait(TimeSpan): wait up to ms for a token. Returns 1 if a token
// was taken, 0 on timeout. ms == 0 is a single immediate check (wait_for(0)); -1
// (Timeout.Infinite) is an infinite wait. Only the unchecked Wait(int) passes less, which
// .NET's elapsed-time test answers at once, as for 0.
int32_t dn2cpp_semaphore_wait_timeout(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_null_check(o);
    if (ms == -1)
    {
        dn2cpp_semaphore_wait(o);
        return 1;
    }
    if (ms < 0)
        ms = 0;
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    std::unique_lock<std::mutex> lk(s->m);
    ++s->waiters;
    bool acquired = s->cv.wait_for(lk, std::chrono::milliseconds(ms), [s] { return s->count > 0; });
    --s->waiters;
    if (!acquired)
        return 0;
    s->count--;
    return 1;
}

// The generated slots have TaskNode* type. Copy their pointer representation instead
// of accessing them through a differently typed Dn2CppTask** lvalue.
static Dn2CppTask* dn2cpp_semaphore_waiter_link(Dn2CppTask* task, size_t offset)
{
    Dn2CppTask* value;
    std::memcpy(&value, reinterpret_cast<char*>(task) + offset, sizeof(value));
    return value;
}

static void dn2cpp_semaphore_set_waiter_link(Dn2CppTask* task, size_t offset, Dn2CppTask* value)
{
    auto* slot = reinterpret_cast<char*>(task) + offset;
    std::memcpy(slot, &value, sizeof(value));
    dn2cpp_gc_write_barrier(slot);
}

// Called with the semaphore mutex held. The scanned semaphore and actual managed
// TaskNode links keep the queue alive only while its owner remains reachable.
static bool dn2cpp_semaphore_remove_waiter_locked(Dn2CppSemaphore* s, Dn2CppTask* task,
    size_t previousOffset, size_t nextOffset)
{
    Dn2CppTask* previous = dn2cpp_semaphore_waiter_link(task, previousOffset);
    Dn2CppTask* next = dn2cpp_semaphore_waiter_link(task, nextOffset);
    bool present = s->asyncHead == task || previous != nullptr;
    if (next != nullptr)
        dn2cpp_semaphore_set_waiter_link(next, previousOffset, previous);
    if (previous != nullptr)
        dn2cpp_semaphore_set_waiter_link(previous, nextOffset, next);
    if (s->asyncHead == task)
        dn2cpp_gc_store_ref(&s->asyncHead, next);
    if (s->asyncTail == task)
        dn2cpp_gc_store_ref(&s->asyncTail, previous);
    dn2cpp_semaphore_set_waiter_link(task, previousOffset, static_cast<Dn2CppTask*>(nullptr));
    dn2cpp_semaphore_set_waiter_link(task, nextOffset, static_cast<Dn2CppTask*>(nullptr));
    return present;
}

static Dn2CppTask* dn2cpp_semaphore_enqueue_locked(Dn2CppSemaphore* s, const Dn2CppTypeInfo* nodeType,
    size_t nodeSize, size_t previousOffset, size_t nextOffset)
{
    auto* task = static_cast<Dn2CppTask*>(dn2cpp_alloc(nodeSize));
    task->type = nodeType;
    dn2cpp_task_init_promise(task, nullptr, DN2CPP_TASK_ASYNC_CONTINUATIONS);
    if (s->asyncHead == nullptr)
    {
        dn2cpp_gc_store_ref(&s->asyncHead, task);
        s->previousOffset = previousOffset;
        s->nextOffset = nextOffset;
    }
    else
    {
        dn2cpp_semaphore_set_waiter_link(s->asyncTail, nextOffset, task);
        dn2cpp_semaphore_set_waiter_link(task, previousOffset, s->asyncTail);
    }
    dn2cpp_gc_store_ref(&s->asyncTail, task);
    return task;
}

Dn2CppTask* dn2cpp_semaphore_create_async_waiter(Dn2CppObject* o, const Dn2CppTypeInfo* nodeType,
    size_t nodeSize, size_t previousOffset, size_t nextOffset)
{
    dn2cpp_null_check(o);
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    std::lock_guard<std::mutex> lk(s->m);
    return dn2cpp_semaphore_enqueue_locked(s, nodeType, nodeSize, previousOffset, nextOffset);
}

struct Dn2CppSemaphoreDeadline
{
    Dn2CppSemaphore* semaphore;
    Dn2CppTask* waiter;
    std::chrono::steady_clock::time_point due;
};

static bool dn2cpp_semaphore_detach_deadline_locked(Dn2CppSemaphoreDeadline* deadline)
{
    auto* s = deadline->semaphore;
    return deadline->waiter->status == DN2CPP_TASK_PENDING
        && dn2cpp_semaphore_remove_waiter_locked(s, deadline->waiter, s->previousOffset, s->nextOffset);
}

static void dn2cpp_semaphore_discard(void* p)
{
    auto* deadline = static_cast<Dn2CppSemaphoreDeadline*>(p);
    std::lock_guard<std::mutex> lk(deadline->semaphore->m);
    // A retained semaphore can be used again after a clean host shutdown.
    dn2cpp_semaphore_detach_deadline_locked(deadline);
}

static void dn2cpp_semaphore_expire(void* p)
{
    auto* deadline = static_cast<Dn2CppSemaphoreDeadline*>(p);
    auto* s = deadline->semaphore;
    Dn2CppCont* ready = nullptr;
    {
        std::lock_guard<std::mutex> lk(s->m);
        // Release and expiry compete for the same queue node. Only the winner
        // settles the promise; an expired waiter never consumes a later permit.
        if (dn2cpp_semaphore_detach_deadline_locked(deadline))
        {
#if defined(__EMSCRIPTEN__) && !defined(__EMSCRIPTEN_PTHREADS__)
            dn2cpp_gc_store_ref(&deadline->waiter->workerKeepAlive, static_cast<void*>(nullptr));
#endif
            dn2cpp_task_try_set_result_deferred(deadline->waiter, 0, &ready);
        }
    }
    dn2cpp_task_dispatch_deferred(ready);
}

Dn2CppTask* dn2cpp_semaphore_wait_async_timeout(Dn2CppObject* o, int32_t ms,
    const Dn2CppTypeInfo* resultType, const Dn2CppTypeInfo* nodeType, size_t nodeSize, size_t prev, size_t next)
{
    dn2cpp_null_check(o);
    dn2cpp_semaphore_timeout_ms(ms);
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    Dn2CppTask* task;
    Dn2CppSemaphoreDeadline* deadline = nullptr;
    {
        std::lock_guard<std::mutex> lk(s->m);
        if (s->count > 0 || ms == 0)
        {
            bool acquired = s->count > 0;
            if (acquired) --s->count;
            return dn2cpp_task_stamp(dn2cpp_task_settled_bool(acquired), resultType);
        }
        task = dn2cpp_semaphore_enqueue_locked(s, nodeType, nodeSize, prev, next);
        if (ms > 0)
        {
            deadline = new (dn2cpp_alloc(sizeof(Dn2CppSemaphoreDeadline))) Dn2CppSemaphoreDeadline{};
            deadline->due = std::chrono::steady_clock::now() + std::chrono::milliseconds(ms);
            dn2cpp_gc_store_ref(&deadline->semaphore, s);
            dn2cpp_gc_store_ref(&deadline->waiter, task);
#if defined(__EMSCRIPTEN__) && !defined(__EMSCRIPTEN_PTHREADS__)
            // There is no deadline worker during a synchronous Web frame. Let
            // Release observe the due time even if the owner has not pumped.
            dn2cpp_gc_store_ref(&task->workerKeepAlive, static_cast<void*>(deadline));
#else
            // Release can win before the timer registration outside this lock.
            task->workerDispatch = DN2CPP_WORKER_DEADLINE;
#endif
        }
    }
    if (deadline != nullptr)
        dn2cpp_task_arm_wall_deadline(task, deadline->due, dn2cpp_semaphore_expire, dn2cpp_semaphore_discard, deadline);
    return task;
}

int32_t dn2cpp_semaphore_remove_async_waiter(Dn2CppObject* o, Dn2CppTask* task,
    size_t previousOffset, size_t nextOffset)
{
    dn2cpp_null_check(o);
    dn2cpp_null_check(task);
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    std::lock_guard<std::mutex> lk(s->m);
    return dn2cpp_semaphore_remove_waiter_locked(s, task, previousOffset, nextOffset);
}

int32_t dn2cpp_semaphore_release(Dn2CppObject* o, int32_t count)
{
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    int prev;
    Dn2CppCont* ready = nullptr;
    {
        std::lock_guard<std::mutex> lk(s->m);
        prev = s->count;
        s->count += count;
#if defined(__EMSCRIPTEN__) && !defined(__EMSCRIPTEN_PTHREADS__)
        std::chrono::steady_clock::time_point releasedAt{};
        bool sampledClock = false;
#endif
        while (s->asyncHead != nullptr && s->count > s->waiters)
        {
            Dn2CppTask* task = s->asyncHead;
            dn2cpp_semaphore_remove_waiter_locked(s, task, s->previousOffset, s->nextOffset);
            // On threaded hosts this is also CoreCLR's linearization point:
            // the still-queued waiter wins even if its timer was due but not
            // yet dispatched. Release does not consult another clock.
#if defined(__EMSCRIPTEN__) && !defined(__EMSCRIPTEN_PTHREADS__)
            auto* deadline = static_cast<Dn2CppSemaphoreDeadline*>(task->workerKeepAlive);
            if (deadline != nullptr && !sampledClock)
            {
                releasedAt = std::chrono::steady_clock::now();
                sampledClock = true;
            }
            bool acquired = deadline == nullptr || releasedAt < deadline->due;
            if (deadline != nullptr)
                dn2cpp_gc_store_ref(&task->workerKeepAlive, static_cast<void*>(nullptr));
#else
            constexpr bool acquired = true;
#endif
            if (acquired) --s->count;
            dn2cpp_task_try_set_result_deferred(task, acquired, &ready);
        }
    }
    for (int32_t i = 0; i < count; i++)
        s->cv.notify_one();
    // Statuses are published in FIFO order under s->m; callbacks may reenter it.
    dn2cpp_task_dispatch_deferred(ready);
    return prev;
}

int32_t dn2cpp_semaphore_count(Dn2CppObject* o)
{
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    std::lock_guard<std::mutex> lk(s->m);
    return s->count;
}

// SemaphoreSlim.WaitAsync([CancellationToken]) -> Task. An immediately available
// token completes synchronously with a pre-completed task — the common case for
// BufferedFileStreamStrategy's per-stream I/O serialization semaphore, whose
// callers await the acquire back-to-back. A contended acquire escapes the real
// blocking wait to the worker pool (dn2cpp_pool_submit, the Task.Run machinery):
// the returned task completes when a Release hands over a token, and the pool
// item's g_inflight_async_tasks count keeps an awaiting task_block asleep rather
// than deadlock-failing. FIFO fairness across concurrent pending waiters is not
// modeled (whichever blocked worker wakes first wins), matching the
// correctness-first minimal model.
static uint64_t dn2cpp_run_semaphore_wait(Dn2CppObject* sem)
{
    dn2cpp_semaphore_wait(sem);
    return 0;
}

Dn2CppTask* dn2cpp_semaphore_wait_async(Dn2CppObject* o, bool cancelable)
{
    auto* s = static_cast<Dn2CppSemaphore*>(o);
    {
        std::lock_guard<std::mutex> lk(s->m);
        if (s->count > 0)
        {
            s->count--;
            return dn2cpp_task_completed();
        }
    }
    return dn2cpp_pool_submit(o, &dn2cpp_run_semaphore_wait,
        cancelable ? 0 : DN2CPP_TASK_ASYNC_CONTINUATIONS);
}

#ifdef DN2CPP_USE_BOEHM_GC
static void GC_CALLBACK dn2cpp_destroy_event(void* storage, void*)
{
    static_cast<Dn2CppEvent*>(storage)->~Dn2CppEvent();
}
#endif

static Dn2CppEvent* dn2cpp_attach_new_event(Dn2CppWaitHandle* handle, bool initial,
    bool manualReset, bool pumpsTaskScheduler)
{
    auto* event = new (dn2cpp_alloc_atomic(sizeof(Dn2CppEvent))) Dn2CppEvent();
    event->signaled = initial;
    event->manualReset = manualReset;
    event->pumpsTaskScheduler = pumpsTaskScheduler;
#ifdef DN2CPP_USE_BOEHM_GC
    // A managed finalizer can still wait or signal through a reachable handle.
    // Run the native destructors only after that graph also becomes unreachable.
    GC_register_finalizer_unreachable(event, dn2cpp_destroy_event, nullptr, nullptr, nullptr);
#endif
    auto* safe = static_cast<Dn2CppSafeWaitHandle*>(
        dn2cpp_safewaithandle_new(reinterpret_cast<intptr_t>(event), 0));
    safe->managedEvent = true;
    dn2cpp_gc_store_ref(&safe->event, event);
    dn2cpp_gc_store_ref(&handle->association, static_cast<Dn2CppObject*>(safe));
    return event;
}

Dn2CppObject* dn2cpp_event_new(int32_t initial, int32_t manualReset, const Dn2CppTypeInfo* ti)
{
    if (manualReset != 0 && manualReset != 1)
        dn2cpp_throw_argument_param(DN2CPP_SR_INVALID_FLAG, "mode");
    auto* handle = static_cast<Dn2CppWaitHandle*>(dn2cpp_alloc(sizeof(Dn2CppWaitHandle)));
    handle->type = ti != nullptr ? ti : &dn2cpp_event_type;
    dn2cpp_attach_new_event(handle, initial != 0, manualReset != 0, false);
    return handle;
}

Dn2CppObject* dn2cpp_task_event_new()
{
    auto* handle = static_cast<Dn2CppTaskEventHandle*>(dn2cpp_alloc(sizeof(Dn2CppTaskEventHandle)));
    handle->type = &dn2cpp_manualresetevent_type;
    dn2cpp_gc_store_ref(&handle->completion, dn2cpp_attach_new_event(handle, false, true, true));
    return handle;
}

static Dn2CppSafeWaitHandle* dn2cpp_as_safe_handle(Dn2CppObject* o)
{
    if (o == nullptr)
        dn2cpp_throw_null_reference();
    return static_cast<Dn2CppSafeWaitHandle*>(o);
}

Dn2CppObject* dn2cpp_safewaithandle_new(intptr_t handle, int32_t ownsHandle)
{
    auto* safe = static_cast<Dn2CppSafeWaitHandle*>(dn2cpp_alloc(sizeof(Dn2CppSafeWaitHandle)));
    safe->type = &dn2cpp_safewaithandle_type;
    safe->hiddenHandle = ~handle;
    safe->ownsHandle = ownsHandle != 0;
    return safe;
}

static bool dn2cpp_is_runtime_event(Dn2CppObject* waitHandle)
{
    return waitHandle->type == &dn2cpp_event_type
        || waitHandle->type == &dn2cpp_manualresetevent_type
        || waitHandle->type == &dn2cpp_autoresetevent_type;
}

void dn2cpp_event_init(Dn2CppObject* receiver, int32_t initial, int32_t manualReset)
{
    if (receiver == nullptr)
        dn2cpp_throw_null_reference();
    auto* event = dn2cpp_event_new(initial, manualReset, &dn2cpp_event_type);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    dn2cpp_gc_store_ref(&static_cast<Dn2CppWaitHandle*>(receiver)->association, event);
}

// Under g_wait_handle_mutex, an initialized EventWaitHandle subclass keeps its
// public SafeWaitHandle on its native event. Other handles store it directly.
static Dn2CppWaitHandle* dn2cpp_waithandle_storage(Dn2CppObject* waitHandle)
{
    auto* wh = static_cast<Dn2CppWaitHandle*>(waitHandle);
    if (wh->association != nullptr && wh->association->type == &dn2cpp_event_type)
        return static_cast<Dn2CppWaitHandle*>(wh->association);
    return wh;
}

static Dn2CppSafeWaitHandle* dn2cpp_waithandle_safe_locked(Dn2CppObject* waitHandle, bool forWait)
{
    auto* wh = dn2cpp_waithandle_storage(waitHandle);
    if (wh->association == nullptr)
    {
        if (forWait)
            dn2cpp_throw_object_disposed();
        dn2cpp_gc_store_ref(&wh->association, dn2cpp_safewaithandle_new(0, 0));
    }
    return static_cast<Dn2CppSafeWaitHandle*>(wh->association);
}

Dn2CppObject* dn2cpp_waithandle_get_safe(Dn2CppObject* waitHandle)
{
    if (waitHandle == nullptr)
        dn2cpp_throw_null_reference();
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    return dn2cpp_waithandle_safe_locked(waitHandle, false);
}

void dn2cpp_waithandle_set_safe(Dn2CppObject* waitHandle, Dn2CppObject* safeHandle)
{
    if (waitHandle == nullptr)
        dn2cpp_throw_null_reference();
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    auto* wh = dn2cpp_waithandle_storage(waitHandle);
    // SafeWaitHandle's nullable setter clears the OS handle. The next getter returns
    // a stable invalid wrapper rather than null.
    dn2cpp_gc_store_ref(&wh->association, safeHandle != nullptr
        ? safeHandle : dn2cpp_safewaithandle_new(0, 0));
}

intptr_t dn2cpp_safewaithandle_get(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    return safe->handle();
}

int32_t dn2cpp_safewaithandle_is_invalid(Dn2CppObject* safeHandle)
{
    if (safeHandle == nullptr)
        return 1;
    auto* safe = static_cast<Dn2CppSafeWaitHandle*>(safeHandle);
    return safe->handle() == 0 || safe->handle() == static_cast<intptr_t>(-1) ? 1 : 0;
}

int32_t dn2cpp_safewaithandle_is_closed(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    return safe->closed ? 1 : 0;
}

static void dn2cpp_safewaithandle_release_locked(Dn2CppSafeWaitHandle* safe)
{
    auto* e = safe->event;
    dn2cpp_gc_store_ref(&safe->event, static_cast<Dn2CppEvent*>(nullptr));
    if (safe->managedEvent)
    {
        {
            std::lock_guard<std::mutex> lk(e->m);
            e->closed = true;
        }
        e->cv.notify_all();
    }
#ifdef _WIN32
    else if (safe->ownsHandle && !dn2cpp_safewaithandle_is_invalid(safe))
        ::CloseHandle(reinterpret_cast<HANDLE>(safe->handle()));
#endif
}

void dn2cpp_safewaithandle_close(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    if (safe->closed)
        return;
    safe->closed = true;
    // Close becomes visible immediately, but an OS handle protected by
    // DangerousAddRef stays live until the matching DangerousRelease.
    if (safe->dangerousRefs == 0)
        dn2cpp_safewaithandle_release_locked(safe);
}

void dn2cpp_safewaithandle_set_invalid(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    // SafeHandle.SetHandleAsInvalid suppresses release without changing the raw
    // handle. IsClosed becomes true immediately; IsInvalid remains a property of
    // the handle value (zero or minus one for SafeWaitHandle).
    safe->closed = true;
    safe->ownsHandle = false;
    safe->managedEvent = false;
    if (safe->dangerousRefs == 0)
        dn2cpp_gc_store_ref(&safe->event, static_cast<Dn2CppEvent*>(nullptr));
}

int32_t dn2cpp_safewaithandle_addref(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    if (safe->closed)
        dn2cpp_throw_object_disposed();
    safe->dangerousRefs++;
    return 1;
}

void dn2cpp_safewaithandle_release(Dn2CppObject* safeHandle)
{
    auto* safe = dn2cpp_as_safe_handle(safeHandle);
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    if (safe->dangerousRefs == 0)
        dn2cpp_throw_invalid_operation();
    safe->dangerousRefs--;
    if (safe->closed && safe->dangerousRefs == 0)
        dn2cpp_safewaithandle_release_locked(safe);
}

void dn2cpp_waithandle_close(Dn2CppObject* waitHandle)
{
    if (waitHandle == nullptr)
        dn2cpp_throw_null_reference();
    Dn2CppSafeWaitHandle* safe = nullptr;
    {
        std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
        auto* wh = dn2cpp_waithandle_storage(waitHandle);
        safe = static_cast<Dn2CppSafeWaitHandle*>(wh->association);
        // A managed WaitHandle subclass can borrow a runtime event's wrapper.
        // Disposing the borrower detaches it without closing the donor.
        if (safe != nullptr && safe->managedEvent && !dn2cpp_is_runtime_event(wh))
        {
            dn2cpp_gc_store_ref(&wh->association, dn2cpp_safewaithandle_new(0, 0));
            safe = nullptr;
        }
    }
    if (safe != nullptr)
        dn2cpp_safewaithandle_close(safe);
}

static Dn2CppEvent* dn2cpp_event_from_operand(Dn2CppObject* o,
    Dn2CppSafeWaitHandle** external)
{
    if (o == nullptr)
        dn2cpp_throw_null_reference();
    std::lock_guard<std::mutex> lk(g_wait_handle_mutex);
    if (o->type != &dn2cpp_safewaithandle_type)
    {
        o = dn2cpp_waithandle_storage(o)->association;
        if (o == nullptr)
            dn2cpp_throw_invalid_operation();
    }
    auto* safe = static_cast<Dn2CppSafeWaitHandle*>(o);
    if (safe->closed)
        dn2cpp_throw_object_disposed();
    if (safe->event != nullptr)
        return safe->event;
    *external = safe;
    return nullptr;
}

static int32_t dn2cpp_external_wait(Dn2CppSafeWaitHandle* safe, int32_t ms)
{
#ifdef _WIN32
    Dn2CppExternalWait blocked(ms);
    dn2cpp_safewaithandle_addref(safe);
    intptr_t raw = dn2cpp_safewaithandle_get(safe);
    DWORD timeout = ms < 0 ? INFINITE : static_cast<DWORD>(ms);
    DWORD result = ::WaitForSingleObject(reinterpret_cast<HANDLE>(raw), timeout);
    dn2cpp_safewaithandle_release(safe);
    if (result == WAIT_OBJECT_0)
        return 1;
    if (result == WAIT_TIMEOUT)
        return 0;
    dn2cpp_throw_invalid_operation();
#else
    (void)safe;
    (void)ms;
    dn2cpp_throw_platform_not_supported("OS-backed WaitHandle is only available on Windows");
#endif
}

void dn2cpp_event_set(Dn2CppObject* o)
{
    Dn2CppSafeWaitHandle* external = nullptr;
    auto* e = dn2cpp_event_from_operand(o, &external);
    if (external != nullptr)
    {
#ifdef _WIN32
        dn2cpp_safewaithandle_addref(external);
        intptr_t raw = dn2cpp_safewaithandle_get(external);
        BOOL result = ::SetEvent(reinterpret_cast<HANDLE>(raw));
        dn2cpp_safewaithandle_release(external);
        if (result == 0)
            dn2cpp_throw_invalid_operation();
        return;
#else
        dn2cpp_throw_platform_not_supported("OS-backed WaitHandle is only available on Windows");
#endif
    }
    {
        std::lock_guard<std::mutex> lk(e->m);
        if (e->closed)
            dn2cpp_throw_object_disposed();
        e->signaled = true;
    }
    // A manual-reset event releases all waiters; an auto-reset event releases one.
    if (e->manualReset)
        e->cv.notify_all();
    else
        e->cv.notify_one();
}

void dn2cpp_event_set_if_open(Dn2CppObject* o)
{
    auto* event = static_cast<Dn2CppTaskEventHandle*>(o)->completion;
    {
        std::lock_guard<std::mutex> lock(event->m);
        if (event->closed)
            return;
        event->signaled = true;
    }
    event->cv.notify_all();
}

void dn2cpp_event_reset(Dn2CppObject* o)
{
    Dn2CppSafeWaitHandle* external = nullptr;
    auto* e = dn2cpp_event_from_operand(o, &external);
    if (external != nullptr)
    {
#ifdef _WIN32
        dn2cpp_safewaithandle_addref(external);
        intptr_t raw = dn2cpp_safewaithandle_get(external);
        BOOL result = ::ResetEvent(reinterpret_cast<HANDLE>(raw));
        dn2cpp_safewaithandle_release(external);
        if (result == 0)
            dn2cpp_throw_invalid_operation();
        return;
#else
        dn2cpp_throw_platform_not_supported("OS-backed WaitHandle is only available on Windows");
#endif
    }
    std::lock_guard<std::mutex> lk(e->m);
    if (e->closed)
        dn2cpp_throw_object_disposed();
    e->signaled = false;
}

// Task completion can depend on the waiting thread's timers and continuations.
// Only task-owned events drive that scheduler; a zero timeout remains a pure probe.
static bool dn2cpp_task_event_wait(Dn2CppEvent* event, std::unique_lock<std::mutex>& lock, int32_t ms)
{
    Dn2CppEntryPollingWait entry(ms < 0);
    auto deadline = std::chrono::steady_clock::now() + std::chrono::milliseconds(ms < 0 ? 0 : ms);
    while (!event->signaled && !event->closed)
    {
        if (ms == 0 || (ms > 0 && std::chrono::steady_clock::now() >= deadline))
            return false;
        uint64_t sample = entry.sample();
        lock.unlock();
        if (entry.observing && dn2cpp_scheduler_has_work())
            entry.resume();
        dn2cpp_sched_pump();
        if (entry.observing && !dn2cpp_scheduler_has_work())
            entry.park_if_unchanged(sample);
        lock.lock();
        if (!event->signaled && !event->closed)
            event->cv.wait_for(lock, std::chrono::milliseconds(1));
    }
    return true;
}

int32_t dn2cpp_event_wait(Dn2CppObject* o)
{
    Dn2CppSafeWaitHandle* external = nullptr;
    auto* e = dn2cpp_event_from_operand(o, &external);
    if (external != nullptr)
        return dn2cpp_external_wait(external, -1);
    std::unique_lock<std::mutex> lk(e->m);
    if (e->pumpsTaskScheduler)
        dn2cpp_task_event_wait(e, lk, -1);
    else
        e->cv.wait(lk, [e] { return e->signaled || e->closed; });
    if (e->closed)
        dn2cpp_throw_object_disposed();
    if (!e->manualReset)
        e->signaled = false; // auto-reset consumes the signal on release
    return 1;                // WaitOne()/Wait() report success (signaled)
}

// WaitOne(int)/Wait(int) (and the TimeSpan forms): wait up to ms for the signal. Returns 1
// if signaled (applying the auto-reset consume), 0 on timeout. ms == 0 is a single
// immediate check; -1 (Timeout.Infinite) is an infinite wait, and less is refused before
// the handle is read.
int32_t dn2cpp_event_wait_timeout(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_timeout_require_ms(ms);
    dn2cpp_null_check(o);
    if (ms < 0)
        return dn2cpp_event_wait(o);
    Dn2CppSafeWaitHandle* external = nullptr;
    auto* e = dn2cpp_event_from_operand(o, &external);
    if (external != nullptr)
        return dn2cpp_external_wait(external, ms);
    std::unique_lock<std::mutex> lk(e->m);
    bool ready = e->pumpsTaskScheduler ? dn2cpp_task_event_wait(e, lk, ms)
        : e->cv.wait_for(lk, std::chrono::milliseconds(ms), [e] { return e->signaled || e->closed; });
    if (!ready)
        return 0;
    if (e->closed)
        dn2cpp_throw_object_disposed();
    if (!e->manualReset)
        e->signaled = false;
    return 1;
}

// MRES.Wait and WaitOne(timeout, exitContext) read the receiver before int validation.
int32_t dn2cpp_event_wait_timeout_receiver_first(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_null_check(o);
    return dn2cpp_event_wait_timeout(o, ms);
}

int32_t dn2cpp_event_is_set(Dn2CppObject* o)
{
    Dn2CppSafeWaitHandle* external = nullptr;
    auto* e = dn2cpp_event_from_operand(o, &external);
    if (e == nullptr)
        dn2cpp_throw_invalid_operation();
    std::lock_guard<std::mutex> lk(e->m);
    if (e->closed)
        dn2cpp_throw_object_disposed();
    return e->signaled ? 1 : 0;
}

namespace
{
constexpr int32_t MaxWaitHandles = 64;
constexpr int32_t WaitTimeout = 258;

[[noreturn]] void dn2cpp_throw_wait_handle_argument(const Dn2CppTypeInfo* type, const char* key, int32_t index)
{
    char name[32];
    std::snprintf(name, sizeof(name), "waitHandles[%d]", static_cast<int>(index));
    dn2cpp_throw_argument_text(type, dn2cpp_sr_text(key), name);
}

// Resolve the array once and hold every SafeWaitHandle until the wait ends. A
// callback can replace an array element, swap a wrapper or dispose it mid-wait.
struct MultiWait
{
    Dn2CppSafeWaitHandle* held[MaxWaitHandles];
    Dn2CppEvent* events[MaxWaitHandles];
    Dn2CppEvent* ordered[MaxWaitHandles];
    int32_t externalIndex[MaxWaitHandles];
#ifdef _WIN32
    HANDLE external[MaxWaitHandles];
#endif
    int32_t count = 0, eventCount = 0, externalCount = 0;
    bool pumps = false;

    ~MultiWait()
    {
        for (int32_t i = 0; i < count; ++i)
            dn2cpp_safewaithandle_release(held[i]);
    }

    void prepare(Dn2CppArrayRef* handles, bool all)
    {
        int32_t duplicate = -1;
        for (int32_t i = 0; i < handles->length; ++i)
        {
            auto* handle = handles->data[i];
            if (handle == nullptr)
                dn2cpp_throw_wait_handle_argument(&dn2cpp_argument_null_exception_type,
                    DN2CPP_SR_ARGUMENT_NULL_ARRAY_ELEMENT, i);

            std::lock_guard<std::mutex> lock(g_wait_handle_mutex);
            auto* safe = dn2cpp_waithandle_safe_locked(handle, true);
            if (safe->closed)
                dn2cpp_throw_object_disposed();
            ++safe->dangerousRefs;
            held[count++] = safe;
            auto* event = safe->event;
            events[i] = event;
            if (event != nullptr)
            {
                auto* end = ordered + eventCount;
                if (all && duplicate < 0 && std::find(ordered, end, event) != end)
                    duplicate = i;
                ordered[eventCount++] = event;
                pumps |= event->pumpsTaskScheduler;
            }
            else
            {
#ifdef _WIN32
                auto raw = reinterpret_cast<HANDLE>(safe->handle());
                if (std::find(external, external + externalCount, raw) != external + externalCount)
                {
                    if (all && duplicate < 0)
                        duplicate = i;
                    continue; // WaitAny uses the first index and passes each HANDLE only once
                }
                external[externalCount] = raw;
#endif
                externalIndex[externalCount++] = i;
            }
        }
        // Complete element validation and retention before reporting a duplicate.
        if (duplicate >= 0)
            dn2cpp_throw_wait_handle_argument(&dn2cpp_duplicate_wait_object_exception_type,
                DN2CPP_SR_DUPLICATE_WAIT_OBJECT, duplicate);
        std::sort(ordered, ordered + eventCount, std::less<Dn2CppEvent*>{});
        eventCount = static_cast<int32_t>(std::unique(ordered, ordered + eventCount) - ordered);
#ifndef _WIN32
        if (all && externalCount != 0)
            dn2cpp_throw_platform_not_supported("OS-backed WaitHandle is only available on Windows");
#endif
    }

    int32_t poll(bool all) const
    {
        // Lock each distinct event in the same order for overlapping wait sets.
        // A zero-duration kernel wait can then commit the external subset while
        // no WaitOne, Set or Reset can change the managed subset.
        std::unique_lock<std::mutex> locks[MaxWaitHandles];
        for (int32_t i = 0; i < eventCount; ++i)
            locks[i] = std::unique_lock<std::mutex>(ordered[i]->m);

        int32_t ready = count;
        for (int32_t i = 0; i < count; ++i)
        {
            auto* event = events[i];
            if (event == nullptr)
                continue;
            if (event->closed)
                dn2cpp_throw_object_disposed();
            if (all && !event->signaled)
                return WaitTimeout;
            if (!all && event->signaled)
            {
                ready = i;
                break;
            }
        }

        // For WaitAny, a later native auto-reset signal must not be consumed
        // when an earlier managed event would win.
        auto n = std::lower_bound(externalIndex, externalIndex + externalCount, ready) - externalIndex;
#ifdef _WIN32
        bool abandoned = false;
#endif
        if (n != 0)
        {
#ifdef _WIN32
            DWORD result = ::WaitForMultipleObjects(static_cast<DWORD>(n), external, all, 0);
            if (result == WAIT_TIMEOUT)
            {
                if (all)
                    return WaitTimeout;
            }
            else if (result < WAIT_OBJECT_0 + static_cast<DWORD>(n))
            {
                if (!all)
                    return externalIndex[result - WAIT_OBJECT_0];
            }
            else if (all && result >= WAIT_ABANDONED_0 && result < WAIT_ABANDONED_0 + static_cast<DWORD>(n))
                abandoned = true;
            else
                dn2cpp_throw_invalid_operation();
#else
            dn2cpp_throw_platform_not_supported("OS-backed WaitHandle is only available on Windows");
#endif
        }
        if (all)
        {
            for (int32_t i = 0; i < eventCount; ++i)
                if (!ordered[i]->manualReset)
                    ordered[i]->signaled = false;
#ifdef _WIN32
            // Win32 acquired the entire set even when a mutex was abandoned.
            if (abandoned)
                dn2cpp_throw_invalid_operation();
#endif
            return 0;
        }
        if (ready == count)
            return WaitTimeout;
        if (!events[ready]->manualReset)
            events[ready]->signaled = false;
        return ready;
    }
};
}

static int32_t dn2cpp_event_wait_multiple(Dn2CppArrayRef* handles, int32_t ms, bool all)
{
    if (handles == nullptr)
        dn2cpp_throw_argument_null_param("waitHandles");
    if (handles->length == 0)
        dn2cpp_throw_argument_message(
            dn2cpp_sr_message(DN2CPP_SR_EMPTY_WAITHANDLE_ARRAY, nullptr, 0), "waitHandles");
    if (handles->length > MaxWaitHandles)
        dn2cpp_throw_sr0(&dn2cpp_not_supported_exception_type, DN2CPP_SR_MAX_WAITHANDLES);
    dn2cpp_timeout_require_ms(ms);

    MultiWait wait;
    wait.prepare(handles, all);
    std::optional<Dn2CppExternalWait> blocked;
    Dn2CppEntryPollingWait entry(ms < 0);
    using Clock = std::chrono::steady_clock;
    auto deadline = Clock::now() + std::chrono::milliseconds(ms);
    for (;;)
    {
        uint64_t sample = entry.sample();
        int32_t result = wait.poll(all);
        if (result != WaitTimeout || ms == 0 || (ms > 0 && Clock::now() >= deadline))
            return result;
        if (wait.pumps)
        {
            if (entry.observing && dn2cpp_scheduler_has_work())
                entry.resume();
            dn2cpp_sched_pump();
        }
        else if (!blocked)
            blocked.emplace(ms);
        if (wait.externalCount != 0 || (wait.pumps && entry.observing && dn2cpp_scheduler_has_work()))
            entry.resume();
        else
            entry.park_if_unchanged(sample);
        auto next = Clock::now() + std::chrono::milliseconds(1);
        std::this_thread::sleep_until(ms < 0 ? next : std::min(next, deadline));
    }
}

int32_t dn2cpp_event_wait_any(Dn2CppArrayRef* handles, int32_t ms)
{
    return dn2cpp_event_wait_multiple(handles, ms, false);
}

int32_t dn2cpp_event_wait_all(Dn2CppArrayRef* handles, int32_t ms)
{
    return dn2cpp_event_wait_multiple(handles, ms, true) != WaitTimeout;
}

// ===== CountdownEvent / Barrier =============================================
// Counter-based synchronization primitives, modeled like the semaphore/event above,
// with a managed type header, built at newobj (the real handle-allocating ctors are
// skipped). They live for the program (a small, bounded leak, like monitors).
// CountdownEvent holds only ints, so it is native-allocated; Barrier holds a managed
// reference (postPhase), so it must be GC-allocated like Timer — the collector never
// scans native-heap words — with placement new constructing the mutex/cv in place.
// Both are non-const and externally visible for the same reason dn2cpp_timer_type is:
// the generated init prologue installs their IDisposable dispatch row, whose
// entry names program-specific emitted type-info the runtime cannot spell.
extern const Dn2CppType dn2cpp_countdown_type_obj;
Dn2CppTypeInfo dn2cpp_countdown_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.CountdownEvent", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, nullptr }, &dn2cpp_countdown_type_obj);
const Dn2CppType dn2cpp_countdown_type_obj = { { &dn2cpp_type_type }, &dn2cpp_countdown_type };
extern const Dn2CppType dn2cpp_barrier_type_obj;
static constexpr auto dn2cpp_barrier_reflection = dn2cpp_native_type_identity("System.Threading");
Dn2CppTypeInfo dn2cpp_barrier_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.Barrier", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, &dn2cpp_barrier_reflection }, &dn2cpp_barrier_type_obj);
const Dn2CppType dn2cpp_barrier_type_obj = { { &dn2cpp_type_type }, &dn2cpp_barrier_type };

struct Dn2CppCountdown : Dn2CppObject
{
    std::mutex m;
    Dn2CppWaitCondition cv;
    int count;
    int initial;
};

Dn2CppObject* dn2cpp_countdown_new(int32_t initialCount)
{
    auto* c = new Dn2CppCountdown();
    c->type = &dn2cpp_countdown_type;
    c->count = initialCount;
    c->initial = initialCount;
    return c; // initialCount == 0 starts already set (count already zero)
}

// CountdownEvent.Signal(n): decrement the count by n; release all waiters when it hits
// zero. Returns 1 if this signal drove the count to zero, else 0. Real .NET throws if a
// signal would drop the count below zero (or signals an already-zero event); here the
// count is clamped at zero instead.
int32_t dn2cpp_countdown_signal(Dn2CppObject* o, int32_t n)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    c->count -= n;
    if (c->count < 0)
        c->count = 0; // clamp (real .NET throws on signal-below-zero)
    bool zero = c->count == 0;
    if (zero)
        c->cv.notify_all();
    return zero ? 1 : 0;
}

// CountdownEvent.AddCount(n): increment the count. Real .NET throws if the event is
// already set; here it is added unconditionally.
void dn2cpp_countdown_add(Dn2CppObject* o, int32_t n)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    c->count += n;
}

// CountdownEvent.TryAddCount(n): add n only if the event is not already set (count > 0).
// Returns 1 if added, 0 if the event was already signaled.
int32_t dn2cpp_countdown_try_add(Dn2CppObject* o, int32_t n)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    if (c->count <= 0)
        return 0;
    c->count += n;
    return 1;
}

// CountdownEvent.Reset(n): reset both the current and initial count to n.
void dn2cpp_countdown_reset(Dn2CppObject* o, int32_t n)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    c->count = n;
    c->initial = n;
}

// CountdownEvent.Reset(): reset the current count back to the initial count.
void dn2cpp_countdown_reset_default(Dn2CppObject* o)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    c->count = c->initial;
}

void dn2cpp_countdown_wait(Dn2CppObject* o)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::unique_lock<std::mutex> lk(c->m);
    c->cv.wait(lk, [c] { return c->count == 0; });
}

// CountdownEvent.Wait(int/TimeSpan): wait up to ms for the count to reach zero. Returns 1
// if signaled, 0 on timeout. ms == 0 is a single immediate check; -1 (Timeout.Infinite)
// is an infinite wait, and less is refused.
int32_t dn2cpp_countdown_wait_timeout(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_timeout_require_ms(ms);
    dn2cpp_null_check(o);
    if (ms < 0)
    {
        dn2cpp_countdown_wait(o);
        return 1;
    }
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::unique_lock<std::mutex> lk(c->m);
    if (!c->cv.wait_for(lk, std::chrono::milliseconds(ms), [c] { return c->count == 0; }))
        return 0;
    return 1;
}

int32_t dn2cpp_countdown_current(Dn2CppObject* o)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    return c->count;
}

int32_t dn2cpp_countdown_initial(Dn2CppObject* o)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    return c->initial;
}

int32_t dn2cpp_countdown_is_set(Dn2CppObject* o)
{
    auto* c = static_cast<Dn2CppCountdown*>(o);
    std::lock_guard<std::mutex> lk(c->m);
    return c->count == 0 ? 1 : 0;
}

struct Dn2CppBarrierArrival;

struct Dn2CppBarrier : Dn2CppObject
{
    std::mutex m;
    Dn2CppWaitCondition cv;
    int total;
    int waiting;
    int64_t phase;
    Dn2CppObject* postPhase;
    std::thread::id postCaller;
    Dn2CppBarrierArrival* postWaiters = nullptr;
};

// Each pending participant's registered stack roots its own callback exception,
// even if another phase finishes before the participant reacquires the mutex.
struct Dn2CppBarrierArrival
{
    Dn2CppBarrier& barrier;
    std::unique_lock<std::mutex>& lock;
    const int64_t phase;
    Dn2CppObject* exception = nullptr;
    Dn2CppBarrierArrival* previous = nullptr;
    Dn2CppBarrierArrival* next = nullptr;

    Dn2CppBarrierArrival(Dn2CppBarrier& b, std::unique_lock<std::mutex>& lk)
        : barrier(b), lock(lk), phase(b.phase)
    {
        ++b.waiting;
        if (b.postPhase != nullptr)
        {
            next = b.postWaiters;
            if (next != nullptr)
                next->previous = this;
            b.postWaiters = this;
        }
    }

    ~Dn2CppBarrierArrival()
    {
        if (!lock.owns_lock())
            lock.lock();
        if (barrier.phase != phase)
            return; // phase completion detached all of its stack slots
        if (barrier.postCaller == std::thread::id{})
            --barrier.waiting;
        if (barrier.postPhase != nullptr)
        {
            if (previous != nullptr)
                previous->next = next;
            else
                barrier.postWaiters = next;
            if (next != nullptr)
                next->previous = previous;
        }
    }
};

Dn2CppObject* dn2cpp_barrier_new(int32_t participantCount, Dn2CppObject* postPhaseAction)
{
    auto* raw = dn2cpp_alloc(sizeof(Dn2CppBarrier)); // GC-allocated: postPhase must be scanned
    auto* b = new (raw) Dn2CppBarrier();
    b->type = &dn2cpp_barrier_type;
    b->total = participantCount;
    b->waiting = 0;
    b->phase = 0;
    dn2cpp_gc_store_ref(&b->postPhase, postPhaseAction);
    return b;
}

static void dn2cpp_barrier_check_post_caller(Dn2CppBarrier* b)
{
    if (b->postCaller == std::this_thread::get_id())
        dn2cpp_throw_invalid_operation_msg("This method may not be called from within the postPhaseAction.");
}

Dn2CppObject* dn2cpp_barrier_post_phase_exception(Dn2CppString* message, Dn2CppObject* inner)
{
    if (message == nullptr)
    {
        const char* text = dn2cpp_sr_text(DN2CPP_SR_BARRIER_POST_PHASE);
        if (text == nullptr)
            text = "The postPhaseAction failed with an exception.";
        message = dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text)));
    }
    return dn2cpp_exception_new(&dn2cpp_barrier_post_phase_exception_type, message, inner);
}

static void dn2cpp_barrier_check_result(std::unique_lock<std::mutex>& lock, Dn2CppObject* exception)
{
    if (exception == nullptr)
        return;
    // Each participant throws its own wrapper around the same callback exception.
    lock.unlock();
    dn2cpp_throw(dn2cpp_barrier_post_phase_exception(nullptr, exception));
}

static Dn2CppObject* dn2cpp_barrier_finish_phase(Dn2CppBarrier* b, std::unique_lock<std::mutex>& lock)
{
    // Arrivals are committed before the callback. Getters can observe the next
    // participant counts while the phase number still names this callback.
    b->waiting = 0;
    struct AdvancePhase
    {
        Dn2CppBarrier* barrier;
        std::unique_lock<std::mutex>& lock;
        ~AdvancePhase()
        {
            if (!lock.owns_lock())
                lock.lock();
            barrier->postCaller = {};
            barrier->postWaiters = nullptr;
            ++barrier->phase;
            barrier->cv.notify_all();
        }
    } advance{b, lock};
    if (b->postPhase == nullptr)
        return nullptr;
    b->postCaller = std::this_thread::get_id();
    b->cv.notify_all(); // committed timed arrivals now wait for the callback
    lock.unlock();
    try
    {
        dn2cpp_paramthread_invoke(b->postPhase, b);
    }
    catch (const Dn2CppException& e)
    {
        Dn2CppObject* exception = e.obj;
        lock.lock();
        for (auto* waiter = b->postWaiters; waiter != nullptr; waiter = waiter->next)
            waiter->exception = exception;
        dn2cpp_exc_inflight_pop(exception);
        return exception;
    }
    return nullptr;
}

// Real .NET's text for Barrier's timeout rejection. It lives in System.Threading's
// resources, outside the CoreLib message table the emitter folds in.
static const char* const kBarrierTimeout =
    "The specified timeout must represent a value between -1 and Int32.MaxValue, inclusive.";

int32_t dn2cpp_barrier_timeout_ms_from_ticks(int64_t ticks)
{
    int64_t ms = static_cast<int64_t>(dn2cpp_timespan_total(Dn2CppTimeSpan{ticks}, 10000LL));
    if (ms < -1 || ms > INT32_MAX)
        dn2cpp_throw_timeout_span(kBarrierTimeout, ticks);
    return static_cast<int32_t>(ms);
}

// Barrier.SignalAndWait(int/TimeSpan): like the blocking form, but a non-last arriver waits
// at most ms. On timeout it rolls back its own signal (waiting--) and returns 0, matching
// .NET (the timed-out signal does not count). -1 (Timeout.Infinite) blocks forever; less
// is refused before the signal.
int32_t dn2cpp_barrier_signal_and_wait_timeout(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_null_check(o);
    if (ms < -1)
        dn2cpp_throw_argument_out_of_range_actual(kBarrierTimeout, "millisecondsTimeout",
            dn2cpp_box(&dn2cpp_int32_type, &ms, sizeof(ms)), dn2cpp_format_int(ms, 4, nullptr));
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::unique_lock<std::mutex> lk(b->m);
    dn2cpp_barrier_check_post_caller(b);
    if (b->postCaller != std::thread::id{})
        dn2cpp_throw_invalid_operation_msg("The number of threads using the barrier exceeded the total number of registered participants.");
    Dn2CppObject* exception;
    if (b->waiting + 1 == b->total)
        exception = dn2cpp_barrier_finish_phase(b, lk);
    else
    {
        Dn2CppBarrierArrival arrival(*b, lk);
        if (ms >= 0 && !b->cv.wait_for(lk, std::chrono::milliseconds(ms), [&] {
                return b->phase != arrival.phase || b->postCaller != std::thread::id{};
            }))
            return 0;
        b->cv.wait(lk, [&] { return b->phase != arrival.phase; });
        exception = arrival.exception;
    }
    dn2cpp_barrier_check_result(lk, exception);
    return 1;
}

int32_t dn2cpp_barrier_signal_and_wait(Dn2CppObject* o)
{
    return dn2cpp_barrier_signal_and_wait_timeout(o, -1);
}

// Barrier.AddParticipant(s): grow the participant count; returns the phase the new
// participants first take part in (the current phase).
int64_t dn2cpp_barrier_add(Dn2CppObject* o, int32_t n)
{
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::unique_lock<std::mutex> lk(b->m);
    dn2cpp_barrier_check_post_caller(b);
    b->total += n;
    int64_t firstPhase = b->phase;
    if (b->postCaller != std::thread::id{})
    {
        ++firstPhase;
        b->cv.wait(lk, [b, firstPhase] { return b->phase >= firstPhase; });
    }
    return firstPhase;
}

// Barrier.RemoveParticipant(s): shrink the participant count. Lowering the count can satisfy
// the current phase for the threads already waiting, so complete it if so.
void dn2cpp_barrier_remove(Dn2CppObject* o, int32_t n)
{
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::unique_lock<std::mutex> lk(b->m);
    dn2cpp_barrier_check_post_caller(b);
    b->total -= n;
    if (b->total > 0 && b->waiting >= b->total)
        dn2cpp_barrier_check_result(lk, dn2cpp_barrier_finish_phase(b, lk));
}

int32_t dn2cpp_barrier_participant_count(Dn2CppObject* o)
{
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::lock_guard<std::mutex> lk(b->m);
    return b->total;
}

int32_t dn2cpp_barrier_participants_remaining(Dn2CppObject* o)
{
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::lock_guard<std::mutex> lk(b->m);
    return b->total - b->waiting;
}

int64_t dn2cpp_barrier_current_phase(Dn2CppObject* o)
{
    auto* b = static_cast<Dn2CppBarrier*>(o);
    std::lock_guard<std::mutex> lk(b->m);
    return b->phase;
}

// ===== ReaderWriterLockSlim ==================================================
// A reader-writer lock on real OS threads: many concurrent readers XOR one writer.
// Modeled like the semaphore/event/countdown/barrier primitives above — native-allocated
// (so the std::mutex/condition_variable members get real ctors) with a managed type header,
// built at newobj (the real handle-allocating ctor is skipped). It lives for the program (a
// small, bounded leak, like monitors).
//
// Writer preference avoids writer starvation: a new reader blocks while a writer is active
// OR any writer is waiting. An upgradeable-read lock (at most one at a time) is tracked by
// its own flag plus its owner thread; it coexists with plain readers but blocks writers
// (a foreign writer waits for readers == 0 AND no upgradeable holder) and excludes other
// upgradeable holders. The upgradeable holder itself may enter the write lock (the .NET
// upgrade path): it waits only for the plain readers to drain, holds both states while
// upgraded, and drops back to upgradeable-read on ExitWriteLock.
//
// Per-thread ownership IS tracked: without it a same-thread re-entry is
// indistinguishable from contention and the lock waits on itself — a hang with no
// output, which real programs reach (GodotSharp's script-load path re-enters its
// upgradeable lock). Every Enter/TryEnter therefore applies real .NET's recursion
// matrix FIRST:
//   NoRecursion       — read->read, write->write, upg->upg, read->write, read->upg,
//                       write->read, write->upg throw LockRecursionException;
//                       upg->read and upg->write (the upgrade) are granted.
//   SupportsRecursion — same-mode re-entries count up; write->read, write->upg,
//                       upg->read, upg->write are granted; read->write and read->upg
//                       still throw (the deadlock-prone shapes .NET refuses even here).
// A granted re-entry never waits (it already holds access — waiting would deadlock
// against a waiting foreign writer), and TryEnter* throws the same way its Enter does
// (measured: the recursion verdict precedes the timeout in .NET). Exit* by a thread
// that does not hold the lock throws SynchronizationLockException instead of corrupting
// the counts. The messages are real .NET's, asserted verbatim by the SyncPrimitives
// gate's RwLockRecursion section against a live oracle.
// Non-const and externally visible: the init prologue installs its IDisposable row.
// ReaderWriterLockSlim.Dispose is already a no-op at the intrinsic call site — the
// interface mouth is what needs the row.
extern const Dn2CppType dn2cpp_rwlock_type_obj;
Dn2CppTypeInfo dn2cpp_rwlock_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.ReaderWriterLockSlim", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_default_ctor_reflection }, &dn2cpp_rwlock_type_obj);
const Dn2CppType dn2cpp_rwlock_type_obj = { { &dn2cpp_type_type }, &dn2cpp_rwlock_type };

struct Dn2CppRwReadHold
{
    std::thread::id owner;
    int count;                           // > 1 only under SupportsRecursion
};

struct Dn2CppRwLock : Dn2CppObject
{
    std::mutex m;
    Dn2CppWaitCondition readersCv;   // waiting readers + upgradeable acquirers
    Dn2CppWaitCondition writersCv;   // waiting writers
    std::vector<Dn2CppRwReadHold> readHolds; // per-thread read holds (size == reader threads)
    bool writer;                         // a write lock is held
    int writeCount;                      // its recursion depth (SupportsRecursion)
    std::thread::id writeOwner;          // the write holder (valid while `writer`)
    int waitingWriters;                  // writers blocked (drives writer preference)
    bool upgradeable;                    // an upgradeable-read lock is held (at most one)
    int upgradeCount;                    // its recursion depth (SupportsRecursion)
    std::thread::id upgradeableOwner;    // the upgradeable holder (upgrade-path identity)
    int32_t policy;                      // LockRecursionPolicy: 0 NoRecursion, 1 SupportsRecursion
};

[[noreturn]] static void dn2cpp_rwlock_throw(const Dn2CppTypeInfo* ti, const char* msg)
{
    dn2cpp_throw(dn2cpp_exception_new(ti,
        dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
}

// Real .NET's LockRecursionException texts (measured; see the section comment).
static const char* const kRwRecursiveRead =
    "Recursive read lock acquisitions not allowed in this mode.";
static const char* const kRwRecursiveWrite =
    "Recursive write lock acquisitions not allowed in this mode.";
static const char* const kRwRecursiveUpgrade =
    "Recursive upgradeable lock acquisitions not allowed in this mode.";
static const char* const kRwReadAfterWrite =
    "A read lock may not be acquired with the write lock held in this mode.";
static const char* const kRwWriteAfterRead =
    "Write lock may not be acquired with read lock held. This pattern is prone to "
    "deadlocks. Please ensure that read locks are released before taking a write "
    "lock. If an upgrade is necessary, use an upgrade lock in place of the read lock.";
static const char* const kRwUpgradeAfterRead =
    "Upgradeable lock may not be acquired with read lock held.";
static const char* const kRwUpgradeAfterWrite =
    "Upgradeable lock may not be acquired with write lock held in this mode. Acquiring "
    "Upgradeable lock gives the ability to read along with an option to upgrade to a writer.";

// Caller holds r->m.
static Dn2CppRwReadHold* dn2cpp_rwlock_find_read(Dn2CppRwLock* r, std::thread::id self)
{
    for (auto& h : r->readHolds)
    {
        if (h.owner == self)
            return &h;
    }
    return nullptr;
}

Dn2CppObject* dn2cpp_rwlock_new(int32_t policy)
{
    auto* r = new Dn2CppRwLock();
    r->type = &dn2cpp_rwlock_type;
    r->writer = false;
    r->writeCount = 0;
    r->waitingWriters = 0;
    r->upgradeable = false;
    r->upgradeCount = 0;
    r->policy = policy;
    return r;
}

// The pre-wait recursion verdict for a read acquire (caller holds r->m). Returns true
// when the hold was granted (or counted) without waiting — a re-entry never queues
// behind a foreign waiting writer, because this thread already has read access.
static bool dn2cpp_rwlock_read_precheck(Dn2CppRwLock* r, std::thread::id self)
{
    if (Dn2CppRwReadHold* h = dn2cpp_rwlock_find_read(r, self))
    {
        if (r->policy == 0)
            dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwRecursiveRead);
        h->count++;
        return true;
    }
    if (r->writer && r->writeOwner == self)
    {
        if (r->policy == 0)
            dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwReadAfterWrite);
        r->readHolds.push_back({ self, 1 });
        return true;
    }
    if (r->upgradeable && r->upgradeableOwner == self)
    {
        // The upgradeable holder already has read access — granted in BOTH modes
        // (measured), and immediately, so a waiting foreign writer cannot deadlock it.
        r->readHolds.push_back({ self, 1 });
        return true;
    }
    return false;
}

// Only indefinite waits park the entry thread. Inline through the mode helpers
// so Enter can discard the timed path entirely.
template<class Predicate>
static DN2CPP_FORCE_INLINE bool dn2cpp_rwlock_wait(Dn2CppWaitCondition& cv,
    std::unique_lock<std::mutex>& lk, int32_t ms, Predicate ready)
{
    if (ms < 0)
    {
        cv.wait(lk, ready);
        return true;
    }
    return cv.wait_for(lk, std::chrono::milliseconds(ms), ready);
}

static DN2CPP_FORCE_INLINE int32_t dn2cpp_rwlock_acquire_read(Dn2CppObject* o, int32_t ms)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::unique_lock<std::mutex> lk(r->m);
    std::thread::id self = std::this_thread::get_id();
    if (dn2cpp_rwlock_read_precheck(r, self))
        return 1;
    if (!dn2cpp_rwlock_wait(r->readersCv, lk, ms, [r] { return !r->writer && r->waitingWriters == 0; }))
        return 0;
    r->readHolds.push_back({ self, 1 });
    return 1;
}

void dn2cpp_rwlock_enter_read(Dn2CppObject* o)
{
    dn2cpp_rwlock_acquire_read(o, -1);
}

void dn2cpp_rwlock_exit_read(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    bool last;
    {
        std::lock_guard<std::mutex> lk(r->m);
        std::thread::id self = std::this_thread::get_id();
        Dn2CppRwReadHold* h = dn2cpp_rwlock_find_read(r, self);
        if (h == nullptr)
            dn2cpp_rwlock_throw(&dn2cpp_synchronization_lock_exception_type,
                "The read lock is being released without being held.");
        if (--h->count > 0)
            return;
        r->readHolds.erase(r->readHolds.begin() + (h - r->readHolds.data()));
        last = r->readHolds.empty();
    }
    if (last)
        r->writersCv.notify_one(); // a waiting writer may now proceed
}

// The pre-wait recursion verdict for a write acquire (caller holds r->m). Returns
// true when the acquire was satisfied by recursion.
static bool dn2cpp_rwlock_write_precheck(Dn2CppRwLock* r, std::thread::id self)
{
    if (r->writer && r->writeOwner == self)
    {
        if (r->policy == 0)
            dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwRecursiveWrite);
        r->writeCount++;
        return true;
    }
    if (dn2cpp_rwlock_find_read(r, self) != nullptr)
    {
        // Refused under BOTH policies (measured): a reader waiting for readers to
        // drain is the deadlock .NET's message spells out.
        dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwWriteAfterRead);
    }
    return false;
}

static DN2CPP_FORCE_INLINE int32_t dn2cpp_rwlock_acquire_write(Dn2CppObject* o, int32_t ms)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::unique_lock<std::mutex> lk(r->m);
    std::thread::id self = std::this_thread::get_id();
    if (dn2cpp_rwlock_write_precheck(r, self))
        return 1;
    // The upgradeable holder upgrading to write: its own upgradeable hold must
    // not block it — it only waits for the plain readers to drain.
    bool upgrading = r->upgradeable && r->upgradeableOwner == self;
    r->waitingWriters++;
    bool acquired = dn2cpp_rwlock_wait(r->writersCv, lk, ms, [r, upgrading] {
        return !r->writer && r->readHolds.empty() && (upgrading || !r->upgradeable);
    });
    r->waitingWriters--;
    if (!acquired)
    {
        // A timed-out writer may have been the last thing blocking readers.
        lk.unlock();
        r->readersCv.notify_all();
        return 0;
    }
    r->writer = true;
    r->writeCount = 1;
    r->writeOwner = self;
    return 1;
}

void dn2cpp_rwlock_enter_write(Dn2CppObject* o)
{
    dn2cpp_rwlock_acquire_write(o, -1);
}

void dn2cpp_rwlock_exit_write(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    {
        std::lock_guard<std::mutex> lk(r->m);
        if (!r->writer || r->writeOwner != std::this_thread::get_id())
            dn2cpp_rwlock_throw(&dn2cpp_synchronization_lock_exception_type,
                "The write lock is being released without being held.");
        if (--r->writeCount > 0)
            return;
        r->writer = false;
    }
    r->writersCv.notify_one(); // prefer handing off to a waiting writer
    r->readersCv.notify_all(); // else release all blocked readers / upgradeable acquirers
}

// The pre-wait recursion verdict for an upgradeable acquire (caller holds r->m).
static bool dn2cpp_rwlock_upgradeable_precheck(Dn2CppRwLock* r, std::thread::id self)
{
    if (r->upgradeable && r->upgradeableOwner == self)
    {
        if (r->policy == 0)
            dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwRecursiveUpgrade);
        r->upgradeCount++;
        return true;
    }
    if (r->writer && r->writeOwner == self)
    {
        if (r->policy == 0)
            dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwUpgradeAfterWrite);
        // SupportsRecursion write->upg (measured OK): the write holder already
        // excludes every other upgradeable candidate, so grant immediately.
        r->upgradeable = true;
        r->upgradeCount = 1;
        r->upgradeableOwner = self;
        return true;
    }
    if (dn2cpp_rwlock_find_read(r, self) != nullptr)
        dn2cpp_rwlock_throw(&dn2cpp_lock_recursion_exception_type, kRwUpgradeAfterRead);
    return false;
}

static DN2CPP_FORCE_INLINE int32_t dn2cpp_rwlock_acquire_upgradeable(Dn2CppObject* o, int32_t ms)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::unique_lock<std::mutex> lk(r->m);
    std::thread::id self = std::this_thread::get_id();
    if (dn2cpp_rwlock_upgradeable_precheck(r, self))
        return 1;
    if (!dn2cpp_rwlock_wait(r->readersCv, lk, ms, [r] { return !r->writer && !r->upgradeable; }))
        return 0;
    r->upgradeable = true;
    r->upgradeCount = 1;
    r->upgradeableOwner = self;
    return 1;
}

void dn2cpp_rwlock_enter_upgradeable(Dn2CppObject* o)
{
    dn2cpp_rwlock_acquire_upgradeable(o, -1);
}

void dn2cpp_rwlock_exit_upgradeable(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    {
        std::lock_guard<std::mutex> lk(r->m);
        if (!r->upgradeable || r->upgradeableOwner != std::this_thread::get_id())
            dn2cpp_rwlock_throw(&dn2cpp_synchronization_lock_exception_type,
                "The upgradeable lock is being released without being held.");
        if (--r->upgradeCount > 0)
            return;
        r->upgradeable = false;
    }
    r->writersCv.notify_one(); // a writer was waiting on the upgradeable hold
    r->readersCv.notify_all(); // and another upgradeable acquirer may proceed
}

// TryEnter*(int ms / TimeSpan): a real timed acquire. Returns 1 if the lock was taken,
// 0 on timeout. ms == 0 is a single immediate check; -1 (Timeout.Infinite) is an
// infinite wait, and less is refused first. The recursion verdict precedes the timed
// wait, exactly as in Enter* — measured: real .NET's TryEnter* throws
// LockRecursionException rather than returning false.
int32_t dn2cpp_rwlock_try_enter_read(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_timeout_require_ms(ms);
    dn2cpp_null_check(o);
    return dn2cpp_rwlock_acquire_read(o, ms);
}

int32_t dn2cpp_rwlock_try_enter_write(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_timeout_require_ms(ms);
    dn2cpp_null_check(o);
    return dn2cpp_rwlock_acquire_write(o, ms);
}

int32_t dn2cpp_rwlock_try_enter_upgradeable(Dn2CppObject* o, int32_t ms)
{
    dn2cpp_timeout_require_ms(ms);
    dn2cpp_null_check(o);
    return dn2cpp_rwlock_acquire_upgradeable(o, ms);
}

int32_t dn2cpp_rwlock_current_read_count(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::lock_guard<std::mutex> lk(r->m);
    // CurrentReadCount counts reader THREADS (recursion does not raise it). Unlike
    // the pre-ownership model, an upgradeable holder that also entered the read lock
    // holds a readHolds entry and is counted — matching real .NET, whose upgradeable
    // owner is excluded only until it acquires a read hold of its own.
    return static_cast<int32_t>(r->readHolds.size());
}

int32_t dn2cpp_rwlock_waiting_write_count(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::lock_guard<std::mutex> lk(r->m);
    return r->waitingWriters;
}

// The per-thread lock-held queries — answerable now that ownership is tracked.
int32_t dn2cpp_rwlock_is_read_held(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::lock_guard<std::mutex> lk(r->m);
    return dn2cpp_rwlock_find_read(r, std::this_thread::get_id()) != nullptr ? 1 : 0;
}

int32_t dn2cpp_rwlock_is_write_held(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::lock_guard<std::mutex> lk(r->m);
    return (r->writer && r->writeOwner == std::this_thread::get_id()) ? 1 : 0;
}

int32_t dn2cpp_rwlock_is_upgradeable_held(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    std::lock_guard<std::mutex> lk(r->m);
    return (r->upgradeable && r->upgradeableOwner == std::this_thread::get_id()) ? 1 : 0;
}

int32_t dn2cpp_rwlock_recursion_policy(Dn2CppObject* o)
{
    auto* r = static_cast<Dn2CppRwLock*>(o);
    return r->policy; // immutable after construction — no lock needed
}

// ===== System.Threading.Timer (per-timer OS thread) =========================
// A Timer owns a dedicated OS thread that waits dueTime, fires TimerCallback(state),
// and — when period is finite (> 0) — re-fires every period. (Distinct from the
// scheduler's Dn2CppTimer, which models Task.Delay.) Unlike the
// blocking primitives above (which hold only ints/bools), a Timer holds *managed*
// references — the callback delegate and its state object — so it is GC-allocated
// (dn2cpp_alloc). While the timer thread runs it keeps the Dn2CppManagedTimer* on its
// GC-scanned stack, so the timer — and through it the callback/state — stay reachable.
// Consequence: a timer is not collected while its thread runs, even if the program drops
// its last reference; in real .NET dropping the reference can let finalization stop the
// timer. dn2cpp is more lenient — a timer runs until Dispose (the gate always disposes).
// The mutex/condition_variable are constructed in place (the GC heap is raw) and never
// destructed, a small bounded leak like the other primitives.
extern const Dn2CppType dn2cpp_timer_type_obj;
extern const Dn2CppType dn2cpp_timeprovider_timer_type_obj;
// Non-const and externally visible (like dn2cpp_string_type): its IDisposable interface
// row points at a program-specific emitted type-info (`ti_System__IDisposable`), so the
// generated init prologue wires it in at startup (dn2cpp_intrinsic_set_interfaces).
// Without the row, `using (new Timer(...))` — which lowers to
// `callvirt IDisposable::Dispose` — dies on the interface-dispatch "has no map" abort
// while the direct Dispose() call works.
// NO_SHALLOW_CLONE: Dn2CppManagedTimer embeds a std::mutex/condition_variable, owns a
// `new std::thread` through `handle`, and holds a count in the process-wide blocked-wait
// principal registry through `counted` — a bitwise copy would be a second owner of all
// three. (The GC allocates it, but placement-new constructs it.)
Dn2CppTypeInfo dn2cpp_timer_type =
    dn2cpp_ti_with_typeobject({ "System.Threading.Timer", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_SEALED | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, nullptr }, &dn2cpp_timer_type_obj);
const Dn2CppType dn2cpp_timer_type_obj = { { &dn2cpp_type_type }, &dn2cpp_timer_type };
static constexpr Dn2CppTypeReflection dn2cpp_timeprovider_timer_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, 0, DN2CPP_TA_NESTED_PRIVATE_SEALED) };
static constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_timeprovider_timer_reflection{
    dn2cpp_timeprovider_timer_reflection_rows };
Dn2CppTypeInfo dn2cpp_timeprovider_timer_type =
    dn2cpp_ti_with_typeobject({ "System.TimeProvider+SystemTimeProviderTimer", nullptr, nullptr, nullptr, nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, DN2CPP_TF_SEALED | DN2CPP_TF_NESTED | DN2CPP_TF_NO_SHALLOW_CLONE, 0, 0, 0, dn2cpp_timeprovider_timer_reflection }, &dn2cpp_timeprovider_timer_type_obj);
const Dn2CppType dn2cpp_timeprovider_timer_type_obj = { { &dn2cpp_type_type }, &dn2cpp_timeprovider_timer_type };

struct Dn2CppManagedTimer : Dn2CppObject
{
    Dn2CppObject* callback;   // TimerCallback delegate (possibly a multicast chain)
    Dn2CppObject* state;      // the object threaded to TimerCallback(state); may be null
    std::mutex m;
    Dn2CppWaitCondition cv;
    int64_t dueMs;            // ms until the next fire; < 0 => idle (Timeout.Infinite)
    int64_t periodMs;         // <= 0 (or Infinite, -1) => one-shot (no re-arm)
    bool disposed;
    bool inCallback;          // a TimerCallback is running (fired, not yet returned)
    bool counted;             // holds one count in the blocked-wait timer principal
    uint64_t generation;      // bumped by Change to abandon an in-progress wait
    void* handle;             // std::thread* (native heap; not a GC pointer)
    std::thread::id threadId; // the timer thread's id (for self-Dispose detection)
};

// Keep `counted` equal to the timer's ARMED state — (a fire is pending and the timer is
// not disposed) OR a callback is in flight — joining/leaving the blocked-wait principal
// set on each transition. Called with t->m held by EVERY writer of dueMs /
// disposed / inCallback, which is what makes the transitions total: Change and Dispose
// are principal transitions exactly like the loop's own fire -> re-arm / fire -> idle
// steps. The count deliberately does NOT follow the timer thread's lifetime: that thread
// lives until Dispose, so a lifetime +1 would disarm the defeated-wait report for as
// long as any program held an undisposed idle timer — a silent hang everywhere, traded
// for the false verdict this fixes (see g_live_timer_threads, dn2cpp_tasks.cpp).
//
// The inCallback term is OR'd outside the !disposed guard on purpose: a Dispose (or a
// disarming Change) racing an in-flight callback must not drop the count while the
// callback — arbitrary managed code that can still settle a task somebody is blocked
// on — is running; the loop's post-callback step is what retires it. Lock order: leave
// wakes every scheduler (t->m, then each scheduler's mtx, taken-and-released); nothing
// takes t->m while holding a scheduler mutex — managed code never runs under one — so
// the order is consistent.
static void dn2cpp_timer_sync_principal(Dn2CppManagedTimer* t)
{
    bool armed = (!t->disposed && t->dueMs >= 0) || t->inCallback;
    if (armed == t->counted)
        return;
    t->counted = armed;
    if (armed)
        dn2cpp_timer_principal_join();
    else
        dn2cpp_timer_principal_leave();
}

// The timer thread body: an interruptible sleep loop. It waits dueMs (or sleeps idle
// when dueMs < 0), then fires the callback OUTSIDE the lock (user code may Change/Dispose
// or block). A Change during the wait bumps `generation` and reschedules; Dispose wakes
// it and ends the loop. After a fire, a positive periodMs re-arms; otherwise the timer
// goes idle (a one-shot fires exactly once until a later Change).
static void dn2cpp_timer_thread(Dn2CppManagedTimer* t)
{
    Dn2CppGCThread guard; // it invokes managed callbacks -> must be GC-registered
    dn2cpp_timer_principal_mark_self(); // a blocking TimerCallback is not its own principal
    std::unique_lock<std::mutex> lk(t->m);
    while (!t->disposed)
    {
        if (t->dueMs < 0)
        {
            // Idle (Timeout.Infinite): sleep until Change arms it or Dispose ends it.
            t->cv.wait(lk, [t] { return t->disposed || t->dueMs >= 0; });
            continue;
        }
        uint64_t gen = t->generation;
        // Interruptible sleep: wakes early on Dispose or a Change (generation bump).
        t->cv.wait_for(lk, std::chrono::milliseconds(t->dueMs),
                       [t, gen] { return t->disposed || t->generation != gen; });
        if (t->disposed)
            break;
        if (t->generation != gen)
            continue; // Change happened during the wait -> reschedule with the new dueMs
        Dn2CppObject* cb = t->callback;
        Dn2CppObject* st = t->state;
        // The callback-in-flight window opens BEFORE the lock drops: the callback can
        // settle a task, so the armed count must cover every instant of its run even if
        // a concurrent Change disarms (or a Dispose lands) while it executes. No
        // principal transition happens here — dueMs >= 0 means `counted` already holds.
        t->inCallback = true;
        lk.unlock();
        try
        {
            dn2cpp_paramthread_invoke(cb, st); // TimerCallback(state) incl. multicast chain
        }
        catch (const Dn2CppException& exception)
        {
            dn2cpp_abort_unhandled_exception(exception.obj);
        }
        dn2cpp_thread_contexts_reset();
        lk.lock();
        t->inCallback = false;
        if (t->disposed)
            t->cv.notify_all();
        if (!t->disposed)
        {
            if (t->generation != gen)
            {
                // A Change landed while the callback was in flight: its dueMs/periodMs
                // ARE the schedule now — real .NET honors a mid-callback Change's due
                // time, and the common idiom depends on it (a one-shot whose callback
                // re-arms itself via Change). An unconditional re-arm/idle overwrite
                // below would clobber it. Nothing to write here — the loop's next
                // iteration waits the Change's dueMs under a fresh generation capture.
            }
            else if (t->periodMs > 0)
                t->dueMs = t->periodMs; // periodic: re-arm for the next tick
            else
                t->dueMs = -1;          // one-shot: go idle until a later Change
        }
        // The loop's own principal transition: a one-shot going idle (or a Dispose that
        // landed mid-callback) leaves the settler set HERE, with the callback fully
        // behind it — delivered, so a wait this timer could no longer settle re-reads
        // its verdict instead of sleeping on. A periodic re-arm keeps the count.
        dn2cpp_timer_sync_principal(t);
        if (t->disposed)
            break;
    }
}

static Dn2CppObject* dn2cpp_timer_new_with_type(Dn2CppTypeInfo* type,
                                                Dn2CppObject* callback, Dn2CppObject* state,
                                                int64_t dueMs, int64_t periodMs)
{
    // GC-allocated (it holds managed callback/state), then constructed in place so the
    // std::mutex / std::condition_variable members get real ctors over the raw GC heap.
    auto* t = static_cast<Dn2CppManagedTimer*>(dn2cpp_alloc(sizeof(Dn2CppManagedTimer)));
    new (t) Dn2CppManagedTimer();
    t->type = type;
    dn2cpp_gc_store_ref(&t->callback, callback);
    dn2cpp_gc_store_ref(&t->state, state);
    t->dueMs = dueMs;
    t->periodMs = periodMs;
    t->disposed = false;
    t->inCallback = false;
    t->counted = false;
    t->generation = 0;
    t->handle = nullptr;
    // A timer born armed joins the settler set BEFORE its thread exists (the CancelAfter
    // rule, dn2cpp_cts_cancel_after): the caller's very next statement may be the Wait()
    // this timer is going to settle, and the timer thread has not necessarily run an
    // instruction by then, and an empty set read in that window is a false verdict.
    // No lock: nothing else can reach `t` yet. A timer born idle (dueMs < 0, the 1-arg
    // ctor) counts for nothing until a Change arms it.
    if (t->dueMs >= 0)
    {
        t->counted = true;
        dn2cpp_timer_principal_join();
    }
    // Capturing the GC-allocated `t` (see dn2cpp_cts_cancel_after in dn2cpp_tasks.cpp):
    // a std::thread closure block is `operator new` memory, not a GC
    // root. It is sound here because the timer loop re-reads `t`'s fields around every
    // wait, so `t` itself stays in a callee-saved register the collector scans — not
    // because capturing it is safe. A timer whose thread ever went to sleep holding
    // nothing but the capture would need CancelAfter's pinned cell.
    // Publish threadId/handle under t->m with the spawn in the same critical section: the
    // timer thread's first act is to take t->m, so an immediate (dueMs == 0) fire cannot
    // see them unset and self-Dispose against a stale identity test — which would join its
    // own thread. Holding t->m across the spawn only blocks the child's t->m acquire.
    std::thread* th;
    {
        std::lock_guard<std::mutex> lk(t->m);
        try
        {
            th = new std::thread([t] { dn2cpp_timer_thread(t); });
        }
        catch (...)
        {
            // No thread was started (a native host can refuse one; on wasm the ctor always
            // throws). Take the +1 back down — nothing else ever will, and a leaked count
            // disarms the defeated-wait report for the rest of the process, turning every
            // later defeated wait into a silent hang.
            if (t->counted)
            {
                t->counted = false;
                dn2cpp_timer_principal_leave();
            }
            throw;
        }
        t->threadId = th->get_id();
        t->handle = th;
    }
    return t;
}

Dn2CppObject* dn2cpp_timer_new(Dn2CppObject* callback, Dn2CppObject* state,
                               int64_t dueMs, int64_t periodMs)
{
    if (callback == nullptr)
        dn2cpp_throw_argument_null_param("callback");
    return dn2cpp_timer_new_with_type(&dn2cpp_timer_type, callback, state, dueMs, periodMs);
}

Dn2CppObject* dn2cpp_timeprovider_timer_new(Dn2CppObject* callback, Dn2CppObject* state,
                                            int64_t dueMs, int64_t periodMs)
{
    if (callback == nullptr)
        dn2cpp_throw_argument_null_param("callback");
    return dn2cpp_timer_new_with_type(&dn2cpp_timeprovider_timer_type,
                                      callback, state, dueMs, periodMs);
}

// Timer.Change(dueTime, period): reschedule. Sets the new dueMs/periodMs, bumps the
// generation so the timer thread abandons any in-progress wait and reschedules, then
// wakes it. After Dispose it returns 0 and leaves the schedule untouched (real .NET
// reports false there); rewriting a disposed timer's dueMs would re-enter the settler
// accounting for a thread that is already joined.
// A Change is a principal transition: arming an idle timer joins the settler
// set before this returns — the caller may block on the callback's settle next — and a
// Change to Timeout.Infinite retires the pending fire, so the principal leaves HERE,
// not at Dispose (a callback in flight keeps its count until it returns).
// ThrowIfLessThan(value, -1), the ActualValue boxed at the overload's `byteWidth`.
static void dn2cpp_timer_require_not_below(int64_t ms, int32_t byteWidth, const char* paramName)
{
    if (ms < -1)
        dn2cpp_throw_argument_out_of_range_bound(DN2CPP_SR_MUST_BE_GREATER_OR_EQUAL, paramName,
            ms, -1, byteWidth);
}

// ThrowIfGreaterThan(value, Timer.MaxSupportedTimeout) over a long.
static void dn2cpp_timer_require_not_above(int64_t ms, const char* paramName)
{
    if (ms > INT64_C(0xFFFFFFFE))
        dn2cpp_throw_argument_out_of_range_bound(DN2CPP_SR_MUST_BE_LESS_OR_EQUAL, paramName,
            ms, INT64_C(0xFFFFFFFE), 8);
}

void dn2cpp_timer_require_int(int64_t dueMs, int64_t periodMs)
{
    dn2cpp_timer_require_not_below(dueMs, 4, "dueTime");
    dn2cpp_timer_require_not_below(periodMs, 4, "period");
}

void dn2cpp_timer_require_long(int64_t dueMs, int64_t periodMs)
{
    dn2cpp_timer_require_not_below(dueMs, 8, "dueTime");
    dn2cpp_timer_require_not_below(periodMs, 8, "period");
    dn2cpp_timer_require_not_above(dueMs, "dueTime");
    dn2cpp_timer_require_not_above(periodMs, "period");
}

void dn2cpp_timer_require_span(int64_t dueMs, int64_t periodMs)
{
    dn2cpp_timer_require_not_below(dueMs, 8, "dueTime");
    dn2cpp_timer_require_not_above(dueMs, "dueTime");
    dn2cpp_timer_require_not_below(periodMs, 8, "period");
    dn2cpp_timer_require_not_above(periodMs, "period");
}

int32_t dn2cpp_timer_change(Dn2CppObject* o, int64_t dueMs, int64_t periodMs)
{
    if (o == nullptr)
        dn2cpp_throw_null_reference();
    auto* t = static_cast<Dn2CppManagedTimer*>(o);
    {
        std::lock_guard<std::mutex> lk(t->m);
        if (t->disposed)
            return 0;
        t->dueMs = dueMs;
        t->periodMs = periodMs;
        t->generation++;
        dn2cpp_timer_sync_principal(t);
    }
    t->cv.notify_one();
    return 1;
}

// Timer.Dispose(): stop the timer. Sets disposed under the lock, wakes the thread, and
// joins it so no callback fires after Dispose returns and the thread is reaped. (This is
// stricter than real .NET, which does not guarantee an in-flight callback has finished;
// joining keeps the gate deterministic.) If the callback itself calls Dispose, joining
// self would deadlock — detect that by comparing thread ids and detach instead, letting
// the loop exit on the disposed flag once the callback returns. Always returns 1.
// Dispose is the other principal transition: a pending fire that will now never
// happen leaves the settler set here, synchronously — a defeated wait re-reads its
// verdict at the Dispose, not at some later thread teardown. A callback in flight keeps
// its count (the inCallback term of the armed predicate) until the loop's post-callback
// step retires it, which the join below waits out.
int32_t dn2cpp_timer_dispose(Dn2CppObject* o)
{
    auto* t = static_cast<Dn2CppManagedTimer*>(o);
    std::thread* th;
    std::thread::id tid;
    {
        std::unique_lock<std::mutex> lk(t->m);
        t->disposed = true;
        dn2cpp_timer_sync_principal(t);
        // Read under t->m: this is the only edge ordering the ctor's publish of
        // handle/threadId before these reads. Claimed there too, so of two racing
        // Disposes only one joins the thread.
        th = static_cast<std::thread*>(t->handle);
        t->handle = nullptr;
        tid = t->threadId;
        t->cv.notify_one();
        if (th != nullptr && tid != std::this_thread::get_id())
            t->cv.wait(lk, [t] { return !t->inCallback; });
    }
    // The join stays OUTSIDE t->m — the timer thread holds it around every wait.
    if (th != nullptr)
    {
        if (std::this_thread::get_id() == tid)
            th->detach(); // Dispose() called from the callback — cannot join self
        else
            th->join();
        delete th;
    }
    return 1;
}
