#include "dn2cpp_metadata_native.h"
// dn2cpp_exceptions.cpp — exception machinery of the dn2cpp runtime:
// dn2cpp_fail / the vcall trap, throw/rethrow + the in-flight exception list,
// throw-time stack traces, and AggregateException.

#include "dn2cpp_core.h"
#include <algorithm>
#include <atomic>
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
#include <cstdarg>  // dn2cpp_report_boundary_exception's printf-style boundary name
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
#include <unordered_map>     // Dn2CppType intern table (one Type per type-info handle)

// Allocation-size query for NativeMemory.AlignedRealloc routes through the PAL
// (malloc_size on macOS, malloc_usable_size on glibc/musl/BSD).
#include "platform/dn2cpp_pal.h"

// An empty virtual slot was called. Name the type and, by scanning its method tables
// for the methods whose slot holds a trap, the method(s) it could have been — the whole
// point of the trap is that "0x0 is not a function" tells nobody which override went
// missing. See the declaration in dn2cpp.h for what this cannot see.
//
// The vtable twin of dn2cpp_slot_missing_report in dn2cpp_casts.cpp, and an abort for
// the same reason: reaching here means the reachability closure and the emitted vtable
// disagree — a build defect no caller could have avoided or can handle.
[[noreturn]] static void dn2cpp_vcall_report(Dn2CppObject* self, const void* trap)
{
    char buf[512];
    const Dn2CppTypeInfo* t = self != nullptr ? self->type : nullptr;
    if (!dn2cpp_type_has_name(t))
        dn2cpp_fail("virtual call through a slot with no emitted implementation "
                    "(receiver unreadable — a struct-returning virtual?)");
    int n = std::snprintf(buf, sizeof(buf),
        "virtual call on %s through a slot with no emitted implementation",
        dn2cpp_diagnostic_type_name(t).c_str());
    if (t->vtable != nullptr)
    {
        const char* sep = " — the method is one of: ";
        for (const Dn2CppTypeInfo* b = t; b != nullptr && n > 0 && n < static_cast<int>(sizeof(buf)); b = b->base)
        {
            for (int32_t i = 0; i < b->reflection().methodCount; i++)
            {
                const Dn2CppMethodInfo m = *b->reflection().methods[i];
                if (m.vtableSlot < 0 || t->vtable[m.vtableSlot] != trap)
                    continue;
                n += std::snprintf(buf + n, sizeof(buf) - static_cast<size_t>(n), "%s%s.%s",
                    sep, dn2cpp_diagnostic_type_name(b).c_str(), m.name != nullptr ? m.name : "?");
                sep = ", ";
                if (n <= 0 || n >= static_cast<int>(sizeof(buf)))
                    break;
            }
        }
    }
    dn2cpp_fail(buf);
}

[[noreturn]] void dn2cpp_vcall_unimplemented(Dn2CppObject* self)
{
    const void* trap = reinterpret_cast<const void*>(&dn2cpp_vcall_unimplemented);
    dn2cpp_reflective_slot_check(trap);
    dn2cpp_vcall_report(self, trap);
}

// Entered through a per-signature trap thunk (declaration comment in dn2cpp.h): the
// thunk hands over its own address, so the scan above matches exactly the slots
// holding it — the same-signature subset, usually one.
[[noreturn]] void dn2cpp_vcall_unimplemented_at(Dn2CppObject* self, const void* slotFn)
{
    dn2cpp_reflective_slot_check(slotFn);
    dn2cpp_vcall_report(self, slotFn);
}

// One image, one registration (the generated init prologue), matching the other
// image-scoped installs (dn2cpp_string_set_interfaces et al.).
static const void* const* g_vcall_trap_fns;
static int32_t g_vcall_trap_count;

void dn2cpp_register_vcall_traps(const void* const* fns, int32_t count)
{
    g_vcall_trap_fns = fns;
    g_vcall_trap_count = count;
}

// Whether `fn` is a vtable dispatch trap — the shared symbol or one of the image's
// registered per-signature thunks. For probes that must not CALL a trapped slot to
// find out (the trap aborts). Linear over a small set, on already-cold paths.
bool dn2cpp_is_vcall_trap(const void* fn)
{
    if (fn == reinterpret_cast<const void*>(&dn2cpp_vcall_unimplemented))
        return true;
    for (int32_t i = 0; i < g_vcall_trap_count; i++)
        if (g_vcall_trap_fns[i] == fn)
            return true;
    return false;
}

[[noreturn]] void dn2cpp_fail(const char* message)
{
    std::fprintf(stderr, "dn2cpp fatal: %s\n", message);
    // abort() does not flush open C streams, so every buffered Console.Write up to
    // this point would vanish — real .NET's crash path does not lose output written
    // before the crash. Through the PAL, not std::fflush: on a target whose console is
    // not stdio the buffer holding those lines is the sink's, not the CRT's.
    dn2cpp_pal_console_flush();
    std::abort();
}

// System.Exception-derived, so `catch (AggregateException)` and `catch (Exception)`
// both match (isinst walks the base chain). Carries an InnerExceptions array on top
// of the uniform exception layout; built by dn2cpp_aggregate_exception_new.
extern const Dn2CppType dn2cpp_aggregate_exception_type_obj;
const Dn2CppTypeInfo dn2cpp_aggregate_exception_type =
    dn2cpp_ti_with_typeobject({ "System.AggregateException", &dn2cpp_exception_type, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, dn2cpp_default_ctor_reflection }, &dn2cpp_aggregate_exception_type_obj);
const Dn2CppType dn2cpp_aggregate_exception_type_obj = { { &dn2cpp_type_type }, &dn2cpp_aggregate_exception_type };

// The in-flight exception list (see the declaration comment in dn2cpp.h): one
// GC-allocated node per thrown-but-not-yet-consumed managed exception, linked
// from a static head so the whole chain — and the exception graph each node
// points at — stays reachable while the object rides the (unscanned) __cxa
// exception buffer through unwinding and finally bodies. Pop is by value:
// popping an object that is not on the list is a harmless no-op. A push with
// no matching pop (a finally overriding the in-flight exception with its own
// throw abandons the original) strands its node, so the list is capped and
// the oldest node dropped beyond the cap — by then the exception is either
// long consumed (rooted from a handler) or abandoned. The mutex is a leaf:
// never held while taking any other lock (the node is allocated before it).
struct Dn2CppInflightExcNode
{
    Dn2CppObject* obj;
    Dn2CppInflightExcNode* next;
};
static std::mutex& g_inflight_exc_mtx = dn2cpp_never_destroyed<std::mutex>();
static DN2CPP_GC_STATIC_ROOT Dn2CppInflightExcNode* g_inflight_excs = nullptr; // static => a GC root
static int g_inflight_exc_count = 0;
static constexpr int kInflightExcCap = 512;

void dn2cpp_exc_inflight_push(Dn2CppObject* obj)
{
    auto* node = static_cast<Dn2CppInflightExcNode*>(dn2cpp_alloc(sizeof(Dn2CppInflightExcNode)));
    node->obj = obj;
    std::lock_guard<std::mutex> lk(g_inflight_exc_mtx);
    dn2cpp_gc_store_ref(&node->next, g_inflight_excs);
    g_inflight_excs = node;
    if (++g_inflight_exc_count > kInflightExcCap)
    {
        Dn2CppInflightExcNode* n = g_inflight_excs;
        while (n->next->next != nullptr)
            n = n->next;
        n->next = nullptr;
        g_inflight_exc_count--;
    }
}

void dn2cpp_exc_inflight_pop(Dn2CppObject* obj)
{
    std::lock_guard<std::mutex> lk(g_inflight_exc_mtx);
    for (Dn2CppInflightExcNode** pp = &g_inflight_excs; *pp != nullptr; pp = &(*pp)->next)
    {
        if ((*pp)->obj == obj)
        {
            Dn2CppInflightExcNode* dead = *pp;
            *pp = dead->next;
            dn2cpp_gc_write_barrier_if_heap(pp); // pp may name the always-rescanned static head
            dead->next = nullptr;
            g_inflight_exc_count--;
            return;
        }
    }
}

// Whether the type's base chain reaches System.Exception. Mirrors the
// interpreter's type_is_exception rather than calling it: dn2cpp_interp.cpp
// stays unlinked unless a hot-update base pulls it in, and a reference from
// this always-linked TU would drag it into every binary.
bool dn2cpp_type_is_exception(const Dn2CppTypeInfo* ti)
{
    for (const Dn2CppTypeInfo* t = ti; t != nullptr; t = t->base)
    {
        if (t == &dn2cpp_exception_type
            || (t->name != nullptr && std::strcmp(t->name, "System.Exception") == 0))
            return true;
    }
    return false;
}

static constexpr int32_t kExcTraceMax = 64;

// Shadow-stack storage (see the contract at Dn2CppShadowStack in
// dn2cpp_core.h). The Dn2CppShadowStack header lives inside a thread_local owner
// struct — valid for the whole thread lifetime — and only the frames buffer
// is heap memory, freed by the owner's destructor on thread exit (the same
// discipline as Dn2CppGCThread's thread-static release). Plain malloc, not
// GC memory: the entries are rodata string literals the collector must never
// scan, and a GC buffer reachable only from raw TLS would not be a root on
// every platform anyway.
static constexpr int32_t kShadowStackCap = 1024;

DN2CPP_CONSTINIT thread_local Dn2CppShadowStack* dn2cpp_shadow_tls = nullptr;

namespace
{
struct Dn2CppShadowStackOwner
{
    Dn2CppShadowStack st{ 0, 0, nullptr };
    ~Dn2CppShadowStackOwner()
    {
        std::free(st.frames);
        st.frames = nullptr;
        st.cap = 0; // a straggler guard destructor may still run: count-only, no write
        dn2cpp_shadow_tls = nullptr;
    }
};
} // namespace

Dn2CppShadowStack* dn2cpp_shadow_stack_acquire()
{
    static thread_local Dn2CppShadowStackOwner owner;
    Dn2CppShadowStack* st = &owner.st;
    if (dn2cpp_shadow_tls == nullptr)
    {
        st->frames = static_cast<const char**>(
            std::malloc(sizeof(const char*) * static_cast<size_t>(kShadowStackCap)));
        st->cap = st->frames != nullptr ? kShadowStackCap : 0; // 0: count-only mode
        dn2cpp_shadow_tls = st;
    }
    return st;
}

// Plain bool, no atomic: the only write is the generated init prologue, before
// any managed code runs, and later thread creation synchronizes-with it.
static bool g_shadow_stack_enabled = false;

void dn2cpp_shadow_stack_mark_enabled()
{
    g_shadow_stack_enabled = true;
}

bool dn2cpp_shadow_stack_is_enabled()
{
    return g_shadow_stack_enabled;
}

void dn2cpp_exc_stamp_trace(Dn2CppObject* obj)
{
    // Guard on the SHAPE, not the caller: IL `throw` may raise any object, and
    // writing the trace slot into one without the exception prefix would
    // corrupt whatever the allocation holds there instead.
    if (obj->type == nullptr || !dn2cpp_type_is_exception(obj->type))
        return;
    // Shadow stack first: when the transpiler planted frame guards and
    // any frame is live on this thread, the recorded names beat a PC walk —
    // they survive -O2 inlining and exist on WASM. Copy EVERY stored frame
    // (min(depth, cap), innermost first, matching kind 0's order), not the
    // kExcTraceMax the PC path caps at: the whole point of the baked names is
    // an exact trace. Frames past `cap` were counted but never stored; record
    // the loss in `dropped` instead of pretending the trace is complete.
    if (const Dn2CppShadowStack* ss = dn2cpp_shadow_tls; ss != nullptr && ss->depth > 0)
    {
        int32_t stored = ss->depth < ss->cap ? ss->depth : ss->cap;
        auto* t = static_cast<Dn2CppExcTrace*>(dn2cpp_alloc_atomic(
            offsetof(Dn2CppExcTrace, entries) + sizeof(void*) * static_cast<size_t>(stored)));
        t->kind = 1;
        t->dropped = ss->depth > ss->cap ? ss->depth - ss->cap : 0;
        t->count = stored;
        for (int32_t i = 0; i < stored; i++)
            t->entries[i] = const_cast<char*>(ss->frames[stored - 1 - i]);
        dn2cpp_gc_store_ref<const Dn2CppExcTrace>(
            &static_cast<Dn2CppExceptionObject*>(obj)->trace, t);
        return;
    }
    void* buf[kExcTraceMax];
    int32_t n = dn2cpp_pal_backtrace(buf, kExcTraceMax);
    if (n <= 0)
        return; // nothing captured (WASM): the slot stays as it was
    // Pointer-free (atomic) GC memory: the entries are function entry
    // addresses (the dn2cpp_pal_backtrace contract) the collector must not
    // scan; the exception object's own reference keeps it alive. The
    // allocation runs BEFORE the throw, in ordinary execution context — the
    // same safety class as the inflight node push.
    auto* t = static_cast<Dn2CppExcTrace*>(dn2cpp_alloc_atomic(
        offsetof(Dn2CppExcTrace, entries) + sizeof(void*) * static_cast<size_t>(n)));
    t->kind = 0;
    t->dropped = 0;
    t->count = n;
    std::memcpy(t->entries, buf, sizeof(void*) * static_cast<size_t>(n));
    dn2cpp_gc_store_ref<const Dn2CppExcTrace>(
        &static_cast<Dn2CppExceptionObject*>(obj)->trace, t);
}

[[noreturn]] void dn2cpp_rethrow(Dn2CppObject* obj)
{
    if (obj == nullptr)
        dn2cpp_throw_null_reference();
    // Preserve semantics: stamp only an exception that was never thrown (a
    // Task faulted with a constructed-but-unthrown exception still gets a
    // trace of this propagation site, which beats none).
    if (!dn2cpp_type_is_exception(obj->type)
        || static_cast<Dn2CppExceptionObject*>(obj)->trace == nullptr)
        dn2cpp_exc_stamp_trace(obj);
    dn2cpp_exc_inflight_push(obj);
    throw Dn2CppException{ obj };
}

DN2CPP_NOINLINE void dn2cpp_exc_capture(Dn2CppHeldException& held) noexcept
{
    // A box left by a handler body that threw is reused.
    if (held.box == nullptr)
        held.box = new std::exception_ptr();
    *held.box = std::current_exception();
}

