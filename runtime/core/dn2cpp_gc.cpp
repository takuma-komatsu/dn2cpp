// dn2cpp_gc.cpp — GC integration of the dn2cpp runtime:
// Boehm init + dn2cpp_runtime_init, GC mode/env
// config, thread & native-callback registration, thread-statics, allocators,
// static-constructor guards, quiesce, the finalizer thread, and GCHandle.

#include "dn2cpp_core.h"
#include "dn2cpp_wait_condition.h"
#include <algorithm>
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
#elif defined(DN2CPP_USE_BOEHM_GC) && defined(__linux__)
#include <link.h>           // dl_iterate_phdr — the segments of that image
#endif
#include <cstdio>   // File read/write (fopen/fread/fwrite)
#include <cerrno>   // File.Delete errno/ENOENT
#include <cstdlib>  // Environment.GetEnvironmentVariable getenv
#include <cstring>  // Type.Assembly identity name compare (dn2cpp_assembly_equals)
#ifdef _WIN32
#include <malloc.h> // Windows CRT _aligned_malloc/_aligned_realloc/_aligned_free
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
#include <unordered_map>     // Dn2CppType intern table (one Type per type-info handle)

// Allocation-size query for NativeMemory.AlignedRealloc routes through the PAL
// (malloc_size on macOS, malloc_usable_size on glibc/musl/BSD).
#include "platform/dn2cpp_pal.h"

#include "dn2cpp_runtime_internal.h" // cross-TU internals of the split runtime unit

// Boehm GC is vendored under third_party/bdwgc and compiled into the runtime
// (see gates/_common.sh::_cache_gc_obj). DN2CPP_USE_BOEHM_GC is defined by
// default; build with DN2CPP_NO_GC=1 to opt out to the calloc fallback.
#ifdef DN2CPP_USE_BOEHM_GC
#include <gc.h>
#include <gc_inline.h> // GC_I_PTRFREE
#include <gc_mark.h>

// ── GC pause-time accounting (optional detail report: DN2CPP_GC_STATS) ─────
// The cumulative duration backs GC.GetTotalPauseDuration. Detailed statistics
// serve gates/measure-gcpause.sh without adding work to allocation paths. The
// on-collection-event callback runs with the GC lock held / the world stopped, so
// it performs NO GC calls and NO allocation: it only reads steady_clock and bumps
// relaxed atomics. The summary (which queries GC_get_gc_no / GC_get_heap_size, both
// of which take the GC lock) is printed from an atexit handler, outside collection.
namespace
{
constexpr int kPauseBucketCount = 7;
// Exclusive upper bounds in ns for the first 6 buckets; the 7th is the overflow.
constexpr long long kPauseBucketNs[kPauseBucketCount - 1] = {
    100000LL, 500000LL, 1000000LL, 5000000LL, 10000000LL, 50000000LL
};
const char* const kPauseBucketLabel[kPauseBucketCount] = {
    "<0.1ms", "<0.5ms", "<1ms", "<5ms", "<10ms", "<50ms", ">=50ms"
};

// Static storage duration → zero-initialized before any use (the atomic default
// ctor leaves the already-zeroed storage untouched), so no explicit init needed.
std::atomic<unsigned long long> g_pause_count;
std::atomic<unsigned long long> g_pause_total_ns;
std::atomic<unsigned long long> g_pause_max_ns;
std::atomic<unsigned long long> g_pause_hist[kPauseBucketCount];
// Set before installing the callback; immutable once managed execution begins.
bool g_pause_details_enabled;
bool g_pause_accounting_supported = true;
// Written at the pause start, read at its end. Collection callbacks never
// overlap, so the timestamp needs no atomic storage.
std::chrono::steady_clock::time_point g_stop_world_at;

void GC_CALLBACK dn2cpp_gc_event(GC_EventType ev)
{
    if (!g_pause_accounting_supported)
        return;
#ifdef GC_THREADS
    constexpr auto start = GC_EVENT_POST_STOP_WORLD;
    constexpr auto end = GC_EVENT_PRE_START_WORLD;
#else
    // A nonincremental single-threaded collection runs synchronously: the
    // application cannot execute between these events. Wasm forces this mode.
    constexpr auto start = GC_EVENT_START;
    constexpr auto end = GC_EVENT_END;
#endif
    if (ev == start)
    {
        g_stop_world_at = std::chrono::steady_clock::now();
        return;
    }
    if (ev != end)
        return;

    auto ns = std::chrono::duration_cast<std::chrono::nanoseconds>(
                  std::chrono::steady_clock::now() - g_stop_world_at).count();
    if (ns < 0)
        ns = 0;
    unsigned long long u = static_cast<unsigned long long>(ns);

    // The callback is serialized by the collector lock. Saturation keeps the
    // public duration monotonic even if the cumulative nanoseconds overflow.
    auto total = g_pause_total_ns.load(std::memory_order_relaxed);
    g_pause_total_ns.store(u > ~0ULL - total ? ~0ULL : total + u, std::memory_order_relaxed);
    if (!g_pause_details_enabled)
        return;
    g_pause_count.fetch_add(1, std::memory_order_relaxed);
    unsigned long long prev = g_pause_max_ns.load(std::memory_order_relaxed);
    while (u > prev && !g_pause_max_ns.compare_exchange_weak(prev, u, std::memory_order_relaxed))
        ; // retry: prev refreshed by compare_exchange_weak

    int bucket = kPauseBucketCount - 1;
    for (int i = 0; i < kPauseBucketCount - 1; ++i)
        if (ns < kPauseBucketNs[i]) { bucket = i; break; }
    g_pause_hist[bucket].fetch_add(1, std::memory_order_relaxed);
}

void dn2cpp_gc_stats_dump()
{
    unsigned long long count = g_pause_count.load();
    unsigned long long total = g_pause_total_ns.load();
    unsigned long long maxns = g_pause_max_ns.load();
    std::fprintf(stderr, "\n=== dn2cpp GC pause stats ===\n");
    std::fprintf(stderr, "collections (GC_no): %lu\n", static_cast<unsigned long>(GC_get_gc_no()));
    std::fprintf(stderr, "heap size:           %.2f MB\n",
                 static_cast<double>(GC_get_heap_size()) / (1024.0 * 1024.0));
    std::fprintf(stderr, "STW pauses:          %llu\n", count);
    std::fprintf(stderr, "  max pause:         %.3f ms\n", maxns / 1e6);
    std::fprintf(stderr, "  total pause:       %.3f ms\n", total / 1e6);
    std::fprintf(stderr, "  mean pause:        %.3f ms\n",
                 count ? (static_cast<double>(total) / static_cast<double>(count)) / 1e6 : 0.0);
    std::fprintf(stderr, "  histogram:\n");
    for (int i = 0; i < kPauseBucketCount; ++i)
        std::fprintf(stderr, "    %-7s %llu\n", kPauseBucketLabel[i], g_pause_hist[i].load());
    std::fprintf(stderr, "=============================\n");
}

// The summary must print exactly once whether the process leaves through the
// exit funnel (which skips atexit) or through a host that returns and runs the
// atexit chain — both call this.
std::once_flag& g_gc_stats_once = dn2cpp_never_destroyed<std::once_flag>();
void dn2cpp_gc_stats_dump_once()
{
    std::call_once(g_gc_stats_once, dn2cpp_gc_stats_dump);
}

// ── Suppressed-finalizer set work counters (opt-in report: DN2CPP_GC_SUPPRESS_STATS)
// These count slot reads under the allocator lock — the indexed hit paths read one
// slot, a full-miss sweep reads every live entry — directly; a wall clock cannot
// separate them from collection time. Independent of DN2CPP_GC_STATS on purpose —
// enabling one must not move the other's stderr.
//
// The reads run under Boehm's allocator lock, where nothing may allocate, collect or
// do I/O — relaxed adds are all these are. They are unconditional: a knob test on the
// suppress and dequeue paths would cost more than the add it guards.
std::atomic<uint64_t> g_suppress_calls;      // SuppressFinalize past the no-Finalize return
std::atomic<uint64_t> g_suppress_recorded;   // …of which entered the set
std::atomic<uint64_t> g_suppress_dequeues;   // finalizer bodies dequeued
std::atomic<uint64_t> g_suppress_probes;     // …of which missed the bound and took the mutex
std::atomic<uint64_t> g_suppress_scans;      // slot walks
std::atomic<uint64_t> g_suppress_slots_walked;
std::atomic<uint64_t> g_suppress_chunks;     // chunks currently on the chain

void dn2cpp_gc_suppress_stats_dump()
{
    unsigned long long scans = g_suppress_scans.load();
    unsigned long long walked = g_suppress_slots_walked.load();
    std::fprintf(stderr, "\n=== dn2cpp GC suppress stats ===\n");
    std::fprintf(stderr, "suppress calls:      %llu\n",
                 static_cast<unsigned long long>(g_suppress_calls.load()));
    std::fprintf(stderr, "  set entries added: %llu\n",
                 static_cast<unsigned long long>(g_suppress_recorded.load()));
    std::fprintf(stderr, "dequeues:            %llu\n",
                 static_cast<unsigned long long>(g_suppress_dequeues.load()));
    std::fprintf(stderr, "  locked probes:     %llu\n",
                 static_cast<unsigned long long>(g_suppress_probes.load()));
    std::fprintf(stderr, "scans:               %llu\n", scans);
    std::fprintf(stderr, "slots walked:        %llu\n", walked);
    std::fprintf(stderr, "  slots per scan:    %.1f\n",
                 scans ? static_cast<double>(walked) / static_cast<double>(scans) : 0.0);
    std::fprintf(stderr, "chunks:              %llu\n",
                 static_cast<unsigned long long>(g_suppress_chunks.load()));
    std::fprintf(stderr, "================================\n");
}

std::once_flag& g_gc_suppress_stats_once = dn2cpp_never_destroyed<std::once_flag>();
void dn2cpp_gc_suppress_stats_dump_once()
{
    std::call_once(g_gc_suppress_stats_once, dn2cpp_gc_suppress_stats_dump);
}

// Parse a boolean env override (0/1, true/false, yes/no, on/off — first letter,
// case-insensitive; "on"/"off" disambiguated by the 2nd char). Returns def unset.
bool dn2cpp_env_bool(const char* name, bool def)
{
    const char* v = dn2cpp_pal_getenv(name);
    if (v == nullptr || v[0] == '\0')
        return def;
    switch (v[0])
    {
        case '0': case 'f': case 'F': case 'n': case 'N': return false;
        case '1': case 't': case 'T': case 'y': case 'Y': return true;
        case 'o': case 'O': return !(v[1] == 'f' || v[1] == 'F'); // off -> false, on -> true
        default:  return def;
    }
}
} // namespace
#endif

// GC collection mode default. Console keeps the classic stop-the-world collector
// (lowest overhead for batch/throughput work); the Godot GDExtension flips this to
// Boehm's incremental mode for bounded frame pauses by calling the setter below
// before managed init runs. DN2CPP_GC_INCREMENTAL overrides that default, and an
// embedding host's startup option overrides the environment (see
// dn2cpp_runtime_init). Defined unconditionally so the setters link even under
// DN2CPP_NO_GC (where they are simply inert).
static int g_gc_incremental_default = 0;
static int g_gc_incremental_startup_override = -1;

#if defined(DN2CPP_USE_BOEHM_GC) && !defined(GC_DISABLE_INCREMENTAL)
// Whether the collector consumes dirty pages. dn2cpp_runtime_init sets it with the
// mode, before any managed reference is stored.
static bool g_gc_tracks_dirty_pages = false;
#endif

void dn2cpp_gc_set_incremental_default(int on)
{
    g_gc_incremental_default = on ? 1 : 0;
}

void dn2cpp_gc_set_incremental_startup_override(int on)
{
    g_gc_incremental_startup_override = on == 0 || on == 1 ? on : -1;
}

// Finalizer drain mode. Console (and anything that never flips this) keeps the
// dedicated finalizer thread: the GC callback enqueues onto the ring and a
// background thread runs each managed Finalize() body. A host with a main-thread
// affinity — the Godot GDExtension, where object destroy / unreference must run
// on the engine's main thread — flips this on before managed init: the finalizer
// thread is never started, and the ring is drained on whatever thread calls
// dn2cpp_gc_drain_finalizers() / GC.WaitForPendingFinalizers() instead. Set-once
// before any thread spawns, so a plain int (like g_gc_incremental_default) is
// enough; defined unconditionally so the setter links under DN2CPP_NO_GC too.
#ifdef __EMSCRIPTEN__
// wasm has no threads, so the dedicated finalizer thread cannot exist: default
// to manual drain, where Finalize() bodies run on whoever calls
// GC.WaitForPendingFinalizers() or the Godot per-frame drain hook.
static int g_finalizer_manual_drain = 1;
#else
static int g_finalizer_manual_drain = 0;
#endif

void dn2cpp_gc_set_manual_finalizer_drain(int on)
{
    g_finalizer_manual_drain = on ? 1 : 0;
}

// Hot-update external allocation hook (see dn2cpp.h). Defined here — not in
// dn2cpp_interp.cpp — so an embedding layer (the Godot GDExtension init) can
// register it unconditionally without pulling the interpreter TU, and its
// base-image-only symbols, into programs that never carry hot-update support.
// The interpreter's patch `newobj` consults it before its default allocation.
Dn2CppObject* (*dn2cpp_interp_alloc_hook)(const Dn2CppTypeInfo* type, size_t size) = nullptr;

void dn2cpp_interp_set_alloc_hook(Dn2CppObject* (*hook)(const Dn2CppTypeInfo* type, size_t size))
{
    dn2cpp_interp_alloc_hook = hook;
}

// Native-callback GC registration (default off). An [UnmanagedCallersOnly] method
// can be invoked from a thread the collector has never seen (a native host's own
// thread pool); with this enabled, the prologue the transpiler injects into every
// such method registers the calling thread on first entry. Set-once before the
// host makes off-main-thread calls. Delegate marshalling also enables it before
// publishing a thunk to native code, where an existing executor may call immediately.
// Its latch is separate from the host's reversible opt-in: a host cannot know when
// native code has discarded every published delegate pointer. Both flags use
// release/acquire publication. Defined
// unconditionally so the setter links under DN2CPP_NO_GC too (where the prologue
// is inert — the calloc fallback needs no thread registration).
static std::atomic<int> g_host_callback_gc_registration{0};
static std::atomic<int> g_delegate_callback_gc_registration{0};

void dn2cpp_set_native_callback_gc_registration(int on)
{
    g_host_callback_gc_registration.store(on ? 1 : 0, std::memory_order_release);
}

void dn2cpp_enable_native_delegate_callback_gc_registration()
{
    g_delegate_callback_gc_registration.store(1, std::memory_order_release);
}

void dn2cpp_native_callback_prologue()
{
#if defined(DN2CPP_USE_BOEHM_GC) && defined(GC_THREADS)
    if (g_host_callback_gc_registration.load(std::memory_order_acquire) != 0
        || g_delegate_callback_gc_registration.load(std::memory_order_acquire) != 0)
        dn2cpp_gc_ensure_thread_registered();
#endif
}

void dn2cpp_gc_ensure_thread_registered()
{
#if defined(DN2CPP_USE_BOEHM_GC) && defined(GC_THREADS)
    thread_local bool t_registered = false;
    if (t_registered || !GC_is_init_called())
        return;
    if (!GC_thread_is_registered())
    {
        struct GC_stack_base sb;
        if (GC_get_stack_base(&sb) != GC_SUCCESS)
            dn2cpp_fail("failed to discover the foreign thread stack");
        if (GC_register_my_thread(&sb) == GC_SUCCESS)
        {
            // A stale entry makes the next collection try to suspend a dead thread.
            // Install a destructor only for registrations we own. The main thread
            // and Dn2CppGCThread already have owners.
            struct ForeignThreadGuard
            {
                ~ForeignThreadGuard()
                {
                    dn2cpp_threadstatic_release();
                    dn2cpp_thread_contexts_release();
                    dn2cpp_isb_pool_release();
                    GC_unregister_my_thread();
                }
            };
            thread_local ForeignThreadGuard guard;
        }
        else if (!GC_thread_is_registered())
            dn2cpp_fail("failed to register the foreign thread with the GC");
    }
    t_registered = true;
#endif
}

#if defined(DN2CPP_USE_BOEHM_GC) && (defined(__APPLE__) || defined(__linux__) || defined(_WIN32))
// Static roots are the writable data of the image this code is in.
// The runtime and generated code link into the same image. A host keeping managed
// references in another image needs the full scan. The collector's scan adds every loaded
// library to each pause, and in a windowed process on Apple the system frameworks overflow
// its root-set table ("Too many root sets").
#define DN2CPP_GC_OWN_IMAGE_ROOTS
#ifdef _WIN32
struct Dn2CppImageRoot
{
    char* begin;
    char* end;
};

