// dn2cpp_system_array.cpp — System.Array (and Span) sort/reverse intrinsics.
//
// The transpiler intercepts Array.Sort / Array.Reverse and the Span<T> sort
// overloads, binding them to these std::sort / std::stable_sort / std::swap based
// routines with the BCL's typed comparers (i4/i8/r8/ref/string-ordinal), plus the
// non-generic Array surface (GetValue/SetValue/CreateInstance).
#include "dn2cpp_core.h"

#include <cstdint>
#include <cstdio>
#include <cstring>
#include <new>
#include <algorithm>
#include <mutex> // fabricated array type-info interning (Array.CreateInstance)
#include <string>
#include <vector>

// ---- Array.Sort / Array.Reverse ----

namespace {
// Records `storage` around moves of its references by plain stores, on every way out. The
// record ahead of the first store is for a mark that ends among them: its last phase rescans
// only what is recorded by then. The one after the last store is for a mark that has used up
// the first and scanned the storage half way. Any address in a block stands for all of it.
struct Dn2CppRefMoveScope
{
    explicit Dn2CppRefMoveScope(void* p) : storage(p)
    {
        dn2cpp_gc_write_barrier_if_heap(storage);
        // Order initialization before a permutation of the existing references.
        std::atomic_thread_fence(std::memory_order_release);
    }
    ~Dn2CppRefMoveScope() { dn2cpp_gc_write_barrier_if_heap(storage); }
    Dn2CppRefMoveScope(const Dn2CppRefMoveScope&) = delete;
    Dn2CppRefMoveScope& operator=(const Dn2CppRefMoveScope&) = delete;
    void* const storage;
};
} // namespace

// Match the default string comparer: null sorts first, including before "".
static inline bool dn2cpp_string_less(Dn2CppObject* x, Dn2CppObject* y)
{
    return dn2cpp_str_compare(reinterpret_cast<Dn2CppString*>(x),
                              reinterpret_cast<Dn2CppString*>(y), 4 /* Ordinal */) < 0;
}

void dn2cpp_array_reverse_i4(Dn2CppArrayI4* a, int32_t start, int32_t count)
{
    for (int32_t i = start, j = start + count - 1; i < j; i++, j--)
        std::swap(a->data[i], a->data[j]);
}

void dn2cpp_array_reverse_ref(Dn2CppArrayRef* a, int32_t start, int32_t count)
{
    Dn2CppRefMoveScope moved(a);
    for (int32_t i = start, j = start + count - 1; i < j; i++, j--)
        std::swap(a->data[i], a->data[j]);
}

template <bool ScanScratch>
static void dn2cpp_reverse_elements(char* base, int32_t es, int32_t count)
{
    if (count < 2)
        return;
    if (ScanScratch && es == static_cast<int32_t>(sizeof(void*)))
    {
        // Not std::reverse: a vectorized one holds elements in registers alone, and the scan
        // of a stopped thread does not read every vector register.
        void** words = reinterpret_cast<void**>(base);
        for (int32_t i = 0, j = count - 1; i < j; i++, j--)
            std::swap(words[i], words[j]);
        return;
    }
    // Reverse whole elements at a time where a typed view is sound. Array data always is
    // aligned to `es`; a span of 8-byte structs on a 32-bit target need not be.
    switch (reinterpret_cast<uintptr_t>(base) % static_cast<uintptr_t>(es) == 0 ? es : 0)
    {
        case 1: std::reverse(reinterpret_cast<uint8_t*>(base),  reinterpret_cast<uint8_t*>(base)  + count); return;
        case 2: std::reverse(reinterpret_cast<uint16_t*>(base), reinterpret_cast<uint16_t*>(base) + count); return;
        case 4: std::reverse(reinterpret_cast<uint32_t*>(base), reinterpret_cast<uint32_t*>(base) + count); return;
        case 8: std::reverse(reinterpret_cast<uint64_t*>(base), reinterpret_cast<uint64_t*>(base) + count); return;
        default: break;
    }
    const size_t bytes = static_cast<size_t>(es);
    alignas(void*) char stackTmp[64]; // the stack scan reads aligned words only
    const bool heapScratch = bytes > sizeof(stackTmp);
    char* tmp = stackTmp;
    if (heapScratch)
    {
        // Scratch that can hold references must stay visible until they are published.
        if constexpr (ScanScratch)
            tmp = static_cast<char*>(dn2cpp_alloc_pinned(bytes));
        else
            tmp = static_cast<char*>(dn2cpp_native_alloc(bytes));
    }
    for (int32_t i = 0, j = count - 1; i < j; i++, j--)
    {
        char* pi = base + static_cast<size_t>(i) * bytes;
        char* pj = base + static_cast<size_t>(j) * bytes;
        if (ScanScratch && heapScratch)
        {
            dn2cpp_gc_memmove_refs(tmp, pi, bytes);
            dn2cpp_gc_memmove_refs(pi, pj, bytes);
            dn2cpp_gc_memmove_refs(pj, tmp, bytes);
        }
        else
        {
            std::memcpy(tmp, pi, bytes);
            std::memcpy(pi, pj, bytes);
            std::memcpy(pj, tmp, bytes);
        }
    }
    if (heapScratch)
    {
        if constexpr (ScanScratch)
            dn2cpp_free_pinned(tmp);
        else
            dn2cpp_native_free(tmp);
    }
}

void dn2cpp_span_reverse_n(void* p, int32_t n, int32_t elemSize)
{
    Dn2CppRefMoveScope moved(p);
#ifdef DN2CPP_USE_BOEHM_GC
    dn2cpp_reverse_elements<true>(static_cast<char*>(p), elemSize, n);
#else
    dn2cpp_reverse_elements<false>(static_cast<char*>(p), elemSize, n);
#endif
}

void dn2cpp_array_reverse_n(Dn2CppArrayN* a, int32_t start, int32_t count)
{
    dn2cpp_span_reverse_n(a->data + static_cast<size_t>(start) * static_cast<size_t>(a->elemSize),
                          count, a->elemSize);
}

void dn2cpp_array_reverse_n_no_refs(Dn2CppArrayN* a, int32_t start, int32_t count)
{
    dn2cpp_reverse_elements<false>(
        a->data + static_cast<size_t>(start) * static_cast<size_t>(a->elemSize), a->elemSize, count);
}

void dn2cpp_array_sort_i4(Dn2CppArrayI4* a, int32_t start, int32_t count)
{
    std::sort(a->data + start, a->data + start + count);
}

void dn2cpp_array_sort_i8(Dn2CppArrayN* a, int32_t start, int32_t count)
{
    auto* d = reinterpret_cast<int64_t*>(a->data);
    std::sort(d + start, d + start + count);
}