[[noreturn]] DN2CPP_NOINLINE void dn2cpp_exc_rethrow(Dn2CppHeldException& held)
{
    std::exception_ptr e = *held.box;
    delete held.box;
    held.box = nullptr;
    std::rethrow_exception(e);
}

const char* dn2cpp_sr_text(const char* key)
{
    for (int32_t i = 0; i < dn2cpp_bcl_message_count; i++)
        if (std::strcmp(dn2cpp_bcl_messages[i].key, key) == 0)
            return dn2cpp_bcl_messages[i].text;
    return nullptr;
}

// The composite-format substitution SR.Format performs, over a template this runtime
// already holds: `{0}` to `{2}` only, no alignment or format specifier, because these are
// exception-message resources and nothing else may reach it. An unresolved template
// (null) yields null, which every caller reads as "no message".
static Dn2CppString* dn2cpp_sr_format(const char* key, const std::string* args, int32_t argc)
{
    const char* tpl = dn2cpp_sr_text(key);
    if (tpl == nullptr)
        return nullptr;
    std::string s;
    for (const char* p = tpl; *p != '\0'; p++)
    {
        if (p[0] == '{' && p[1] >= '0' && p[1] <= '9' && p[2] == '}' && p[1] - '0' < argc)
        {
            s += args[p[1] - '0'];
            p += 2;
            continue;
        }
        s += *p;
    }
    return dn2cpp_string_from_utf8(s.c_str(), static_cast<int32_t>(s.size()));
}

static std::string dn2cpp_sr_arg(Dn2CppString* s)
{
    if (s == nullptr)
        return std::string();
    int32_t n = dn2cpp_string_to_utf8(s, nullptr, 0);
    std::string out(static_cast<size_t>(n > 0 ? n : 0), '\0');
    if (n > 0)
        dn2cpp_string_to_utf8(s, out.data(), n);
    return out;
}

Dn2CppString* dn2cpp_sr_message(const char* key, Dn2CppString* const* args, int32_t argc)
{
    if (argc < 0 || argc > 4)
        dn2cpp_throw_invalid_operation();
    const char* text = dn2cpp_sr_text(key);
    if (text == nullptr)
        return nullptr;
    Dn2CppString* format = dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text)));
    // Formatting arguments as UTF-8 would replace lone surrogate code units.
    std::u16string result;
    for (int32_t i = 0; i < format->length; i++)
    {
        if (i + 2 < format->length && format->chars[i] == u'{'
            && format->chars[i + 1] >= u'0' && format->chars[i + 1] < u'0' + argc
            && format->chars[i + 2] == u'}')
        {
            Dn2CppString* value = args[format->chars[i + 1] - u'0'];
            if (value != nullptr)
                result.append(value->chars, static_cast<size_t>(value->length));
            i += 2;
        }
        else
            result += format->chars[i];
    }
    return dn2cpp_string_from_chars(result.data(), dn2cpp_string_checked_length(static_cast<int64_t>(result.size())));
}

// The message real .NET's parameterless ctor of this exception type gives — the SR text
// folded in by the emitter. Only the handles this runtime raises are mapped; a generated
// type-info reads null and keeps Exception.Message's type-name fallback, which is what
// .NET gives a derived exception whose ctor set no message.
static const char* dn2cpp_default_message_key(const Dn2CppTypeInfo* ti)
{
    if (ti == &dn2cpp_overflow_exception_type) return DN2CPP_SR_OVERFLOW;
    if (ti == &dn2cpp_index_out_of_range_exception_type) return DN2CPP_SR_INDEX_OUT_OF_RANGE;
    if (ti == &dn2cpp_argument_exception_type) return DN2CPP_SR_ARGUMENT;
    if (ti == &dn2cpp_duplicate_wait_object_exception_type) return DN2CPP_SR_DUPLICATE_WAIT_OBJECT;
    if (ti == &dn2cpp_culture_not_found_exception_type) return DN2CPP_SR_CULTURE_NOT_SUPPORTED;
    if (ti == &dn2cpp_argument_out_of_range_exception_type) return DN2CPP_SR_ARGUMENT_OUT_OF_RANGE;
    if (ti == &dn2cpp_argument_null_exception_type) return DN2CPP_SR_ARGUMENT_NULL;
    if (ti == &dn2cpp_invalid_operation_exception_type) return DN2CPP_SR_INVALID_OPERATION;
    if (ti == &dn2cpp_invalid_program_exception_type) return DN2CPP_SR_INVALID_PROGRAM;
    if (ti == &dn2cpp_timeout_exception_type) return DN2CPP_SR_TIMEOUT;
    if (ti == &dn2cpp_object_disposed_exception_type) return DN2CPP_SR_OBJECT_DISPOSED;
    if (ti == &dn2cpp_arithmetic_exception_type) return DN2CPP_SR_ARITHMETIC;
    if (ti == &dn2cpp_out_of_memory_exception_type) return DN2CPP_SR_OUT_OF_MEMORY;
    if (ti == &dn2cpp_invalid_cast_exception_type) return DN2CPP_SR_INVALID_CAST;
    if (ti == &dn2cpp_array_type_mismatch_exception_type) return DN2CPP_SR_ARRAY_TYPE_MISMATCH;
    if (ti == &dn2cpp_type_load_exception_type) return DN2CPP_SR_TYPE_LOAD;
    if (ti == &dn2cpp_not_supported_exception_type) return DN2CPP_SR_NOT_SUPPORTED;
    if (ti == &dn2cpp_platform_not_supported_exception_type) return DN2CPP_SR_PLATFORM_NOT_SUPPORTED;
    if (ti == &dn2cpp_format_exception_type) return DN2CPP_SR_FORMAT;
    if (ti == &dn2cpp_io_exception_type) return DN2CPP_SR_IO;
    if (ti == &dn2cpp_file_not_found_exception_type) return DN2CPP_SR_FILE_NOT_FOUND;
    if (ti == &dn2cpp_directory_not_found_exception_type) return DN2CPP_SR_DIRECTORY_NOT_FOUND;
    if (ti == &dn2cpp_unauthorized_access_exception_type) return DN2CPP_SR_UNAUTHORIZED_ACCESS;
    if (ti == &dn2cpp_key_not_found_exception_type) return DN2CPP_SR_KEY_NOT_FOUND;
    if (ti == &dn2cpp_ambiguous_match_exception_type) return DN2CPP_SR_AMBIGUOUS_MATCH;
    if (ti == &dn2cpp_missing_method_exception_type) return DN2CPP_SR_MISSING_METHOD;
    if (ti == &dn2cpp_null_reference_exception_type) return DN2CPP_SR_NULL_REFERENCE;
    if (ti == &dn2cpp_divide_by_zero_exception_type) return DN2CPP_SR_DIVIDE_BY_ZERO;
    if (ti == &dn2cpp_synchronization_lock_exception_type) return DN2CPP_SR_SYNCHRONIZATION_LOCK;
    if (ti == &dn2cpp_target_invocation_exception_type) return DN2CPP_SR_TARGET_INVOCATION;
    if (ti == &dn2cpp_target_parameter_count_exception_type) return DN2CPP_SR_TARGET_PARAMETER_COUNT;
    if (ti == &dn2cpp_entry_point_not_found_exception_type) return DN2CPP_SR_ENTRY_POINT_NOT_FOUND;
    return nullptr;
}

Dn2CppString* dn2cpp_default_message(const Dn2CppTypeInfo* ti)
{
    const char* key = dn2cpp_default_message_key(ti);
    if (key == nullptr)
        return nullptr;
    const char* text = dn2cpp_sr_text(key);
    return text == nullptr
        ? nullptr
        : dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text)));
}

void dn2cpp_overflow()
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_overflow_exception_type,
        dn2cpp_default_message(&dn2cpp_overflow_exception_type), nullptr));
}

void dn2cpp_integer_overflow(int32_t bits, int32_t isSigned)
{
    const char* key = isSigned
        ? (bits == 8 ? DN2CPP_SR_OVERFLOW_I8 : bits == 16 ? DN2CPP_SR_OVERFLOW_I16
            : bits == 32 ? DN2CPP_SR_OVERFLOW_I32 : DN2CPP_SR_OVERFLOW_I64)
        : (bits == 8 ? DN2CPP_SR_OVERFLOW_U8 : bits == 16 ? DN2CPP_SR_OVERFLOW_U16
            : bits == 32 ? DN2CPP_SR_OVERFLOW_U32 : DN2CPP_SR_OVERFLOW_U64);
    dn2cpp_throw_sr0(&dn2cpp_overflow_exception_type, key);
}

// ThrowHelper trap intrinsics: allocate a managed exception of the matching type and
// throw it (catchable). The BCL's exception-construction IL stays out of the program;
// its message does not — the type's real .NET default text is folded in at transpile
// time. Allocation must go through dn2cpp_exception_new: a bare Dn2CppObject header
// would under-size the exception prefix that the throw stamps and that
// .Message/.InnerException/.HResult read.
[[noreturn]] void dn2cpp_throw_of(const Dn2CppTypeInfo* ti)
{
    dn2cpp_throw(dn2cpp_exception_new(ti, dn2cpp_default_message(ti), nullptr));
}

// The same trap with a message the EMITTER resolved: the text is already the final
// sentence, including the " (Parameter 'x')" tail when the site named an
// ExceptionArgument.
[[noreturn]] void dn2cpp_throw_of_msg(const Dn2CppTypeInfo* ti, const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(ti,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// A trap whose message is a composite SR format the CALLER can fill — the sites that
// hold the operand .NET's own message names (the parsed string, the duplicate key). The
// template resolving to null degrades to the type's default, never to a raw "{0}".
[[noreturn]] void dn2cpp_throw_sr1(const Dn2CppTypeInfo* ti, const char* key, Dn2CppString* a0)
{
    Dn2CppString* args[] = { a0 };
    Dn2CppString* msg = dn2cpp_sr_message(key, args, 1);
    dn2cpp_throw(dn2cpp_exception_new(ti,
        msg != nullptr ? msg : dn2cpp_default_message(ti), nullptr));
}

[[noreturn]] void dn2cpp_throw_sr0(const Dn2CppTypeInfo* ti, const char* key)
{
    Dn2CppString* msg = dn2cpp_sr_format(key, nullptr, 0);
    dn2cpp_throw(dn2cpp_exception_new(ti,
        msg != nullptr ? msg : dn2cpp_default_message(ti), nullptr));
}

static bool g_managed_reflection = false;

void dn2cpp_set_managed_reflection()
{
    g_managed_reflection = true;
}

[[noreturn]] void dn2cpp_throw_not_runtime_type(const char* unsupported)
{
    if (g_managed_reflection)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_MUST_BE_TYPE);
    dn2cpp_throw_platform_not_supported(unsupported);
}

[[noreturn]] void dn2cpp_throw_sr2(const Dn2CppTypeInfo* ti, const char* key, Dn2CppString* a0,
    Dn2CppString* a1)
{
    Dn2CppString* args[] = { a0, a1 };
    Dn2CppString* msg = dn2cpp_sr_message(key, args, 2);
    dn2cpp_throw(dn2cpp_exception_new(ti,
        msg != nullptr ? msg : dn2cpp_default_message(ti), nullptr));
}

// The message of ThrowHelper.ThrowArgumentException_BadComparer: the comparer's ToString,
// or `text` for a null one (null reads as "").
static Dn2CppObject* dn2cpp_bad_comparer_new(Dn2CppObject* comparer, const char* text)
{
    if (text == nullptr)
        text = "";
    Dn2CppString* name = comparer != nullptr
        ? dn2cpp_object_tostring(comparer)
        : dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text)));
    Dn2CppString* args[] = { name };
    Dn2CppString* msg = dn2cpp_sr_message(DN2CPP_SR_BOGUS_ICOMPARER, args, 1);
    return dn2cpp_exception_new(&dn2cpp_argument_exception_type,
        msg != nullptr ? msg : dn2cpp_default_message(&dn2cpp_argument_exception_type), nullptr);
}

[[noreturn]] void dn2cpp_throw_bad_comparer(Dn2CppObject* comparer)
{
    dn2cpp_throw(dn2cpp_bad_comparer_new(comparer, nullptr));
}

// `inner` stays in the in-flight list until the replacement holds it or is built, so a
// collection the comparer's ToString triggers cannot reclaim it.
[[noreturn]] void dn2cpp_throw_sort_failed(Dn2CppObject* inner, Dn2CppObject* comparer,
    const char* comparerText)
{
    if (inner == nullptr || inner->type != &dn2cpp_index_out_of_range_exception_type)
        dn2cpp_throw_search_failed(inner);
    Dn2CppObject* e = dn2cpp_bad_comparer_new(comparer, comparerText);
    dn2cpp_exc_inflight_pop(inner);
    dn2cpp_throw(e);
}

[[noreturn]] void dn2cpp_throw_of_msg_inner(const Dn2CppTypeInfo* ti, const char* message,
    Dn2CppObject* inner)
{
    dn2cpp_throw(dn2cpp_exception_new(ti, message != nullptr
        ? dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message)))
        : dn2cpp_default_message(ti), inner));
}

[[noreturn]] void dn2cpp_throw_search_failed(Dn2CppObject* inner)
{
    Dn2CppString* msg = dn2cpp_sr_format(DN2CPP_SR_ICOMPARER_FAILED, nullptr, 0);
    Dn2CppObject* e = dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
        msg != nullptr ? msg : dn2cpp_default_message(&dn2cpp_invalid_operation_exception_type), inner);
    dn2cpp_exc_inflight_pop(inner);
    dn2cpp_throw(e);
}