// GC_add_roots can initialize the collector. Discover the whole set first so a
// failed lookup leaves Boehm's normal scan enabled and registers no partial set.
static std::vector<Dn2CppImageRoot> dn2cpp_gc_find_own_image_roots()
{
    // A runtime global identifies the DLL even when the executable is a native host.
    const auto* anchor = reinterpret_cast<const char*>(&g_finalizer_manual_drain);
    MEMORY_BASIC_INFORMATION region;
    if (VirtualQuery(anchor, &region, sizeof(region)) != sizeof(region) || region.Type != MEM_IMAGE)
        return {};
    char* const image = static_cast<char*>(region.AllocationBase);
    constexpr DWORD writable = PAGE_READWRITE | PAGE_WRITECOPY
                             | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    constexpr DWORD readable = writable | PAGE_READONLY | PAGE_EXECUTE_READ;
    const auto queryReadable = [&](const void* address)
    {
        return VirtualQuery(address, &region, sizeof(region)) == sizeof(region)
            && region.AllocationBase == image && region.Type == MEM_IMAGE
            && region.State == MEM_COMMIT && (region.Protect & PAGE_GUARD) == 0
            && (region.Protect & readable) != 0;
    };
    // The binding table is emitted by the application. A split build needs the full scan.
    if (!queryReadable(&dn2cpp_type_bind_count) || !queryReadable(image)
        || region.RegionSize < sizeof(IMAGE_NT_HEADERS))
        return {};
    const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
    const size_t offset = static_cast<size_t>(dos->e_lfanew);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || offset < sizeof(*dos)
        || offset % alignof(IMAGE_NT_HEADERS) != 0 || offset > region.RegionSize - sizeof(IMAGE_NT_HEADERS))
        return {};
    const auto* nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(image + offset);
    const size_t tableOffset = offset + sizeof(*nt);
    const size_t headerSize = nt->OptionalHeader.SizeOfHeaders;
    const size_t imageSize = nt->OptionalHeader.SizeOfImage;
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR_MAGIC
        || nt->FileHeader.SizeOfOptionalHeader != sizeof(IMAGE_OPTIONAL_HEADER)
        || headerSize > region.RegionSize || headerSize > imageSize || tableOffset > headerSize
        || nt->FileHeader.NumberOfSections > (headerSize - tableOffset) / sizeof(IMAGE_SECTION_HEADER))
        return {};

    std::vector<Dn2CppImageRoot> roots;
    bool coversAnchor = false;
    const auto* sections = reinterpret_cast<const IMAGE_SECTION_HEADER*>(image + tableOffset);
    for (unsigned i = 0; i < nt->FileHeader.NumberOfSections; ++i)
    {
        const auto& section = sections[i];
        if ((section.Characteristics & IMAGE_SCN_MEM_WRITE) == 0)
            continue;
        // VirtualSize includes the zero-filled tail, where uninitialized statics live.
        const size_t length = section.Misc.VirtualSize != 0
            ? section.Misc.VirtualSize : section.SizeOfRawData;
        if (length == 0)
            continue;
        const size_t rva = section.VirtualAddress;
        if ((section.Characteristics & IMAGE_SCN_MEM_DISCARDABLE) != 0
            || rva < headerSize || rva >= imageSize || length > imageSize - rva)
            return {};
        // The CRT makes its writable .fptable read-only during startup. Match the
        // collector's live page protections within each candidate section.
        char* const end = image + rva + length;
        for (char* p = image + rva; p < end; )
        {
            if (!queryReadable(p))
                return {};
            char* const next = std::min(end, static_cast<char*>(region.BaseAddress) + region.RegionSize);
            if (next <= p)
                return {};
            if ((region.Protect & writable) != 0)
            {
                roots.push_back({p, next});
                if (p <= anchor && anchor < next)
                    coversAnchor = true;
            }
            p = next;
        }
    }
    if (!coversAnchor)
        return {};
    return roots;
}
#elif defined(__APPLE__)
static bool dn2cpp_gc_register_own_image_roots()
{
    Dl_info info;
    if (dladdr(reinterpret_cast<void*>(&dn2cpp_runtime_init), &info) == 0
        || info.dli_fbase == nullptr)
        return false;
    bool found = false;
    const auto* hdr = static_cast<const struct mach_header_64*>(info.dli_fbase);
    for (const char* seg : { "__DATA", "__DATA_DIRTY" })
    {
        unsigned long size = 0;
        uint8_t* data = getsegmentdata(hdr, seg, &size);
        if (data != nullptr && size != 0)
        {
            GC_add_roots(data, data + size);
            found = true;
        }
    }
    return found;
}
#else
static int dn2cpp_gc_register_if_own_image(struct dl_phdr_info* info, size_t, void*)
{
    const ElfW(Addr) self = reinterpret_cast<ElfW(Addr)>(&dn2cpp_gc_register_if_own_image) - info->dlpi_addr;
    const ElfW(Phdr)* const begin = info->dlpi_phdr;
    const ElfW(Phdr)* const end = begin + info->dlpi_phnum;
    const ElfW(Phdr)* relro = nullptr;
    bool own = false;
    for (const ElfW(Phdr)* p = begin; p != end; ++p)
    {
        if (p->p_type == PT_GNU_RELRO)
            relro = p;
        else if (p->p_type == PT_LOAD && self - p->p_vaddr < p->p_memsz)
            own = true;
    }
    if (!own)
        return 0;
    for (const ElfW(Phdr)* p = begin; p != end; ++p)
    {
        if (p->p_type != PT_LOAD || (p->p_flags & PF_W) == 0)
            continue;
        // Constants that the loader relocates (type tables, mostly) and then makes read-only
        // hold no managed reference. GNU ld starts the data segment with them, lld gives them
        // a segment of their own.
        const auto constants = relro != nullptr && relro->p_vaddr == p->p_vaddr
            ? std::min(relro->p_memsz, p->p_memsz) : 0;
        char* const data = reinterpret_cast<char*>(info->dlpi_addr + p->p_vaddr);
        GC_add_roots(data + constants, data + p->p_memsz);
    }
    return 1;
}

static bool dn2cpp_gc_register_own_image_roots()
{
    return dl_iterate_phdr(&dn2cpp_gc_register_if_own_image, nullptr) != 0;
}
#endif
#endif

void dn2cpp_runtime_init(Dn2CppCpuFeaturesInit initCpuFeatures)
{
    // Hand the generated metadata to the type-info handles the runtime owns, before
    // anything can allocate or throw one of them. Each handle ships as a stub (name +
    // base); the program being run is what knows the type's vtable, its instance size
    // and its reflection tables, and it says so here. Whole-struct copy, not a field
    // merge: `meta` describes the same managed type, so every member of it — including
    // the Type object the emitted metadata interned — is the more complete answer.
    for (int32_t i = 0; i < dn2cpp_type_bind_count; i++)
        *dn2cpp_type_binds[i].target = *dn2cpp_type_binds[i].meta;
    // An ISA-using image supplies its detector. The runtime archive is shared by
    // ISA and non-ISA outputs, so it cannot own an unconditional reference to the
    // app-specific detector TU. Resolution still happens once at startup.
    if (initCpuFeatures != nullptr)
        initCpuFeatures();
#ifdef _WIN32
    // Windows CRT stdio defaults to text mode, translating every outgoing '\n' —
    // including newlines INSIDE a written string — to "\r\n". Real .NET writes a
    // string's bytes verbatim and appends Environment.NewLine only for WriteLine, so
    // put the streams in binary mode and let the console writers emit the platform
    // newline explicitly. No-op on POSIX.
    //
    // The only reference to `stdout` outside the PAL, and not a write: it configures
    // the stream the Windows PAL's console sink happens to use. A target whose console
    // is not stdio makes this inert rather than wrong.
    _setmode(_fileno(stdout), _O_BINARY);
    _setmode(_fileno(stderr), _O_BINARY);
#endif
#ifdef DN2CPP_USE_BOEHM_GC
#ifdef DN2CPP_GC_OWN_IMAGE_ROOTS
    // Before GC_INIT, which installs the scan of every loaded library that
    // DN2CPP_GC_SELF_ROOTS=0 brings back.
    bool ownImageRoots = dn2cpp_env_bool("DN2CPP_GC_SELF_ROOTS", true);
#ifdef _WIN32
    std::vector<Dn2CppImageRoot> imageRoots;
    if (ownImageRoots && !GC_is_init_called())
        imageRoots = dn2cpp_gc_find_own_image_roots();
    ownImageRoots = !imageRoots.empty();
#endif
    if (ownImageRoots)
        GC_set_no_dls(1);
#endif
    // Manual mode owns callback dispatch as well as managed-body execution.
    // Select it before GC initialization and any registrations/threads, never
    // by switching a live collector that may already be invoking callbacks.
    if (g_finalizer_manual_drain != 0)
        GC_set_finalize_on_demand(1);
    // The collector allocates a fraction of the live data and roots before it runs again.
    // Without a floor, a small heap would spend its time in the fixed cost of collections.
    GC_set_min_bytes_allocd(4 * 1024 * 1024);
    GC_INIT();
    // Managed finalizers are unordered, but their object graphs must remain
    // readable until the body runs. Without this post-pass, no-order registration
    // keeps only the finalizable object itself: a finalizer that reads an array
    // field can observe storage the same collection already reclaimed.
    GC_set_java_finalization(1);
#ifdef _WIN32
    for (const auto& range : imageRoots)
        GC_add_roots(range.begin, range.end);
#elif defined(DN2CPP_GC_OWN_IMAGE_ROOTS)
    if (ownImageRoots && !dn2cpp_gc_register_own_image_roots())
        dn2cpp_fail("GC: found no writable data of the image that holds the runtime");
#endif
#ifdef __EMSCRIPTEN__
    // bdwgc's EMSCRIPTEN arm reports an empty static-data root range
    // (gcconfig.h: DATASTART == DATAEND), so no data-segment global — neither a
    // GC-ref static field nor one of the runtime's own root heads — is scanned
    // unless registered by hand. Every such global carries DN2CPP_GC_STATIC_ROOT,
    // which places it in the dn2cpp_roots data section; the linker synthesizes
    // __start_/__stop_ symbols around that section (for both the main module and
    // a SIDE_MODULE=2 link), and this registers the whole span in one call.
    // Strong references on purpose: this TU itself defines annotated globals, so
    // the section always exists — and were it ever to vanish we want a loud link
    // error, not a data-segment root the collector silently stops scanning.
    {
        extern char __start_dn2cpp_roots;
        extern char __stop_dn2cpp_roots;
        GC_add_roots(&__start_dn2cpp_roots, &__stop_dn2cpp_roots);
    }
#endif
    // Permit threads we spawn ourselves (std::thread, which calls the real
    // pthread_create — not GC's pthread redirect) to register with the collector.
    // Only declared by gc.h in a threaded build; the wasm arm compiles without
    // GC_THREADS (single-threaded, and bdwgc's EMSCRIPTEN arm #errors under it).
#ifdef GC_THREADS
    GC_allow_register_threads();
#endif
    // The real CoreLib stores weak-handle values *tagged*: WeakReference ORs
    // the trackResurrection bit (|1) and the COM-aware bit (|2) into the
    // Dn2CppHandleSlot address it keeps in the heap field _taggedHandle. This
    // build does not enable ALL_INTERIOR_POINTERS, so a heap-scanned word
    // pointing at cell+1..3 fails Boehm's valid-offset check and would NOT
    // keep the cell alive — a long WeakReference held only through heap
    // fields would have its cell reclaimed and later reads would touch freed
    // memory. (Stack words are exempt: the stack scan falls back to GC_base.)
    // Registering the three tag displacements makes the tagged heap word a
    // recognized reference to the cell.
    GC_REGISTER_DISPLACEMENT(1);
    GC_REGISTER_DISPLACEMENT(2);
    GC_REGISTER_DISPLACEMENT(3);
    // A pointer field in the heap may likewise hold a string only by the address of its
    // code units, which dn2cpp_string_alloc puts right behind the header.
    GC_REGISTER_DISPLACEMENT(sizeof(Dn2CppString));

    // GC collection mode. The default comes from g_gc_incremental_default (console
    // = stop-the-world, Godot = incremental); the environment overrides it, then
    // an embedding host's startup option wins over both. The same binary can thus
    // switch modes without a rebuild:
    //   DN2CPP_GC_INCREMENTAL=0/1  force incremental off / on (overrides the default)
    //   DN2CPP_GC_TIME_LIMIT_MS    per-increment pause target in ms (default 5)
    //   DN2CPP_GC_STATS            report the active mode now + a pause summary at exit
    bool incremental = dn2cpp_env_bool("DN2CPP_GC_INCREMENTAL", g_gc_incremental_default != 0);
    if (g_gc_incremental_startup_override >= 0)
        incremental = g_gc_incremental_startup_override != 0;
#ifdef __EMSCRIPTEN__
    // wasm has no mprotect/signal VDB, so bdwgc would fall back to DEFAULT_VDB
    // (every page reported always-dirty) — the incremental machinery then costs
    // its bookkeeping and buys nothing. Force stop-the-world regardless of env or
    // default: the Godot-lane generated init sets the incremental default blindly
    // for every target, and this is the one where the mode cannot pay off.
    incremental = false;
#endif
    unsigned long ms = 5;
    if (incremental)
    {
        const char* lim = dn2cpp_pal_getenv("DN2CPP_GC_TIME_LIMIT_MS");
        if (lim != nullptr)
        {
            long v = std::strtol(lim, nullptr, 10);
            if (v > 0)
                ms = static_cast<unsigned long>(v);
        }
        GC_set_time_limit(ms);
        GC_enable_incremental();
    }
#ifndef GC_DISABLE_INCREMENTAL
    g_gc_tracks_dirty_pages = GC_is_incremental_mode() != 0;
#endif
    // Pauses are measured from runtime startup, not from the first query or
    // only when diagnostics happen to be enabled.
#ifndef GC_THREADS
    g_pause_accounting_supported = !incremental;
#endif
    g_pause_details_enabled = dn2cpp_pal_getenv("DN2CPP_GC_STATS") != nullptr;
    GC_set_on_collection_event(dn2cpp_gc_event);
    if (g_pause_details_enabled)
    {
        // Print the active mode immediately (not via atexit), so it is observable
        // even when the host does not exit cleanly (e.g. the Godot engine).
        unsigned gcVersion = GC_get_version();
        std::fprintf(stderr, "[dn2cpp] GC version: %d.%d.%d\n",
                     static_cast<int>((gcVersion >> 16) & 0xffu),
                     static_cast<int>((gcVersion >> 8) & 0xffu),
                     static_cast<int>(gcVersion & 0xffu));
        if (incremental)
            std::fprintf(stderr, "[dn2cpp] GC mode: incremental (time-limit %lu ms)\n", ms);
        else
            std::fprintf(stderr, "[dn2cpp] GC mode: stop-the-world\n");
#ifdef _WIN32
        std::fprintf(stderr, "[dn2cpp] GC static roots: %s\n", GC_get_no_dls() ? "own image" : "all images");
#endif
        // How much of the heap the incremental collector WOULD write-protect to
        // recover dirty bits. It describes the platform's dirty-bit strategy, not the
        // mode in force, and reads the same under stop-the-world. Both selectable
        // backends run MANUAL_VDB and never actually protect a page, but they answer
        // this query differently: the fork's gcconfig.h forces MANUAL_VDB into the
        // same branch that undefines every mprotect-style VDB, so it always reads 0.
        // Upstream is only told via -DMANUAL_VDB, which leaves those VDBs compiled in
        // and skips just the runtime probe (GC_dirty_init) that would zero this out,
        // so it falls back to a page-size heuristic and reads nonzero — 1 where a
        // heap block is exactly one page, 3 where it is not (16 KB-page arm64 macOS
        // protects the pointer-free heap too) — despite protecting nothing.
        //
        // Whether a kernel write into a managed buffer actually bounces is this value
        // AND incremental mode — report that conjunction rather than leave a reader to
        // combine the two.
        int needs = GC_incremental_protection_needs();
        std::fprintf(stderr,
                     "[dn2cpp] GC protects: %d (0=none, 1=pointerful heap, 3=+pointer-free)"
                     "; kernel-write bounce: %s\n",
                     needs, (incremental && needs != GC_PROTECTS_NONE) ? "on" : "off");
        std::atexit(dn2cpp_gc_stats_dump_once);
    }
    //   DN2CPP_GC_SUPPRESS_STATS   suppressed-finalizer set work summary at exit
    if (dn2cpp_pal_getenv("DN2CPP_GC_SUPPRESS_STATS") != nullptr)
        std::atexit(dn2cpp_gc_suppress_stats_dump_once);
#endif
    // No curl_global_init here, though this is the ordering curl's documentation asks
    // for: a hard reference from a TU EVERY program links makes every program link
    // libcurl, Mbed TLS and the embedded CA bundle, which no dead-strip can undo. It
    // runs lazily under std::call_once on the first request instead — the trade is
    // written out at EnsureGlobalInit in intrinsics/dn2cpp_http2_stream.cpp.
    //
    // Pre-claim the main thread's Thread object as managed id 1 (init always
    // runs on the main thread, before any pool worker or host thread exists),
    // so the lazy path in dn2cpp_thread_current can hand every OTHER
    // non-trampoline thread a fresh id instead of assuming it is main.
    dn2cpp_thread_materialize_main();
}

// The single exit path of a generated console `main` (and of Environment.Exit).
//
// The background threads this runtime spawns — the finalizer thread and the
// Task.Run pool workers — are detached and have no stop mechanism, by design
// ("process-lifetime pool"). Returning from `main` would run `exit()`, which
// destroys every static object those threads may still touch. The runtime's own
// locks are never destroyed (dn2cpp_never_destroyed), but standard-library and
// third-party statics are not under that control, and a mutex locked after its
// destructor ran gets EINVAL from pthread_mutex_lock, which libc++ turns into
// an uncaught std::system_error and the process aborts. So terminate without
// unwinding any of it. Real .NET exits the same way — background threads are
// not joined and static state is not torn down.
//
// Only the C stdio buffers must be committed by hand, since _Exit does not.
[[noreturn]] void dn2cpp_environment_exit(int32_t code)
{
#ifdef DN2CPP_USE_BOEHM_GC
    // _Exit skips the atexit chain this is normally registered on.
    if (dn2cpp_pal_getenv("DN2CPP_GC_STATS") != nullptr)
        dn2cpp_gc_stats_dump_once();
    if (dn2cpp_pal_getenv("DN2CPP_GC_SUPPRESS_STATS") != nullptr)
        dn2cpp_gc_suppress_stats_dump_once();
#endif
    dn2cpp_pal_console_flush();
#ifdef DN2CPP_EXIT_VIA_STDEXIT
    // Sanitizer builds: LeakSanitizer reports from an atexit handler, which
    // _Exit would skip. Such a build reintroduces the teardown race by design.
    std::exit(code);
#else
    std::_Exit(code);
#endif
}

// Per-thread GC-visible storage for managed thread-static fields whose type holds
// GC references. Raw C++ thread_local (TLV) storage is not scanned by the collector
// on every platform (Darwin TLV blocks are malloc-backed), so an object whose only
// reference lives in such a field could be collected while still in use. Generated
// code funnels those fields through this block instead: uncollectable => scanned as
// a GC root, zero-filled => a fresh thread sees default(T), which matches .NET
// ([ThreadStatic] initializers run only on the initializing thread).
static thread_local void* t_threadstatic_block = nullptr;