// Double.CompareTo's total order: NaN below every number (including -inf) and equal to
// itself, +0.0 and -0.0 equal. A raw `<` predicate is not a strict weak ordering — NaN
// compares false both ways — so std::sort over an array holding one would be undefined
// behavior. Matches the order the transpiler inlines (MethodCompiler.TryCompareLValue).
template <typename F>
static inline bool dn2cpp_float_less(F x, F y)
{
    if (x < y)
        return true;
    if (y < x || x == y)
        return false;
    return x != x && y == y; // x is NaN and y is not: NaN sorts first
}

void dn2cpp_array_sort_r8(Dn2CppArrayN* a, int32_t start, int32_t count)
{
    auto* d = reinterpret_cast<double*>(a->data);
    std::sort(d + start, d + start + count, dn2cpp_float_less<double>);
}

void dn2cpp_array_sort_str(Dn2CppArrayRef* a, int32_t start, int32_t count)
{
    dn2cpp_span_sort_str(a->data + start, count);
}

// Comparer-driven sort: order `count` elements from `start` by a managed
// IComparer<T>.Compare, reached through `cmp(ctx, x, y)` (the transpiler emits a
// captureless thunk that does the interface dispatch; `ctx` is the comparer). A
// stable sort gives deterministic equal-key order (.NET's Sort is unspecified for
// equal keys). The caller routes a null comparer to the natural-order helpers above.
void dn2cpp_array_sort_cmp_i4(Dn2CppArrayI4* a, int32_t start, int32_t count, void* ctx, int32_t (*cmp)(void*, int32_t, int32_t))
{
    std::stable_sort(a->data + start, a->data + start + count,
        [=](int32_t x, int32_t y) { return cmp(ctx, x, y) < 0; });
}

void dn2cpp_array_sort_cmp_i8(Dn2CppArrayN* a, int32_t start, int32_t count, void* ctx, int32_t (*cmp)(void*, int64_t, int64_t))
{
    auto* d = reinterpret_cast<int64_t*>(a->data);
    std::stable_sort(d + start, d + start + count,
        [=](int64_t x, int64_t y) { return cmp(ctx, x, y) < 0; });
}

void dn2cpp_array_sort_cmp_r8(Dn2CppArrayN* a, int32_t start, int32_t count, void* ctx, int32_t (*cmp)(void*, double, double))
{
    auto* d = reinterpret_cast<double*>(a->data);
    std::stable_sort(d + start, d + start + count,
        [=](double x, double y) { return cmp(ctx, x, y) < 0; });
}

// Reference elements + managed comparer need a hand-written merge sort:
// std::stable_sort spills runs into an operator-new buffer the collector never scans,
// and the comparer is arbitrary managed code that may allocate — a collection then
// would reclaim elements whose only reference sits in the spill. Bottom-up merge
// through GC-visible scratch instead; both ping-pong buffers are scanned memory and
// the full element set is in `src` during every pass. A stable sort's result is
// unique, so the order matches std::stable_sort exactly.
static void dn2cpp_stable_sort_ref(Dn2CppObject** p, int32_t n, void* ctx,
    int32_t (*cmp)(void*, Dn2CppObject*, Dn2CppObject*))
{
    if (n < 2)
        return;
    auto** scratch = static_cast<Dn2CppObject**>(
        dn2cpp_alloc(sizeof(Dn2CppObject*) * static_cast<size_t>(n)));
    Dn2CppRefMoveScope moved(p);
    Dn2CppObject** src = p;
    Dn2CppObject** dst = scratch;
    for (int32_t width = 1; width < n; width *= 2)
    {
        for (int32_t lo = 0; lo < n; lo += 2 * width)
        {
            int32_t mid = lo + width < n ? lo + width : n;
            int32_t hi = lo + 2 * width < n ? lo + 2 * width : n;
            int32_t i = lo, j = mid, k = lo;
            while (i < mid && j < hi)
            {
                int32_t s = cmp(ctx, src[j], src[i]) < 0 ? j++ : i++; // ties take the left run => stable
                // Managed comparison can initialize more objects before the next moves.
                std::atomic_thread_fence(std::memory_order_release);
                dst[k++] = src[s];
            }
            while (i < mid)
                dst[k++] = src[i++];
            while (j < hi)
                dst[k++] = src[j++];
        }
        Dn2CppObject** t = src;
        src = dst;
        dst = t;
    }
    if (src != p)
        std::memcpy(p, src, sizeof(Dn2CppObject*) * static_cast<size_t>(n));
}

void dn2cpp_array_sort_cmp_ref(Dn2CppArrayRef* a, int32_t start, int32_t count, void* ctx, int32_t (*cmp)(void*, Dn2CppObject*, Dn2CppObject*))
{
    dn2cpp_stable_sort_ref(a->data + start, count, ctx, cmp);
}

// The boxed three-way an object-element sort/search compares with: an explicit
// System.Collections.IComparer.Compare dispatched through the interface the caller names, else
// (including a null comparer — that IS Comparer.Default) dn2cpp_object_compare. `cmp(a,b) < 0`
// means a sorts before b, the convention dn2cpp_array_sort_cmp_ref expects.
namespace {
struct Dn2CppBoxedOrderCtx
{
    const Dn2CppTypeInfo* icomparable_ti;
    Dn2CppObject* comparer;
    const Dn2CppTypeInfo* icomparer_ti;
    int32_t comparer_slot;
};
int32_t dn2cpp_boxed_order(void* ctxp, Dn2CppObject* a, Dn2CppObject* b)
{
    auto* c = static_cast<Dn2CppBoxedOrderCtx*>(ctxp);
    if (c->comparer != nullptr)
    {
        const void** slots = dn2cpp_resolve_interface(c->comparer->type, c->icomparer_ti);
        return (reinterpret_cast<int32_t (*)(Dn2CppObject*, Dn2CppObject*, Dn2CppObject*)>(
                    const_cast<void*>(slots[c->comparer_slot])))(c->comparer, a, b);
    }
    return dn2cpp_object_compare(a, b, c->icomparable_ti);
}
} // namespace

static Dn2CppObject* (*dn2cpp_array_default_comparer_getter)() = nullptr;

void dn2cpp_array_set_default_comparer_getter(Dn2CppObject* (*getter)())
{
    dn2cpp_array_default_comparer_getter = getter;
}

bool dn2cpp_array_is_default_comparer(Dn2CppObject* comparer)
{
    return comparer == nullptr || (dn2cpp_array_default_comparer_getter != nullptr
        && comparer == dn2cpp_array_default_comparer_getter());
}