// Keyed by the handle a box carries, which is the one handle each of these types has.
[[noreturn]] void dn2cpp_throw_compareto_type_mismatch(const Dn2CppTypeInfo* self)
{
    struct Row { const Dn2CppTypeInfo* ti; const char* key; };
    static const Row rows[] = {
        { &dn2cpp_bool_type, DN2CPP_SR_MUST_BE_BOOLEAN },
        { &dn2cpp_char_type, DN2CPP_SR_MUST_BE_CHAR },
        { &dn2cpp_sbyte_type, DN2CPP_SR_MUST_BE_SBYTE },
        { &dn2cpp_byte_type, DN2CPP_SR_MUST_BE_BYTE },
        { &dn2cpp_int16_type, DN2CPP_SR_MUST_BE_INT16 },
        { &dn2cpp_uint16_type, DN2CPP_SR_MUST_BE_UINT16 },
        { &dn2cpp_int32_type, DN2CPP_SR_MUST_BE_INT32 },
        { &dn2cpp_uint32_type, DN2CPP_SR_MUST_BE_UINT32 },
        { &dn2cpp_int64_type, DN2CPP_SR_MUST_BE_INT64 },
        { &dn2cpp_uint64_type, DN2CPP_SR_MUST_BE_UINT64 },
        { &dn2cpp_single_type, DN2CPP_SR_MUST_BE_SINGLE },
        { &dn2cpp_double_type, DN2CPP_SR_MUST_BE_DOUBLE },
        { &dn2cpp_intptr_type, DN2CPP_SR_MUST_BE_INTPTR },
        { &dn2cpp_uintptr_type, DN2CPP_SR_MUST_BE_UINTPTR },
        { &dn2cpp_decimal_type, DN2CPP_SR_MUST_BE_DECIMAL },
        { &dn2cpp_datetime_type, DN2CPP_SR_MUST_BE_DATETIME },
        { &dn2cpp_timespan_type, DN2CPP_SR_MUST_BE_TIMESPAN },
        { &dn2cpp_datetimeoffset_type, DN2CPP_SR_MUST_BE_DATETIMEOFFSET },
        { &dn2cpp_dateonly_type, DN2CPP_SR_MUST_BE_DATEONLY },
        { &dn2cpp_timeonly_type, DN2CPP_SR_MUST_BE_TIMEONLY },
        { &dn2cpp_string_type, DN2CPP_SR_MUST_BE_STRING },
    };
    for (const Row& r : rows)
        if (r.ti == self)
            if (const char* text = dn2cpp_sr_text(r.key))
                dn2cpp_throw_argument_msg(text);
    dn2cpp_throw_argument();
}

using Dn2CppExceptionGetter = Dn2CppString* (*)(Dn2CppObject*);

// The override of a System.Exception getter in `ti`'s slot, or null where the slot holds
// a trap, so that the caller reads what the exception stores.
static Dn2CppExceptionGetter dn2cpp_exception_override(const Dn2CppTypeInfo* ti, int32_t slot)
{
    if (slot < 0 || ti == nullptr || ti->vtable == nullptr)
        return nullptr;
    const void* fn = ti->vtable[slot];
    return fn != nullptr && !dn2cpp_is_vcall_trap(fn)
        ? reinterpret_cast<Dn2CppExceptionGetter>(const_cast<void*>(fn)) : nullptr;
}

static bool dn2cpp_exception_overrides_message(const Dn2CppTypeInfo* ti)
{
    return dn2cpp_exception_override(ti, dn2cpp_exception_get_message_slot) != nullptr;
}

// These resources take one literal operand. Keep it in UTF-16 so names containing
// NUL or unpaired surrogates survive even when the image has no managed Message override.
static Dn2CppString* dn2cpp_message_with_argument(const char* key, Dn2CppString* value)
{
    const char* text = dn2cpp_sr_text(key);
    if (text == nullptr)
        return nullptr;
    Dn2CppString* pattern = dn2cpp_string_from_utf8(text, static_cast<int32_t>(std::strlen(text)));
    Dn2CppString* placeholder = dn2cpp_string_literal(u"{0}", 3);
    DN2CPP_WEB_GC_LIVENESS(pattern);
    DN2CPP_WEB_GC_LIVENESS(value);
    return dn2cpp_str_replace_str(pattern, placeholder, value);
}

// Managed overrides append the parameter/value tails from the stored fields. Without
// that layout and dispatch, bake the same tails into the stored UTF-16 message once.
[[noreturn]] static void dn2cpp_raise_argument(const Dn2CppTypeInfo* ti, Dn2CppString* sentence,
    Dn2CppString* paramName, Dn2CppObject* actualValue, const std::string* actualText,
    uint32_t hresult = 0)
{
    Dn2CppObject* e = dn2cpp_exception_new(ti, nullptr, nullptr);
    if (hresult != 0)
        reinterpret_cast<Dn2CppExceptionObject*>(e)->hresult = static_cast<int32_t>(hresult);
    bool stored = dn2cpp_argument_exception_store(e, paramName, actualValue);
    Dn2CppString* message = sentence != nullptr ? sentence : dn2cpp_default_message(ti);
    if (message != nullptr && (!stored || !dn2cpp_exception_overrides_message(ti)))
    {
        if (paramName != nullptr && paramName->length != 0)
        {
            if (Dn2CppString* tail = dn2cpp_message_with_argument(DN2CPP_SR_PARAM_NAME, paramName); tail != nullptr)
            {
                Dn2CppString* separator = dn2cpp_string_literal(u" ", 1);
                DN2CPP_WEB_GC_LIVENESS(message);
                DN2CPP_WEB_GC_LIVENESS(tail);
                message = dn2cpp_string_concat3(message, separator, tail);
            }
        }
        if (actualText != nullptr)
        {
            Dn2CppString* value = dn2cpp_string_from_utf8(actualText->data(), static_cast<int32_t>(actualText->size()));
            if (Dn2CppString* tail = dn2cpp_message_with_argument(DN2CPP_SR_ACTUAL_VALUE, value); tail != nullptr)
            {
#ifdef _WIN32
                Dn2CppString* newline = dn2cpp_string_literal(u"\r\n", 2);
#else
                Dn2CppString* newline = dn2cpp_string_literal(u"\n", 1);
#endif
                DN2CPP_WEB_GC_LIVENESS(message);
                DN2CPP_WEB_GC_LIVENESS(tail);
                message = dn2cpp_string_concat3(message, newline, tail);
            }
        }
    }
    dn2cpp_gc_store_ref(&reinterpret_cast<Dn2CppExceptionObject*>(e)->message, message);
    dn2cpp_throw(e);
}

static Dn2CppString* dn2cpp_param_name_string(const char* paramName)
{
    if (paramName == nullptr)
        return nullptr;
    return dn2cpp_string_from_utf8(paramName, static_cast<int32_t>(std::strlen(paramName)));
}

// Each generated operand must survive later operand construction on Web;
// a local alone may still be folded back onto the wasm operand stack.
[[noreturn]] static void dn2cpp_raise_argument_named(const Dn2CppTypeInfo* ti,
    Dn2CppString* message, const char* paramName, Dn2CppObject* actual,
    const std::string* actualText, uint32_t hresult = 0)
{
    Dn2CppString* name = dn2cpp_param_name_string(paramName);
    DN2CPP_WEB_GC_LIVENESS(message);
    DN2CPP_WEB_GC_LIVENESS(actual);
    dn2cpp_raise_argument(ti, message, name, actual, actualText, hresult);
}

static bool (*g_culture_exception_store)(Dn2CppObject*, Dn2CppString*, int32_t) = nullptr;

void dn2cpp_set_culture_exception_store(bool (*store)(Dn2CppObject*, Dn2CppString*, int32_t))
{
    g_culture_exception_store = store;
}

bool dn2cpp_culture_exception_store(Dn2CppObject* e, Dn2CppString* invalidCultureName,
    int32_t invalidCultureId)
{
    return g_culture_exception_store != nullptr
        && g_culture_exception_store(e, invalidCultureName, invalidCultureId);
}