void* dn2cpp_threadstatic_block(int32_t size)
{
    if (t_threadstatic_block == nullptr)
        t_threadstatic_block = dn2cpp_alloc_pinned((size_t)size);
    return t_threadstatic_block;
}

// Thread exit: .NET drops a dead thread's thread-static values, so free the
// (uncollectable, hence never collected) block or every dead thread would leak it
// and everything it references. Both runtime and foreign thread guards release
// this block while the thread is still registered.
void dn2cpp_threadstatic_release()
{
    if (t_threadstatic_block != nullptr)
    {
        dn2cpp_free_pinned(t_threadstatic_block);
        t_threadstatic_block = nullptr;
    }
}

// Per-thread SynchronizationContext.Current and execution context. Each is a
// managed object whose only reference may be its slot, so the slots live in
// GC-visible pinned storage — the t_threadstatic_block rationale above: raw C++
// thread_local is not scanned on every platform. The thread_local here only
// caches their address. Reads before any install stay allocation-free.
struct Dn2CppThreadContexts
{
    Dn2CppObject* sync;
    Dn2CppObject* execution;
};
static thread_local Dn2CppThreadContexts* t_contexts = nullptr;
static thread_local Dn2CppSyncContextPost t_sync_ctx_post{}; // image data and code, not GC references

// Clearing a slot of a thread that never installed one has nothing to store.
static bool dn2cpp_thread_contexts_ensure(const Dn2CppObject* ctx)
{
    if (t_contexts == nullptr && ctx != nullptr)
        t_contexts = static_cast<Dn2CppThreadContexts*>(dn2cpp_alloc_pinned(sizeof(Dn2CppThreadContexts)));
    return t_contexts != nullptr;
}

Dn2CppObject* dn2cpp_exec_ctx_get()
{
    return t_contexts != nullptr ? t_contexts->execution : nullptr;
}

void dn2cpp_exec_ctx_set(Dn2CppObject* ctx)
{
    if (dn2cpp_thread_contexts_ensure(ctx))
        dn2cpp_gc_store_ref(&t_contexts->execution, ctx);
}

Dn2CppObject* dn2cpp_sync_ctx_get()
{
    return t_contexts != nullptr ? t_contexts->sync : nullptr;
}

Dn2CppSyncContextPost dn2cpp_sync_ctx_get_post()
{
    return t_sync_ctx_post;
}

void dn2cpp_sync_ctx_set(Dn2CppObject* ctx, const Dn2CppTypeInfo* baseType,
    const Dn2CppTypeInfo* callbackType, int32_t postSlot)
{
    if (!dn2cpp_thread_contexts_ensure(ctx))
        return;
    dn2cpp_gc_store_ref(&t_contexts->sync, ctx);
    // Native hosts that own their own pump install only Current.
    t_sync_ctx_post = ctx != nullptr && baseType != nullptr && ctx->type != baseType
        ? Dn2CppSyncContextPost{ctx->type->vtable[postSlot], callbackType}
        : Dn2CppSyncContextPost{};
}

void (*dn2cpp_exec_ctx_switch)(Dn2CppObject* ctx) = nullptr;

void dn2cpp_thread_contexts_reset()
{
    // The switch goes first: a change callback can install a synchronization context.
    if (dn2cpp_exec_ctx_switch != nullptr)
        dn2cpp_exec_ctx_switch(nullptr);
    dn2cpp_sync_ctx_set(nullptr);
}

// Thread exit: drop the slots with the thread, like the thread-static block —
// .NET's Thread fields die with their thread too.
void dn2cpp_thread_contexts_release()
{
    if (t_contexts != nullptr)
    {
        dn2cpp_free_pinned(t_contexts);
        t_contexts = nullptr;
        t_sync_ctx_post = {};
    }
}

// ===== static-constructor first-use guards (slow path) ========================
// The generated inline X__ensure guards fast-path on an acquire load of the
// per-cctor atomic flag; the first use of each type lands here. One global
// mutex + condvar serialize the bookkeeping only — the cctor body itself runs
// OUTSIDE the lock, so independent types initialize in parallel and a cctor
// that first-uses another type re-enters this function cleanly. The in-flight
// list nodes live on the initializing threads' stacks (linked and unlinked
// under the mutex), so there is nothing to allocate or collect.
struct Dn2CppCctorRun
{
    std::atomic<int8_t>* flag;
    std::thread::id owner;
    Dn2CppCctorRun* next;
};
static std::mutex& g_cctor_mtx = dn2cpp_never_destroyed<std::mutex>();
static Dn2CppWaitCondition& g_cctor_cv = dn2cpp_never_destroyed<Dn2CppWaitCondition>();
static Dn2CppCctorRun* g_cctor_running = nullptr; // guarded by g_cctor_mtx

// A thread parked on another thread's in-flight run, linked from its own stack.
struct Dn2CppCctorWait
{
    std::atomic<int8_t>* flag;
    std::thread::id waiter;
    Dn2CppCctorWait* next;
};
static Dn2CppCctorWait* g_cctor_waiting = nullptr; // guarded by g_cctor_mtx

// Caller holds g_cctor_mtx.
static Dn2CppCctorRun* dn2cpp_cctor_find_run(const std::atomic<int8_t>* flag)
{
    Dn2CppCctorRun* r = g_cctor_running;
    while (r != nullptr && r->flag != flag)
        r = r->next;
    return r;
}

// Caller holds g_cctor_mtx. Follows run -> owner -> the run that owner waits on ...
// Every wait is linked only after this test, so the chain ends or reaches `self`.
static bool dn2cpp_cctor_wait_closes_cycle(const Dn2CppCctorRun* run, std::thread::id self)
{
    while (run != nullptr)
    {
        if (run->owner == self)
            return true;
        const Dn2CppCctorWait* w = g_cctor_waiting;
        while (w != nullptr && w->waiter != run->owner)
            w = w->next;
        if (w == nullptr)
            return false;
        run = dn2cpp_cctor_find_run(w->flag);
    }
    return false;
}

// Holds this thread's wait record while it contends for `flag`. Built and destroyed
// with g_cctor_mtx held, so every exit unlinks the record under the lock.
class Dn2CppCctorWaitScope
{
public:
    Dn2CppCctorWaitScope(std::atomic<int8_t>* flag, std::thread::id self) : node_{ flag, self, nullptr } {}
    Dn2CppCctorWaitScope(const Dn2CppCctorWaitScope&) = delete;
    Dn2CppCctorWaitScope& operator=(const Dn2CppCctorWaitScope&) = delete;
    ~Dn2CppCctorWaitScope()
    {
        if (!linked_)
            return;
        for (Dn2CppCctorWait** pp = &g_cctor_waiting; *pp != nullptr; pp = &(*pp)->next)
        {
            if (*pp == &node_)
            {
                *pp = node_.next;
                break;
            }
        }
    }
    void link()
    {
        if (linked_)
            return;
        node_.next = g_cctor_waiting;
        g_cctor_waiting = &node_;
        linked_ = true;
    }

private:
    Dn2CppCctorWait node_;
    bool linked_ = false;
};

// INVARIANT: a cctor that ends in an exception leaves its type PERMANENTLY
// UNINITIALIZED, as on .NET. Latching the done flag on a throwing body would declare
// a half-initialized type ready, so a caller that catches the failure and touches the
// type again sails through the fast path onto statics that were never assigned — a
// SIGSEGV frames away from anything mentioning a static constructor.
//
// A failure is REMEMBERED instead: the flag stays 0, the thrown managed object is
// wrapped in TypeInitializationException and recorded against the flag's address.
// The initial caller and every later __ensure receive that same wrapper.
//
// The record is consulted only on the slow path and a SUCCEEDING cctor still latches
// to 1, so the inline fast path emitted ahead of every static access is untouched.
struct Dn2CppCctorFailure
{
    std::atomic<int8_t>* flag; // identity of the type whose initializer failed
    Dn2CppObject* exc;         // the managed exception it threw (null: a non-managed failure)
    Dn2CppCctorFailure* next;
};
// static => a GC root, so the recorded exception graph outlives the throw (the
// DN2CPP_GC_STATIC_ROOT / dn2cpp_alloc'd-node discipline of the in-flight list).
static DN2CPP_GC_STATIC_ROOT Dn2CppCctorFailure* g_cctor_failed = nullptr; // guarded by g_cctor_mtx

// Caller holds g_cctor_mtx.
static Dn2CppCctorFailure* dn2cpp_cctor_find_failure(const std::atomic<int8_t>* flag)
{
    for (Dn2CppCctorFailure* f = g_cctor_failed; f != nullptr; f = f->next)
    {
        if (f->flag == flag)
            return f;
    }
    return nullptr;
}

// Re-raise a remembered type-initialization failure. dn2cpp_rethrow preserves the
// already-captured trace (it stamps only a never-thrown object), so every touch
// reports the site the initializer actually failed at, exactly as .NET's cached
// TypeInitializationException does.
[[noreturn]] static void dn2cpp_cctor_replay_failure(Dn2CppObject* exc)
{
    if (exc != nullptr)
        dn2cpp_rethrow(exc);
    // A non-managed failure (a C++ exception with no managed object) cannot be
    // replayed as a managed throw, and answering with a *different* exception
    // would be a lie about what went wrong. Fail loudly instead — the type is
    // unusable and there is nothing catchable to hand back.
    dn2cpp_fail("static constructor failed with a non-managed exception; the type is unusable");
}

static void dn2cpp_cctor_unlink(Dn2CppCctorRun* node, Dn2CppCctorFailure* failure)
{
    std::lock_guard<std::mutex> lk(g_cctor_mtx);
    for (Dn2CppCctorRun** pp = &g_cctor_running; *pp != nullptr; pp = &(*pp)->next)
    {
        if (*pp == node)
        {
            *pp = node->next;
            break;
        }
    }
    if (failure != nullptr)
    {
        // Failure: record, and leave the flag at 0 so no fast path ever reads this
        // type as initialized. A thread parked in the wait below re-tests the record.
        dn2cpp_gc_store_ref(&failure->next, g_cctor_failed);
        g_cctor_failed = failure;
    }
    else
    {
        node->flag->store(1, std::memory_order_release);
    }
    g_cctor_cv.notify_all();
}

void dn2cpp_cctor_run_once(std::atomic<int8_t>* flag, void (*body)(), const char* typeName)
{
    dn2cpp_cctor_run_once(flag, body == nullptr ? nullptr : +[](void* run) {
        reinterpret_cast<void (*)()>(run)();
    }, reinterpret_cast<void*>(body), typeName);
}

void dn2cpp_cctor_run_once(std::atomic<int8_t>* flag, void (*body)(void*), void* argument, const char* typeName)
{
    const std::thread::id self = std::this_thread::get_id();
    std::unique_lock<std::mutex> lk(g_cctor_mtx);
    bool failed = false;
    Dn2CppObject* failure = nullptr;
    {
        Dn2CppCctorWaitScope wait(flag, self);
        for (;;)
        {
            if (flag->load(std::memory_order_acquire))
                return; // completed while we contended for the lock / waited
            if (Dn2CppCctorFailure* f = dn2cpp_cctor_find_failure(flag))
            {
                failed = true;
                failure = f->exc;
                break;
            }
            Dn2CppCctorRun* r = dn2cpp_cctor_find_run(flag);
            if (r == nullptr)
                break; // no one is initializing this type — it is ours to run
            // A wait that would close a cycle returns to the partial state, as on .NET:
            // the owner is this thread, or is blocked on a chain of runs leading back
            // to it. Re-tested on every wakeup, since the chain moves while we wait.
            if (dn2cpp_cctor_wait_closes_cycle(r, self))
                return;
            wait.link();
            g_cctor_cv.wait(lk); // another thread's init is in flight — block for it
        }
    }
    if (failed)
    {
        // Initialization already failed: re-raise, never re-run. Outside the lock —
        // the replay allocates (the in-flight root node) and runs arbitrary unwinding.
        lk.unlock();
        dn2cpp_cctor_replay_failure(failure);
    }
    Dn2CppCctorRun node{ flag, self, g_cctor_running };
    g_cctor_running = &node;
    lk.unlock();
    // The failure record is allocated in the handler — ordinary execution context,
    // the exception already caught — never while unwinding, the same safety class as
    // the in-flight node push. Re-entrancy is unaffected: the record is published only
    // after the run node is unlinked, so a nested __ensure from this very cctor still
    // meets the owner test above and sees the partial state.
    try
    {
        if (body != nullptr)
            body(argument);
    }
    catch (const Dn2CppException& e)
    {
        Dn2CppObject* wrapper = dn2cpp_type_initialization_exception(typeName, e.obj);
        // Publish only a fully stamped wrapper: a waiting thread may replay it
        // as soon as unlink releases the mutex.
        dn2cpp_exc_stamp_trace(wrapper);
        auto* f = static_cast<Dn2CppCctorFailure*>(dn2cpp_alloc(sizeof(Dn2CppCctorFailure)));
        DN2CPP_WEB_GC_LIVENESS(wrapper);
        f->flag = flag;
        dn2cpp_gc_store_ref(&f->exc, wrapper);
        dn2cpp_cctor_unlink(&node, f);
        dn2cpp_exc_inflight_pop(e.obj);
        dn2cpp_rethrow(f->exc);
    }
    catch (...)
    {
        auto* f = static_cast<Dn2CppCctorFailure*>(dn2cpp_alloc(sizeof(Dn2CppCctorFailure)));
        f->flag = flag;
        f->exc = nullptr;
        dn2cpp_cctor_unlink(&node, f);
        throw;
    }
    dn2cpp_cctor_unlink(&node, nullptr);
}

void dn2cpp_cctor_run_startup(void (*ensure)(), const char* type, bool propagateFailure)
{
    try
    {
        ensure();
    }
    catch (const Dn2CppException& e)
    {
        if (propagateFailure)
            throw;
        dn2cpp_report_boundary_exception(e.obj, "the startup static constructor of %s",
            type != nullptr ? type : "<unknown>");
    }
}

// GC.GetAllocatedBytesForCurrentThread accounting: per-thread cumulative REQUESTED
// bytes (no granule rounding), pinned blocks included — slightly above real .NET.
// A collector with THREAD_LOCAL_ALLOC counts the two hot allocators itself, in the
// record it looks up anyway: a second thread-local access shows in every small object.
static thread_local uint64_t t_gc_bytes_allocated;
#ifndef DN2CPP_USE_BOEHM_GC
// Process total for GC.GetTotalAllocatedBytes when Boehm's own lifetime counter
// (GC_get_total_bytes) is not there to answer.
static std::atomic<uint64_t> g_gc_total_bytes_fallback;
#endif

static inline void gc_account_alloc(size_t size)
{
    t_gc_bytes_allocated += size;
#ifndef DN2CPP_USE_BOEHM_GC
    g_gc_total_bytes_fallback.fetch_add(size, std::memory_order_relaxed);
#endif
}

void* dn2cpp_alloc(size_t size)
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Conservative GC heap (zero-initialized by GC_MALLOC).
    void* p = GC_MALLOC(size);
#else
    // Fallback allocator: zero-filled, never collected.
    void* p = std::calloc(1, size);
#endif
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
#ifndef THREAD_LOCAL_ALLOC
    gc_account_alloc(size);
#endif
    return p;
}

std::atomic<bool> dn2cpp_has_raw_md{false};

namespace
{
#ifdef DN2CPP_USE_BOEHM_GC
int raw_md_kind()
{
    // Scan and clear like NORMAL, with a distinct kind so arbitrary GC buffers
    // can never be mistaken for an array header by an erased byref reader.
    static const int kind = static_cast<int>(GC_new_kind(GC_new_free_list(), GC_DS_LENGTH, 1, 1));
    return kind;
}
#else
struct RawMdRange
{
    uintptr_t start;
    size_t size;
};

std::vector<RawMdRange>& raw_md_ranges()
{
    // The calloc fallback never frees managed allocations; these owners have
    // the same lifetime. Boehm needs no registry or additional strong roots.
    static auto& ranges = dn2cpp_never_destroyed<std::vector<RawMdRange>>();
    return ranges;
}

std::mutex& raw_md_mutex()
{
    static auto& mutex = dn2cpp_never_destroyed<std::mutex>();
    return mutex;
}
#endif
}

void* dn2cpp_alloc_raw_md(size_t size)
{
#ifdef DN2CPP_USE_BOEHM_GC
    void* p = GC_generic_malloc(size, raw_md_kind());
#else
    void* p = std::calloc(1, size);
#endif
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    gc_account_alloc(size);
#ifndef DN2CPP_USE_BOEHM_GC
    try
    {
        std::lock_guard<std::mutex> lock(raw_md_mutex());
        auto& ranges = raw_md_ranges();
        uintptr_t start = reinterpret_cast<uintptr_t>(p);
        auto it = std::lower_bound(ranges.begin(), ranges.end(), start,
            [](const RawMdRange& range, uintptr_t address) { return range.start < address; });
        ranges.insert(it, {start, size});
    }
    catch (const std::bad_alloc&)
    {
        dn2cpp_fail("OutOfMemoryException");
    }
#endif
    dn2cpp_has_raw_md.store(true, std::memory_order_release);
    return p;
}

Dn2CppMDArray* dn2cpp_raw_md_owner(const void* slot)
{
    if (!dn2cpp_has_raw_md.load(std::memory_order_acquire))
        return nullptr;
#ifdef DN2CPP_USE_BOEHM_GC
    void* owner = GC_base(const_cast<void*>(slot));
    if (owner == nullptr || GC_get_kind_and_size(owner, nullptr) != raw_md_kind())
        return nullptr;
    return static_cast<Dn2CppMDArray*>(owner);
#else
    std::lock_guard<std::mutex> lock(raw_md_mutex());
    auto& ranges = raw_md_ranges();
    uintptr_t address = reinterpret_cast<uintptr_t>(slot);
    auto it = std::upper_bound(ranges.begin(), ranges.end(), address,
        [](uintptr_t value, const RawMdRange& range) { return value < range.start; });
    if (it == ranges.begin())
        return nullptr;
    --it;
    return address - it->start < it->size
        ? reinterpret_cast<Dn2CppMDArray*>(it->start) : nullptr;
#endif
}