void dn2cpp_array_sort_object(Dn2CppObject* arr, int32_t index, int32_t length,
                              const Dn2CppTypeInfo* icomparable_ti, Dn2CppObject* comparer,
                              const Dn2CppTypeInfo* icomparer_ti, int32_t comparer_slot)
{
    if (arr == nullptr)
        dn2cpp_throw_argument_null_param("keys");
    dn2cpp_array_require_rank1(arr);
    int64_t offset = static_cast<int64_t>(index) - dn2cpp_array_get_lower_bound_dyn(arr, 0);
    if (offset < 0)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_NEED_NON_NEG_NUM, "index");
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_NEED_NON_NEG_NUM, "length");
    // The BCL range check wraps in Int32; element access still uses wide coordinates.
    if (static_cast<int32_t>(static_cast<uint32_t>(dn2cpp_array_length_dyn(arr))
        - static_cast<uint32_t>(offset)) < length)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_INVALID_OFF_LEN);
    if (length <= 1)
        return;
    const auto* elem = arr->type->elementType;
    if (dn2cpp_array_is_default_comparer(comparer) && elem != nullptr
        && (elem->flags & (DN2CPP_TF_PRIMITIVE | DN2CPP_TF_ENUM)) != 0)
    {
        if (static_cast<uint32_t>(offset) > static_cast<uint32_t>(dn2cpp_array_length_dyn(arr))
            || static_cast<uint32_t>(length) > static_cast<uint32_t>(dn2cpp_array_length_dyn(arr)) - static_cast<uint32_t>(offset))
            dn2cpp_throw_argument_out_of_range();
    }
    else if (index >= static_cast<int32_t>(static_cast<uint32_t>(index) + static_cast<uint32_t>(length) - 1u))
        return;
    // A wrapped nonexistent start must fault before allocating the boxed window.
    if (offset >= dn2cpp_array_length_dyn(arr))
    {
        try
        {
            dn2cpp_array_get_value(arr, static_cast<int64_t>(index));
        }
        catch (Dn2CppException& e)
        {
            dn2cpp_throw_sort_failed(e.obj, comparer, "System.Collections.Comparer");
        }
    }
    // Box the [index, index+length) window into a managed (GC-scanned) ref buffer, so the boxes
    // survive a collection a comparison may trigger; buf itself is stack-rooted here. Sort the
    // buffer with the proven ref primitive, then write the permutation back — dn2cpp_array_set_value
    // applies real .NET's SetValue coercion (unbox to the element's stored rep, widening/exactness).
    Dn2CppArrayRef* buf = dn2cpp_newarr_ref(length);
    Dn2CppBoxedOrderCtx ctx{ icomparable_ti, comparer, icomparer_ti, comparer_slot };
    try
    {
        // Element access shares Sort's BadComparer exception boundary with comparisons.
        for (int32_t i = 0; i < length; i++)
            dn2cpp_gc_store_ref(&buf->data[i], dn2cpp_array_get_value(arr, static_cast<int64_t>(index) + i));
        dn2cpp_array_sort_cmp_ref(buf, 0, length, &ctx, &dn2cpp_boxed_order);
    }
    catch (Dn2CppException& e)
    {
        // A null comparer is Comparer.Default, which the message names.
        dn2cpp_throw_sort_failed(e.obj, comparer, "System.Collections.Comparer");
    }
    for (int32_t i = 0; i < length; i++)
        dn2cpp_array_set_value(arr, buf->data[i], static_cast<int64_t>(index) + i);
}

// Element-sized elements (struct / long / double / short / 64-bit enum …) + a managed
// comparer. Elements move as opaque byte blocks and reach the comparer by ADDRESS — a
// struct of arbitrary width has no uniform by-value C signature — so this one routine
// serves every element type the i4/ref reps do not.
//
// Same GC constraint as dn2cpp_stable_sort_ref, and stricter: an element may *contain*
// managed references, so the scratch must be GC-visible rather than operator-new.
static void dn2cpp_stable_sort_n(char* base, int32_t n, size_t es, void* ctx,
    int32_t (*cmp)(void*, const void*, const void*))
{
    if (n < 2)
        return;
    char* scratch = static_cast<char*>(dn2cpp_alloc(es * static_cast<size_t>(n)));
    Dn2CppRefMoveScope moved(base);
    char* src = base;
    char* dst = scratch;
    for (int32_t width = 1; width < n; width *= 2)
    {
        for (int32_t lo = 0; lo < n; lo += 2 * width)
        {
            int32_t mid = lo + width < n ? lo + width : n;
            int32_t hi = lo + 2 * width < n ? lo + 2 * width : n;
            int32_t i = lo, j = mid, k = lo;
            while (i < mid && j < hi)
            {
                // Ties take the left run => stable.
                int32_t s = cmp(ctx, src + static_cast<size_t>(j) * es,
                                     src + static_cast<size_t>(i) * es) < 0 ? j++ : i++;
                dn2cpp_memmove_release(dst + static_cast<size_t>(k++) * es, src + static_cast<size_t>(s) * es, es);
            }
            while (i < mid)
                std::memcpy(dst + static_cast<size_t>(k++) * es, src + static_cast<size_t>(i++) * es, es);
            while (j < hi)
                std::memcpy(dst + static_cast<size_t>(k++) * es, src + static_cast<size_t>(j++) * es, es);
        }
        char* t = src;
        src = dst;
        dst = t;
    }
    if (src != base)
        std::memcpy(base, src, es * static_cast<size_t>(n));
}

void dn2cpp_array_sort_cmp_n(Dn2CppArrayN* a, int32_t start, int32_t count, void* ctx,
                             int32_t (*cmp)(void*, const void*, const void*))
{
    size_t es = static_cast<size_t>(a->elemSize);
    dn2cpp_stable_sort_n(a->data + static_cast<size_t>(start) * es, count, es, ctx, cmp);
}

void dn2cpp_span_sort_cmp_n(void* p, int32_t n, int32_t elemSize, void* ctx,
                            int32_t (*cmp)(void*, const void*, const void*))
{
    dn2cpp_stable_sort_n(static_cast<char*>(p), n, static_cast<size_t>(elemSize), ctx, cmp);
}