[[noreturn]] void dn2cpp_throw_culture_not_found(Dn2CppString* invalidCultureName,
    int32_t invalidCultureId)
{
    const Dn2CppTypeInfo* ti = &dn2cpp_culture_not_found_exception_type;
    Dn2CppObject* e = dn2cpp_exception_new(ti, nullptr, nullptr);
    Dn2CppString* paramName = dn2cpp_param_name_string(invalidCultureName == nullptr ? "culture" : "name");
    bool argumentStored = dn2cpp_argument_exception_store(e, paramName, nullptr);
    bool cultureStored = dn2cpp_culture_exception_store(e, invalidCultureName, invalidCultureId);
    Dn2CppString* message = dn2cpp_default_message(ti);
    if (message != nullptr && (!argumentStored || !cultureStored || !dn2cpp_exception_overrides_message(ti)))
    {
        if (Dn2CppString* tail = dn2cpp_message_with_argument(DN2CPP_SR_PARAM_NAME, paramName))
        {
            Dn2CppString* separator = dn2cpp_string_literal(u" ", 1);
            DN2CPP_WEB_GC_LIVENESS(message);
            DN2CPP_WEB_GC_LIVENESS(tail);
            message = dn2cpp_string_concat3(message, separator, tail);
        }
        Dn2CppString* identifier = invalidCultureName;
        if (invalidCultureName == nullptr)
        {
            char text[64];
            int length = std::snprintf(text, sizeof(text), "%d (0x%04x)", invalidCultureId,
                static_cast<uint32_t>(invalidCultureId));
            identifier = dn2cpp_string_from_utf8(text, length);
        }
        if (Dn2CppString* tail = dn2cpp_message_with_argument(DN2CPP_SR_CULTURE_INVALID_IDENTIFIER, identifier))
        {
#ifdef _WIN32
            Dn2CppString* newline = dn2cpp_string_literal(u"\r\n", 2);
#else
            Dn2CppString* newline = dn2cpp_string_literal(u"\n", 1);
#endif
            DN2CPP_WEB_GC_LIVENESS(message);
            DN2CPP_WEB_GC_LIVENESS(tail);
            message = dn2cpp_string_concat3(message, newline, tail);
        }
    }
    dn2cpp_gc_store_ref(&reinterpret_cast<Dn2CppExceptionObject*>(e)->message, message);
    dn2cpp_throw(e);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_value(const char* key,
    const char* paramName, int32_t value)
{
    Dn2CppString* text = dn2cpp_format_int(value, 4, nullptr);
    std::string args[2] = { std::string(paramName), dn2cpp_sr_arg(text) };
    Dn2CppString* sentence = dn2cpp_sr_format(key, args, 2);
    Dn2CppObject* actual = dn2cpp_box(&dn2cpp_int32_type, &value, sizeof(value));
    DN2CPP_WEB_GC_LIVENESS(sentence);
    dn2cpp_raise_argument_named(&dn2cpp_argument_out_of_range_exception_type,
        sentence, paramName, actual, &args[1]);
}

[[noreturn]] void dn2cpp_throw_argument_param(const char* key, const char* paramName)
{
    dn2cpp_raise_argument_named(&dn2cpp_argument_exception_type, dn2cpp_sr_format(key, nullptr, 0),
        paramName, nullptr, nullptr);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_param(const char* key,
    const char* paramName)
{
    dn2cpp_raise_argument_named(&dn2cpp_argument_out_of_range_exception_type, dn2cpp_sr_format(key, nullptr, 0),
        paramName, nullptr, nullptr);
}

[[noreturn]] static void dn2cpp_raise_out_of_range_bound(const char* key,
    const char* paramName, Dn2CppString* valueText, Dn2CppString* boundText,
    Dn2CppObject* actual)
{
    std::string args[3] = { paramName != nullptr ? std::string(paramName) : std::string(),
        dn2cpp_sr_arg(valueText), dn2cpp_sr_arg(boundText) };
    Dn2CppString* sentence = dn2cpp_sr_format(key, args, 3);
    DN2CPP_WEB_GC_LIVENESS(actual);
    dn2cpp_raise_argument_named(&dn2cpp_argument_out_of_range_exception_type,
        sentence, paramName, actual, &args[1]);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_bound(const char* key,
    const char* paramName, int32_t value, int32_t bound)
{
    Dn2CppString* valueText = dn2cpp_format_int(value, 4, nullptr);
    Dn2CppString* boundText = dn2cpp_format_int(bound, 4, nullptr);
    DN2CPP_WEB_GC_LIVENESS(valueText);
    Dn2CppObject* actual = dn2cpp_box(&dn2cpp_int32_type, &value, sizeof(value));
    DN2CPP_WEB_GC_LIVENESS(valueText);
    DN2CPP_WEB_GC_LIVENESS(boundText);
    dn2cpp_raise_out_of_range_bound(key, paramName, valueText, boundText, actual);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_bound(const char* key,
    const char* paramName, int64_t value, int64_t bound, int32_t byteWidth)
{
    if (byteWidth == 4)
        dn2cpp_throw_argument_out_of_range_bound(key, paramName,
            static_cast<int32_t>(value), static_cast<int32_t>(bound));
    if (byteWidth != 8)
        dn2cpp_throw_invalid_operation();
    Dn2CppString* valueText = dn2cpp_format_int(value, 8, nullptr);
    Dn2CppString* boundText = dn2cpp_format_int(bound, 8, nullptr);
    DN2CPP_WEB_GC_LIVENESS(valueText);
    Dn2CppObject* actual = dn2cpp_box(&dn2cpp_int64_type, &value, sizeof(value));
    DN2CPP_WEB_GC_LIVENESS(valueText);
    DN2CPP_WEB_GC_LIVENESS(boundText);
    dn2cpp_raise_out_of_range_bound(key, paramName, valueText, boundText, actual);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_actual(const char* sentence,
    const char* paramName, Dn2CppObject* actual, Dn2CppString* actualText)
{
    std::string text = dn2cpp_sr_arg(actualText);
    Dn2CppString* message = sentence != nullptr
        ? dn2cpp_string_from_utf8(sentence, static_cast<int32_t>(std::strlen(sentence)))
        : nullptr;
    DN2CPP_WEB_GC_LIVENESS(actual);
    dn2cpp_raise_argument_named(&dn2cpp_argument_out_of_range_exception_type, message,
        paramName, actual, &text);
}

[[noreturn]] void dn2cpp_throw_argument_out_of_range_bound_u32(const char* key,
    const char* paramName, uint32_t value, uint32_t bound)
{
    Dn2CppString* valueText = dn2cpp_format_uint(value, 4, nullptr);
    Dn2CppString* boundText = dn2cpp_format_uint(bound, 4, nullptr);
    DN2CPP_WEB_GC_LIVENESS(valueText);
    Dn2CppObject* actual = dn2cpp_box(&dn2cpp_uint32_type, &value, sizeof(value));
    DN2CPP_WEB_GC_LIVENESS(valueText);
    DN2CPP_WEB_GC_LIVENESS(boundText);
    dn2cpp_raise_out_of_range_bound(key, paramName, valueText, boundText, actual);
}

[[noreturn]] void dn2cpp_throw_argument_null_param(const char* paramName)
{
    dn2cpp_raise_argument_named(&dn2cpp_argument_null_exception_type,
        dn2cpp_sr_format(DN2CPP_SR_ARGUMENT_NULL, nullptr, 0), paramName, nullptr, nullptr);
}

[[noreturn]] void dn2cpp_throw_argument_null_name(Dn2CppString* paramName)
{
    Dn2CppString* message = dn2cpp_sr_format(DN2CPP_SR_ARGUMENT_NULL, nullptr, 0);
    DN2CPP_WEB_GC_LIVENESS(paramName);
    dn2cpp_raise_argument(&dn2cpp_argument_null_exception_type,
        message, paramName, nullptr, nullptr);
}

[[noreturn]] void dn2cpp_throw_argument_text(const Dn2CppTypeInfo* ti, const char* sentence,
    const char* paramName)
{
    Dn2CppString* message = sentence != nullptr
        ? dn2cpp_string_from_utf8(sentence, static_cast<int32_t>(std::strlen(sentence)))
        : nullptr;
    dn2cpp_raise_argument_named(ti, message, paramName, nullptr, nullptr);
}

[[noreturn]] void dn2cpp_throw_argument_message(Dn2CppString* message, const char* paramName)
{
    dn2cpp_raise_argument_named(&dn2cpp_argument_exception_type, message,
        paramName, nullptr, nullptr);
}

void dn2cpp_throw_index_out_of_range() { dn2cpp_throw_of(&dn2cpp_index_out_of_range_exception_type); }
void dn2cpp_throw_argument_out_of_range() { dn2cpp_throw_of(&dn2cpp_argument_out_of_range_exception_type); }
void dn2cpp_throw_argument_null() { dn2cpp_throw_of(&dn2cpp_argument_null_exception_type); }
void dn2cpp_throw_argument() { dn2cpp_throw_of(&dn2cpp_argument_exception_type); }
void dn2cpp_throw_invalid_operation() { dn2cpp_throw_of(&dn2cpp_invalid_operation_exception_type); }
void dn2cpp_throw_object_disposed() { dn2cpp_throw_of(&dn2cpp_object_disposed_exception_type); }

[[noreturn]] void dn2cpp_throw_object_disposed_named(Dn2CppString* objectName, Dn2CppString* message)
{
    const Dn2CppTypeInfo* ti = &dn2cpp_object_disposed_exception_type;
    Dn2CppObject* e = dn2cpp_exception_new(ti, message != nullptr ? message : dn2cpp_default_message(ti), nullptr);
    bool stored = dn2cpp_object_disposed_exception_store(e, objectName);
    if ((!stored || !dn2cpp_exception_overrides_message(ti))
        && objectName != nullptr && objectName->length != 0)
    {
        Dn2CppString* tail = dn2cpp_sr_message(DN2CPP_SR_OBJECT_DISPOSED_NAME, &objectName, 1);
        if (tail != nullptr)
        {
#ifdef _WIN32
            Dn2CppString* newline = dn2cpp_string_literal(u"\r\n", 2);
#else
            Dn2CppString* newline = dn2cpp_string_literal(u"\n", 1);
#endif
            auto* exception = static_cast<Dn2CppExceptionObject*>(e);
            dn2cpp_gc_store_ref(&exception->message,
                dn2cpp_string_concat3(exception->message, newline, tail));
        }
    }
    dn2cpp_throw(e);
}
void dn2cpp_throw_arithmetic() { dn2cpp_throw_of(&dn2cpp_arithmetic_exception_type); }
void dn2cpp_throw_out_of_memory() { dn2cpp_throw_of(&dn2cpp_out_of_memory_exception_type); }
void dn2cpp_throw_type_load() { dn2cpp_throw_of(&dn2cpp_type_load_exception_type); }

static void (*g_type_load_name_store)(Dn2CppObject*, Dn2CppString*) = nullptr;

void dn2cpp_set_type_load_name_store(void (*store)(Dn2CppObject*, Dn2CppString*))
{
    g_type_load_name_store = store;
}

void dn2cpp_throw_invalid_initializer(const char* typeName, const char* assemblyName, bool isEnum)
{
    std::string text = isEnum ? "Method in an Enum."
        : std::string("Could not load type '") + typeName + "' from assembly '"
            + dn2cpp_assembly_display_name_utf8(assemblyName) + "'.";
    Dn2CppString* message = dn2cpp_string_from_utf8(text.data(), static_cast<int32_t>(text.size()));
    Dn2CppObject* e = dn2cpp_exception_new(&dn2cpp_type_load_exception_type, message, nullptr);
    if (g_type_load_name_store != nullptr)
    {
        auto* name = dn2cpp_string_from_utf8(typeName, static_cast<int32_t>(std::strlen(typeName)));
        g_type_load_name_store(e, name);
    }
    dn2cpp_throw(e);
}
void dn2cpp_throw_not_supported() { dn2cpp_throw_of(&dn2cpp_not_supported_exception_type); }
void dn2cpp_throw_key_not_found() { dn2cpp_throw_of(&dn2cpp_key_not_found_exception_type); }
void dn2cpp_throw_null_reference() { dn2cpp_throw_of(&dn2cpp_null_reference_exception_type); }
void dn2cpp_throw_delegate_null_this()
{
    const char* msg = "Delegate to an instance method cannot have null 'this'.";
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_argument_exception_type,
        dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr));
}
void dn2cpp_throw_divide_by_zero() { dn2cpp_throw_of(&dn2cpp_divide_by_zero_exception_type); }
void dn2cpp_throw_format() { dn2cpp_throw_of(&dn2cpp_format_exception_type); }
void dn2cpp_throw_format_value(Dn2CppString* value)
{
    dn2cpp_throw_sr1(&dn2cpp_format_exception_type,
        DN2CPP_SR_FORMAT_INVALID_STRING_WITH_VALUE, value);
}

// Diagnosable NotSupportedException — the same catchable type as the bare
// dn2cpp_throw_not_supported, carrying the reason. For AOT-boundary misses
// whose cause is invisible at the catch site.
void dn2cpp_throw_not_supported_msg(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_not_supported_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

void dn2cpp_throw_invoker_missing(const char* message, const void* call)
{
    Dn2CppObject* obj = dn2cpp_exception_new(&dn2cpp_platform_not_supported_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr);
    reinterpret_cast<Dn2CppExceptionObject*>(obj)->hresult = static_cast<int32_t>(0x80131539u);
    dn2cpp_exc_stamp_trace(obj);
    dn2cpp_exc_inflight_push(obj);
    throw Dn2CppInvokerMissing{ { obj }, call };
}

// Diagnosable ArgumentException — the same catchable type as the bare
// dn2cpp_throw_argument, carrying the reason. The Marshal marshalability verdict
// (dn2cpp_marshal_require_size) is the caller: real .NET's refusal names the type it
// refused, and a bare ArgumentException at a Marshal.SizeOf call site says nothing
// about WHICH of the argument's properties disqualified it.
void dn2cpp_throw_argument_msg(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_argument_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// Diagnosable InvalidOperationException — the same catchable type as the bare
// dn2cpp_throw_invalid_operation, carrying the reason: the family is what a caller
// catches, the message is what tells them which overload they wanted.
void dn2cpp_throw_invalid_operation_msg(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_invalid_operation_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// Constructor-resolution miss (Activator.CreateInstance and friends): a
// catchable MissingMethodException carrying the diagnosable reason, like the
// dynamic-codegen PNSE trap below.
void dn2cpp_throw_member_access(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_member_access_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

void dn2cpp_throw_missing_method(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_missing_method_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// No constructor body runs for a runtime-raised exception, so the HResult the
// managed constructor would set (COR_E_AMBIGUOUSIMPLEMENTATION) is stamped here.
[[noreturn]] static void dn2cpp_throw_ambiguous_implementation_string(Dn2CppString* message)
{
    auto* ex = reinterpret_cast<Dn2CppExceptionObject*>(dn2cpp_exception_new(
        &dn2cpp_ambiguous_implementation_exception_type, message, nullptr));
    ex->hresult = static_cast<int32_t>(0x8013106Au);
    dn2cpp_throw(ex);
}

void dn2cpp_throw_ambiguous_implementation(const char* message)
{
    dn2cpp_throw_ambiguous_implementation_string(
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))));
}

void dn2cpp_throw_ambiguous_implementation_for(const void* receiver, const char* head, const char* tail)
{
    dn2cpp_throw_ambiguous_implementation_string(dn2cpp_string_concat3(
        dn2cpp_string_from_utf8(head, static_cast<int32_t>(std::strlen(head))),
        dn2cpp_type_tostring(static_cast<const Dn2CppObject*>(receiver)->type),
        dn2cpp_string_from_utf8(tail, static_cast<int32_t>(std::strlen(tail)))));
}

[[noreturn]] void dn2cpp_throw_dll_not_found(const char* moduleName)
{
    std::string message = "Unable to load shared library '";
    message += moduleName;
    message += "'.";
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_dll_not_found_exception_type,
        dn2cpp_string_from_utf8(message.c_str(), static_cast<int32_t>(message.size())), nullptr));
}

[[noreturn]] void dn2cpp_throw_entry_point_not_found(const char* entryPoint)
{
    std::string message = "Unable to find an entry point named '";
    message += entryPoint;
    message += "'.";
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_entry_point_not_found_exception_type,
        dn2cpp_string_from_utf8(message.c_str(), static_cast<int32_t>(message.size())), nullptr));
}

// ResourceManager asked for a set no loaded assembly embeds. The TYPE is the point:
// .NET's documentation tells callers to catch MissingManifestResourceException, so any
// other family makes the documented `catch` silently not fire. The message stays
// dn2cpp's own; only the family is a compatibility claim.
void dn2cpp_throw_missing_manifest_resource(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_missing_manifest_resource_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// Dynamic-code-generation trap: any statically-cut Reflection.Emit / DLR
// CallSite / Expression.Compile member throws this catchable
// PlatformNotSupportedException at run time (the NativeAOT posture), carrying
// the member name in the message for diagnosability.
void dn2cpp_throw_platform_not_supported(const char* message)
{
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_platform_not_supported_exception_type,
        dn2cpp_string_from_utf8(message, static_cast<int32_t>(std::strlen(message))), nullptr));
}

// A permanent capability boundary, independent of reflection preservation.
bool dn2cpp_allocation_unsupported(const Dn2CppTypeInfo* ti)
{
    return ti != nullptr && (ti->reflection().activation & DN2CPP_TA_ALLOCATION_UNSUPPORTED) != 0;
}

void dn2cpp_throw_allocation_unsupported()
{
    dn2cpp_throw_platform_not_supported("Allocation of this runtime type is not supported");
}

void dn2cpp_require_allocation_supported(const Dn2CppTypeInfo* ti)
{
    if (dn2cpp_allocation_unsupported(ti))
        dn2cpp_throw_allocation_unsupported();
}

// The DN2CPP_TF_LAYOUT_UNKNOWN guard. See the flag's doc in dn2cpp_core.h for why a
// stamped 1 must not be answered and why the test is the bit rather than the number.
void dn2cpp_require_layout(const Dn2CppTypeInfo* ti)
{
    if (dn2cpp_signature_kind(ti) != 0)
        dn2cpp_throw_platform_not_supported("Reflection: a signature type has no allocation layout");
    if (ti == nullptr || (ti->flags & DN2CPP_TF_LAYOUT_UNKNOWN) == 0)
        return;
    const auto name = dn2cpp_diagnostic_type_name(ti, "<unnamed type>");
    char buf[512];
    std::snprintf(buf, sizeof(buf),
        "The size of '%s' is not available: the transpiler reached this value type "
        "through a type token only, so it carries no emitted field layout, and its CLR "
        "layout extent could not be modeled either (a field typed at an intrinsic or "
        "external type of unmodeled width, an uncompleted generic instantiation, or an "
        "explicit layout the emitted C++ cannot represent). Use the type in code — a "
        "value of it anywhere gives it a real layout — rather than naming it only in a "
        "typeof/MakeGenericType.",
        name.c_str());
    dn2cpp_throw_platform_not_supported(buf);
}

// Constructor-free runtime faults use only their owned type handles. Generated
// exception types keep the base default until their managed constructor sets it.
static int32_t dn2cpp_exception_default_hresult(const Dn2CppTypeInfo* ti)
{
    struct Row { const Dn2CppTypeInfo* type; uint32_t hresult; };
    static const Row rows[] = {
        { &dn2cpp_overflow_exception_type, 0x80131516u },
        { &dn2cpp_index_out_of_range_exception_type, 0x80131508u },
        { &dn2cpp_argument_exception_type, 0x80070057u },
        { &dn2cpp_duplicate_wait_object_exception_type, 0x80131529u },
        { &dn2cpp_culture_not_found_exception_type, 0x80070057u },
        { &dn2cpp_com_exception_type, 0x80004005u },
        { &dn2cpp_argument_out_of_range_exception_type, 0x80131502u },
        { &dn2cpp_argument_null_exception_type, 0x80004003u },
        { &dn2cpp_invalid_operation_exception_type, 0x80131509u },
        { &dn2cpp_timeout_exception_type, 0x80131505u },
        { &dn2cpp_object_disposed_exception_type, 0x80131622u },
        { &dn2cpp_out_of_memory_exception_type, 0x8007000Eu },
        { &dn2cpp_arithmetic_exception_type, 0x80070216u },
        { &dn2cpp_invalid_cast_exception_type, 0x80004002u },
        { &dn2cpp_type_load_exception_type, 0x80131522u },
        { &dn2cpp_dll_not_found_exception_type, 0x80131524u },
        { &dn2cpp_entry_point_not_found_exception_type, 0x80131523u },
        { &dn2cpp_not_supported_exception_type, 0x80131515u },
        { &dn2cpp_format_exception_type, 0x80131537u },
        { &dn2cpp_platform_not_supported_exception_type, 0x80131539u },
        { &dn2cpp_io_exception_type, 0x80131620u },
        { &dn2cpp_file_not_found_exception_type, 0x80070002u },
        { &dn2cpp_file_load_exception_type, 0x80131621u },
        { &dn2cpp_directory_not_found_exception_type, 0x80070003u },
        { &dn2cpp_path_too_long_exception_type, 0x800700CEu },
        { &dn2cpp_unauthorized_access_exception_type, 0x80070005u },
        { &dn2cpp_key_not_found_exception_type, 0x80131577u },
        { &dn2cpp_rank_exception_type, 0x80131517u },
        { &dn2cpp_array_type_mismatch_exception_type, 0x80131503u },
        { &dn2cpp_ambiguous_match_exception_type, 0x8000211Du },
        { &dn2cpp_ambiguous_implementation_exception_type, 0x8013106Au },
        { &dn2cpp_application_exception_type, 0x80131600u },
        { &dn2cpp_target_invocation_exception_type, 0x80131604u },
        { &dn2cpp_type_initialization_exception_type, 0x80131534u },
        { &dn2cpp_target_exception_type, 0x80131603u },
        { &dn2cpp_target_parameter_count_exception_type, 0x8002000Eu },
        { &dn2cpp_missing_method_exception_type, 0x80131513u },
        { &dn2cpp_missing_field_exception_type, 0x80131511u },
        { &dn2cpp_member_access_exception_type, 0x8013151Au },
        { &dn2cpp_field_access_exception_type, 0x80131507u },
        { &dn2cpp_bad_image_format_exception_type, 0x8007000Bu },
        { &dn2cpp_invalid_program_exception_type, 0x8013153Au },
        { &dn2cpp_missing_manifest_resource_exception_type, 0x80131532u },
        { &dn2cpp_null_reference_exception_type, 0x80004003u },
        { &dn2cpp_divide_by_zero_exception_type, 0x80020012u },
        { &dn2cpp_synchronization_lock_exception_type, 0x80131518u },
        { &dn2cpp_thread_state_exception_type, 0x80131520u },
    };
    for (const auto& row : rows)
        if (row.type == ti)
            return static_cast<int32_t>(row.hresult);
    return static_cast<int32_t>(0x80131500u);
}