bool dn2cpp_gc_is_atomic(const void* block)
{
#ifdef DN2CPP_USE_BOEHM_GC
    return GC_get_kind_and_size(block, nullptr) == GC_I_PTRFREE;
#else
    (void)block;
    return false;
#endif
}

void* dn2cpp_alloc_atomic(size_t size)
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Pointer-free GC block: collected/reachable like GC_MALLOC's, but never
    // scanned. NOT zero-filled (the atomic allocator does not clear) — callers
    // that rely on zeroed memory must memset.
    void* p = GC_MALLOC_ATOMIC(size);
#else
    // Fallback allocator: leave it uninitialized too, so the two builds agree on
    // the (no-zeroing) contract.
    void* p = std::malloc(size);
#endif
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
#ifndef THREAD_LOCAL_ALLOC
    gc_account_alloc(size);
#endif
    return p;
}

#if defined(DN2CPP_USE_BOEHM_GC) && !defined(GC_DISABLE_INCREMENTAL)
// The collector records the page of the address. A small object never leaves its page
// and a large block is rescanned when any of its pages is recorded, so an interior
// address needs no lookup, and recording a page outside the heap is harmless.
void dn2cpp_gc_write_barrier(void* heapAddress)
{
    if (g_gc_tracks_dirty_pages && heapAddress != nullptr)
        GC_end_stubborn_change(heapAddress);
}

void dn2cpp_gc_write_ref_barrier(void* heapAddress, const void* referent)
{
    if (!g_gc_tracks_dirty_pages)
        return;
    // Keep the referent live through dirtying without a shared GC root.
#if defined(__GNUC__)
    GC_end_stubborn_change(heapAddress);
    __asm__ __volatile__("" : : "r"(referent) : "memory");
#else
    const void* volatile live = referent;
    std::atomic_signal_fence(std::memory_order_seq_cst);
    GC_end_stubborn_change(heapAddress);
    std::atomic_signal_fence(std::memory_order_seq_cst);
    live = nullptr;
#endif
}
#endif

void dn2cpp_gc_memmove_refs(void* destination, const void* source, size_t bytes)
{
    if (bytes == 0)
        return;
    dn2cpp_memmove_release(destination, source, bytes);
    dn2cpp_gc_write_barrier_if_heap(destination);
}

int dn2cpp_gc_kernel_write_unsafe(const void* p)
{
#ifdef DN2CPP_USE_BOEHM_GC
    if (p == nullptr)
        return 0;
    // Stop-the-world never protects anything, so every console binary answers
    // here and pays nothing.
    if (!GC_is_incremental_mode())
        return 0;
    // Under MANUAL_VDB nothing is ever mprotected, but only the fork's build
    // reports that as GC_PROTECTS_NONE; upstream's plain -DMANUAL_VDB build
    // reports a nonzero page-size heuristic instead (see dn2cpp_core.h), so
    // this check short-circuits on the fork only — upstream falls through to
    // the heap-pointer check below and answers 1, conservatively.
    if (GC_incremental_protection_needs() == GC_PROTECTS_NONE)
        return 0;
    // Outside the heap — the C stack (where a `localloc`/`stackalloc` buffer
    // lands), malloc'd PAL memory, the data segment — nothing is protected.
    return GC_is_heap_ptr(p) ? 1 : 0;
#else
    (void)p; // calloc fallback: no collector, no protection.
    return 0;
#endif
}

void* dn2cpp_alloc_pinned(size_t size)
{
#ifdef DN2CPP_USE_BOEHM_GC
    void* p = GC_MALLOC_UNCOLLECTABLE(size);
    if (p != nullptr)
        std::memset(p, 0, size);
#else
    void* p = std::calloc(1, size);
#endif
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    gc_account_alloc(size);
    return p;
}

void dn2cpp_free_pinned(void* p)
{
#ifdef DN2CPP_USE_BOEHM_GC
    GC_FREE(p);
#else
    std::free(p);
#endif
}

// ── raw native (GC-unmanaged) heap ──────────────────────────────────────────
// Thin wrappers over the C allocator. Unlike dn2cpp_alloc, these never touch the
// GC heap (no GC_MALLOC even under DN2CPP_USE_BOEHM_GC), so the block is neither
// scanned nor collected — exactly like .NET's NativeMemory / Marshal.AllocHGlobal
// unmanaged heap. Allocation failure raises OutOfMemoryException, matching .NET.
void* dn2cpp_native_alloc(size_t byteCount)
{
    void* p = std::malloc(byteCount);
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return p;
}

// Alloc(elementCount, elementSize): an overflow-checked product, allocated
// uninitialized (NativeMemory.Alloc's two-arg form is malloc, not calloc).
void* dn2cpp_native_alloc_checked(size_t elementCount, size_t elementSize)
{
    // The overflow arms below throw and the allocation arm aborts, and the split is
    // the point: the product not fitting is decided before the allocator is asked
    // anything, so an exception object can still be allocated (real .NET agrees —
    // NativeMemory.Alloc(nuint.MaxValue, 4) is a catchable OutOfMemoryException).
    // Once malloc has said no, allocating that object is the one thing that cannot
    // be done, so that arm stays an abort.
    size_t total;
#if defined(__GNUC__) || defined(__clang__)
    if (__builtin_mul_overflow(elementCount, elementSize, &total))
        dn2cpp_throw_out_of_memory();
#else
    // MSVC has no __builtin_mul_overflow; do the overflow check by hand (dn2cpp
    // targets 64-bit only, so size_t is always wide enough for this division).
    total = elementCount * elementSize;
    if (elementCount != 0 && total / elementCount != elementSize)
        dn2cpp_throw_out_of_memory();
#endif
    void* p = std::malloc(total);
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return p;
}

// AllocZeroed: calloc zero-fills and does its own overflow-checked product.
void* dn2cpp_native_calloc(size_t elementCount, size_t elementSize)
{
    void* p = std::calloc(elementCount, elementSize);
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return p;
}

void* dn2cpp_native_realloc(void* ptr, size_t byteCount)
{
    void* p = std::realloc(ptr, byteCount);
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return p;
}

void dn2cpp_native_free(void* ptr)
{
    // free(nullptr) is a no-op, matching NativeMemory.Free(null) /
    // Marshal.FreeHGlobal(IntPtr.Zero).
    std::free(ptr);
}

// ── aligned native (GC-unmanaged) heap ──────────────────────────────────────
// Round `byteCount` up to a multiple of `alignment` (a power of two), as
// std::aligned_alloc requires the size to be a multiple of the alignment.
static size_t dn2cpp_align_up(size_t byteCount, size_t alignment)
{
    return (byteCount + (alignment - 1)) & ~(alignment - 1);
}

// NativeMemory.AlignedAlloc(byteCount, alignment): alignment must be a non-zero
// power of two (else ArgumentException, matching .NET). A zero byteCount still
// returns a valid, distinct, aligned pointer (one alignment unit). Allocation
// failure raises OutOfMemoryException.
//
// The alignment check is the ONE argument validation in this file, and therefore the
// one failure here that is a managed throw rather than an abort. Every other abort in
// this TU reports an allocation that failed, where a managed throw is not available at
// all — minting the exception object needs the allocator that just said no. Here
// nothing has been asked of the allocator yet, the fault is a caller's argument, and
// real .NET answers it with a catchable ArgumentException (measured on CoreCLR:
// alignment 0, 3 and 24 all give System.ArgumentException with no ParamName;
// alignment 1 and byteCount 0 are both accepted). A pool that sizes its
// alignment from configuration must be able to reject one bad row and carry on.
void* dn2cpp_native_aligned_alloc(size_t byteCount, size_t alignment)
{
    if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_ALIGNMENT_MUST_BE_POW2);
    // Every POSIX aligned allocator refuses an alignment below sizeof(void*) —
    // posix_memalign says so in its contract (EINVAL), and std::aligned_alloc
    // inherits it in practice on both the macOS and the glibc implementations,
    // so AlignedAlloc(n, 1) / (n, 2) / (n, 4) came back null and reported
    // "OutOfMemoryException" for a request .NET accepts and satisfies. Clamping
    // is sound rather than a papering-over: both values are powers of two, so a
    // block aligned to the larger one is aligned to the smaller one too, and the
    // caller asked for a MINIMUM. The Android arm has always clamped for exactly
    // this reason; the clamp is hoisted here so the generic arm cannot be the one
    // that forgot.
    size_t effAlign = alignment < sizeof(void*) ? sizeof(void*) : alignment;
    // Round to the EFFECTIVE alignment: C11 aligned_alloc wants a size that is a
    // multiple of the alignment it is actually handed, so rounding to the
    // caller's smaller value would hand it a size it may reject.
    size_t rounded = dn2cpp_align_up(byteCount, effAlign);
    if (rounded == 0)
        rounded = effAlign;  // AlignedAlloc(0, a) returns a valid pointer in .NET
    // The Windows CRT has no std::aligned_alloc; _aligned_malloc is its native
    // equivalent (note the reversed (size, alignment) argument order), paired
    // with _aligned_free/_aligned_realloc below rather than plain free/realloc
    // (mixing the two allocator families corrupts the heap on Windows).
#if defined(_WIN32)
    void* p = _aligned_malloc(rounded, effAlign);
#elif defined(__ANDROID__)
    // Bionic's own aligned_alloc requires API 28+; posix_memalign is available
    // from a much lower API and is freed with plain free() just like
    // aligned_alloc.
    void* p = nullptr;
    if (::posix_memalign(&p, effAlign, rounded) != 0)
        p = nullptr;
#else
    void* p = std::aligned_alloc(effAlign, rounded);
#endif
    if (p == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return p;
}

// NativeMemory.AlignedRealloc: there is no portable aligned realloc, so allocate
// a fresh aligned block, copy the lesser of the old and new usable sizes (the old
// size comes from the platform's allocation-size query — copying within both
// blocks is always in-bounds), then free the old block. A null `ptr` degenerates
// to a plain AlignedAlloc, matching realloc / .NET.
void* dn2cpp_native_aligned_realloc(void* ptr, size_t byteCount, size_t alignment)
{
#ifdef _WIN32
    // _aligned_realloc does its own copy-and-free (and behaves like
    // _aligned_malloc when ptr is null), so no manual copy is needed here —
    // unlike the portable arm below, which has no such primitive to call.
    // Same validation, same answer as the POSIX arm — which reaches it by
    // delegating to dn2cpp_native_aligned_alloc below, so the two arms agree on
    // a bad alignment without this line having a POSIX twin to drift from.
    if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_ALIGNMENT_MUST_BE_POW2);
    // The same sizeof(void*) clamp dn2cpp_native_aligned_alloc applies, and here
    // it is a correctness requirement rather than a portability one: the Windows CRT's
    // _aligned_realloc must be handed the alignment the block was originally
    // allocated with, and that block came from _aligned_malloc(effAlign).
    size_t effAlign = alignment < sizeof(void*) ? sizeof(void*) : alignment;
    size_t rounded = dn2cpp_align_up(byteCount, effAlign);
    if (rounded == 0)
        rounded = effAlign;
    void* fresh = _aligned_realloc(ptr, rounded, effAlign);
    if (fresh == nullptr)
        dn2cpp_fail("OutOfMemoryException");
    return fresh;
#else
    void* fresh = dn2cpp_native_aligned_alloc(byteCount, alignment);
    if (ptr != nullptr)
    {
        size_t oldSize = dn2cpp_pal_malloc_usable_size(ptr);
        size_t newRounded = dn2cpp_align_up(byteCount, alignment);
        if (newRounded == 0)
            newRounded = alignment;
        std::memcpy(fresh, ptr, oldSize < newRounded ? oldSize : newRounded);
        std::free(ptr);
    }
    return fresh;
#endif
}

void dn2cpp_native_aligned_free(void* ptr)
{
#ifdef _WIN32
    _aligned_free(ptr); // _aligned_free(nullptr) is a no-op too
#else
    // macOS/Linux release aligned_alloc memory with plain free; free(nullptr) is
    // a no-op, matching NativeMemory.AlignedFree(null).
    std::free(ptr);
#endif
}