// The parallel key+value sort: Array.Sort<TKey,TValue>(TKey[] keys, TValue[] items[, cmp])
// and MemoryExtensions.Sort<TKey,TValue>(Span keys, Span items[, cmp]). `keys`/`items` are
// the two element buffers (an array's data, a span's f__reference) with the strides their
// reps pack at; `items` may be null (a bare key sort — .NET allows it). Keys reach the
// comparison by address, so one routine serves every key rep.
//
// Sort an index permutation by key, then permute both buffers through scratch. The index
// vector holds no managed reference, so the comparer may allocate and collect while every
// element is still in its original slot; the permute phase runs no managed code. The
// scratch is dn2cpp_alloc, not std::vector: an operator-new buffer is invisible to the
// collector, and a reference living only there — even across a memcpy — is a hole.
//
// stable_sort keeps a deterministic equal-key order (.NET's introsort promises none).
void dn2cpp_sort_pair(void* keys, int32_t keyStride, void* items, int32_t itemStride,
                      int32_t start, int32_t count, void* ctx,
                      int32_t (*cmp)(void*, const void*, const void*))
{
    if (count < 2)
        return;
    size_t ks = static_cast<size_t>(keyStride);
    size_t vs = static_cast<size_t>(itemStride);
    char* k = static_cast<char*>(keys) + static_cast<size_t>(start) * ks;
    char* v = items != nullptr
        ? static_cast<char*>(items) + static_cast<size_t>(start) * vs
        : nullptr;

    std::vector<int32_t> idx(static_cast<size_t>(count));
    for (int32_t i = 0; i < count; i++)
        idx[static_cast<size_t>(i)] = i;
    std::stable_sort(idx.begin(), idx.end(), [=](int32_t a, int32_t b) {
        return cmp(ctx, k + static_cast<size_t>(a) * ks, k + static_cast<size_t>(b) * ks) < 0;
    });

    char* kbuf = static_cast<char*>(dn2cpp_alloc(ks * static_cast<size_t>(count)));
    char* vbuf = v != nullptr
        ? static_cast<char*>(dn2cpp_alloc(vs * static_cast<size_t>(count)))
        : nullptr;
    for (int32_t i = 0; i < count; i++)
    {
        size_t src = static_cast<size_t>(idx[static_cast<size_t>(i)]);
        std::memcpy(kbuf + static_cast<size_t>(i) * ks, k + src * ks, ks);
        if (v != nullptr)
            std::memcpy(vbuf + static_cast<size_t>(i) * vs, v + src * vs, vs);
    }
    Dn2CppRefMoveScope movedKeys(k), movedItems(v);
    std::memcpy(k, kbuf, ks * static_cast<size_t>(count));
    if (v != nullptr)
        std::memcpy(v, vbuf, vs * static_cast<size_t>(count));
}

// span.Sort: same algorithms over a raw element pointer + length (the span's
// f__reference/f__length). Natural order, then comparer-driven (stable, deterministic
// equal-key order like the array path).
void dn2cpp_span_sort_i4(int32_t* p, int32_t n) { std::sort(p, p + n); }
void dn2cpp_span_sort_i8(int64_t* p, int32_t n) { std::sort(p, p + n); }
void dn2cpp_span_sort_r8(double* p, int32_t n) { std::sort(p, p + n, dn2cpp_float_less<double>); }

void dn2cpp_span_sort_str(Dn2CppObject** p, int32_t n)
{
    Dn2CppRefMoveScope moved(p);
    std::sort(p, p + n, dn2cpp_string_less);
}

void dn2cpp_span_sort_cmp_i4(int32_t* p, int32_t n, void* ctx, int32_t (*cmp)(void*, int32_t, int32_t))
{
    std::stable_sort(p, p + n, [=](int32_t x, int32_t y) { return cmp(ctx, x, y) < 0; });
}

void dn2cpp_span_sort_cmp_i8(int64_t* p, int32_t n, void* ctx, int32_t (*cmp)(void*, int64_t, int64_t))
{
    std::stable_sort(p, p + n, [=](int64_t x, int64_t y) { return cmp(ctx, x, y) < 0; });
}

void dn2cpp_span_sort_cmp_r8(double* p, int32_t n, void* ctx, int32_t (*cmp)(void*, double, double))
{
    std::stable_sort(p, p + n, [=](double x, double y) { return cmp(ctx, x, y) < 0; });
}

void dn2cpp_span_sort_cmp_ref(Dn2CppObject** p, int32_t n, void* ctx, int32_t (*cmp)(void*, Dn2CppObject*, Dn2CppObject*))
{
    dn2cpp_stable_sort_ref(p, n, ctx, cmp);
}

// The span key+value overload (MemoryExtensions.Sort<TKey,TValue>) is dn2cpp_sort_pair,
// shared with Array.Sort<TKey,TValue> — see above.

// ---- non-generic System.Array surface (GetValue/SetValue/CreateInstance) ----
// Element slots are read/written through the boxed-value conversion cores that live in
// the reflection unit beside the Activator argument binder (dn2cpp_array_box_element /
// dn2cpp_array_store_boxed / dn2cpp_prim_code / dn2cpp_prim_storage_width, declared in
// dn2cpp_core.h).

// A uniform runtime view over any array object: the element identity + packed
// storage, for SZ arrays of every rep (ref / packed-int32 / element-sized) and
// MD arrays, including rank-one non-SZ arrays. Faults loud on an object
// without array identity rather than guessing at its element type.
struct Dn2CppArrayViewRT
{
    const Dn2CppTypeInfo* elem;
    bool elemIsRef;
    int32_t rank;
    int32_t elemSize;
    char* data;
    Dn2CppMDArray* md; // non-null -> MD layout (lengths per dimension)
    int32_t length;    // total element count
};

static void dn2cpp_array_view_rt(Dn2CppObject* a, Dn2CppArrayViewRT* v)
{
    if (a == nullptr)
        dn2cpp_throw_null_reference();
    const Dn2CppTypeInfo* t = a->type;
    if (t == nullptr || (t->flags & DN2CPP_TF_ARRAY) == 0 || t->elementType == nullptr)
        dn2cpp_throw_platform_not_supported(
            "this array carries no element identity in this image (reflection over it is not supported)");
    const Dn2CppTypeInfo* el = t->elementType;
    v->elem = el;
    v->elemIsRef = dn2cpp_array_element_is_reference(el);
    if (dn2cpp_is_md_array(t))
    {
        auto* md = reinterpret_cast<Dn2CppMDArray*>(a);
        v->rank = md->rank;
        v->elemSize = md->elemSize;
        v->data = md->data;
        v->md = md;
        v->length = dn2cpp_md_total_length(md);
        return;
    }
    v->rank = 1;
    v->md = nullptr;
    if (v->elemIsRef)
    {
        auto* arr = reinterpret_cast<Dn2CppArrayRef*>(a);
        v->elemSize = static_cast<int32_t>(sizeof(Dn2CppObject*));
        v->data = reinterpret_cast<char*>(&arr->data[0]);
        v->length = arr->length;
        return;
    }
    const auto* storage = (el->flags & DN2CPP_TF_ENUM) != 0 ? dn2cpp_enum_storage_type(el) : el;
    bool isI4 = storage == &dn2cpp_int32_type || storage == &dn2cpp_uint32_type;
    if (isI4)
    {
        auto* arr = reinterpret_cast<Dn2CppArrayI4*>(a);
        v->elemSize = 4;
        v->data = reinterpret_cast<char*>(&arr->data[0]);
        v->length = arr->length;
        return;
    }
    auto* arr = reinterpret_cast<Dn2CppArrayN*>(a);
    v->elemSize = arr->elemSize;
    v->data = &arr->data[0];
    v->length = arr->length;
}