Dn2CppObject* dn2cpp_exception_new(const Dn2CppTypeInfo* ti, Dn2CppString* message, Dn2CppObject* inner)
{
    // Size by the type, not by the prefix: a runtime-RAISED ArgumentNullException is
    // allocated here, but the type declares a field of its own (_paramName), and after
    // the startup bind the handle says so (instanceSize > 0). Allocating the bare prefix
    // would put that field past the end of the object. The GC zeroes, so a field no site
    // names (dn2cpp_raise_argument stores the argument family's) reads back null.
    const size_t prefix = dn2cpp_is_aggregate_exception_type(ti)
        ? sizeof(Dn2CppAggregateExceptionObject) : sizeof(Dn2CppExceptionObject);
    size_t size = ti->instanceSize > static_cast<int32_t>(prefix)
        ? static_cast<size_t>(ti->instanceSize) : prefix;
    auto* e = static_cast<Dn2CppExceptionObject*>(dn2cpp_alloc(size));
    e->type = ti;
    // Emitted exception types may own finalizers on runtime allocation paths too.
    if (ti->finalizer() != nullptr)
        dn2cpp_register_finalizer(e);
    dn2cpp_gc_store_ref(&e->message, message);
    dn2cpp_gc_store_ref(&e->inner, inner);
    e->hresult = dn2cpp_exception_default_hresult(ti);
    return e;
}

static void (*g_type_initialization_exception_store)(Dn2CppObject*, Dn2CppString*) = nullptr;

void dn2cpp_set_type_initialization_exception_store(void (*store)(Dn2CppObject*, Dn2CppString*))
{
    g_type_initialization_exception_store = store;
}

Dn2CppObject* dn2cpp_type_initialization_exception(const char* typeName, Dn2CppObject* inner)
{
    Dn2CppString* name = dn2cpp_string_from_utf8(typeName, static_cast<int32_t>(std::strlen(typeName)));
    Dn2CppString* message = dn2cpp_message_with_argument(DN2CPP_SR_TYPE_INITIALIZATION, name);
    Dn2CppObject* wrapper = dn2cpp_exception_new(&dn2cpp_type_initialization_exception_type, message, inner);
    DN2CPP_WEB_GC_LIVENESS(name);
    if (g_type_initialization_exception_store != nullptr)
        g_type_initialization_exception_store(wrapper, name);
    return wrapper;
}

Dn2CppObject* dn2cpp_exception_for_hresult(int32_t hresult)
{
    if (hresult >= 0)
        return nullptr;

    const Dn2CppTypeInfo* ti = &dn2cpp_com_exception_type;
    switch (static_cast<uint32_t>(hresult))
    {
        case 0x80070057u: ti = &dn2cpp_argument_exception_type; break;
        case 0x8007000Eu: ti = &dn2cpp_out_of_memory_exception_type; break;
        case 0x80070005u: ti = &dn2cpp_unauthorized_access_exception_type; break;
    }
    auto* ex = reinterpret_cast<Dn2CppExceptionObject*>(
        dn2cpp_exception_new(ti, dn2cpp_default_message(ti), nullptr));
    ex->hresult = hresult;
    return ex;
}

// Exception.get_InnerException on an object dn2cpp_exception_new produced.
Dn2CppObject* dn2cpp_exception_inner(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    return reinterpret_cast<Dn2CppExceptionObject*>(ex)->inner;
}

// System.Exception.get_HResult: the int32 stored on the prefix — the type's
// default seeded at allocation, overwritten by set_HResult from a managed ctor
// or an API-specific error code. A parameterless Argument*/FileNotFound* exception's
// get_Message override probes this (`_message == null && HResult == COR_E_*`) to
// pick its resource default, so a real value here (not a zero stub)
// makes those default messages exact.
int32_t dn2cpp_exception_hresult(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    return reinterpret_cast<Dn2CppExceptionObject*>(ex)->hresult;
}

// The STORED message: the Dn2CppString* the ctor chain seeded on the prefix, or the
// base Exception.Message fallback text when it is null. This is System.Exception's own
// (non-overridden) get_Message body — what a non-virtual `base.Message` inside a derived
// override resolves to, and what dn2cpp_exception_message falls back to when no override
// is dispatched.
Dn2CppString* dn2cpp_exception_message_stored(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    auto* e = reinterpret_cast<Dn2CppExceptionObject*>(ex);
    if (e->message != nullptr)
        return e->message;
    // Null message: .NET's base Exception.Message fallback. The exact per-derived
    // default text lives in unread BCL resources; dn2cpp always throws with a
    // message, so this base form is the documented approximation for the rare
    // default-constructed case.
    std::string s = "Exception of type '";
    s += dn2cpp_diagnostic_type_name(ex->type, "System.Exception");
    s += "' was thrown.";
    return dn2cpp_string_from_utf8(s.c_str(), static_cast<int32_t>(s.size()));
}

// Exception.get_Message with virtual dispatch: the .NET semantics of `ex.Message` where
// ex is statically System.Exception. A derived type may OVERRIDE get_Message
// (ArgumentException appends "(Parameter 'x')", FileNotFoundException builds its text
// lazily); when the receiver's vtable carries a real override in the get_Message slot,
// call it. Otherwise — no override, so the slot holds a dispatch trap (the shared
// symbol or a registered per-signature thunk; get_Message returns a pointer, so the
// per-slot struct-return stub is never installed here) or nullptr — fall back to the
// stored message. dn2cpp_exception_get_message_slot is a generated program constant
// (the base declaration's slot; every override shares it).
Dn2CppString* dn2cpp_exception_message(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    if (auto getter = dn2cpp_exception_override(ex->type, dn2cpp_exception_get_message_slot))
        return getter(ex);
    if (dn2cpp_is_aggregate_exception_type(ex->type))
        return dn2cpp_aggregate_exception_message(ex);
    return dn2cpp_exception_message_stored(ex);
}

// ---- stack-trace resolution (function entry -> managed name) ---------------
//
// Index the reflection rows' body addresses and the image's name-only rows for
// stripped types. Build lazily on the first render, never at throw. A captured
// entry matches an emitted entry exactly or not at all.
//
// Exact match is load-bearing. A nearest-row-below rule with any tolerance renames
// the throw machinery as whatever managed body precedes it in the image — the linker
// interleaves runtime C++, intrinsic bodies and non-emitted functions between the
// rows, and no tolerance separates the two populations. The table carries no sizes,
// so inside-vs-past is not decidable from it; the frame's own function entry, from
// the platform's unwind data, is what decides it.
//
// Declared degradations:
//   - -O2 inlining erases frames; only what the unwinder sees is reported.
//   - A shared-generic body has no name of its own. The index keeps the first
//     reflection or name-only row for its address, and marks distinct aliases
//     (pre-folded, or found at that address) with "[shared generic]". The
//     representative need not be the executing instantiation.
//   - A frame whose function is not a table row (runtime C++, an intrinsic body, an
//     unemitted BCL body, the PAL, another image) is DROPPED, never misnamed — which
//     is also why the capture's own frames need no skip count.
//   - Interpreted (hot-update patch) frames have no native fnPtr and are
//     invisible; the AOT frames around them still resolve.

static std::atomic<const Dn2CppStackNameImage*> g_stack_names{ nullptr };

void dn2cpp_stack_names_install(const Dn2CppStackNameImage* image)
{
    // The image owns these immutable rows and installs them before managed code runs.
    g_stack_names.store(image, std::memory_order_release);
}

struct Dn2CppExcFrameEntry
{
    uintptr_t fn;
    const Dn2CppTypeInfo* owner;
    const char* typeName;
    const char* methodName;
    bool collapsed; // distinct names share this fnPtr (shared generics / ICF)
};

static bool dn2cpp_exc_same_name(const Dn2CppExcFrameEntry& a, const Dn2CppExcFrameEntry& b)
{
    if (a.owner != nullptr && b.owner != nullptr && a.owner != b.owner)
        return false;
    auto name = [](const Dn2CppExcFrameEntry& row) {
        return row.owner != nullptr ? row.owner->name : row.typeName;
    };
    const char* aName = name(a);
    const char* bName = name(b);
    if (aName != bName && (aName == nullptr || bName == nullptr || std::strcmp(aName, bName) != 0))
        return false;
    if (aName == nullptr && a.owner != b.owner)
        return false;
    return std::strcmp(a.methodName != nullptr ? a.methodName : "",
                       b.methodName != nullptr ? b.methodName : "") == 0;
}

struct Dn2CppExcFrameIndex
{
    std::vector<Dn2CppExcFrameEntry> entries;
    std::once_flag once;
};

static std::vector<Dn2CppExcFrameEntry>& dn2cpp_exc_fn_index()
{
    static Dn2CppExcFrameIndex& state = dn2cpp_never_destroyed<Dn2CppExcFrameIndex>();
    std::call_once(state.once, []
    {
        std::vector<Dn2CppExcFrameEntry> rows;
        auto addMethod = [&rows](Dn2CppMetadataHandle<Dn2CppMethodInfo> mi)
        {
            if (mi->fnPtr != nullptr)
            {
                const auto* owner = mi->declaringType;
                rows.push_back({ reinterpret_cast<uintptr_t>(mi->fnPtr),
                    owner, nullptr, mi->name, false });
            }
        };
        auto add = [&addMethod](Dn2CppMetadataTable<Dn2CppMethodInfo> table, int32_t count)
        {
            for (int32_t i = 0; i < count; i++)
                addMethod(table[i]);
        };
        const int32_t handleCount = dn2cpp_type_registry_handle_count();
        for (int32_t k = 0; k < handleCount; k++)
        {
            const Dn2CppTypeInfo* ti = dn2cpp_type_registry_handle(k);
            add(ti->reflection().methods, ti->reflection().methodCount);
            add(ti->reflection().ctors, ti->reflection().ctorCount);
            const auto initializer = ti->reflection().initializer;
            if (initializer != nullptr)
                addMethod(initializer);
        }
        if (const auto* image = g_stack_names.load(std::memory_order_acquire))
        {
            static constexpr uint32_t extraTag = 0x80000000u;
            constexpr uint32_t collapsedTag = 0x40000000u;
            const auto nameAt = [image](uint32_t ref)
            {
                return (ref & extraTag) != 0
                    ? image->extraNamePool + (ref & ~extraTag) : image->namePool + ref;
            };
            for (int32_t k = 0; k < image->count; k++)
            {
                const auto& block = image->blocks[k];
                for (int32_t i = 0; i < block.count; i++)
                {
                    const auto& row = block.rows[i];
                    const uint32_t typeRef = row.typeOffset & ~collapsedTag;
                    const auto typeIndex = (typeRef & extraTag) != 0
                        ? (typeRef & ~extraTag) - image->ownerTypeStart
                        : UINT32_MAX;
                    const auto* owner = typeIndex < static_cast<uint32_t>(handleCount)
                        ? dn2cpp_type_registry_handle(static_cast<int32_t>(typeIndex)) : nullptr;
                    rows.push_back({ reinterpret_cast<uintptr_t>(row.entry), owner,
                        owner == nullptr ? nameAt(typeRef) : nullptr, nameAt(row.methodOffset),
                        (row.typeOffset & collapsedTag) != 0 });
                }
            }
        }
        // Stable within one function: no type-name reconstruction to sort the index.
        std::stable_sort(rows.begin(), rows.end(),
            [](const Dn2CppExcFrameEntry& a, const Dn2CppExcFrameEntry& b) { return a.fn < b.fn; });
        for (size_t i = 0; i < rows.size(); i++)
        {
            if (!state.entries.empty() && state.entries.back().fn == rows[i].fn)
            {
                // A reflection row or a linker-folded body can win over a
                // name-only row; still propagate its pre-folded aliases.
                auto& representative = state.entries.back();
                representative.collapsed = representative.collapsed
                    || rows[i].collapsed || !dn2cpp_exc_same_name(representative, rows[i]);
                continue;
            }
            state.entries.push_back(rows[i]);
        }
    });
    return state.entries;
}