// Finalizer support. A Boehm finalization callback runs from GC context, possibly
// RE-ENTRANTLY from inside another GC_MALLOC call, so a callback that takes a lock or
// allocates can deadlock against itself on one thread. The callback here therefore does
// the strict minimum — a fixed-capacity ring buffer via plain atomics, no lock, no GC
// allocation on the fast path — and a dedicated finalizer thread, the only place a
// managed Finalize() override runs, polls the ring. A full ring spills to an unbounded
// malloc'd overflow list (see the spill comment below). The thread starts lazily on the
// first dn2cpp_register_finalizer call.
#ifdef DN2CPP_USE_BOEHM_GC
namespace
{
// Sized generously: the ring only needs to outrun the finalizer thread's
// drain rate between polls, not hold every finalizable object a program will
// ever create. GC_MALLOC_UNCOLLECTABLE (not GC_MALLOC): it must never move
// and must stay alive for the process's lifetime, but Boehm still needs to
// scan it (it holds live Dn2CppObject* pointers — the ring is the thing that
// keeps a finalizable object reachable between "queued" and "run").
constexpr uint64_t kFinalizerRingCapacity = 1u << 16;
// Each slot is itself an atomic and doubles as its own publish flag: the GC
// callback release-stores the object *into the slot* rather than bumping head
// and then writing a plain pointer. The plain-pointer form had a data race —
// the callback published head (fetch_add) before writing the slot, so the
// finalizer thread could observe the advanced head and read the slot before it
// was written, dispatching Finalize() on a stale (or still-zero) pointer. A
// null slot now means "not yet published"; the finalizer thread waits on it and
// clears it back to null once drained, so a wrapped physical slot can't be
// mistaken for a fresh entry. GC_MALLOC_UNCOLLECTABLE zero-fills, so a freshly
// allocated ring is all-null (all "empty").
static_assert(std::atomic<Dn2CppObject*>::is_always_lock_free,
    "finalizer ring relies on lock-free atomic pointer slots");
static_assert(sizeof(std::atomic<Dn2CppObject*>) == sizeof(Dn2CppObject*),
    "atomic slot must match a raw pointer so zero-filled GC memory reads as all-null");
std::atomic<Dn2CppObject*>* g_finalizer_ring = nullptr;
std::atomic<uint64_t> g_finalizer_head{0}; // count enqueued (slot each producer claims)
std::atomic<uint64_t> g_finalizer_tail{0}; // count drained by the finalizer thread
// True only on the dedicated finalizer thread. WaitForPendingFinalizers called
// from a Finalize() body would otherwise wait on its own not-yet-published tail
// forever; real .NET returns immediately on the finalizer thread (a finalizer
// calling GC.WaitForPendingFinalizers completes normally).
thread_local bool t_on_finalizer_thread = false;
// Serializes manual-mode drains across OS threads. The tail counter has a
// single writer per drain pass, but manual mode lets *any* managed thread
// drain (per-frame hook, GC.WaitForPendingFinalizers from a worker): two
// concurrent drains would snapshot the same tail and either run the same
// object's Finalize() twice or spin forever on a slot the other thread
// already cleared. The same-thread reentrancy guard below stays a
// thread_local checked *before* this lock, so a Finalize() body that drains
// again returns instead of self-deadlocking.
std::mutex& g_finalizer_drain_mtx = dn2cpp_never_destroyed<std::mutex>();
// In manual mode the runtime owns every Boehm invocation. Enter a scope before
// dequeue, not at callback entry, so shutdown can also join that publication gap.
// Ordinary callers can still dispatch concurrently, preserving Wait's snapshot.
std::atomic<uint64_t> g_finalizer_dispatch_active{0};
thread_local bool t_dispatching_finalizers = false;

// Overflow spill for the ring (real .NET's f-reachable queue is unbounded): one
// collection wave can make far more objects finalizable than the ring holds, and in
// manual-drain mode there may be no consumer until the next frame. Blocking the
// producer would deadlock — manual mode has nobody to wait for, and a Finalize() body
// that allocates is itself a producer — so overflow grows into malloc'd chunks.
//
// The callback runs after GC_invoke_finalizers releases the allocator lock, with the
// world running, so malloc and GC_add_roots are both safe here. GC ALLOCATION is not:
// it re-enters GC_notify_or_invoke_finalizers and can nest another callback on this
// thread, so the spill mutex is never held across one.
//
// Rooting: a pending object's only reference may be the queue, and a malloc'd chunk is
// invisible to the collector — so every chunk is GC_add_roots'd for exactly as long as
// it lives and unregistered right before free(). Entries are nulled as they are handed
// to the finalizer body, so a drained object is not pinned by a stale slot.
constexpr uint32_t kFinalizerSpillChunkEntries = 1u << 13;
struct Dn2CppFinalizerSpillChunk
{
    Dn2CppFinalizerSpillChunk* next;
    uint32_t count;   // filled entries (producer end)
    uint32_t drained; // consumed entries (consumer end)
    Dn2CppObject* objs[kFinalizerSpillChunkEntries];
};
std::mutex& g_finalizer_spill_mtx = dn2cpp_never_destroyed<std::mutex>();
Dn2CppFinalizerSpillChunk* g_finalizer_spill_head = nullptr; // oldest, consumed first
Dn2CppFinalizerSpillChunk* g_finalizer_spill_tail = nullptr; // newest, appended to
// Enqueued/drained counts mirror the ring's head/tail so
// WaitForPendingFinalizers can wait on a "pending as of now" snapshot that
// covers spilled entries too.
std::atomic<uint64_t> g_finalizer_spill_enqueued{0};
std::atomic<uint64_t> g_finalizer_spill_drained{0};

void dn2cpp_finalizer_spill_push(Dn2CppObject* obj)
{
    std::lock_guard<std::mutex> lock(g_finalizer_spill_mtx);
    Dn2CppFinalizerSpillChunk* c = g_finalizer_spill_tail;
    if (c == nullptr || c->count == kFinalizerSpillChunkEntries)
    {
        c = static_cast<Dn2CppFinalizerSpillChunk*>(
            std::malloc(sizeof(Dn2CppFinalizerSpillChunk)));
        if (c == nullptr)
            dn2cpp_fail("out of memory (finalizer overflow chunk)");
        c->next = nullptr;
        c->count = 0;
        c->drained = 0;
        // Root the chunk before anything is stored into it; until then the
        // object is still rooted by this callback frame's stack. Conservative
        // scanning of the header/index words is harmless over-approximation.
        GC_add_roots(c, reinterpret_cast<char*>(c) + sizeof(Dn2CppFinalizerSpillChunk));
        if (g_finalizer_spill_tail != nullptr)
            g_finalizer_spill_tail->next = c;
        else
            g_finalizer_spill_head = c;
        g_finalizer_spill_tail = c;
    }
    c->objs[c->count++] = obj;
    g_finalizer_spill_enqueued.fetch_add(1, std::memory_order_release);
}

// Take the oldest spilled entry, or null if none is pending. Chunks that are
// both full and fully drained are unrooted and freed here; a partially filled
// tail chunk is kept so an active overflow wave does not thrash
// malloc/GC_add_roots at every push/pop interleave.
Dn2CppObject* dn2cpp_finalizer_spill_pop()
{
    std::lock_guard<std::mutex> lock(g_finalizer_spill_mtx);
    for (;;)
    {
        Dn2CppFinalizerSpillChunk* c = g_finalizer_spill_head;
        if (c == nullptr)
            return nullptr;
        if (c->drained < c->count)
        {
            Dn2CppObject* obj = c->objs[c->drained];
            c->objs[c->drained] = nullptr; // stop rooting once handed to the body
            c->drained++;
            return obj;
        }
        if (c->count < kFinalizerSpillChunkEntries)
            return nullptr; // partially filled tail chunk, currently empty — keep it
        g_finalizer_spill_head = c->next;
        if (g_finalizer_spill_tail == c)
            g_finalizer_spill_tail = nullptr;
        GC_remove_roots(c, reinterpret_cast<char*>(c) + sizeof(Dn2CppFinalizerSpillChunk));
        std::free(c);
    }
}

void GC_CALLBACK dn2cpp_finalizer_callback(void* obj, void* /* clientData */)
{
    // Fast path: claim a ring slot only when there is room (a CAS claim, not a
    // blind fetch_add — a full ring must leave head untouched so the overflow
    // entry is not double-counted by the ring's own accounting). The room
    // check can race a concurrent drain advancing tail; the miss direction is
    // a spurious spill, which is correct just slower.
    uint64_t h = g_finalizer_head.load(std::memory_order_relaxed);
    for (;;)
    {
        if (h - g_finalizer_tail.load(std::memory_order_acquire) >= kFinalizerRingCapacity)
        {
            // Ring full: spill to the unbounded overflow list instead of
            // failing — a bulk wave (or a manual-drain frame gap) legitimately
            // exceeds any fixed capacity, and real .NET's f-reachable queue
            // never drops or blocks.
            dn2cpp_finalizer_spill_push(static_cast<Dn2CppObject*>(obj));
            return;
        }
        // Release-store publishes obj: it pairs with the finalizer thread's
        // acquire load of this same slot, ordering the object write before the
        // reader can see the slot turn non-null. The room check above
        // guarantees the previous occupant of this physical slot was already
        // drained and cleared.
        if (g_finalizer_head.compare_exchange_weak(h, h + 1, std::memory_order_relaxed))
        {
            g_finalizer_ring[h % kFinalizerRingCapacity].store(
                static_cast<Dn2CppObject*>(obj), std::memory_order_release);
            // A pinned block is rescanned only when dirty; the release/acquire
            // pairing on the slot is unaffected.
            dn2cpp_gc_write_barrier(&g_finalizer_ring[h % kFinalizerRingCapacity]);
            return;
        }
    }
}

// Client-data tag on every registration ReRegisterForFinalize arms. An
// allocation-time registration passes null instead, so a suppress that removes
// a registration can tell "armed after a queuing" (worth a marker below) from
// the plain Dispose-pattern suppress, which stays markerless and cheap.
char g_finalizer_rereg_tag;

// Objects suppressed AFTER the collector had already queued them. Boehm's
// deregistration only edits its finalizer table, which no longer holds an entry
// the collection moved onto the ring, so the ring's consumer has to drop the
// entry instead — real .NET reads a header bit at dequeue for the same reason.
//
// A slot is a SHORT Boehm disappearing link, and both halves earn their keep. Weak,
// so membership roots nothing and the set can be unbounded. Short, so an entry
// naming an object that was never really queued (a second suppress on a live one)
// is cleared exactly when that object becomes finalizer-reachable, and so cannot
// swallow a finalizer a later ReRegisterForFinalize armed; a long link outlives
// that transition. Chunks are malloc'd, never rooted — a scanned slot would mark
// its own referent, and Boehm requires a heap address of the referent, not of the
// link — and never moved, since relocating a slot means re-registering its link
// against a referent that may have died in between.
//
// The registrar edit that JUSTIFIES a set write, and the set read that justifies
// a registrar probe, are one step under g_suppress_mtx — hence the _locked
// halves below. A dequeue may skip the mutex only on a zero bound, and a
// suppress raises the bound before its first registrar edit, so a zero read
// predates the whole critical section. Observed half-done, a suppress raced
// by ReRegisterForFinalize runs one registration's body twice: the dequeue
// misses a marker not yet published and runs it, then the collector clears
// that marker as it queues the re-registration, and the second entry runs it
// again.
//
// An entry also records whether the suppress REMOVED a registration that
// ReRegisterForFinalize had armed (recognisable by its tagged client data).
// Queued, that order means "drop the queued entry, keep the future one" —
// real .NET runs the finalizer once, after the NEXT unreachability — so the
// dequeue that drops the entry re-arms the registration the suppress removed.
// On an object that was merely live the collector clears the marker at
// f-reachability before it can act, and the removal already was the suppress.
constexpr uint32_t kSuppressChunkEntries = 64;
struct Dn2CppSuppressSlot
{
    void* value;     // GC_HIDE_POINTER'd; the registered link — collector clears to null
    uint8_t restore; // re-arm the re-registration on drop; ours alone, under g_suppress_mtx
};
struct Dn2CppSuppressChunk
{
    Dn2CppSuppressChunk* next;
    Dn2CppSuppressSlot slots[kSuppressChunkEntries];
};
std::mutex& g_suppress_mtx = dn2cpp_never_destroyed<std::mutex>();
Dn2CppSuppressChunk* g_suppress_head = nullptr;
// Upper bound on occupied slots — an in-flight suppress holds a transient +1,
// and the collector clears a slot without telling us, so this only falls back
// to the truth on a full miss sweep. It exists so the drain of a program that
// never suppresses post-enqueue (i.e. nearly every one) costs a single
// relaxed load.
std::atomic<uint64_t> g_suppress_count{0};

// Open-addressed index (hidden -> slot) making add and take O(1). It holds only
// plain data — hidden keys and slot addresses — so it may rehash freely while
// the slots it names never move; the disappearing links live in the slots
// alone, so no rehash ever re-registers one. The collector clears a slot
// without telling the index; a stale entry is harmless (its slot verifies
// null) and is reclaimed on detection or by a sweep. Invariant: a slot holds a
// non-null value iff exactly one live entry names it with that value as key —
// insert follows the link registration, and every consume erases the entry as
// it clears or freelists the slot, all under g_suppress_mtx.
struct Dn2CppSuppressIndexEntry
{
    void* key;
    Dn2CppSuppressSlot* slot; // null = empty; &g_suppress_index_tomb = erased
};
Dn2CppSuppressSlot g_suppress_index_tomb;
Dn2CppSuppressIndexEntry* g_suppress_index = nullptr;
size_t g_suppress_index_cap = 0;  // 0 or a power of two
size_t g_suppress_index_used = 0; // live + tombstones
size_t g_suppress_index_live = 0;

// Free slots, disjoint from indexed ones and never link-registered: a consumed
// slot is unregistered before it is pushed, and bdwgc deletes a short link from
// its own table as it clears the slot, so a harvested one carries none either.
Dn2CppSuppressSlot** g_suppress_free = nullptr;
size_t g_suppress_free_len = 0;
size_t g_suppress_free_cap = 0;

size_t dn2cpp_suppress_index_hash(void* key)
{
    // Fibonacci scramble; the caller masks. Plain arithmetic, no seed.
    return static_cast<size_t>(
        (static_cast<uint64_t>(reinterpret_cast<uintptr_t>(key))
         * 0x9E3779B97F4A7C15ull) >> 32);
}

Dn2CppSuppressIndexEntry* dn2cpp_suppress_index_find(void* key)
{
    if (g_suppress_index_live == 0)
        return nullptr;
    size_t mask = g_suppress_index_cap - 1;
    for (size_t i = dn2cpp_suppress_index_hash(key) & mask;; i = (i + 1) & mask)
    {
        Dn2CppSuppressIndexEntry& e = g_suppress_index[i];
        if (e.slot == nullptr)
            return nullptr;
        if (e.slot != &g_suppress_index_tomb && e.key == key)
            return &e;
    }
}

// Callers guarantee key is absent and a free entry exists (insert grows first).
void dn2cpp_suppress_index_place(void* key, Dn2CppSuppressSlot* slot)
{
    size_t mask = g_suppress_index_cap - 1;
    for (size_t i = dn2cpp_suppress_index_hash(key) & mask;; i = (i + 1) & mask)
    {
        Dn2CppSuppressIndexEntry& e = g_suppress_index[i];
        if (e.slot != nullptr && e.slot != &g_suppress_index_tomb)
            continue;
        if (e.slot == nullptr)
            g_suppress_index_used++;
        e.key = key;
        e.slot = slot;
        g_suppress_index_live++;
        return;
    }
}

void dn2cpp_suppress_index_rehash(size_t newCap)
{
    Dn2CppSuppressIndexEntry* old = g_suppress_index;
    size_t oldCap = g_suppress_index_cap;
    g_suppress_index = static_cast<Dn2CppSuppressIndexEntry*>(
        std::calloc(newCap, sizeof(Dn2CppSuppressIndexEntry)));
    if (g_suppress_index == nullptr)
        dn2cpp_fail("out of memory (suppressed-finalizer index)");
    g_suppress_index_cap = newCap;
    g_suppress_index_used = 0;
    g_suppress_index_live = 0;
    for (size_t i = 0; i < oldCap; i++)
        if (old[i].slot != nullptr && old[i].slot != &g_suppress_index_tomb)
            dn2cpp_suppress_index_place(old[i].key, old[i].slot);
    std::free(old);
}

void dn2cpp_suppress_index_insert(void* key, Dn2CppSuppressSlot* slot)
{
    // Keep half the table free so probes terminate; a tombstone-heavy table is
    // rehashed at the same size, dropping them.
    if ((g_suppress_index_used + 1) * 2 > g_suppress_index_cap)
        dn2cpp_suppress_index_rehash(
            g_suppress_index_cap == 0 ? 64
            : g_suppress_index_live * 4 <= g_suppress_index_cap
                ? g_suppress_index_cap
                : g_suppress_index_cap * 2);
    dn2cpp_suppress_index_place(key, slot);
}

void dn2cpp_suppress_index_erase(Dn2CppSuppressIndexEntry* e)
{
    e->key = nullptr;
    e->slot = &g_suppress_index_tomb;
    g_suppress_index_live--;
}

void dn2cpp_suppress_free_reserve(size_t cap)
{
    if (g_suppress_free_cap >= cap)
        return;
    size_t newCap = g_suppress_free_cap == 0 ? kSuppressChunkEntries : g_suppress_free_cap;
    while (newCap < cap)
        newCap *= 2;
    auto* grown = static_cast<Dn2CppSuppressSlot**>(
        std::realloc(g_suppress_free, newCap * sizeof(Dn2CppSuppressSlot*)));
    if (grown == nullptr)
        dn2cpp_fail("out of memory (suppressed-finalizer set)");
    g_suppress_free = grown;
    g_suppress_free_cap = newCap;
}

void dn2cpp_suppress_free_push(Dn2CppSuppressSlot* slot)
{
    dn2cpp_suppress_free_reserve(g_suppress_free_len + 1);
    g_suppress_free[g_suppress_free_len++] = slot;
}

// Every read of a registered slot's value runs under Boehm's ALLOCATOR lock,
// not just g_suppress_mtx: the collector clears such a slot with a plain write
// while the world runs (GC_finalize), so a read anywhere else is a data race.
// Only reads go in a callback — the public link register / unregister calls
// take the allocator lock themselves and would self-deadlock inside one. A
// matched slot stays valid after the callback returns: every caller
// strong-roots obj (parameter or dequeue local), so its short link cannot be
// collector-cleared in between.
struct Dn2CppSuppressProbe
{
    Dn2CppSuppressSlot* slot;
    void* hidden;
    bool match;
};

void* GC_CALLBACK dn2cpp_probe_suppress_slot(void* data)
{
    auto& probe = *static_cast<Dn2CppSuppressProbe*>(data);
    probe.match = probe.slot->value == probe.hidden;
    g_suppress_scans.fetch_add(1, std::memory_order_relaxed);
    g_suppress_slots_walked.fetch_add(1, std::memory_order_relaxed);
    return nullptr;
}

// Full sweep: counts verified-live entries and harvests collector-cleared
// slots onto the free list, erasing their stale entries. It walks the index,
// not the chunks — freelisted slots have no entry to visit. The caller
// reserved free-list capacity for every live entry: nothing here may allocate
// under the allocator lock.
struct Dn2CppSuppressSweep
{
    uint64_t occupied;
};

void* GC_CALLBACK dn2cpp_sweep_suppress_index(void* data)
{
    auto& sweep = *static_cast<Dn2CppSuppressSweep*>(data);
    uint64_t walked = 0;
    for (size_t i = 0; i < g_suppress_index_cap; i++)
    {
        Dn2CppSuppressIndexEntry& e = g_suppress_index[i];
        if (e.slot == nullptr || e.slot == &g_suppress_index_tomb)
            continue;
        walked++;
        if (e.slot->value != nullptr)
        {
            sweep.occupied++;
            continue;
        }
        g_suppress_free[g_suppress_free_len++] = e.slot;
        dn2cpp_suppress_index_erase(&e);
    }
    g_suppress_scans.fetch_add(1, std::memory_order_relaxed);
    g_suppress_slots_walked.fetch_add(walked, std::memory_order_relaxed);
    return nullptr;
}

void dn2cpp_suppress_sweep_locked(Dn2CppSuppressSweep* sweep)
{
    dn2cpp_suppress_free_reserve(g_suppress_free_len + g_suppress_index_live);
    GC_call_with_alloc_lock(dn2cpp_sweep_suppress_index, sweep);
}

Dn2CppSuppressSlot* dn2cpp_suppress_slot_acquire_locked()
{
    if (g_suppress_free_len == 0)
    {
        // Harvest collector-cleared slots first, then top the free list up to a
        // fraction of the live set: the sweep's walk is repaid by that many O(1)
        // acquisitions before the list can empty again. Without the top-up an
        // add-heavy program whose entries the collector keeps clearing would
        // sweep every chunk's worth of adds — quadratic again.
        Dn2CppSuppressSweep sweep{0};
        dn2cpp_suppress_sweep_locked(&sweep);
        size_t want = g_suppress_index_live / 2 + kSuppressChunkEntries;
        while (g_suppress_free_len < want)
        {
            auto* c = static_cast<Dn2CppSuppressChunk*>(
                std::calloc(1, sizeof(Dn2CppSuppressChunk)));
            if (c == nullptr)
                dn2cpp_fail("out of memory (suppressed-finalizer set)");
            c->next = g_suppress_head;
            g_suppress_head = c;
            g_suppress_chunks.fetch_add(1, std::memory_order_relaxed);
            dn2cpp_suppress_free_reserve(g_suppress_free_len + kSuppressChunkEntries);
            for (uint32_t i = 0; i < kSuppressChunkEntries; i++)
                g_suppress_free[g_suppress_free_len++] = &c->slots[i];
        }
    }
    return g_suppress_free[--g_suppress_free_len];
}

void dn2cpp_suppress_set_add_locked(Dn2CppObject* obj, bool restore)
{
    void* hidden = reinterpret_cast<void*>(GC_HIDE_POINTER(obj));
    Dn2CppSuppressIndexEntry* e = dn2cpp_suppress_index_find(hidden);
    if (e != nullptr)
    {
        Dn2CppSuppressProbe probe{e->slot, hidden, false};
        GC_call_with_alloc_lock(dn2cpp_probe_suppress_slot, &probe);
        if (probe.match)
        {
            // Already recorded; a repeated suppress is legal. It can only
            // strengthen the record: a later suppress that removed a fresh
            // re-registration owes the dequeue its re-arm.
            if (restore)
                e->slot->restore = 1;
            return;
        }
        // The entry outlived its referent — the collector cleared the slot and
        // obj now owns the address. Reclaim, then record obj afresh.
        dn2cpp_suppress_free_push(e->slot);
        dn2cpp_suppress_index_erase(e);
    }
    Dn2CppSuppressSlot* slot = dn2cpp_suppress_slot_acquire_locked();
    slot->restore = restore ? 1 : 0; // before value: a reused slot's byte is stale
    slot->value = hidden;
    // An unregistered link never disappears, so the slot would name this address
    // forever — and Boehm hands a dead object's address to the next allocation, so
    // an unrelated object landing there would match and lose its finalizer with
    // nothing said. Hand the slot back instead: the suppress is then simply not
    // honoured for an already-queued object, which costs one extra finalization and
    // is visible. Both non-success codes are reachable — GC_NO_MEMORY once the
    // default GC_oom_fn has returned null, GC_UNIMPLEMENTED under GC_FIND_LEAK,
    // where the whole disappearing-link machinery opts out.
    int rc = GC_general_register_disappearing_link(&slot->value, obj);
    if (rc != GC_SUCCESS && rc != GC_DUPLICATE)
    {
        slot->value = nullptr;
        dn2cpp_suppress_free_push(slot);
        return;
    }
    dn2cpp_suppress_index_insert(hidden, slot);
    g_suppress_recorded.fetch_add(1, std::memory_order_relaxed);
    g_suppress_count.fetch_add(1, std::memory_order_release);
}

// True when obj's finalization was suppressed post-enqueue; consumes the entry.
bool dn2cpp_suppress_set_take_locked(Dn2CppObject* obj, bool* restore)
{
    void* hidden = reinterpret_cast<void*>(GC_HIDE_POINTER(obj));
    Dn2CppSuppressIndexEntry* e = dn2cpp_suppress_index_find(hidden);
    if (e != nullptr)
    {
        Dn2CppSuppressProbe probe{e->slot, hidden, false};
        GC_call_with_alloc_lock(dn2cpp_probe_suppress_slot, &probe);
        if (probe.match)
        {
            *restore = e->slot->restore != 0;
            GC_unregister_disappearing_link(&e->slot->value);
            // Unregistered first: the collector no longer knows the slot, so this
            // plain clear cannot race its own.
            e->slot->value = nullptr;
            dn2cpp_suppress_free_push(e->slot);
            dn2cpp_suppress_index_erase(e);
            g_suppress_count.fetch_sub(1, std::memory_order_release);
            return true;
        }
        // Stale entry for a previous occupant of obj's address — the same miss
        // the cleared slot always was; reclaim it on the way.
        dn2cpp_suppress_free_push(e->slot);
        dn2cpp_suppress_index_erase(e);
    }
    // A full miss swept every entry, so the bound can be retightened here — and
    // only here, which is what lets a set the collector emptied stop costing a
    // probe. Cannot erase an in-flight suppress's +1: bump and retighten share
    // the mutex.
    Dn2CppSuppressSweep sweep{0};
    dn2cpp_suppress_sweep_locked(&sweep);
    g_suppress_count.store(sweep.occupied, std::memory_order_release);
    return false;
}

// Run one dequeued object's Finalize() body. Shared by the dedicated finalizer
// thread and the manual (main-thread) drain so both consumers behave identically.
// An uncaught finalizer exception crashes the process in real .NET (an
// InvalidOperationException thrown from a finalizer body
// aborts with no further finalizers run) — match that instead of swallowing it,
// so any other queued finalizer is correctly left un-run rather than papered over.
//
// NOINLINE so this frame DIES on return: inlined, its object slots join the
// consumer's long-lived loop frame, which is scanned live on every collection
// and out of the idle scrub's reach — pinning a dropped entry's object past
// the second unreachability its re-registration waits for.
DN2CPP_NOINLINE void dn2cpp_run_finalizer_body(Dn2CppObject* obj)
{
    g_suppress_dequeues.fetch_add(1, std::memory_order_relaxed);
    // The one place every queued entry passes through, so the one place a
    // suppress that arrived after the enqueue can still cancel the body. The
    // unlocked bound is the fast path for the programs that never suppress one:
    // a suppress raises the bound before its first registrar edit, so reading
    // zero means no suppress critical section is in flight or published — this
    // dequeue linearizes before all of them, a race it legitimately wins.
    if (g_suppress_count.load(std::memory_order_acquire) != 0)
    {
        g_suppress_probes.fetch_add(1, std::memory_order_relaxed);
        // The body must NOT run under this lock: a Finalize calling
        // SuppressFinalize(this) takes the same, non-recursive, mutex.
        std::lock_guard<std::mutex> lock(g_suppress_mtx);
        bool restore = false;
        if (dn2cpp_suppress_set_take_locked(obj, &restore))
        {
            // A registration still on the object was armed AFTER that suppress:
            // the collector consumed the one whose queuing produced this entry,
            // so the only thing that can have put one back is
            // ReRegisterForFinalize undoing the suppress. Honour it from THIS
            // entry, taking it so nothing fires twice. Dropping instead needs
            // the object to become unreachable a second time, which a
            // conservative scan may never grant.
            GC_finalization_proc rearmed = nullptr;
            void* rearmedData = nullptr;
            GC_register_finalizer_no_order(obj, nullptr, nullptr, &rearmed, &rearmedData);
            if (rearmed == nullptr)
            {
                // The marker's suppress came AFTER a re-registration and removed
                // it (queue -> re-register -> suppress). The queued entry is
                // dropped, but the registration must come back: real .NET runs
                // it once, after the next unreachability. Re-armed under the
                // mutex, so a racing suppress serializes behind this dequeue
                // and sees the registration it must remove.
                if (restore)
                    GC_register_finalizer_no_order(obj, dn2cpp_finalizer_callback,
                        &g_finalizer_rereg_tag, &rearmed, &rearmedData);
                return;
            }
        }
    }
    try
    {
        if (const auto finalize = obj->type->finalizer())
            finalize(obj);
    }
    catch (Dn2CppException& ex)
    {
        const auto name = dn2cpp_diagnostic_type_name(ex.obj != nullptr ? ex.obj->type : nullptr, "<unknown>");
        char buf[256];
        std::snprintf(buf, sizeof(buf), "unhandled exception in finalizer: %s", name.c_str());
        dn2cpp_fail(buf);
    }
}

// Zero the band of dead stack just below the caller's frame. A conservative scan walks
// everything above the scanned thread's live SP, so a stale object pointer parked in
// that band pins whatever heap block it names — including one already freed and reused,
// which then never becomes f-reachable however often the program collects. Managed code
// cannot scrub this itself: a source-level stomp helper is pure and the optimizer
// deletes it. noinline so the buffer occupies fresh frames below the caller; volatile
// so the stores are not elided.
//
// This is the tree's ONE deliberate large stack frame, exempted from
// DN2CPP_MAX_STACK_FRAME by hand: the frame IS the function, so moving the band to the
// heap would scrub heap — the opposite of what a conservative stack scan needs.
//
// 16 KiB is a band, not a bound. On a target with smaller thread stacks this call is
// itself the overflow: shrinking it trades scrub coverage for headroom, deleting it
// trades a leak no test reproduces.
#if defined(__clang__) || defined(__GNUC__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wframe-larger-than="
#endif
#if defined(_MSC_VER) && defined(_M_X64)
DN2CPP_NOINLINE void dn2cpp_scrub_stack(
    volatile uintptr_t home0 = 0, volatile uintptr_t home1 = 0,
    volatile uintptr_t home2 = 0, volatile uintptr_t home3 = 0)
#else
DN2CPP_NOINLINE void dn2cpp_scrub_stack()
#endif
{
#if defined(_MSC_VER) && defined(_M_X64)
    // Win64 home slots sit above the local band and can retain dead roots.
    // Volatile parameters let MSVC clear them without touching register saves.
    home0 = 0;
    home1 = 0;
    home2 = 0;
    home3 = 0;
#endif
    volatile char band[16384];
    for (size_t i = 0; i < sizeof(band); i++)
        band[i] = 0;
}
#if defined(__clang__) || defined(__GNUC__)
#pragma GCC diagnostic pop
#endif

// The dedicated finalizer thread's lifecycle, for dn2cpp_runtime_quiesce: the
// handle is retained (never detached) so a host can join the thread before
// unloading the library. The running flag is double-checked because
// dn2cpp_ensure_finalizer_thread runs on every finalizable allocation — the
// common already-running case must stay a single atomic load.
std::mutex& g_finalizer_thread_mtx = dn2cpp_never_destroyed<std::mutex>();
std::thread& g_finalizer_thread = dn2cpp_never_destroyed<std::thread>();
std::atomic<int> g_finalizer_thread_running{0};
std::atomic<int> g_finalizer_stop{0};
std::atomic<int> g_finalizer_exited{0};

void dn2cpp_finalizer_thread_main()
{
    Dn2CppGCThread guard; // Finalize() bodies run managed code -> must be GC-registered
    t_on_finalizer_thread = true;
    // Resume from the global drain cursor, not 0: a restarted thread (after a
    // quiesce) must keep consuming where its predecessor stopped, or its ring
    // position would fall out of step with the producers'.
    uint64_t tail = g_finalizer_tail.load(std::memory_order_acquire);
    bool ranSinceIdle = false;
    for (;;)
    {
        std::atomic<Dn2CppObject*>& slot = g_finalizer_ring[tail % kFinalizerRingCapacity];
        Dn2CppObject* obj = slot.load(std::memory_order_acquire);
        if (obj == nullptr)
        {
            // Slot not yet published (a producer bumped head but has not
            // release-stored obj here yet, or nothing is queued). Catch up on
            // any overflow spill first — spilled entries only exist because
            // the ring was full at their enqueue, so by the time the ring
            // looks empty they are the oldest pending work. Then plain
            // sleep-poll, not a condition_variable: this thread must never
            // block on a primitive the GC callback (running on whatever thread
            // triggers a collection) could contend on.
            Dn2CppObject* spilled = dn2cpp_finalizer_spill_pop();
            if (spilled != nullptr)
            {
                dn2cpp_run_finalizer_body(spilled);
                g_finalizer_spill_drained.fetch_add(1, std::memory_order_release);
                dn2cpp_entry_poll_changed();
                ranSinceIdle = true;
                continue;
            }
            // Checked only with the ring and the spill both empty, so a stop
            // never abandons work that is already queued.
            if (g_finalizer_stop.load(std::memory_order_acquire))
                break;
            // Going idle: scrub the stack the drained bodies dirtied, once per
            // idle transition, so no stale object pointer sits in the scanned
            // band for as long as this thread keeps sleeping.
            if (ranSinceIdle)
            {
                dn2cpp_scrub_stack();
                ranSinceIdle = false;
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
            continue;
        }
        // Clear the slot before running the finalizer: a wrapped producer can
        // then reuse this physical cell without its leftover pointer being
        // mistaken for a fresh entry, and the ring stops keeping a finalized
        // (or resurrection-eligible) object reachable. The release store on
        // g_finalizer_tail below publishes this clear to a reusing producer.
        slot.store(nullptr, std::memory_order_relaxed);
        dn2cpp_run_finalizer_body(obj);
        // Ring drains must arm the idle scrub exactly like spill drains: this
        // body's dead frames (and the enqueue callback's, from any collection it
        // ran) hold object pointers, and a thread that sleeps over them pins
        // those blocks for as long as it keeps sleeping — including an object a
        // dropped-entry's re-registration needs collectable a second time.
        ranSinceIdle = true;
        tail++;
        g_finalizer_tail.store(tail, std::memory_order_release);
        dn2cpp_entry_poll_changed();
    }
    g_finalizer_exited.store(1, std::memory_order_release);
}

void dn2cpp_ensure_finalizer_thread()
{
    // std::call_once (not compare_exchange_strong on its own): guarantees
    // g_finalizer_ring is fully allocated — with a happens-before edge — before
    // any other thread's dn2cpp_register_finalizer call returns and reaches a
    // GC_MALLOC that could invoke the callback that writes into it.
    static std::once_flag& once = dn2cpp_never_destroyed<std::once_flag>();
    std::call_once(once, [] {
        g_finalizer_ring = static_cast<std::atomic<Dn2CppObject*>*>(
            GC_MALLOC_UNCOLLECTABLE(sizeof(std::atomic<Dn2CppObject*>) * kFinalizerRingCapacity));
    });
    // Manual-drain mode (Godot): no background thread — the ring is drained
    // on the calling thread via dn2cpp_gc_drain_finalizers(). The GC callback
    // still enqueues here as normal. g_finalizer_manual_drain is set once,
    // before managed init and thus before this first registration runs.
    if (g_finalizer_manual_drain != 0)
        return;
    if (g_finalizer_thread_running.load(std::memory_order_acquire) != 0)
        return;
    // The spawn is not part of the call_once: after a quiesce joined the
    // thread, the next finalizable allocation must be able to start it again.
    std::lock_guard<std::mutex> lk(g_finalizer_thread_mtx);
    if (g_finalizer_thread_running.load(std::memory_order_relaxed) != 0
        || g_finalizer_stop.load(std::memory_order_relaxed) != 0)
        return;
    g_finalizer_exited.store(0, std::memory_order_relaxed);
    g_finalizer_thread = std::thread(dn2cpp_finalizer_thread_main);
    g_finalizer_thread_running.store(1, std::memory_order_release);
}

// The finalizer-thread half of dn2cpp_runtime_quiesce. Polls, no cv: the
// finalizer thread never blocks on a primitive the GC callback could contend
// on, and its idle loop already wakes every 2ms. Returns 1 (joined), 0 (was
// not running — Godot's manual-drain lane always lands here), or -1 (deadline
// passed with a Finalize() body still running; the thread is detached and
// left stopped for good).
int32_t dn2cpp_finalizer_quiesce(std::chrono::steady_clock::time_point deadline, bool infinite)
{
    {
        std::lock_guard<std::mutex> lk(g_finalizer_thread_mtx);
        // A deadline callback may allocate after this worker exits. Do not
        // allow that allocation to respawn it during the remaining quiesce.
        g_finalizer_stop.store(1, std::memory_order_release);
        if (g_finalizer_thread_running.load(std::memory_order_relaxed) == 0)
            return 0;
    }
    while (g_finalizer_exited.load(std::memory_order_acquire) == 0)
    {
        if (!infinite && std::chrono::steady_clock::now() >= deadline)
        {
            g_finalizer_thread.detach();
            return -1; // running + stop stay set: dead, not respawnable
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    g_finalizer_thread.join();
    std::lock_guard<std::mutex> lk(g_finalizer_thread_mtx);
    g_finalizer_exited.store(0, std::memory_order_relaxed);
    g_finalizer_thread_running.store(0, std::memory_order_release);
    return 1;
}
} // namespace
#endif

int32_t dn2cpp_runtime_quiesce(int32_t timeout_ms)
{
    // Serialize whole quiesces: two callers joining the same handles is UB.
    static std::mutex& mtx = dn2cpp_never_destroyed<std::mutex>();
    std::lock_guard<std::mutex> lk(mtx);
    bool infinite = timeout_ms < 0;
    auto deadline = std::chrono::steady_clock::now()
        + std::chrono::milliseconds(infinite ? 0 : timeout_ms);
    // A running pool item (or finalizer) may already be waiting on a timed
    // semaphore, or may arm its next wait during shutdown. Keep deadlines live
    // until those callers finish. Conversely a timer may enqueue continuations:
    // do not let them restart the pool until the dispatcher itself is joined.
    int32_t pool = dn2cpp_pool_quiesce(deadline, infinite);
    int32_t parallel = dn2cpp_parallel_quiesce(deadline, infinite);
#ifdef DN2CPP_USE_BOEHM_GC
    int32_t fin = dn2cpp_finalizer_quiesce(deadline, infinite);
#else
    int32_t fin = 0;
#endif
    if (pool < 0 || parallel < 0 || fin < 0)
        return -1;
    int32_t timers = dn2cpp_deadlines_quiesce(deadline, infinite);
    if (timers < 0)
        return -1;
    dn2cpp_deadlines_resume();
#ifdef DN2CPP_USE_BOEHM_GC
    g_finalizer_stop.store(0, std::memory_order_release);
#endif
    dn2cpp_pool_resume();
    return timers + pool + parallel + fin;
}

void dn2cpp_register_finalizer(Dn2CppObject* obj)
{
#ifdef DN2CPP_USE_BOEHM_GC
    dn2cpp_ensure_finalizer_thread();
    GC_finalization_proc oldProc;
    void* oldData;
    // _no_order matches .NET's unspecified ordering across finalizable objects.
    // Runtime initialization enables the separate reachability post-pass that
    // keeps each queued object's fields readable without imposing an order.
    GC_register_finalizer_no_order(obj, dn2cpp_finalizer_callback, nullptr, &oldProc, &oldData);
#else
    // DN2CPP_NO_GC: the calloc fallback never collects, so an object is never
    // unreachable and its finalizer would never fire anyway — no-op.
    (void)obj;
#endif
}

void dn2cpp_gc_suppress_finalize(Dn2CppObject* obj)
{
    if (obj == nullptr)
        dn2cpp_throw_argument_null_param("obj");
#ifdef DN2CPP_USE_BOEHM_GC
    if (obj->type->finalizer() == nullptr)
        return; // no Finalize override -> nothing was ever registered
    g_suppress_calls.fetch_add(1, std::memory_order_relaxed);
    // Initialised because the call below is a no-op that leaves both UNTOUCHED
    // under GC_FIND_LEAK, and oldProc is read.
    GC_finalization_proc oldProc = nullptr;
    void* oldData = nullptr;
    // Under the set's lock, because the unregister is what the record MEANS: a
    // consumer that reads the set between the two sees an object with neither.
    std::lock_guard<std::mutex> lock(g_suppress_mtx);
    // Raise the bound BEFORE the registrar edit: a drain that read zero then
    // predates this whole critical section. A transient over-count is legal —
    // the bound is an upper bound by contract.
    g_suppress_count.fetch_add(1, std::memory_order_release);
    // Passing a null fn unregisters the current finalizer (GC_register_
    // finalizer's documented contract) without invoking it.
    GC_register_finalizer_no_order(obj, nullptr, nullptr, &oldProc, &oldData);
    // A null previous registration means Boehm's table no longer held the object:
    // a collection has already moved it onto the ring (or it has already been
    // finalized, or suppressed before). Only the queue's consumer can honour the
    // suppress from here, so record it for that consumer.
    if (oldProc == nullptr)
        dn2cpp_suppress_set_add_locked(obj, /*restore=*/false);
    else if (oldData == &g_finalizer_rereg_tag)
        // The registration this removed was armed by ReRegisterForFinalize, so
        // the object may be sitting queued (queue -> re-register -> suppress):
        // the marker tells the dequeue to drop the entry AND re-arm what this
        // removed. If the object was merely live, the collector clears the
        // marker at f-reachability and the removal alone was the suppress.
        dn2cpp_suppress_set_add_locked(obj, /*restore=*/true);
    g_suppress_count.fetch_sub(1, std::memory_order_release);
#else
    (void)obj;
#endif
}

void dn2cpp_gc_reregister_for_finalize(Dn2CppObject* obj)
{
    if (obj == nullptr)
        dn2cpp_throw_argument_null_param("obj");
#ifdef DN2CPP_USE_BOEHM_GC
    if (obj->type->finalizer() == nullptr)
        return; // matches real GC.ReRegisterForFinalize: legal, but a no-op
                 // on a type that was never finalizable
    // Outside g_suppress_mtx, and it is the only one of the three paths that may
    // be: this one never reads the set, and Boehm publishes the registration
    // atomically, so a concurrent dequeue probe reads it before or after.
    //
    // No suppressed-set edit here on purpose, in either direction. For an entry
    // naming a LIVE object the collector drops it when obj next becomes
    // finalizer-reachable, before it could cancel the registration this call
    // just made. For one naming an already-queued object the registration
    // itself is the undo, and the ring's consumer reads it —
    // dn2cpp_run_finalizer_body; clearing the entry here instead would let the
    // queued body run in ADDITION to the re-registered one.
    dn2cpp_ensure_finalizer_thread();
    GC_finalization_proc oldProc;
    void* oldData;
    // Tagged client data — see g_finalizer_rereg_tag: a suppress that removes
    // this registration must know it was armed by a re-register, because on a
    // queued object it then has to survive the drop of the queued entry.
    GC_register_finalizer_no_order(obj, dn2cpp_finalizer_callback,
        &g_finalizer_rereg_tag, &oldProc, &oldData);
#else
    (void)obj;
#endif
}

DN2CPP_NOINLINE void dn2cpp_keep_alive(const void* obj)
{
    // The volatile Web use keeps the marker observable through wasm optimization;
    // elsewhere the out-of-line call is the barrier (the build does no LTO).
#if defined(__EMSCRIPTEN__)
    const void* volatile observed = obj;
    (void)observed;
#elif defined(__GNUC__)
    __asm__ __volatile__("" : : "r"(obj) : "memory");
#else
    (void)obj;
#endif
}

Dn2CppGcCollectionPause::Dn2CppGcCollectionPause() noexcept
{
#ifdef DN2CPP_USE_BOEHM_GC
    GC_disable();
#endif
}

Dn2CppGcCollectionPause::~Dn2CppGcCollectionPause() noexcept
{
#ifdef DN2CPP_USE_BOEHM_GC
    GC_enable();
#endif
}

#ifdef DN2CPP_USE_BOEHM_GC
static void dn2cpp_gc_publish_finalizers()
{
    if (g_finalizer_manual_drain == 0)
    {
        while (GC_should_invoke_finalizers())
            GC_invoke_finalizers();
        return;
    }
    if (t_dispatching_finalizers || !GC_should_invoke_finalizers())
        return;
    struct DispatchGuard
    {
        DispatchGuard()
        {
            t_dispatching_finalizers = true;
            g_finalizer_dispatch_active.fetch_add(1, std::memory_order_acq_rel);
        }
        ~DispatchGuard()
        {
            g_finalizer_dispatch_active.fetch_sub(1, std::memory_order_release);
            t_dispatching_finalizers = false;
        }
    } dispatchGuard;
    while (GC_should_invoke_finalizers())
        GC_invoke_finalizers();
}

static void* GC_CALLBACK dn2cpp_gc_finalizer_dispatch_busy(void* result)
{
    // Called under Boehm's allocator lock: seeing a dequeue's empty list must
    // also observe the dispatch-scope increment that preceded that dequeue.
    *static_cast<bool*>(result) = GC_should_invoke_finalizers()
        || g_finalizer_dispatch_active.load(std::memory_order_acquire) != 0;
    return nullptr;
}
#endif

void dn2cpp_gc_collect()
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Clear the dead band this call chain is about to be scanned over: the
    // collector's frames land in part of it, but every deterministic retry of
    // Collect() rebuilds the same layout, so a stale pointer in a slot the
    // collector's own frames never reach would otherwise survive round after
    // round and pin its (possibly reused) block forever.
    dn2cpp_scrub_stack();
    GC_gcollect();
    // A collection only *decides* which newly-unreachable objects are
    // finalizable; actually invoking their callbacks normally happens lazily
    // on a later allocation. Drain explicitly so a Collect() the caller pairs
    // with WaitForPendingFinalizers observes them promptly instead of racing
    // the next GC_MALLOC.
    dn2cpp_gc_publish_finalizers();
#endif
}

// Run every managed Finalize() body queued on the ring as of entry, on the
// calling thread. This is the manual-drain counterpart to the dedicated
// finalizer thread: the Godot GDExtension flips manual mode on so RefCounted
// teardown (engine object destroy / unreference) runs on the engine's main
// thread — via GC.WaitForPendingFinalizers and the per-frame process hook —
// rather than off-thread. No-op unless manual mode is active.
static void dn2cpp_gc_drain_finalizers_impl(bool shutdown)
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Only meaningful in manual-drain mode: with the dedicated finalizer thread
    // running it is the sole ring consumer, and a second consumer here would race
    // the tail counter. No-op otherwise, so callers need not know the active mode.
    if (g_finalizer_manual_drain == 0)
        return;
    // A collector callback must only publish, never wait for a consumer that
    // may itself be joining this dispatch scope at shutdown.
    if (t_dispatching_finalizers)
        return;

    // Reentrancy guard: a Finalize() body that itself collects + drains (directly
    // or via GC.WaitForPendingFinalizers) must not re-enter this loop and spin on
    // the slot the outer call already cleared. The reentrant call returns; the
    // outer loop's head snapshot bounds this drain, and anything a finalizer body
    // queues is picked up by the next top-level drain (matching real
    // WaitForPendingFinalizers' "pending as of now" contract).
    static thread_local bool draining = false;
    if (draining)
        return;
    draining = true;
    struct DrainGuard { ~DrainGuard() { draining = false; } } drainGuard;

    // Cross-thread exclusion (the thread_local guard above only stops the
    // same thread re-entering): manual mode lets any managed thread drain, and
    // two concurrent drains sharing a tail snapshot would double-run or spin.
    // Taken *after* the reentrancy check so a draining Finalize() body never
    // self-deadlocks; a second thread blocks here until the first pass ends,
    // which also gives its WaitForPendingFinalizers caller the completion
    // guarantee it came for. The head/tail snapshot happens under the lock so
    // it observes the previous drainer's progress.
    std::lock_guard<std::mutex> drainLock(g_finalizer_drain_mtx);

    if (shutdown)
    {
        // The host has paused collection. Under consumer exclusion, flush the
        // pending list and join every invocation that could have dequeued from
        // it. Once empty and idle, a later dispatch scope has nothing to publish.
        for (;;)
        {
            dn2cpp_gc_publish_finalizers();
            bool busy;
            GC_call_with_alloc_lock(dn2cpp_gc_finalizer_dispatch_busy, &busy);
            if (!busy)
                break;
#ifdef DN2CPP_FINALIZER_SHUTDOWN_TEST
            extern void dn2cpp_finalizer_shutdown_waiting();
            dn2cpp_finalizer_shutdown_waiting();
#endif
            std::this_thread::yield();
        }
    }
    if (g_finalizer_ring == nullptr)
        return; // nothing finalizable was ever registered -> ring not allocated

    uint64_t target = g_finalizer_head.load(std::memory_order_acquire);
    uint64_t spillTarget = g_finalizer_spill_enqueued.load(std::memory_order_acquire);
    uint64_t tail = g_finalizer_tail.load(std::memory_order_relaxed);
    bool ranAny = false;
    while (tail < target)
    {
        std::atomic<Dn2CppObject*>& slot = g_finalizer_ring[tail % kFinalizerRingCapacity];
        Dn2CppObject* obj = slot.load(std::memory_order_acquire);
        if (obj == nullptr)
        {
            // head was bumped but this slot is not yet published — only possible
            // when a collection is triggered off the draining thread (the GC
            // callback runs on whatever thread hits the allocation). Yield until
            // the producer's release-store lands, mirroring the finalizer thread.
            std::this_thread::yield();
            continue;
        }
        // Clear before running (same reasoning as the thread): a wrapped producer
        // can reuse this cell, and the ring stops pinning a finalized object.
        slot.store(nullptr, std::memory_order_relaxed);
        dn2cpp_run_finalizer_body(obj);
        ranAny = true;
        tail++;
        g_finalizer_tail.store(tail, std::memory_order_release);
    }
    // Overflow spill: entries that could not claim a ring slot. Bounded by the
    // same entry snapshot (anything spilled by a finalizer body above belongs
    // to the next top-level drain). Every snapshot entry was fully pushed
    // before the snapshot, so a pop can only come back empty here if the
    // counters were corrupted — bail rather than spin forever.
    while (g_finalizer_spill_drained.load(std::memory_order_relaxed) < spillTarget)
    {
        Dn2CppObject* obj = dn2cpp_finalizer_spill_pop();
        if (obj == nullptr)
            break;
        dn2cpp_run_finalizer_body(obj);
        ranAny = true;
        g_finalizer_spill_drained.fetch_add(1, std::memory_order_release);
    }
    // Same idle-transition hygiene as the dedicated thread: the drained bodies'
    // stack band belongs to this (usually long-lived engine main) thread, and a
    // stale object pointer left there would pin a reused block until the next
    // drain happens to dirty the same slot.
    if (ranAny)
        dn2cpp_scrub_stack();
#endif
}

void dn2cpp_gc_drain_finalizers()
{
#ifdef DN2CPP_USE_BOEHM_GC
    // On-demand callbacks from organic collections are pumped at the same
    // per-frame boundary that already runs their managed bodies. No notifier
    // or extra finalizer thread is needed for a host that polls this entry.
    if (g_finalizer_manual_drain != 0)
        dn2cpp_gc_publish_finalizers();
#endif
    dn2cpp_gc_drain_finalizers_impl(false);
}

void dn2cpp_gc_drain_finalizers_for_shutdown()
{
    dn2cpp_gc_drain_finalizers_impl(true);
}

void dn2cpp_gc_wait_for_pending_finalizers()
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Mirror dn2cpp_gc_collect's drain — needed here too, since
    // WaitForPendingFinalizers can be called without a preceding explicit
    // Collect() (e.g. right after an organic collection).
    dn2cpp_gc_publish_finalizers();
    // Manual-drain mode: no finalizer thread to wait on — the callbacks above
    // only enqueued onto the ring. Run those bodies here, on the calling (main)
    // thread, so RefCounted engine teardown happens on the main thread.
    if (g_finalizer_manual_drain != 0)
    {
        dn2cpp_gc_drain_finalizers_impl(false);
        return;
    }
    // On the finalizer thread itself (i.e. called from a Finalize() body):
    // return immediately, matching real .NET. The
    // in-flight item's tail is only published after its body returns, so
    // waiting here would deadlock the finalizer thread against itself and
    // stall all finalization for the rest of the process.
    if (t_on_finalizer_thread)
        return;
    // Wait until the finalizer thread has drained everything queued as of
    // this call (a snapshot of head plus the overflow-spill count — anything
    // queued afterward is not this call's problem, matching real
    // WaitForPendingFinalizers' "as of now" contract). No finalizer thread has
    // been started yet iff nothing was ever finalizable, in which case both
    // counts are still 0 and this returns immediately.
    uint64_t target = g_finalizer_head.load(std::memory_order_acquire);
    uint64_t spillTarget = g_finalizer_spill_enqueued.load(std::memory_order_acquire);
    Dn2CppEntryPollingWait entry(true);
    for (;;)
    {
        uint64_t sample = entry.sample();
        if (g_finalizer_tail.load(std::memory_order_acquire) >= target
            && g_finalizer_spill_drained.load(std::memory_order_acquire) >= spillTarget)
            break;
        entry.park_if_unchanged(sample);
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
#endif
}

int64_t dn2cpp_gc_get_total_memory(int32_t forceFullCollection)
{
#ifdef DN2CPP_USE_BOEHM_GC
    if (forceFullCollection)
        dn2cpp_gc_collect();
    return static_cast<int64_t>(GC_get_heap_size() - GC_get_free_bytes());
#else
    (void)forceFullCollection;
    return 0; // heap usage is not modeled under the calloc fallback
#endif
}

int64_t dn2cpp_gc_allocated_bytes_current_thread()
{
    uint64_t bytes = t_gc_bytes_allocated;
#ifdef THREAD_LOCAL_ALLOC
    bytes += GC_get_thread_requested_bytes();
#endif
    return static_cast<int64_t>(bytes);
}

int64_t dn2cpp_gc_total_allocated_bytes()
{
#ifdef DN2CPP_USE_BOEHM_GC
    // GC_get_total_bytes is unsynchronized; take its value under Boehm's lock.
    GC_word total = 0;
    GC_get_heap_usage_safe(nullptr, nullptr, nullptr, nullptr, &total);
    return static_cast<int64_t>(total);
#else
    return static_cast<int64_t>(g_gc_total_bytes_fallback.load(std::memory_order_relaxed));
#endif
}

int32_t dn2cpp_gc_collection_count()
{
#ifdef DN2CPP_USE_BOEHM_GC
    // GC_get_gc_no is the count of completed collection cycles; it is the same
    // value dn2cpp_gc_stats_dump already reports. Boehm has no per-generation
    // counters, so this answers every generation.
    return static_cast<int32_t>(GC_get_gc_no());
#else
    return 0; // no collections occur under the calloc fallback
#endif
}

int64_t dn2cpp_gc_total_pause_ticks()
{
#ifdef DN2CPP_USE_BOEHM_GC
    if (!g_pause_accounting_supported)
        dn2cpp_throw_platform_not_supported("GC pause duration is unavailable for a nonthreaded incremental collector.");
    // Dividing the saturated unsigned nanoseconds first keeps the signed ticks
    // representable and nonnegative. Readers never take the collector lock.
    return static_cast<int64_t>(g_pause_total_ns.load(std::memory_order_relaxed) / 100);
#else
    return 0; // no collector, hence no pauses
#endif
}

int64_t dn2cpp_gc_heap_size_bytes()
{
#ifdef DN2CPP_USE_BOEHM_GC
    return static_cast<int64_t>(GC_get_heap_size());
#else
    return 0; // heap size is not modeled under the calloc fallback
#endif
}

int64_t dn2cpp_gc_free_bytes()
{
#ifdef DN2CPP_USE_BOEHM_GC
    return static_cast<int64_t>(GC_get_free_bytes());
#else
    return 0; // free-byte accounting is not modeled under the calloc fallback
#endif
}

// Live slots store GCHandleType + 1 so a cleared pool entry has its own kind.
enum class Dn2CppHandleKind : int32_t
{
    Released = 0,
    Weak,
    WeakTrackResurrection,
    Normal,
    Pinned
};

// Raw handles are aligned slot addresses: WeakReference reserves their low bits.
// A slot from the public handle pool stays valid until it is freed, even when only
// native code owns the token. A collectible weak slot is an atomic GC allocation.
struct Dn2CppHandleSlot
{
    union
    {
        Dn2CppObject* target;
        intptr_t hiddenTarget;
    };
    Dn2CppHandleKind kind;
    bool pooled; // the slot is a Dn2CppGCHandleCell
};

struct Dn2CppGCHandleCell : Dn2CppHandleSlot
{
    void* dataAddr;    // Pinned data address, or next free slot while pooled
    intptr_t weakCell; // Public weak handle's underlying disappearing-link slot
};
namespace
{
constexpr Dn2CppHandleKind dn2cpp_handle_kind(int32_t handleType)
{
    // Use unsigned addition because InternalAlloc can receive any int32_t.
    return static_cast<Dn2CppHandleKind>(handleType + 1u);
}

constexpr bool dn2cpp_handle_is_weak(Dn2CppHandleKind kind)
{
    return kind == Dn2CppHandleKind::Weak || kind == Dn2CppHandleKind::WeakTrackResurrection;
}

#ifdef DN2CPP_USE_BOEHM_GC
constexpr bool dn2cpp_handle_uses_long_link(Dn2CppHandleKind kind)
{
    return kind == Dn2CppHandleKind::WeakTrackResurrection;
}

// The body of dn2cpp_weakcell_read, run while holding Boehm's allocator lock.
void* dn2cpp_weakcell_read_locked(void* p)
{
    auto* cell = static_cast<const Dn2CppHandleSlot*>(p);
    // Boehm clears a disappearing/long link by writing a *raw* 0 into the slot
    // (finalize.c: `*link = NULL`) once the referent is collected — this must
    // read back as null. That raw 0 is NOT the same bit pattern as a hidden
    // null: GC_HIDE_POINTER(p) is ~p, so a live referent never stores 0, and a
    // WeakReference constructed on null stores GC_HIDE_POINTER(nullptr) == ~0
    // (which reveals back to null). So hiddenTarget == 0 uniquely means
    // "collected"; revealing it would instead yield ~0, a non-null garbage
    // pointer the caller would go on to dereference.
    if (cell->hiddenTarget == 0)
        return nullptr;
    return reinterpret_cast<void*>(GC_REVEAL_POINTER(cell->hiddenTarget));
}
#endif
// Weak mutations must unlink, replace and relink as one operation. Strong
// slot reads and writes take the same lock as InternalCompareExchange.
std::mutex& g_internal_handle_mtx = dn2cpp_never_destroyed<std::mutex>();

Dn2CppObject* dn2cpp_weakcell_read(const Dn2CppHandleSlot* cell)
{
#ifdef DN2CPP_USE_BOEHM_GC
    // Boehm's documented contract for disappearing links (gc.h): a disguised
    // pointer must be accessed under the allocator lock — otherwise the
    // collector can decide the referent is dead between our load of the
    // hidden value and the reveal, handing back a pointer to reclaimed
    // memory. Holding the lock stalls collection until the revealed pointer
    // is a visible strong reference on this (registered, scanned) stack.
    return static_cast<Dn2CppObject*>(GC_call_with_alloc_lock(
        dn2cpp_weakcell_read_locked, const_cast<Dn2CppHandleSlot*>(cell)));
#else
    return reinterpret_cast<Dn2CppObject*>(cell->hiddenTarget);
#endif
}

// Stores target (hidden) and registers a disappearing or long link for GC-heap
// targets. Boehm requires the link slot inside a GC-allocated object; the
// atomic Dn2CppHandleSlot satisfies that.
void dn2cpp_weakcell_write_and_link(Dn2CppHandleSlot* cell, Dn2CppObject* target)
{
#ifdef DN2CPP_USE_BOEHM_GC
    dn2cpp_store_release(&cell->hiddenTarget, static_cast<intptr_t>(GC_HIDE_POINTER(target)));
    // Managed targets outside Boehm's heap, including image-resident
    // RuntimeType objects, have process lifetime and need no disappearing link.
    if (target == nullptr || GC_base(target) == nullptr)
        return;
    void** link = reinterpret_cast<void**>(&cell->hiddenTarget);
    if (dn2cpp_handle_uses_long_link(cell->kind))
        GC_register_long_link(link, target);
    else
        GC_general_register_disappearing_link(link, target);
#else
    dn2cpp_store_release(&cell->hiddenTarget, reinterpret_cast<intptr_t>(target));
#endif
}

// Unregisters whatever link kind cell currently holds (a no-op if none is
// registered, or if the link was already cleared by a collection).
void dn2cpp_weakcell_unlink(Dn2CppHandleSlot* cell)
{
#ifdef DN2CPP_USE_BOEHM_GC
    void** link = reinterpret_cast<void**>(&cell->hiddenTarget);
    if (dn2cpp_handle_uses_long_link(cell->kind))
        GC_unregister_long_link(link);
    else
        GC_unregister_disappearing_link(link);
#endif
}
} // namespace

static Dn2CppGCHandleCell* dn2cpp_gchandle_cell_take();

intptr_t dn2cpp_gchandle_internal_alloc(Dn2CppObject* target, int32_t handleType)
{
    const auto kind = dn2cpp_handle_kind(handleType);
    if (kind == Dn2CppHandleKind::Normal || kind == Dn2CppHandleKind::Pinned)
    {
        void* dataAddr = kind == Dn2CppHandleKind::Pinned ? dn2cpp_pinned_data_addr(target) : nullptr;
        auto h = dn2cpp_gchandle_alloc(target, dataAddr, handleType);
        return reinterpret_cast<intptr_t>(static_cast<Dn2CppHandleSlot*>(h.cell));
    }
    if (!dn2cpp_handle_is_weak(kind))
        dn2cpp_fail("GCHandle.InternalAlloc: invalid handle type");
    Dn2CppHandleSlot* slot = dn2cpp_gchandle_cell_take();
    slot->kind = kind;
    dn2cpp_weakcell_write_and_link(slot, target);
    return reinterpret_cast<intptr_t>(slot);
}

intptr_t dn2cpp_weakslot_alloc(Dn2CppObject* target, int32_t handleType)
{
    const auto kind = dn2cpp_handle_kind(handleType);
    if (!dn2cpp_handle_is_weak(kind))
        dn2cpp_fail("GCHandle.InternalAlloc: invalid handle type");
    auto* slot = static_cast<Dn2CppHandleSlot*>(dn2cpp_alloc_atomic(sizeof(Dn2CppHandleSlot)));
    slot->kind = kind;
    slot->pooled = false;
    dn2cpp_weakcell_write_and_link(slot, target);
    return reinterpret_cast<intptr_t>(slot);
}

Dn2CppObject* dn2cpp_gchandle_internal_get(intptr_t handle)
{
    auto* cell = reinterpret_cast<Dn2CppHandleSlot*>(handle);
    if (cell == nullptr)
        return nullptr;
    if (dn2cpp_handle_is_weak(cell->kind))
        return dn2cpp_weakcell_read(cell);
    std::lock_guard<std::mutex> lk(g_internal_handle_mtx);
    return cell->target;
}

static void dn2cpp_handle_slot_set_locked(Dn2CppHandleSlot* cell, Dn2CppObject* target)
{
    if (dn2cpp_handle_is_weak(cell->kind))
    {
        dn2cpp_weakcell_unlink(cell);
        dn2cpp_weakcell_write_and_link(cell, target);
    }
    else
        dn2cpp_gchandle_set_target({static_cast<Dn2CppGCHandleCell*>(cell)}, target);
}

void dn2cpp_gchandle_internal_set(intptr_t handle, Dn2CppObject* target)
{
    if (handle == 0)
        return;
    std::lock_guard<std::mutex> lk(g_internal_handle_mtx);
    dn2cpp_handle_slot_set_locked(reinterpret_cast<Dn2CppHandleSlot*>(handle), target);
}

void dn2cpp_gchandle_internal_free(intptr_t handle)
{
    auto* cell = reinterpret_cast<Dn2CppHandleSlot*>(handle);
    if (cell == nullptr)
        return;
    if (dn2cpp_handle_is_weak(cell->kind))
    {
        std::lock_guard<std::mutex> lk(g_internal_handle_mtx);
        dn2cpp_weakcell_unlink(cell);
        cell->hiddenTarget = 0;
    }
    if (cell->pooled)
        dn2cpp_gchandle_free_value({static_cast<Dn2CppGCHandleCell*>(cell)});
}

Dn2CppObject* dn2cpp_gchandle_internal_compare_exchange(intptr_t handle, Dn2CppObject* value, Dn2CppObject* oldValue)
{
    auto* cell = reinterpret_cast<Dn2CppHandleSlot*>(handle);
    if (cell == nullptr)
        return nullptr;
    std::lock_guard<std::mutex> lk(g_internal_handle_mtx);
    Dn2CppObject* prev = dn2cpp_handle_is_weak(cell->kind) ? dn2cpp_weakcell_read(cell) : cell->target;
    if (prev == oldValue)
        dn2cpp_handle_slot_set_locked(cell, value);
    return prev;
}

// DependentHandle (see the Dn2CppDependentCell header note): the target rides
// the low-level weak table above, the dependent is an ordinary scanned pointer
// in the cell. The cell is ordinary GC memory — the handle value embedded in
// ConditionalWeakTable's Entry structs keeps it alive, and a Dispose'd cell is
// reclaimed organically once no handle copy survives.
Dn2CppDependentHandle dn2cpp_dependenthandle_alloc(Dn2CppObject* target, Dn2CppObject* dependent)
{
    auto* cell = static_cast<Dn2CppDependentCell*>(dn2cpp_alloc(sizeof(Dn2CppDependentCell)));
    cell->targetWeak = dn2cpp_weakslot_alloc(target, 0); // 0 = Weak (short link)
    dn2cpp_gc_store_ref(&cell->dependent, dependent);
    return Dn2CppDependentHandle{cell};
}

int32_t dn2cpp_dependenthandle_is_allocated(Dn2CppDependentHandle h)
{
    return h.cell != nullptr ? 1 : 0;
}

Dn2CppObject* dn2cpp_dependenthandle_target(Dn2CppDependentHandle h)
{
    return h.cell == nullptr ? nullptr : dn2cpp_gchandle_internal_get(h.cell->targetWeak);
}

Dn2CppObject* dn2cpp_dependenthandle_target_and_dependent(Dn2CppDependentHandle h, Dn2CppObject** dependent)
{
    // The ephemeron read contract: the dependent is handed out only while the
    // target is still alive (a collected/nulled target yields (null, null)).
    Dn2CppObject* target = dn2cpp_dependenthandle_target(h);
    dn2cpp_store_release(dependent, target != nullptr ? h.cell->dependent : nullptr);
    dn2cpp_gc_write_barrier_if_heap(dependent);
    return target;
}

void dn2cpp_dependenthandle_set_target_null(Dn2CppDependentHandle h)
{
    if (h.cell != nullptr)
        dn2cpp_gchandle_internal_set(h.cell->targetWeak, nullptr);
}

void dn2cpp_dependenthandle_set_dependent(Dn2CppDependentHandle h, Dn2CppObject* dependent)
{
    if (h.cell != nullptr)
        dn2cpp_gc_store_ref(&h.cell->dependent, dependent);
}

void dn2cpp_dependenthandle_free_value(Dn2CppDependentHandle h)
{
    if (h.cell == nullptr)
        return;
    dn2cpp_gchandle_internal_free(h.cell->targetWeak);
    h.cell->targetWeak = 0;
    dn2cpp_gc_store_ref(&h.cell->dependent, static_cast<Dn2CppObject*>(nullptr));
}

void dn2cpp_dependenthandle_free(Dn2CppDependentHandle* h)
{
    dn2cpp_dependenthandle_free_value(*h);
    h->cell = nullptr;
}

int64_t dn2cpp_tickcount64()
{
    return std::chrono::duration_cast<std::chrono::milliseconds>(
               std::chrono::steady_clock::now().time_since_epoch())
        .count();
}

int32_t dn2cpp_current_processor_id()
{
    // A stable per-thread round-robin id in [0, hardware_concurrency) — callers
    // (SharedArrayPoolPartitions) use it only as a partition-spreading hint.
    static std::atomic<uint32_t> next{0};
    static const uint32_t ncpu = std::max(1u, std::thread::hardware_concurrency());
    thread_local const int32_t id =
        static_cast<int32_t>(next.fetch_add(1, std::memory_order_relaxed) % ncpu);
    return id;
}

// GCHandle's public struct model (see the Dn2CppGCHandle header note): every allocated
// handle owns one shared cell — the moral equivalent of a real .NET handle-table slot.
// The cell is GC_MALLOC_UNCOLLECTABLE (dn2cpp_alloc_pinned): scanned by the collector,
// so a Normal/Pinned cell's `target` is a strong root even when nothing in GC-visible
// memory references the cell (a ToIntPtr value parked on the native side still keeps
// its target alive), but never collected, so the ToIntPtr address stays valid for the
// handle's lifetime. Weak/WeakTrackResurrection cells hold only the internal
// weak-table handle above. Free clears the cell (kind -> 0) and recycles it through
// the pool below — never GC_FREE (see the header note: a stale struct copy may still
// point at the cell, and reallocation as an unrelated object would turn that stale
// read into type confusion; a pooled cell is always a valid cell, so a stale read at
// worst observes a later handle's slot, exactly like real .NET's recycled table slot).
namespace
{
// Free pool of cleared cells (linked through dataAddr, which is only ever read as a
// link while kind == 0). The head is a static (data segment = a Boehm root), but the
// cells are uncollectable anyway — the pool exists to bound the footprint, not to
// root anything. The mutex also serializes the freed-state check-and-clear so a
// double Free through two copies cannot push one cell twice.
Dn2CppGCHandleCell* g_gchandle_cell_pool = nullptr;
std::mutex& g_gchandle_pool_mtx = dn2cpp_never_destroyed<std::mutex>();

// Real .NET's exact wording, thrown for every operation on a
// zeroed/never-allocated handle and for FromIntPtr(0).
[[noreturn]] void dn2cpp_gchandle_throw_not_initialized()
{
    const char* msg = "Handle is not initialized.";
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
        dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
}

// A stale copy can still read a null Target. Writes and address queries must
// reject it before touching dataAddr, which holds the free-list link.
Dn2CppGCHandleCell* dn2cpp_gchandle_require_live(Dn2CppGCHandle h)
{
    if (h.cell == nullptr || h.cell->kind == Dn2CppHandleKind::Released)
        dn2cpp_gchandle_throw_not_initialized();
    return h.cell;
}

// Real .NET's exact wording (measured) for AddrOfPinnedObject on a live non-Pinned
// (Normal/Weak/WeakTrackResurrection) handle.
[[noreturn]] void dn2cpp_gchandle_throw_not_pinned()
{
    const char* msg = "Handle is not pinned.";
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
        dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
}

// Clears the cell and returns it to the pool; a cell already freed through another
// copy is a silent no-op (measured: real .NET does not throw on a stale copy's
// Free). The weak-table release happens after the pool lock drops — no nested locks
// (g_internal_handle_mtx is independent), and the weak handle was already detached from the
// cell, so a concurrent Alloc reusing the cell cannot interfere.
void dn2cpp_gchandle_cell_release(Dn2CppGCHandleCell* cell)
{
    intptr_t weak = 0;
    Dn2CppHandleKind kind;
    {
        std::lock_guard<std::mutex> lk(g_gchandle_pool_mtx);
        kind = cell->kind;
        if (kind == Dn2CppHandleKind::Released)
            return;
        weak = cell->weakCell;
        cell->kind = Dn2CppHandleKind::Released;
        cell->target = nullptr;
        cell->weakCell = 0;
        cell->dataAddr = g_gchandle_cell_pool;
        g_gchandle_cell_pool = cell;
    }
    if (dn2cpp_handle_is_weak(kind))
        dn2cpp_gchandle_internal_free(weak);
}
} // namespace

static Dn2CppGCHandleCell* dn2cpp_gchandle_cell_take()
{
    {
        std::lock_guard<std::mutex> lk(g_gchandle_pool_mtx);
        if (Dn2CppGCHandleCell* cell = g_gchandle_cell_pool)
        {
            g_gchandle_cell_pool = static_cast<Dn2CppGCHandleCell*>(cell->dataAddr);
            cell->dataAddr = nullptr;
            return cell;
        }
    }
    // uncollectable + zero-filled (see dn2cpp_alloc_pinned)
    auto* cell = static_cast<Dn2CppGCHandleCell*>(dn2cpp_alloc_pinned(sizeof(Dn2CppGCHandleCell)));
    cell->pooled = true;
    return cell;
}

Dn2CppGCHandle dn2cpp_gchandle_alloc(Dn2CppObject* target, void* dataAddr, int32_t handleType)
{
    Dn2CppGCHandleCell* cell = dn2cpp_gchandle_cell_take();
    const auto kind = dn2cpp_handle_kind(handleType);
    if (handleType < 0 || dn2cpp_handle_is_weak(kind)) // InternalAlloc rejects negative inputs.
    {
        // An uncollectable cell is marked from birth, so it is black by
        // definition: this store is only ever seen through the barrier.
        cell->weakCell = dn2cpp_weakslot_alloc(target, handleType);
        dn2cpp_gc_write_barrier(&cell->weakCell);
    }
    else // Normal or Pinned: a strong pointer + (Pinned) the pinned data address
    {
        dn2cpp_gc_store_ref(&cell->target, target);
        cell->dataAddr = dataAddr;
    }
    cell->kind = kind;
    return Dn2CppGCHandle{cell};
}

Dn2CppObject* dn2cpp_gchandle_target(Dn2CppGCHandle h)
{
    Dn2CppGCHandleCell* cell = h.cell;
    if (cell == nullptr)
        dn2cpp_gchandle_throw_not_initialized(); // default(GCHandle) / the copy Free zeroed
    if (dn2cpp_handle_is_weak(cell->kind))
        return dn2cpp_gchandle_internal_get(cell->weakCell);
    // A freed cell (kind 0) reads null WITHOUT throwing — measured: a stale copy of a
    // Free'd handle returns a null Target on real .NET (the invalidated slot).
    return cell->target;
}

void dn2cpp_gchandle_set_target(Dn2CppGCHandle h, Dn2CppObject* value)
{
    Dn2CppGCHandleCell* cell = dn2cpp_gchandle_require_live(h);
    if (dn2cpp_handle_is_weak(cell->kind))
    {
        dn2cpp_gchandle_internal_set(cell->weakCell, value);
        return;
    }
    if (cell->kind == Dn2CppHandleKind::Pinned)
    {
        // Pinned re-pins (measured: real .NET allows the set and AddrOfPinnedObject
        // then reports the NEW referent). The rep is not statically known here, so
        // discover the data address from the runtime type.
        cell->dataAddr = dn2cpp_pinned_data_addr(value);
    }
    dn2cpp_gc_store_ref(&cell->target, value);
}

void* dn2cpp_gchandle_addr(Dn2CppGCHandle h)
{
    Dn2CppGCHandleCell* cell = dn2cpp_gchandle_require_live(h);
    if (cell->kind != Dn2CppHandleKind::Pinned)
        dn2cpp_gchandle_throw_not_pinned(); // live Normal/Weak handle: not pinned
    return cell->dataAddr;
}

int32_t dn2cpp_gchandle_is_allocated(Dn2CppGCHandle h)
{
    // The struct's own word, NOT the cell state — real .NET reads _handle != 0, so a
    // stale copy of a Free'd handle still reports true (measured) while the copy Free
    // zeroed reports false. Never throws, unlike Target.
    return h.cell != nullptr ? 1 : 0;
}

void dn2cpp_gchandle_free(Dn2CppGCHandle* h)
{
    if (h->cell == nullptr)
        dn2cpp_gchandle_throw_not_initialized(); // re-Free of this copy / default(GCHandle)
    dn2cpp_gchandle_cell_release(h->cell);       // reaches every copy (shared cell)
    h->cell = nullptr; // this copy reads unallocated; other copies keep the stale pointer
}

void dn2cpp_gchandle_free_value(Dn2CppGCHandle h)
{
    // Free called on an rvalue receiver: no storage to zero back into, but clearing
    // the shared cell still invalidates every other copy of the handle.
    if (h.cell == nullptr)
        dn2cpp_gchandle_throw_not_initialized();
    dn2cpp_gchandle_cell_release(h.cell);
}

intptr_t dn2cpp_gchandle_to_intptr(Dn2CppGCHandle h)
{
    // The cell address IS the handle value (real .NET returns the stable table slot):
    // stable across calls and collections, and — the cell being uncollectable AND
    // scanned — it roots the target even if this integer is the handle's only
    // surviving representation. 0 (never a throw — measured) for a zeroed handle.
    return reinterpret_cast<intptr_t>(h.cell);
}

Dn2CppGCHandle dn2cpp_gchandle_from_intptr(intptr_t v)
{
    if (v == 0)
        dn2cpp_gchandle_throw_not_initialized(); // measured: real .NET rejects 0
    return Dn2CppGCHandle{reinterpret_cast<Dn2CppGCHandleCell*>(v)};
}