// The flattened element slot for the (object, int/long index) forms. Real .NET:
// an index beyond the 2 GB model is ArgumentOutOfRange naming `index` (checked
// before the rank), a multi-dimensional receiver ArgumentException ("Array was
// not a one-dimensional array."), an out-of-bounds index IndexOutOfRangeException.
static void* dn2cpp_array_slot_linear(const Dn2CppArrayViewRT* v, int64_t index)
{
    if (index > INT32_MAX || index < INT32_MIN)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_HUGE_ARRAY_NOT_SUPPORTED, "index");
    if (v->rank != 1)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_NEED_1D_ARRAY);
    int64_t offset = index - (v->md != nullptr ? v->md->lowerBounds[0] : 0);
    if (offset < 0 || offset >= v->length)
        dn2cpp_throw_index_out_of_range();
    return v->data + static_cast<size_t>(offset) * static_cast<size_t>(v->elemSize);
}

// The element slot for the indices-array forms. Real .NET: null indices throw
// ArgumentNullException, a rank mismatch ArgumentException, any index beyond the
// 2 GB model ArgumentOutOfRange naming `index` before any bounds check, and an
// out-of-bounds index IndexOutOfRangeException.
static void* dn2cpp_array_slot_indices(const Dn2CppArrayViewRT* v, const int64_t* idx, int32_t n)
{
    if (n != v->rank)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANK_INDICES);
    for (int32_t d = 0; d < n; d++)
        if (idx[d] > INT32_MAX || idx[d] < INT32_MIN)
            dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_HUGE_ARRAY_NOT_SUPPORTED, "index");
    int64_t flat = 0;
    for (int32_t d = 0; d < n; d++)
    {
        int64_t len = v->md != nullptr ? v->md->lengths[d] : v->length;
        int64_t lo = v->md != nullptr ? v->md->lowerBounds[d] : 0;
        int64_t i = idx[d] - lo;
        if (i < 0 || i >= len)
            dn2cpp_throw_index_out_of_range();
        flat = flat * len + i;
    }
    return v->data + static_cast<size_t>(flat) * static_cast<size_t>(v->elemSize);
}

Dn2CppObject* dn2cpp_array_get_value(Dn2CppObject* a, int64_t index)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    return dn2cpp_array_box_element(v.elem, dn2cpp_array_slot_linear(&v, index), v.elemSize, v.elemIsRef, v.md != nullptr);
}

void dn2cpp_array_set_value(Dn2CppObject* a, Dn2CppObject* value, int64_t index)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    dn2cpp_array_store_boxed(value, v.elem, dn2cpp_array_slot_linear(&v, index),
                             v.elemSize, v.elemIsRef, v.md != nullptr);
}

// The indices copied out of the managed int[]/long[] argument (null ->
// ArgumentNullException). No array has more than 32 dimensions, so a longer
// indices array is the rank mismatch .NET reports.
static int32_t dn2cpp_array_copy_indices(Dn2CppObject* indices, int32_t isLong, int64_t* out)
{
    if (indices == nullptr)
        dn2cpp_throw_argument_null_param("indices");
    int32_t n;
    if (isLong != 0)
    {
        auto* arr = reinterpret_cast<Dn2CppArrayN*>(indices);
        n = arr->length;
        if (n > 32)
            dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANK_INDICES);
        for (int32_t i = 0; i < n; i++)
            std::memcpy(&out[i], arr->data + static_cast<size_t>(i) * 8, 8);
    }
    else
    {
        auto* arr = reinterpret_cast<Dn2CppArrayI4*>(indices);
        n = arr->length;
        if (n > 32)
            dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANK_INDICES);
        for (int32_t i = 0; i < n; i++)
            out[i] = arr->data[i];
    }
    return n;
}

Dn2CppObject* dn2cpp_array_get_value_indices(Dn2CppObject* a, Dn2CppObject* indices, int32_t isLong)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    int64_t idx[32];
    int32_t n = dn2cpp_array_copy_indices(indices, isLong, idx);
    return dn2cpp_array_box_element(v.elem, dn2cpp_array_slot_indices(&v, idx, n), v.elemSize, v.elemIsRef, v.md != nullptr);
}

void dn2cpp_array_set_value_indices(Dn2CppObject* a, Dn2CppObject* value, Dn2CppObject* indices, int32_t isLong)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    int64_t idx[32];
    int32_t n = dn2cpp_array_copy_indices(indices, isLong, idx);
    dn2cpp_array_store_boxed(value, v.elem, dn2cpp_array_slot_indices(&v, idx, n),
                             v.elemSize, v.elemIsRef, v.md != nullptr);
}

// The fixed-arity GetValue(int, int[, int]) / SetValue(object, int, int[, int])
// forms, lowered with an inline index pack. Each form takes one rank, which .NET
// checks first and names in its sentence.
static void dn2cpp_array_require_fixed_rank(const Dn2CppArrayViewRT* v, int32_t n)
{
    if (v->rank != n)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type,
            n == 2 ? DN2CPP_SR_NEED_2D_ARRAY : DN2CPP_SR_NEED_3D_ARRAY);
}

Dn2CppObject* dn2cpp_array_get_value_fixed(Dn2CppObject* a, const int32_t* idx, int32_t n)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    dn2cpp_array_require_fixed_rank(&v, n);
    int64_t idx64[3];
    for (int32_t i = 0; i < n; i++)
        idx64[i] = idx[i];
    return dn2cpp_array_box_element(v.elem, dn2cpp_array_slot_indices(&v, idx64, n), v.elemSize, v.elemIsRef, v.md != nullptr);
}

void dn2cpp_array_set_value_fixed(Dn2CppObject* a, Dn2CppObject* value, const int32_t* idx, int32_t n)
{
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    dn2cpp_array_require_fixed_rank(&v, n);
    int64_t idx64[3];
    for (int32_t i = 0; i < n; i++)
        idx64[i] = idx[i];
    dn2cpp_array_store_boxed(value, v.elem, dn2cpp_array_slot_indices(&v, idx64, n),
                             v.elemSize, v.elemIsRef, v.md != nullptr);
}

// Runtime-dispatched array shape queries, for receivers whose static type
// degraded to System.Array/object (the emitter keeps the fast inline forms for
// statically-typed receivers). An MD array is recognized by its type-info's
// arrayRank; a bad dimension throws IndexOutOfRangeException like real .NET.
static Dn2CppMDArray* dn2cpp_array_as_md(Dn2CppObject* a)
{
    if (a == nullptr)
        dn2cpp_throw_null_reference();
    const Dn2CppTypeInfo* t = a->type;
    if (dn2cpp_is_md_array(t))
        return reinterpret_cast<Dn2CppMDArray*>(a);
    return nullptr;
}

int32_t dn2cpp_array_rank_dyn(Dn2CppObject* a)
{
    Dn2CppMDArray* md = dn2cpp_array_as_md(a);
    return md != nullptr ? md->rank : 1;
}

int32_t dn2cpp_array_length_dyn(Dn2CppObject* a)
{
    Dn2CppMDArray* md = dn2cpp_array_as_md(a);
    return md != nullptr ? dn2cpp_md_total_length(md)
                         : reinterpret_cast<Dn2CppArray*>(a)->length;
}