// The captured entry either IS a table row's fnPtr — the row's body is the
// frame's function, no approximation involved — or the frame belongs to a
// function the table does not carry and is dropped. The return-address -1
// correction lives with the platform data that needs it (the PAL), not here:
// an entry address is not a PC.
static const Dn2CppExcFrameEntry* dn2cpp_exc_resolve_entry(void* fnEntry)
{
    const std::vector<Dn2CppExcFrameEntry>& index = dn2cpp_exc_fn_index();
    if (index.empty() || fnEntry == nullptr)
        return nullptr;
    uintptr_t p = reinterpret_cast<uintptr_t>(fnEntry);
    size_t lo = 0, hi = index.size();
    while (lo < hi)
    {
        size_t mid = (lo + hi) / 2;
        if (index[mid].fn < p)
            lo = mid + 1;
        else
            hi = mid;
    }
    if (lo == index.size() || index[lo].fn != p)
        return nullptr; // not an emitted table body: drop, never misattribute
    return &index[lo];
}

// One captured frame's rendered text ("Type.Method()[ [shared generic]]",
// no "   at " prefix, no newline), appended to `out`; false — with nothing
// appended — when the entry does not resolve, and the frame is dropped. Shared
// by the exception trace render and the StackTrace(Exception) frame
// materialization so the two cannot drift: a frame the render prints
// and the materialization drops (or renders differently) would be a silent
// inconsistency.
static bool dn2cpp_exc_frame_text(void* fnEntry, std::string& out)
{
    const Dn2CppExcFrameEntry* e = dn2cpp_exc_resolve_entry(fnEntry);
    if (e == nullptr)
        return false;
    if (e->owner != nullptr)
        out += dn2cpp_diagnostic_type_name(e->owner, "<unknown>");
    else
        out += e->typeName != nullptr ? e->typeName : "<unknown>";
    out += '.';
    out += e->methodName != nullptr ? e->methodName : "<unknown>";
    out += "()";
    if (e->collapsed)
        out += " [shared generic]";
    return true;
}

// Renders the resolved frames ("   at Type.Method()" per line, '\n'-joined, no
// trailing newline) into `out`; false when nothing was captured or nothing
// resolves — the caller degrades to null / no trace section. Frame format
// divergences from real .NET, declared: no parameter list, no "in file:line"
// (dn2cpp emits no debug map), '\n' on every platform, and a shared-generic
// frame names its representative instantiation with a "[shared generic]" mark.
// A kind-1 (shadow-stack) trace renders its baked names directly — no capture
// resolution, so no frame can fail to resolve or be dropped here.
static bool dn2cpp_exc_trace_render(Dn2CppObject* ex, std::string& out)
{
    if (ex == nullptr || ex->type == nullptr || !dn2cpp_type_is_exception(ex->type))
        return false;
    const Dn2CppExcTrace* trace = static_cast<Dn2CppExceptionObject*>(ex)->trace;
    if (trace == nullptr)
        return false;
    if (trace->kind == 1)
    {
        // Frames the shadow stack's capacity lost at capture were the
        // innermost ones: say so, deterministically, at the head — that is
        // where they would have been. (Also covers count-only mode, where
        // cap == 0 stored nothing and every frame is in `dropped`.)
        bool any = false;
        if (trace->dropped > 0)
        {
            out += "   at <";
            out += std::to_string(trace->dropped);
            out += " innermost frames past shadow-stack capacity>";
            any = true;
        }
        for (int32_t i = 0; i < trace->count; i++)
        {
            if (any)
                out += '\n';
            out += "   at ";
            out += static_cast<const char*>(trace->entries[i]);
            any = true;
        }
        return any;
    }
    if (trace->count <= 0)
        return false;
    bool any = false;
    for (int32_t i = 0; i < trace->count; i++)
    {
        std::string line;
        if (!dn2cpp_exc_frame_text(trace->entries[i], line))
            continue;
        if (any)
            out += '\n';
        out += "   at ";
        out += line;
        any = true;
    }
    return any;
}

static int32_t g_exception_get_stacktrace_slot = -1;
static int32_t g_exception_get_source_slot = -1;

void dn2cpp_set_exception_getter_slots(int32_t stackTrace, int32_t source)
{
    g_exception_get_stacktrace_slot = stackTrace;
    g_exception_get_source_slot = source;
}

Dn2CppString* dn2cpp_exception_stacktrace(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    if (auto getter = dn2cpp_exception_override(ex->type, g_exception_get_stacktrace_slot))
        return getter(ex);
    return dn2cpp_exception_stacktrace_stored(ex);
}

Dn2CppString* dn2cpp_exception_source(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    if (auto getter = dn2cpp_exception_override(ex->type, g_exception_get_source_slot))
        return getter(ex);
    return dn2cpp_exception_source_stored(ex);
}

Dn2CppString* dn2cpp_exception_source_stored(Dn2CppObject* ex)
{
    return dn2cpp_null_check(reinterpret_cast<Dn2CppExceptionObject*>(ex))->source;
}

// Exception.get_StackTrace: the trace captured when this exception was thrown,
// resolved against the reflection method table — or null for an exception that
// was never thrown (exact: real .NET is null there too), on a target with no
// stack walk (WASM), or when nothing resolves.
Dn2CppString* dn2cpp_exception_stacktrace_stored(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    std::string s;
    if (!dn2cpp_exc_trace_render(ex, s))
        return nullptr;
    return dn2cpp_string_from_utf8(s.c_str(), static_cast<int32_t>(s.size()));
}

#ifdef _WIN32
static constexpr char16_t kExceptionNewline[] = u"\r\n";
#else
static constexpr char16_t kExceptionNewline[] = u"\n";
#endif

static void dn2cpp_append_exception_text(std::u16string& out, Dn2CppString* text)
{
    if (text != nullptr)
        out.append(text->chars, static_cast<size_t>(text->length));
}

Dn2CppString* dn2cpp_exception_base_tostring(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    std::u16string s;
    if (dn2cpp_type_has_name(ex->type))
        dn2cpp_append_exception_text(s, dn2cpp_type_tostring(ex->type));
    else
        s = u"System.Exception";
    Dn2CppString* msg = dn2cpp_exception_message(ex);
    if (msg != nullptr && msg->length != 0)
    {
        s += u": ";
        dn2cpp_append_exception_text(s, msg);
    }
    if (Dn2CppObject* inner = dn2cpp_exception_inner(ex); inner != nullptr)
    {
        s += kExceptionNewline;
        s += u" ---> ";
        dn2cpp_append_exception_text(s, dn2cpp_object_tostring_virtual(inner));
        s += kExceptionNewline;
        s += u"   --- End of inner exception stack trace ---";
    }
    if (Dn2CppString* trace = dn2cpp_exception_stacktrace(ex); trace != nullptr)
    {
        s += kExceptionNewline;
        dn2cpp_append_exception_text(s, trace);
    }
    return dn2cpp_string_from_chars(s.data(), dn2cpp_string_checked_length(static_cast<int64_t>(s.size())));
}

Dn2CppString* dn2cpp_exception_tostring(Dn2CppObject* ex)
{
    Dn2CppString* base = dn2cpp_exception_base_tostring(ex);
    if (!dn2cpp_is_aggregate_exception_type(ex->type))
        return base;
    auto* aggregate = static_cast<Dn2CppAggregateExceptionObject*>(ex);
    auto* children = aggregate->innerExceptions;
    if (children == nullptr || children->length <= 1)
        return base;
    std::u16string s(base->chars, static_cast<size_t>(base->length));
    for (int32_t i = 0; i < children->length; i++)
    {
        // The base formatter already wrote InnerException, even if its reference recurs.
        if (children->data[i] == aggregate->inner)
            continue;
        s += kExceptionNewline;
        s += u" ---> (Inner Exception #";
        const std::string index = std::to_string(i);
        s.append(index.begin(), index.end());
        s += u") ";
        dn2cpp_append_exception_text(s, dn2cpp_object_tostring_virtual(children->data[i]));
        s += u"<---";
        s += kExceptionNewline;
    }
    return dn2cpp_string_from_chars(s.data(), dn2cpp_string_checked_length(static_cast<int64_t>(s.size())));
}

// Appends a managed string's UTF-8 bytes to `s`.
static void dn2cpp_append_utf8(std::string& s, Dn2CppString* str);

static void dn2cpp_report_unhandled_exception_chain(Dn2CppObject* ex, const char* prefix)
{
    std::string type;
    dn2cpp_append_utf8(type, dn2cpp_type_tostring(ex->type));
    Dn2CppString* msg = dn2cpp_exception_message(ex);
    int32_t n = dn2cpp_string_to_utf8(msg, nullptr, 0);
    char* buf = static_cast<char*>(dn2cpp_alloc(static_cast<size_t>(n) + 1));
    dn2cpp_string_to_utf8(msg, buf, n);
    buf[n] = '\0';
    std::fprintf(stderr, "%s%s: %s\n", prefix, type.c_str(), buf);
    if (Dn2CppObject* inner = dn2cpp_exception_inner(ex); inner != nullptr)
    {
        dn2cpp_report_unhandled_exception_chain(inner, " ---> ");
        std::fprintf(stderr, "   --- End of inner exception stack trace ---\n");
    }
    // The trace stamped at throw, when one was captured and resolves —
    // same lines Exception.StackTrace renders, best-effort by design.
    std::string trace;
    if (dn2cpp_exc_trace_render(ex, trace))
        std::fprintf(stderr, "%s\n", trace.c_str());
}

void dn2cpp_report_unhandled_exception(Dn2CppObject* ex)
{
    dn2cpp_report_unhandled_exception_chain(ex, "Unhandled exception. ");
}

// ---- the host boundary (see the doctrine at the declarations in dn2cpp_core.h)
// Written once during a host's initialization, read from every boundary
// afterwards. A plain pointer rather than an atomic on purpose: the write
// happens on the host's init thread before the host has published anything that
// could call back in (the GDExtension init before ClassDB registration, the
// mono-module entry before it returns the callback table), so no reader exists
// yet at the moment of the store.
static Dn2CppBoundarySink g_boundary_sink = nullptr;

void dn2cpp_set_boundary_exception_sink(Dn2CppBoundarySink sink)
{
    g_boundary_sink = sink;
}

int dn2cpp_boundary_sink_installed()
{
    return g_boundary_sink != nullptr ? 1 : 0;
}

// The sinkless report, and the fallback when a sink itself fails. Deliberately
// prints the exception's ToString rather than only its type name: a boundary
// report is the ONLY trace of a fault the caller decided to survive, and
// "NullReferenceException" without the message names a class of bug rather than
// a bug. The wording keeps the "unhandled managed exception" phrase every
// existing consumer greps for.
static void dn2cpp_report_boundary_tostring_failure(Dn2CppObject* exc, const char* where)
{
    const auto type = dn2cpp_diagnostic_type_name(exc->type, "<unknown>");
    std::fprintf(stderr,
        "[dn2cpp] unhandled managed exception in %s: %s (its ToString threw)\n",
        where, type.c_str());
    std::fflush(stderr);
}

static void dn2cpp_report_boundary_stderr(Dn2CppObject* exc, const char* where)
{
    if (exc == nullptr)
    {
        std::fprintf(stderr, "[dn2cpp] unhandled managed exception in %s: <null>\n", where);
        std::fflush(stderr);
        return;
    }
    std::string text;
    // ToString carries "<FullTypeName>: <Message>", the " ---> " inner chain and
    // the trace captured at throw. It runs managed-adjacent code (a virtual
    // get_Message override is a transpiled body), so a fault in there must not
    // replace the report we are in the middle of making.
    try
    {
        dn2cpp_append_utf8(text, dn2cpp_exception_tostring(exc));
    }
    catch (Dn2CppException& nested)
    {
        dn2cpp_exc_inflight_pop(nested.obj);
        dn2cpp_report_boundary_tostring_failure(exc, where);
        return;
    }
    catch (...)
    {
        dn2cpp_report_boundary_tostring_failure(exc, where);
        return;
    }
    std::fprintf(stderr, "[dn2cpp] unhandled managed exception in %s: %s\n", where, text.c_str());
    std::fflush(stderr);
}

void dn2cpp_report_boundary_exception(Dn2CppObject* exc, const char* where_fmt, ...)
{
    // The exception is being swallowed here — drop the in-flight root first, so
    // a sink that allocates (every one of them does: they format a message) does
    // not keep a dead exception object reachable through the in-flight list.
    if (exc != nullptr)
        dn2cpp_exc_inflight_pop(exc);
    char where[512];
    std::va_list args;
    va_start(args, where_fmt);
    int n = std::vsnprintf(where, sizeof(where), where_fmt, args);
    va_end(args);
    if (n < 0)
        where[0] = '\0'; // an encoding error in the NAME must not lose the report
    Dn2CppBoundarySink sink = g_boundary_sink;
    if (sink != nullptr)
    {
        try
        {
            sink(where, exc);
            return;
        }
        catch (Dn2CppException& nested)
        {
            // The host's own logger faulted. Report both, on the one channel
            // that cannot fail — losing the original here is how a boundary
            // becomes silent.
            dn2cpp_exc_inflight_pop(nested.obj);
            dn2cpp_report_boundary_stderr(nested.obj, "the boundary error sink");
        }
        catch (...)
        {
            std::fprintf(stderr, "[dn2cpp] the boundary error sink raised a non-managed exception\n");
        }
    }
    dn2cpp_report_boundary_stderr(exc, where);
}

// Appends a managed string's UTF-8 bytes to `s` (a no-op for null).
static void dn2cpp_append_utf8(std::string& s, Dn2CppString* str)
{
    if (str == nullptr)
        return;
    int32_t n = dn2cpp_string_to_utf8(str, nullptr, 0);
    size_t base = s.size();
    s.resize(base + static_cast<size_t>(n));
    if (n > 0)
        dn2cpp_string_to_utf8(str, &s[base], n);
}

// The dn2cpp_fail on the POSIX arm below must NEVER become a managed throw:
// Environment.FailFast's whole contract is that it terminates without running catch
// or finally. Here abort IS the requested behaviour, not a fault report.
[[noreturn]] void dn2cpp_environment_failfast(Dn2CppString* message, Dn2CppObject* exception)
{
    // Real .NET opens its stderr report with "Process terminated." and follows it
    // with the message, the (managed) stack trace and the exception's ToString.
    // dn2cpp keeps no managed stack traces, so the trace section is simply absent;
    // the rest is reproduced, and the abort below matches .NET's termination
    // (SIGABRT on POSIX), which is what the exit status a caller can observe is
    // pinned to there.
    std::string s = "Process terminated. ";
    dn2cpp_append_utf8(s, message);
    if (exception != nullptr)
    {
        s += '\n';
        dn2cpp_append_utf8(s, dn2cpp_exception_tostring(exception));
    }
#ifdef _WIN32
    // On Windows real .NET's FailFast is not a crash: the CLR's fatal-error policy
    // hands the process a clean exit of COR_E_FAILFAST (0x80131623), never an SEH
    // exception. Only FailFast diverges this way — dn2cpp_fail's other callers crash
    // on both sides and stay on the abort() arm.
    std::fprintf(stderr, "dn2cpp fatal: %s\n", s.c_str());
    dn2cpp_pal_console_flush();
    std::_Exit(static_cast<int>(0x80131623));
#else
    dn2cpp_fail(s.c_str()); // flushes stdio, then abort()
#endif
}

// ---- managed stack traces (real where a capture exists, degraded elsewhere —
//      see the header for the rationale) ----

// The text a walked-but-unavailable trace/frame reports. It says WHY it is empty:
// returning "" would read as "the stack was empty", which is a silent lie, and a
// human reading a log deserves the reason. Real .NET would print real frames here —
// this is an INTENTIONAL DIVERGENCE, which is why its gate is a freeze gate.
static const char* const k_stacktrace_unavailable = "   at <stack trace unavailable in AOT>\n";
static const char* const k_stackframe_unavailable = "<stack frame unavailable in AOT>\n";

// The two handles' public field surface, real .NET's exactly (the hand-writing
// argument is at dn2cpp_primflds_bool in dn2cpp_typeinfo.cpp). Both are consts whose
// value is a fact about the CLR, so the degraded trace model does not reach them.
static Dn2CppObject* dn2cpp_ownfld_stackframe_OFFSET_UNKNOWN(Dn2CppObject*)
{ int32_t v = -1; return dn2cpp_box(&dn2cpp_int32_type, &v, sizeof(v)); }
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_stackframe,
    { "OFFSET_UNKNOWN", &dn2cpp_stackframe_type, &dn2cpp_int32_type,
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_LITERAL,
      dn2cpp_ownfld_stackframe_OFFSET_UNKNOWN, nullptr, nullptr, 0, 0x8056, 0 },
);
static Dn2CppObject* dn2cpp_ownfld_stacktrace_METHODS_TO_SKIP(Dn2CppObject*)
{ int32_t v = 0; return dn2cpp_box(&dn2cpp_int32_type, &v, sizeof(v)); }
DN2CPP_NATIVE_FIELDS(dn2cpp_ownflds_stacktrace,
    { "METHODS_TO_SKIP", &dn2cpp_stacktrace_type, &dn2cpp_int32_type,
      DN2CPP_FLDA_STATIC | DN2CPP_FLDA_PUBLIC | DN2CPP_FLDA_LITERAL,
      dn2cpp_ownfld_stacktrace_METHODS_TO_SKIP, nullptr, nullptr, 0, 0x8056, 0 },
);

extern const Dn2CppType dn2cpp_stackframe_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION(dn2cpp_stackframe_type_reflection, dn2cpp_ownflds_stackframe, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR);
const Dn2CppTypeInfo dn2cpp_stackframe_type =
    dn2cpp_ti_with_typeobject({ "System.Diagnostics.StackFrame", nullptr, nullptr, nullptr, dn2cpp_stackframe_tostring, nullptr, nullptr, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppStackFrame), 0, 0, 0, 0, 0, dn2cpp_stackframe_type_reflection },
                              &dn2cpp_stackframe_type_obj);
const Dn2CppType dn2cpp_stackframe_type_obj = { { &dn2cpp_type_type }, &dn2cpp_stackframe_type };

extern const Dn2CppType dn2cpp_stacktrace_type_obj;
DN2CPP_NATIVE_TYPE_REFLECTION(dn2cpp_stacktrace_type_reflection, dn2cpp_ownflds_stacktrace, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, nullptr, nullptr, {}, 0, DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR);
const Dn2CppTypeInfo dn2cpp_stacktrace_type =
    dn2cpp_ti_with_typeobject({ "System.Diagnostics.StackTrace", nullptr, nullptr, nullptr, dn2cpp_stacktrace_tostring, nullptr, nullptr, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppStackTrace), 0, 0, 0, 0, 0, dn2cpp_stacktrace_type_reflection },
                              &dn2cpp_stacktrace_type_obj);
const Dn2CppType dn2cpp_stacktrace_type_obj = { { &dn2cpp_type_type }, &dn2cpp_stacktrace_type };

Dn2CppStackFrame* dn2cpp_stackframe_new(Dn2CppString* fileName, int32_t line, int32_t column)
{
    auto* f = static_cast<Dn2CppStackFrame*>(dn2cpp_alloc(sizeof(Dn2CppStackFrame)));
    f->type = &dn2cpp_stackframe_type;
    dn2cpp_gc_store_ref(&f->fileName, fileName);
    f->lineNumber = line;
    f->columnNumber = column;
    f->methodDesc = nullptr; // only a materialized capture (below) fills it
    return f;
}

// One materialized frame of a captured trace: the rendered method text
// and nothing else — a captured frame never carries a fileName (dn2cpp emits no
// debug map), which is what keeps the render arms below exclusive.
static Dn2CppStackFrame* dn2cpp_stackframe_of_text(const char* text, size_t len)
{
    Dn2CppStackFrame* f = dn2cpp_stackframe_new(nullptr, 0, 0);
    dn2cpp_gc_store_ref(&f->methodDesc,
        dn2cpp_string_from_utf8(text, static_cast<int32_t>(len)));
    return f;
}

// One rendered frame line, without the "   at " prefix the trace adds.
static void dn2cpp_stackframe_render(std::string& s, Dn2CppStackFrame* f)
{
    // A frame materialized from a shadow-stack / exception capture carries its
    // rendered method text (and never a fileName, so this arm and the
    // caller-supplied one below cannot both apply). The text matches the
    // exception render's frame lines byte-for-byte — same source strings.
    if (f != nullptr && f->methodDesc != nullptr)
    {
        dn2cpp_append_utf8(s, f->methodDesc);
        s += '\n';
        return;
    }
    if (f == nullptr || f->fileName == nullptr)
    {
        s += k_stackframe_unavailable;
        return;
    }
    // A caller-supplied (file, line) frame is real information, so report it. The
    // method is the part AOT cannot recover, and the text says so rather than
    // inventing a name.
    s += "<unknown method> in ";
    dn2cpp_append_utf8(s, f->fileName);
    s += ":line ";
    s += std::to_string(static_cast<long long>(f->lineNumber));
    s += '\n';
}

Dn2CppString* dn2cpp_stackframe_tostring(Dn2CppObject* sf)
{
    std::string s;
    dn2cpp_stackframe_render(s, reinterpret_cast<Dn2CppStackFrame*>(sf));
    return dn2cpp_string_from_utf8(s.c_str(), static_cast<int32_t>(s.size()));
}

// Null-tolerant by design — see the header. A null frame is one WE handed out, and it
// reports exactly what a walked frame would: no file, no line, no column.
Dn2CppString* dn2cpp_stackframe_file_name(Dn2CppStackFrame* sf)
{
    return sf != nullptr ? sf->fileName : nullptr;
}

int32_t dn2cpp_stackframe_line_number(Dn2CppStackFrame* sf)
{
    return sf != nullptr ? sf->lineNumber : 0;
}

int32_t dn2cpp_stackframe_column_number(Dn2CppStackFrame* sf)
{
    return sf != nullptr ? sf->columnNumber : 0;
}

// Wraps a frames array into a trace object — every Dn2CppStackTrace is built
// here, so `dropped` cannot be left uninitialized by a new constructor.
static Dn2CppStackTrace* dn2cpp_stacktrace_wrap(Dn2CppArrayRef* frames, int32_t dropped)
{
    auto* st = static_cast<Dn2CppStackTrace*>(dn2cpp_alloc(sizeof(Dn2CppStackTrace)));
    st->type = &dn2cpp_stacktrace_type;
    dn2cpp_gc_store_ref(&st->frames, frames);
    st->dropped = dropped;
    return st;
}

// The zero-frame trace every degraded answer shares: a real object, no frames,
// nothing dropped — the degraded zero-frame shape, bit-for-bit.
static Dn2CppStackTrace* dn2cpp_stacktrace_empty(const Dn2CppTypeInfo* frameArrTi)
{
    return dn2cpp_stacktrace_wrap(dn2cpp_array_empty_ref(frameArrTi), 0);
}

// Capacity drops the innermost frames first. A negative skip consumes nothing,
// and a skip beyond the logical depth leaves an empty trace.
template<class NameAt>
static DN2CPP_FORCE_INLINE Dn2CppStackTrace* dn2cpp_stacktrace_shadow(
    const Dn2CppTypeInfo* frameArrTi, int32_t stored, int32_t dropped, int32_t skipFrames, NameAt nameAt)
{
    const int32_t skip = skipFrames < 0 ? 0 : skipFrames;
    const int32_t skipDropped = std::min(skip, dropped);
    const int32_t skipStored = std::min(skip - skipDropped, stored);
    const int32_t count = stored - skipStored;
    auto* frames = count > 0 ? dn2cpp_newarr_ref_t(count, frameArrTi) : dn2cpp_array_empty_ref(frameArrTi);
    for (int32_t i = 0; i < count; ++i)
    {
        const char* name = nameAt(skipStored + i);
        dn2cpp_gc_store_ref(&frames->data[i],
            reinterpret_cast<Dn2CppObject*>(dn2cpp_stackframe_of_text(name, std::strlen(name))));
    }
    return dn2cpp_stacktrace_wrap(frames, dropped - skipDropped);
}

// The caller's guard is the innermost live frame. This constructor pushes no frame.
Dn2CppStackTrace* dn2cpp_stacktrace_new(const Dn2CppTypeInfo* frameArrTi, int32_t skipFrames)
{
    // No live shadow frames (flag-off, or a thread that has run no guarded
    // body): the degraded zero-frame object, unchanged.
    const Dn2CppShadowStack* ss = dn2cpp_shadow_tls;
    if (ss == nullptr || ss->depth <= 0)
        return dn2cpp_stacktrace_empty(frameArrTi);
    const int32_t stored = std::min(ss->depth, ss->cap);
    // Live frames are in push order, outermost first.
    return dn2cpp_stacktrace_shadow(frameArrTi, stored, ss->depth - stored, skipFrames,
        [ss, stored](int32_t i) { return ss->frames[stored - 1 - i]; });
}

// new StackTrace(Exception[, skipFrames]) — contract in the header. Runs
// UNCONDITIONALLY of --shadow-stack: the stamped trace exists flag-off too
// (kind 0) and ex.StackTrace already renders it there, so answering
// "unavailable" beside it would be the silent inconsistency §4-B forbids.
Dn2CppStackTrace* dn2cpp_stacktrace_of_exception(const Dn2CppTypeInfo* frameArrTi,
                                                 Dn2CppObject* ex, int32_t skipFrames)
{
    // Same shape test as the stamp: null, or a base chain that never reaches
    // System.Exception (no trace slot to read), degrades to zero frames (real
    // .NET throws ArgumentNullException on null — declared divergence). An
    // UNTHROWN exception's trace is null: zero frames too (real .NET reports
    // an empty trace there as well).
    if (ex == nullptr || ex->type == nullptr || !dn2cpp_type_is_exception(ex->type))
        return dn2cpp_stacktrace_empty(frameArrTi);
    const Dn2CppExcTrace* trace = static_cast<Dn2CppExceptionObject*>(ex)->trace;
    if (trace == nullptr)
        return dn2cpp_stacktrace_empty(frameArrTi);
    if (trace->kind == 1)
    {
        // The stamp already stores names innermost first.
        return dn2cpp_stacktrace_shadow(frameArrTi, trace->count, trace->dropped, skipFrames,
            [trace](int32_t i) { return static_cast<const char*>(trace->entries[i]); });
    }
    const int32_t skip = skipFrames < 0 ? 0 : skipFrames;
    // Kind 0: resolve each entry through the same helper the render uses, dropping
    // what does not resolve exactly as the render drops it — so skip counts only
    // frames a caller could observe (FrameCount and ToString stay consistent
    // under skip), never the capture machinery's own unresolvable entries.
    std::vector<std::string> lines;
    for (int32_t i = 0; i < trace->count; i++)
    {
        std::string line;
        if (dn2cpp_exc_frame_text(trace->entries[i], line))
            lines.push_back(std::move(line));
    }
    size_t start = static_cast<size_t>(skip) < lines.size()
        ? static_cast<size_t>(skip) : lines.size();
    int32_t n = static_cast<int32_t>(lines.size() - start);
    Dn2CppArrayRef* frames = n > 0 ? dn2cpp_newarr_ref_t(n, frameArrTi)
                                   : dn2cpp_array_empty_ref(frameArrTi);
    for (int32_t i = 0; i < n; i++)
    {
        const std::string& line = lines[start + static_cast<size_t>(i)];
        dn2cpp_gc_store_ref(&frames->data[i],
            reinterpret_cast<Dn2CppObject*>(dn2cpp_stackframe_of_text(line.c_str(), line.size())));
    }
    return dn2cpp_stacktrace_wrap(frames, 0);
}

Dn2CppStackTrace* dn2cpp_stacktrace_of_frame(const Dn2CppTypeInfo* frameArrTi, Dn2CppObject* frame)
{
    Dn2CppArrayRef* frames = dn2cpp_newarr_ref_t(1, frameArrTi);
    dn2cpp_gc_store_ref(&frames->data[0], frame);
    return dn2cpp_stacktrace_wrap(frames, 0);
}

int32_t dn2cpp_stacktrace_frame_count(Dn2CppStackTrace* st)
{
    if (st == nullptr)
        dn2cpp_throw_null_reference();
    return st->frames->length;
}

Dn2CppArrayRef* dn2cpp_stacktrace_get_frames(Dn2CppStackTrace* st)
{
    if (st == nullptr)
        dn2cpp_throw_null_reference();
    return st->frames;
}

Dn2CppObject* dn2cpp_stacktrace_get_frame(Dn2CppStackTrace* st, int32_t index)
{
    if (st == nullptr)
        dn2cpp_throw_null_reference();
    // Out of range is null, not a throw — that is real .NET's contract, and it is
    // what makes GetFrame(0) on an empty trace the well-defined answer every caller
    // of a degraded StackTrace ends up taking.
    if (index < 0 || index >= st->frames->length)
        return nullptr;
    return st->frames->data[index];
}