int32_t dn2cpp_array_get_length_dyn(Dn2CppObject* a, int32_t dim)
{
    Dn2CppMDArray* md = dn2cpp_array_as_md(a);
    if (md != nullptr)
    {
        if (dim < 0 || dim >= md->rank)
            dn2cpp_throw_index_out_of_range();
        return md->lengths[dim];
    }
    if (dim != 0)
        dn2cpp_throw_index_out_of_range();
    return reinterpret_cast<Dn2CppArray*>(a)->length;
}

int32_t dn2cpp_array_get_lower_bound_dyn(Dn2CppObject* a, int32_t dim)
{
    Dn2CppMDArray* md = dn2cpp_array_as_md(a);
    if (md != nullptr)
    {
        if (dim < 0 || dim >= md->rank)
            dn2cpp_throw_index_out_of_range();
        return md->lowerBounds[dim];
    }
    if (dim != 0)
        dn2cpp_throw_index_out_of_range();
    return 0;
}

int32_t dn2cpp_array_get_upper_bound_dyn(Dn2CppObject* a, int32_t dim)
{
    return static_cast<int32_t>(static_cast<uint32_t>(dn2cpp_array_get_lower_bound_dyn(a, dim))
        + static_cast<uint32_t>(dn2cpp_array_get_length_dyn(a, dim)) - 1u);
}

// Array.Reverse(Array[, int index, int length]) checks the range before the rank.
void dn2cpp_array_reverse_dyn(Dn2CppObject* a, int32_t index, int32_t length)
{
    if (a == nullptr)
        dn2cpp_throw_argument_null_param("array");
    Dn2CppArrayViewRT v;
    dn2cpp_array_view_rt(a, &v);
    int64_t offset = static_cast<int64_t>(index) - (v.md != nullptr ? v.md->lowerBounds[0] : 0);
    if (offset < 0)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_NEED_NON_NEG_NUM, "index");
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_NEED_NON_NEG_NUM, "length");
    if (static_cast<int32_t>(static_cast<uint32_t>(v.length) - static_cast<uint32_t>(offset)) < length)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_INVALID_OFF_LEN);
    if (v.rank != 1)
        dn2cpp_throw_sr0(&dn2cpp_rank_exception_type, DN2CPP_SR_RANK_SINGLE_DIM_ONLY);
    if (length <= 1)
        return;
    // A wrapped check can admit an invalid slice; never derive a raw data pointer from it.
    if (offset > v.length || length > v.length - offset)
    {
        const auto* elem = a->type->elementType;
        if (elem != nullptr && (elem->flags & (DN2CPP_TF_PRIMITIVE | DN2CPP_TF_ENUM | DN2CPP_TF_ARRAY)) != 0)
            dn2cpp_throw_argument_out_of_range();
        int32_t last = static_cast<int32_t>(static_cast<uint32_t>(index) + static_cast<uint32_t>(length) - 1u);
        if (index >= last)
            return;
        dn2cpp_array_get_value(a, static_cast<int64_t>(index));
    }
    alignas(void*) char tmp[64]; // the stack scan reads aligned words only
    int32_t w = v.elemSize;
    if (w > 64)
        dn2cpp_throw_platform_not_supported("Array.Reverse over >64-byte elements is not supported");
    char* lo = v.data + static_cast<size_t>(offset) * w;
    char* hi = v.data + static_cast<size_t>(offset + length - 1) * w;
    Dn2CppRefMoveScope moved(lo);
    while (lo < hi)
    {
        std::memcpy(tmp, lo, w);
        std::memcpy(lo, hi, w);
        std::memcpy(hi, tmp, w);
        lo += w;
        hi -= w;
    }
}

// ---- Array.CreateInstance ----

// Fabricated array type-infos: Array.CreateInstance over an element type whose
// T[] was never statically instantiated needs a fresh array identity at run
// time (elementType + rank + the ARRAY flag) so GetValue/SetValue/GetType keep
// working over the result. Interned per (element, rank, SZ shape) behind a mutex and
// allocated uncollectable (a type-info lives for the process). Requests first
// resolve against the image's static registry (ti_arr_ rows at rank 1, ti_md_
// rows above it), so an in-image array type keeps its emitted identity.
struct Dn2CppDynArrayTiNode
{
    const Dn2CppTypeInfo* elem;
    int32_t rank;
    bool nonSz;
    const Dn2CppTypeInfo* ti;
    Dn2CppDynArrayTiNode* next;
};

const Dn2CppTypeInfo* dn2cpp_array_ti(const Dn2CppTypeInfo* elem, int32_t rank, bool nonSz)
{
    if (elem == nullptr || rank < 1)
        return nullptr;
    if (elem == &dn2cpp_unresolved_metadata_type)
        dn2cpp_throw_platform_not_supported("Reflection: unresolved array element type.");
    nonSz = nonSz && rank == 1;
    if (const Dn2CppTypeInfo* st = dn2cpp_find_array_ti_rank(elem, rank, nonSz))
        return st;
    static std::mutex& mtx = dn2cpp_never_destroyed<std::mutex>();
    static Dn2CppDynArrayTiNode* head = nullptr;
    std::lock_guard<std::mutex> lk(mtx);
    for (Dn2CppDynArrayTiNode* n = head; n != nullptr; n = n->next)
        if (n->elem == elem && n->rank == rank && n->nonSz == nonSz)
            return n->ti;
    auto* ti = new (dn2cpp_alloc_pinned(sizeof(Dn2CppTypeInfo))) Dn2CppTypeInfo{};
    ti->flags = DN2CPP_TF_ARRAY | DN2CPP_TF_SEALED | (nonSz ? DN2CPP_TF_NON_SZ_ARRAY : 0);
    ti->elementType = elem;
    ti->arrayRank = rank;
    auto* node = static_cast<Dn2CppDynArrayTiNode*>(dn2cpp_alloc_pinned(sizeof(Dn2CppDynArrayTiNode)));
    node->elem = elem;
    node->rank = rank;
    node->nonSz = nonSz;
    node->ti = ti;
    node->next = head;
    head = node;
    return ti;
}

// The MD-array type-info a `new T[,]` site stamps: interned like the above so
// two allocations of the same shape share one identity. Null element (a
// shared-generic body without a concrete element identity) keeps the legacy
// null header.
const Dn2CppTypeInfo* dn2cpp_mdarr_ti(const Dn2CppTypeInfo* elem, int32_t rank)
{
    if (elem == nullptr)
        return nullptr;
    return dn2cpp_array_ti(elem, rank, rank == 1);
}

static const Dn2CppTypeInfo* dn2cpp_array_require_element_type(Dn2CppType* type)
{
    const Dn2CppTypeInfo* element = dn2cpp_type_require(type);
    if (dn2cpp_signature_kind(element) == 2)
        dn2cpp_throw_not_supported();
    if (dn2cpp_type_contains_generic_parameters(element) || dn2cpp_type_metadata_only(element))
        dn2cpp_throw_not_supported();
    if (element == &dn2cpp_void_type)
        dn2cpp_throw_not_supported_msg("Arrays of System.Void are not supported.");
    if ((element->flags & DN2CPP_TF_BYREFLIKE) != 0)
        dn2cpp_throw_not_supported_msg("Cannot create arrays of ByRef-like values.");
    return element;
}

static void dn2cpp_array_check_upper_bound(int32_t lowerBound, int32_t length)
{
    if (static_cast<int64_t>(lowerBound) + length - 1 > INT32_MAX)
        dn2cpp_throw_argument_text(&dn2cpp_argument_out_of_range_exception_type,
            "Higher indices will exceed Int32.MaxValue because of large lower bound and/or length.", nullptr);
}

// Array.CreateInstance(Type, lengths...): allocate under the element's storage
// rep (packed int32 / element-sized / reference), tagged with the (possibly
// fabricated) precise array identity. Matches real .NET's exceptions, in its
// order: null element type ArgumentNullException, a negative length
// ArgumentOutOfRangeException, a void or by-ref-like element
// NotSupportedException. rank > 1 allocates the MD layout.
static Dn2CppObject* dn2cpp_array_create_instance_bounds(Dn2CppType* t, const int32_t* lengths,
                                                        int32_t rank, const int32_t* lowerBounds)
{
    if (t == nullptr)
        dn2cpp_throw_argument_null_param("elementType");
    // An EMPTY lengths array is ArgumentException in real .NET. Without this the
    // rank-1 arm below reads lengths[0] out of bounds — on a caller-supplied array,
    // whose length arrives from a deserializer or a reflective call site.
    if (rank <= 0)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_NEED_AT_LEAST_1_RANK);
    // Only the fixed-arity forms reach a negative length here (every lengths-array
    // form screens its elements first): `length`, or `length1`..`length3`.
    for (int32_t i = 0; i < rank; i++)
        if (lengths[i] < 0)
            dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE,
                rank == 1 ? "length" : i == 0 ? "length1" : i == 1 ? "length2" : "length3",
                lengths[i]);
    const Dn2CppTypeInfo* el = dn2cpp_array_require_element_type(t);
    if (dn2cpp_has_signature_array_element(el) && rank > 32)
        dn2cpp_throw_type_load();
    if (lowerBounds != nullptr)
        for (int32_t i = 0; i < rank; i++)
            dn2cpp_array_check_upper_bound(lowerBounds[i], lengths[i]);
    bool isRef = dn2cpp_array_element_is_reference(el);
    bool isPointer = dn2cpp_signature_kind(el) != 0;
    bool isEnum = (el->flags & DN2CPP_TF_ENUM) != 0;
    const Dn2CppTypeInfo* eff = isEnum
        ? dn2cpp_enum_storage_type(el)
        : el;
    int32_t code = isRef ? -1 : dn2cpp_prim_code(eff); // -1: not a primitive (dn2cpp_prim_code's miss value)
    int32_t elemSize;
    if (isRef || isPointer)
        elemSize = static_cast<int32_t>(sizeof(Dn2CppObject*));
    else if (code >= 0)
        elemSize = dn2cpp_prim_storage_width(code);
    else if (el == &dn2cpp_intptr_type || el == &dn2cpp_uintptr_type)
        elemSize = static_cast<int32_t>(sizeof(intptr_t));
    else if (el->instanceSize > 0)
    {
        // The stride the elements are laid out at. An unmodeled-extent shell stamps 1,
        // which would build an array whose N elements overlap inside N bytes — silent
        // aliasing, so the layout bit traps here, before the allocation.
        dn2cpp_require_layout(el);
        elemSize = el->instanceSize;
    }
    else
        dn2cpp_throw_platform_not_supported(
            "Array.CreateInstance: the element type's layout is not modeled in this image");
    bool nonSz = rank == 1 && lowerBounds != nullptr && lowerBounds[0] != 0;
    const Dn2CppTypeInfo* arrTi = dn2cpp_array_ti(el, rank, nonSz);
    // A struct element may hold references: keep the GC scanning it.
    const bool atomic = isPointer || isEnum || code >= 0 || el == &dn2cpp_intptr_type || el == &dn2cpp_uintptr_type;
    if (dn2cpp_is_md_array(arrTi))
        return reinterpret_cast<Dn2CppObject*>(dn2cpp_newmdarr(arrTi, rank, lengths, elemSize, lowerBounds, atomic));
    int32_t len = lengths[0];
    if (isRef)
        return reinterpret_cast<Dn2CppObject*>(dn2cpp_newarr_ref_t(len, arrTi));
    bool isI4 = eff == &dn2cpp_int32_type || eff == &dn2cpp_uint32_type;
    if (!atomic)
        return reinterpret_cast<Dn2CppObject*>(dn2cpp_newarr_n_t(len, elemSize, arrTi));
    if (isI4)
        return reinterpret_cast<Dn2CppObject*>(dn2cpp_newarr_i4_t(len, arrTi));
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_newarr_n_atomic_t(len, elemSize, arrTi));
}

Dn2CppObject* dn2cpp_array_create_instance(Dn2CppType* t, const int32_t* lengths, int32_t rank)
{
    return dn2cpp_array_create_instance_bounds(t, lengths, rank, nullptr);
}

[[noreturn]] static void dn2cpp_array_throw_dimensions_exceeded()
{
    // This message belongs to the 64-bit CoreCLR VM resource table.
    if (sizeof(void*) == 8)
        dn2cpp_throw_of_msg(&dn2cpp_out_of_memory_exception_type, "Array dimensions exceeded supported range.");
    dn2cpp_throw_out_of_memory();
}

// Ranked array constructors take lengths, or interleaved (lower bound, length) pairs.
// Reflection's binder has already converted each argument to Int32; null denotes zero.
Dn2CppObject* dn2cpp_array_construct_ranked(const Dn2CppTypeInfo* arrayType, Dn2CppObject** args,
                                           bool hasBounds)
{
    const int32_t rank = arrayType->arrayRank;
    if (rank < 1 || rank > 32)
        dn2cpp_throw_invalid_operation();
    int32_t lengths[32];
    int32_t bounds[32];
    auto argument = [args](int32_t index) {
        int32_t value = 0;
        if (args[index] != nullptr)
            std::memcpy(&value, args[index] + 1, sizeof(value));
        return value;
    };
    uint64_t count = 1;
    bool dimensionTooLong = false;
    for (int32_t i = 0; i < rank; i++)
    {
        bounds[i] = hasBounds ? argument(2 * i) : 0;
        lengths[i] = argument(hasBounds ? 2 * i + 1 : i);
        if (lengths[i] < 0)
            dn2cpp_overflow();
        // The CLR reports Array.MaxLength only after validating all bounds.
        dimensionTooLong |= lengths[i] > 0x7FFFFFC7;
        dn2cpp_array_check_upper_bound(bounds[i], lengths[i]);
        count *= static_cast<uint32_t>(lengths[i]);
        if (count > UINT32_MAX)
            dn2cpp_array_throw_dimensions_exceeded();
    }
    if (dimensionTooLong)
        dn2cpp_array_throw_dimensions_exceeded();
    if (count > INT32_MAX)
        dn2cpp_throw_out_of_memory();
    return dn2cpp_array_create_instance_bounds(dn2cpp_get_type_from_handle(arrayType->elementType),
        lengths, rank, hasBounds ? bounds : nullptr);
}