Dn2CppString* dn2cpp_stacktrace_tostring(Dn2CppObject* obj)
{
    auto* st = reinterpret_cast<Dn2CppStackTrace*>(obj);
    // "Unavailable" is the answer ONLY when there is genuinely nothing: no
    // frames AND nothing dropped. A trace whose every frame fell past the
    // shadow-stack capacity still says what happened via the marker below.
    if (st == nullptr || (st->frames->length == 0 && st->dropped == 0))
        return dn2cpp_string_from_utf8(k_stacktrace_unavailable,
                                       static_cast<int32_t>(std::strlen(k_stacktrace_unavailable)));
    std::string s;
    if (st->dropped > 0)
    {
        // The same capacity marker the exception-side kind-1 render prints, at
        // the head — where the lost innermost frames would have been. A LINE,
        // never a frame: FrameCount/GetFrames/GetFrame cover materialized
        // frames only.
        s += "   at <";
        s += std::to_string(st->dropped);
        s += " innermost frames past shadow-stack capacity>";
        s += '\n';
    }
    for (int32_t i = 0; i < st->frames->length; i++)
    {
        s += "   at ";
        dn2cpp_stackframe_render(s, reinterpret_cast<Dn2CppStackFrame*>(st->frames->data[i]));
    }
    return dn2cpp_string_from_utf8(s.c_str(), static_cast<int32_t>(s.size()));
}

bool dn2cpp_is_aggregate_exception_type(const Dn2CppTypeInfo* ti)
{
    for (; ti != nullptr; ti = ti->base)
        if (ti == &dn2cpp_aggregate_exception_type)
            return true;
    return false;
}

// Build an AggregateException wrapping `inner` (an Exception[]). InnerException is the
// first element (matching real .NET's AggregateException(Exception[]) ctor), or null
// when empty. The snapshot stays GC-reachable through the returned object's field.
Dn2CppObject* dn2cpp_aggregate_exception_new(Dn2CppArrayRef* inner)
{
    return dn2cpp_aggregate_exception_new(inner, nullptr);
}

Dn2CppObject* dn2cpp_aggregate_exception_new(Dn2CppArrayRef* inner, Dn2CppString* message)
{
    return dn2cpp_aggregate_exception_new(inner, message, true);
}

Dn2CppObject* dn2cpp_aggregate_exception_new(Dn2CppArrayRef* inner, Dn2CppString* message, bool use_default_message)
{
    Dn2CppObject* e = dn2cpp_exception_new(&dn2cpp_aggregate_exception_type, nullptr, nullptr);
    dn2cpp_aggregate_exception_init(e, inner, message, use_default_message);
    return e;
}

// `snapshot` becomes the exception's own array: it must hold no nulls and no
// other owner may mutate it.
static void dn2cpp_aggregate_exception_adopt(Dn2CppObject* ex, Dn2CppArrayRef* snapshot, Dn2CppString* message,
    bool use_default_message = true)
{
    // The named CoreLib EDI overload passes an explicit null through to Exception.
    // Its ordinary lazy Message fallback must use the exception's actual type.
    if (message == nullptr && use_default_message)
        message = dn2cpp_string_literal(u"One or more errors occurred.", 28);
    auto* e = reinterpret_cast<Dn2CppAggregateExceptionObject*>(ex);
    dn2cpp_gc_store_ref(&e->message, message);
    dn2cpp_gc_store_ref(&e->inner,
                        (snapshot != nullptr && snapshot->length > 0) ? snapshot->data[0] : nullptr);
    e->hresult = static_cast<int32_t>(0x80131500); // base default; get_HResult reads the shared prefix slot
    // Runtime producers may supply an untyped array; the getter binds the snapshot's
    // precise managed Exception[] handle before exposing it to collection dispatch.
    dn2cpp_gc_store_ref(&e->innerExceptions, snapshot);
    dn2cpp_gc_store_ref(&e->innerWrapper, static_cast<Dn2CppObject*>(nullptr));
}

void dn2cpp_aggregate_exception_init(Dn2CppObject* ex, Dn2CppArrayRef* inner, Dn2CppString* message)
{
    dn2cpp_aggregate_exception_init(ex, inner, message, true);
}

void dn2cpp_aggregate_exception_init(Dn2CppObject* ex, Dn2CppArrayRef* inner, Dn2CppString* message, bool use_default_message)
{
    Dn2CppArrayRef* snapshot = nullptr;
    if (inner != nullptr)
    {
        snapshot = dn2cpp_newarr_ref_t(inner->length, inner->type);
        for (int32_t i = 0; i < inner->length; i++)
        {
            if (inner->data[i] == nullptr)
                dn2cpp_throw_argument_msg("An element of innerExceptions was null.");
            dn2cpp_gc_store_ref(&snapshot->data[i], inner->data[i]);
        }
    }
    dn2cpp_aggregate_exception_adopt(ex, snapshot, message, use_default_message);
}

Dn2CppString* dn2cpp_aggregate_exception_message(Dn2CppObject* ex)
{
    Dn2CppString* base = dn2cpp_exception_message_stored(ex);
    if (!dn2cpp_is_aggregate_exception_type(ex->type))
        return base;
    auto* inner = reinterpret_cast<Dn2CppAggregateExceptionObject*>(ex)->innerExceptions;
    if (inner == nullptr || inner->length == 0)
        return base;
    std::u16string result(base->chars, static_cast<size_t>(base->length));
    for (int32_t i = 0; i < inner->length; i++)
    {
        result.append(u" (");
        Dn2CppString* message = dn2cpp_exception_message(inner->data[i]);
        if (message != nullptr)
            result.append(message->chars, static_cast<size_t>(message->length));
        result += u')';
    }
    return dn2cpp_string_from_chars(result.data(), dn2cpp_string_checked_length(static_cast<int64_t>(result.size())));
}

// The end of the inner-exception chain, or for an aggregate the first exception on it
// that is no aggregate of a single exception.
Dn2CppObject* dn2cpp_exception_get_base(Dn2CppObject* ex)
{
    dn2cpp_null_check(ex);
    if (!dn2cpp_is_aggregate_exception_type(ex->type))
    {
        while (auto* inner = reinterpret_cast<Dn2CppExceptionObject*>(ex)->inner)
            ex = inner;
        return ex;
    }
    while (dn2cpp_is_aggregate_exception_type(ex->type))
    {
        auto* inner = reinterpret_cast<Dn2CppAggregateExceptionObject*>(ex)->innerExceptions;
        if (inner == nullptr || inner->length != 1)
            break;
        ex = inner->data[0];
    }
    return ex;
}

static Dn2CppAggregateExceptionObject* dn2cpp_require_aggregate(Dn2CppObject* ex)
{
    if (ex == nullptr)
        dn2cpp_throw_null_reference();
    if (!dn2cpp_is_aggregate_exception_type(ex->type))
        dn2cpp_throw_not_supported_msg("AggregateException member requires the aggregate object layout.");
    return reinterpret_cast<Dn2CppAggregateExceptionObject*>(ex);
}

// The memoized ReadOnlyCollection<Exception> for get_InnerExceptions, and its setter.
// The WRAPPER is built by the emit arm (it is managed BCL IL, which the runtime cannot
// construct); the runtime owns only the slot it is cached in, because the slot has to
// live on the exception object and outlive the call. Real .NET's InnerExceptions is a
// field, so two reads are reference-equal.
Dn2CppObject* dn2cpp_aggregate_inner_wrapper(Dn2CppObject* ex)
{
    return dn2cpp_require_aggregate(ex)->innerWrapper;
}

void dn2cpp_aggregate_set_inner_wrapper(Dn2CppObject* ex, Dn2CppObject* wrapper)
{
    dn2cpp_gc_store_ref(&dn2cpp_require_aggregate(ex)->innerWrapper,
                        wrapper);
}

// AggregateException.get_InnerExceptions: the stored Exception[] array. `arrTi` is the
// caller-supplied precise per-element handle (ti_arr_System_Exception, which carries
// the SZArray interface-dispatch map); stamping it lets the result resolve
// IReadOnlyList<Exception>/IEnumerable<Exception> member calls on the array itself.
// This is now the wrapper's BACKING list rather than the property's answer — the
// property hands back the ReadOnlyCollection above.
Dn2CppArrayRef* dn2cpp_aggregate_inner_exceptions(Dn2CppObject* ex, const Dn2CppTypeInfo* arrTi)
{
    auto* aggregate = dn2cpp_require_aggregate(ex);
    auto* a = aggregate->innerExceptions;
    if (a == nullptr)
    {
        // A parameterless `new AggregateException()` stores no array, but real .NET's
        // InnerExceptions is an EMPTY collection there, never null — and the
        // ReadOnlyCollection ctor wrapping it rejects a null list. Hand back a real
        // zero-length Exception[] so the empty case reads .Count == 0 like .NET.
        a = dn2cpp_newarr_ref_t(0, arrTi);
        dn2cpp_gc_store_ref(
            &aggregate->innerExceptions, a);
        return a;
    }
    if (arrTi != nullptr)
        a->type = arrTi;
    return a;
}

Dn2CppObject* dn2cpp_aggregate_exception_flatten(Dn2CppObject* ex)
{
    auto* aggregate = dn2cpp_require_aggregate(ex);
    std::vector<Dn2CppObject*> flattened;
    std::vector<Dn2CppAggregateExceptionObject*> pending{aggregate};
    // Aggregate nesting is breadth-first; repeated exception references remain repeated.
    for (size_t next = 0; next < pending.size(); next++)
    {
        auto* inner = pending[next]->innerExceptions;
        if (inner == nullptr)
            continue;
        for (int32_t i = 0; i < inner->length; i++)
        {
            auto* current = inner->data[i];
            if (current == nullptr)
                continue;
            if (dn2cpp_is_aggregate_exception_type(current->type))
                pending.push_back(reinterpret_cast<Dn2CppAggregateExceptionObject*>(current));
            else
                flattened.push_back(current);
        }
    }
    auto* result = dn2cpp_newarr_ref_t(dn2cpp_string_checked_length(static_cast<int64_t>(flattened.size())),
        aggregate->innerExceptions != nullptr ? aggregate->innerExceptions->type : nullptr);
    for (size_t i = 0; i < flattened.size(); i++)
        dn2cpp_gc_store_ref(&result->data[i], flattened[i]);
    // Exact aggregates use base.Message (including its null fallback).
    // Subclasses retain virtual Message.
    auto* message = ex->type == &dn2cpp_aggregate_exception_type
        ? dn2cpp_exception_message_stored(ex) : dn2cpp_exception_message(ex);
    Dn2CppObject* e = dn2cpp_exception_new(&dn2cpp_aggregate_exception_type, nullptr, nullptr);
    dn2cpp_aggregate_exception_adopt(e, result, message);
    return e;
}

[[noreturn]] void dn2cpp_throw_argument_sr(const Dn2CppTypeInfo* ti, const char* key,
    const char* paramName, Dn2CppString* const* args, int32_t argc, uint32_t hresult)
{
    Dn2CppString* message = dn2cpp_sr_message(key, args, argc);
    dn2cpp_raise_argument_named(ti, message, paramName, nullptr, nullptr, hresult);
}

[[noreturn]] void dn2cpp_throw_invalid_enum_value(int32_t value, const char* enumName,
    const char* paramName)
{
    Dn2CppString* args[2] = { dn2cpp_format_int(value, 4, nullptr),
        dn2cpp_string_from_utf8(enumName, static_cast<int32_t>(std::strlen(enumName))) };
    dn2cpp_throw_argument_sr(&dn2cpp_argument_exception_type, DN2CPP_SR_INVALID_ENUM_VALUE,
        paramName, args, 2);
}

[[noreturn]] void dn2cpp_throw_min_max(Dn2CppString* min, Dn2CppString* max)
{
    dn2cpp_throw_sr2(&dn2cpp_argument_exception_type, DN2CPP_SR_MIN_MAX_VALUE, min, max);
}

[[noreturn]] void dn2cpp_throw_min_max_int(int64_t min, int64_t max, int32_t byteWidth)
{
    Dn2CppString* minText = dn2cpp_format_int(min, byteWidth, nullptr);
    Dn2CppString* maxText = dn2cpp_format_int(max, byteWidth, nullptr);
    DN2CPP_WEB_GC_LIVENESS(minText);
    dn2cpp_throw_min_max(minText, maxText);
}

[[noreturn]] void dn2cpp_throw_min_max_uint(uint64_t min, uint64_t max, int32_t byteWidth)
{
    Dn2CppString* minText = dn2cpp_format_uint(min, byteWidth, nullptr);
    Dn2CppString* maxText = dn2cpp_format_uint(max, byteWidth, nullptr);
    DN2CPP_WEB_GC_LIVENESS(minText);
    dn2cpp_throw_min_max(minText, maxText);
}

[[noreturn]] void dn2cpp_throw_min_max_r8(double min, double max)
{
    Dn2CppString* minText = dn2cpp_double_to_string(min);
    Dn2CppString* maxText = dn2cpp_double_to_string(max);
    DN2CPP_WEB_GC_LIVENESS(minText);
    dn2cpp_throw_min_max(minText, maxText);
}

[[noreturn]] void dn2cpp_throw_min_max_r4(float min, float max)
{
    Dn2CppString* minText = dn2cpp_float_to_string(min);
    Dn2CppString* maxText = dn2cpp_float_to_string(max);
    DN2CPP_WEB_GC_LIVENESS(minText);
    dn2cpp_throw_min_max(minText, maxText);
}


[[noreturn]] void dn2cpp_throw_argument_out_of_range_actual_sr1(const char* key,
    Dn2CppString* arg, const char* paramName, Dn2CppObject* actual, Dn2CppString* actualText)
{
    Dn2CppString* args[] = { arg };
    Dn2CppString* sentence = dn2cpp_sr_message(key, args, 1);
    DN2CPP_WEB_GC_LIVENESS(actual);
    DN2CPP_WEB_GC_LIVENESS(actualText);
    std::string text = dn2cpp_sr_arg(actualText);
    dn2cpp_raise_argument_named(&dn2cpp_argument_out_of_range_exception_type, sentence,
        paramName, actual, &text);
}