// A negative element of a lengths array: .NET names the element, "lengths[i]".
static void dn2cpp_array_check_length_elements(const Dn2CppArrayI4* lengths)
{
    for (int32_t i = 0; i < lengths->length; i++)
        if (lengths->data[i] < 0)
        {
            char name[24];
            std::snprintf(name, sizeof(name), "lengths[%d]", static_cast<int>(i));
            dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_NEED_NON_NEG_NUM, name);
        }
}

// An invalid rank has a diagnostic spelling but must not enter the type interner.
[[noreturn]] static void dn2cpp_array_throw_excess_rank(const Dn2CppTypeInfo* element, int32_t rank)
{
    Dn2CppString* name = dn2cpp_type_tostring(element);
    Dn2CppString* assembly = dn2cpp_assembly_full_name(element->reflection().assemblyName);
    std::u16string text = u"'";
    text.append(name->chars, static_cast<size_t>(name->length));
    text += u'[';
    text.append(static_cast<size_t>(rank - 1), u',');
    text += u"]' from assembly '";
    text.append(assembly->chars, static_cast<size_t>(assembly->length));
    text += u"' has too many dimensions.";
    Dn2CppString* message = dn2cpp_string_from_chars(text.data(),
        dn2cpp_string_checked_length(static_cast<int64_t>(text.size())));
    dn2cpp_throw(dn2cpp_exception_new(&dn2cpp_type_load_exception_type, message, nullptr));
}

// The (Type, int[] lengths[, int[] lowerBounds]) forms, in .NET's check order;
// hasBounds tells the second form's null lowerBounds from the first form's
// absent one. More than 32 dimensions is the TypeLoadException the array type
// raises after element-type validation. Explicit bounds are retained;
// all-zero rank-one bounds retain the SZ form.
Dn2CppObject* dn2cpp_array_create_instance_lengths(Dn2CppType* t, Dn2CppArrayI4* lengths,
                                                   Dn2CppArrayI4* lowerBounds, int32_t hasBounds)
{
    if (t == nullptr)
        dn2cpp_throw_argument_null_param("elementType");
    if (lengths == nullptr)
        dn2cpp_throw_argument_null_param("lengths");
    if (hasBounds != 0 && lowerBounds == nullptr)
        dn2cpp_throw_argument_null_param("lowerBounds");
    if (lowerBounds != nullptr && lowerBounds->length != lengths->length)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANKS_AND_BOUNDS);
    if (lengths->length < 1)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_NEED_AT_LEAST_1_RANK);
    dn2cpp_array_check_length_elements(lengths);
    const Dn2CppTypeInfo* element = dn2cpp_array_require_element_type(t);
    if (lengths->length > 32)
        dn2cpp_array_throw_excess_rank(element, lengths->length);
    return dn2cpp_array_create_instance_bounds(t, lengths->data, lengths->length,
        lowerBounds != nullptr ? lowerBounds->data : nullptr);
}

// The element type of array type `arrayType` when it has `rank` dimensions, else
// ArgumentException: a non-array type names `arrayType`, as does a multi-dimensional
// type given one length (`singleLength`); a rank a lengths array does not state is
// the indices-length mismatch, naming nothing. An SZ identity reports arrayRank 1,
// or 0 for the shared reference-element identity.
static Dn2CppType* dn2cpp_array_type_element_of_rank(const Dn2CppTypeInfo* ti, int32_t rank,
                                                     bool singleLength)
{
    if ((ti->flags & DN2CPP_TF_ARRAY) == 0 || ti->elementType == nullptr)
        dn2cpp_throw_argument_param(DN2CPP_SR_HAS_TO_BE_ARRAY_CLASS, "arrayType");
    if ((ti->arrayRank > 1 ? ti->arrayRank : 1) != rank)
    {
        if (singleLength)
            dn2cpp_throw_argument_param(DN2CPP_SR_RANK_MULTI_DIM_NOT_SUPPORTED, "arrayType");
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANK_INDICES);
    }
    return dn2cpp_get_type_from_handle(ti->elementType);
}

// Array.CreateInstanceFromArrayType(Type arrayType, int length): the element
// comes off the ARRAY type's own identity (GetElementType), then the plain
// path applies. .NET screens the length before the type.
Dn2CppObject* dn2cpp_array_create_instance_from_arraytype(Dn2CppType* arrayType,
                                                          const int32_t* lengths, int32_t rank)
{
    if (arrayType == nullptr)
        dn2cpp_throw_argument_null_param("arrayType");
    for (int32_t i = 0; i < rank; i++)
        if (lengths[i] < 0)
            dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length",
                lengths[i]);
    const Dn2CppTypeInfo* ti = dn2cpp_type_require(arrayType);
    return dn2cpp_array_create_instance(dn2cpp_array_type_element_of_rank(ti, rank, true),
                                        lengths, rank);
}

// The (Type, int[] lengths[, int[] lowerBounds]) forms, in .NET's check order: the
// nulls, the bounds count, the type and its rank, an SZ type's zero bound, then the
// lengths. Non-SZ input types accept explicit bounds.
Dn2CppObject* dn2cpp_array_create_instance_from_arraytype_lengths(Dn2CppType* arrayType,
                                                                  Dn2CppArrayI4* lengths,
                                                                  Dn2CppArrayI4* lowerBounds,
                                                                  int32_t hasBounds)
{
    if (arrayType == nullptr)
        dn2cpp_throw_argument_null_param("arrayType");
    if (lengths == nullptr)
        dn2cpp_throw_argument_null_param("lengths");
    if (hasBounds != 0 && lowerBounds == nullptr)
        dn2cpp_throw_argument_null_param("lowerBounds");
    if (lowerBounds != nullptr && lowerBounds->length != lengths->length)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_RANKS_AND_BOUNDS);
    const Dn2CppTypeInfo* ti = dn2cpp_type_require(arrayType);
    Dn2CppType* elem = dn2cpp_array_type_element_of_rank(ti, lengths->length, false);
    bool sz = dn2cpp_is_sz_array(ti);
    if (sz && lowerBounds != nullptr && lowerBounds->data[0] != 0)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_NON_ZERO_LOWER_BOUND);
    dn2cpp_array_check_length_elements(lengths);
    return dn2cpp_array_create_instance_bounds(elem, lengths->data, lengths->length,
        lowerBounds != nullptr ? lowerBounds->data : nullptr);
}
