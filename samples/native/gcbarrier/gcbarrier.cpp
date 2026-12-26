// Deterministic write-barrier probe, linked against the real runtime.
//
// A managed churn program reaches the incremental collector's mark window only
// by luck. Here the cycle is driven by hand — GC_start_incremental_collection
// then a counted number of GC_collect_a_little steps — so the store lands at a
// known point of a known cycle and the outcome is a fact, not a race.
//
// The invariant under test: what runs here is a partial cycle, which marks from
// the dirty blocks and the roots only, so a block it already marked and left
// clean is never rescanned and a plain store into one is invisible to it — the
// referent is swept while live. dn2cpp_gc_write_barrier — and
// dn2cpp_gc_memmove_refs for the bulk move — is the only thing that says
// otherwise. The unbarriered arms are negative controls: were they to survive,
// the barriered arms would be asserting nothing.
//
// Every store therefore runs on a thread the collector never learns about. In a
// threaded build the conservative scan dirties whatever object it finds a
// pointer to on a scanned stack, so a holder named from any thread the collector
// knows is rescanned inside the same cycle whatever the barrier did, and the
// unbarriered arms survive vacuously. Registering that thread and joining it
// does not help: unregistering waits out the collection in progress, and does so
// with the storing stack still in the root set. Only the main thread is ever
// registered while a cycle is live, and it reaches the holder through an
// uncollectable anchor rather than naming it — pushing an anchor stops at the
// holder's mark bit without looking inside it.
//
// Two ways this probe can read as a pass while testing nothing, so neither is
// assumed. A cycle that ended before the store: the window is calibrated once
// and re-proved on every trial. And a payload the host retains regardless: a
// fifth subject publishes nowhere, under the identical cycle, and must be lost
// every time. Each failure is by name.
//
// The second part is the runtime's own moves in place, the reversals and sorts,
// which rearrange references with plain stores and record the storage around
// them. First each helper alone: a plain store puts the payload into the clean
// array, the helper moves it, and only then a cycle opens, which looks into the
// array only if the helper recorded it. A sort allocates its scratch, so that
// thread has to be registered, and gone before the cycle opens. This does not
// tell a record made ahead of the moves from one made behind them, and both are
// needed, so two more cycles meet a sort half way. Its thread is again one the
// collector never learns about: it allocates while the collector is disabled, and
// stands still in a comparison while the main thread drives the cycle.

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <thread>

#include <gc.h>
#include <gc_mark.h>

#include "dn2cpp_core.h"

// These tables live in generated.cpp for every real program; this one holds no
// managed code, so it supplies the empty forms the runtime's startup reads. One
// zeroed row rather than none, the emitter's own spelling for an empty table:
// the count is what the runtime reads, and MSVC rejects a zero-sized array.
const Dn2CppTypeRegEntry dn2cpp_type_registry[] = { {} };
const void* const dn2cpp_metadata_blocks[] = { nullptr };
const Dn2CppMetadataImage dn2cpp_metadata_image{};
const std::size_t dn2cpp_metadata_block_count = 1;
const Dn2CppTypeRegistryInfo dn2cpp_type_registry_info = {};
const Dn2CppTypeBind dn2cpp_type_binds[] = { {} };
const int32_t dn2cpp_type_bind_count = 0;
const Dn2CppAssemblyRegEntry dn2cpp_assembly_registry[] = { {} };
const int32_t dn2cpp_assembly_registry_count = 0;
const Dn2CppDelegateReflEntry dn2cpp_delegate_refl_registry[] = { {} };
const int32_t dn2cpp_delegate_refl_registry_count = 0;
const Dn2CppGvmRowDispatch dn2cpp_gvm_row_dispatch[] = { {} };
const int32_t dn2cpp_gvm_row_dispatch_count = 0;
const Dn2CppVirtualMethodTarget* const dn2cpp_virtual_method_targets[] = { nullptr };
const int32_t dn2cpp_virtual_method_target_count = 0;
const Dn2CppItfImplSlots dn2cpp_itf_impl_slots[] = { {} };
const int32_t dn2cpp_itf_impl_slot_count = 0;
const Dn2CppRenamedSlotBody dn2cpp_renamed_slot_bodies[] = { {} };
const int32_t dn2cpp_renamed_slot_body_count = 0;
const Dn2CppBclMessage dn2cpp_bcl_messages[] = { {} };
const int32_t dn2cpp_bcl_message_count = 0;
const int32_t dn2cpp_exception_get_message_slot = -1;
bool dn2cpp_argument_exception_store(Dn2CppObject*, Dn2CppString*, Dn2CppObject*) { return false; }
bool dn2cpp_object_disposed_exception_store(Dn2CppObject*, Dn2CppString*) { return false; }
const Dn2CppRuntimeTemplate* const dn2cpp_runtime_templates = nullptr;
const int32_t dn2cpp_runtime_template_count = 0;

namespace
{

enum Subject
{
    PlainStore = 0,
    BarrieredStore,
    PlainMemmove,
    BarrieredMemmove,
    Unpublished,
    ByrefStore,
    SubjectCount
};

const char* const kSubjectNames[SubjectCount] = {
    "plain store", "barriered store", "plain memmove", "dn2cpp_gc_memmove_refs",
    "unpublished control", "byref store"
};

// Every increment count from 0 up, rather than one chosen count: which counts
// land the store inside the window is a heap-shape artefact, while the totals
// the gate asserts are all-or-nothing under either mode.
const int kSteps = 64;

// The window must outlast the step budget on every host, with room for the
// increment GC_start_incremental_collection spends on the caller's behalf.
const int kMinCycleIncrements = 96;

// A size class of the payload's own. Allocating in the ballast's class walks the
// ballast's reclaim list, and every step of that walk spends a collector
// increment — enough of them to close the window inside the allocation.
const size_t kPayloadSize = 500;

// Reclamation is read off the finalizer, never off the slot: a swept block may
// still hold its old bytes, so reading the payload back would answer "alive" for
// memory the collector has already handed out.
volatile int g_finalized;

// Set by a worker that could not register with the collector. Its body is then
// skipped, because an unregistered thread must not allocate.
volatile bool g_thread_failed;

void GC_CALLBACK OnFinalize(void* /*obj*/, void* /*client*/)
{
    g_finalized = 1;
}

// The anchor is uncollectable, so it is a root and never moves; the holder every
// subject stores into hangs off it and is reached ONLY through it. The hop is
// what makes a pointer the main thread leaves behind harmless: the conservative
// scan dirties the anchor, and rescanning the anchor stops at the holder's mark
// bit without scanning the holder's contents.
void** g_anchor;

// The trial's payload, carried from the thread that allocates it to the thread
// that stores it as a complement, so the word itself is never a pointer the
// conservative scan could follow.
uintptr_t g_hidden_payload;

// Ballast, rooted uncollectably and re-dirtied before every cycle: a partial
// cycle is no longer than its dirty-block count, and a clean block is invisible
// to it. Too short a cycle finishes inside the step budget, leaving no window for
// the store to fall into — which reads as "no barrier needed", green and wrong.
void** g_ballast;
int g_ballast_nodes;

DN2CPP_NOINLINE void GrowBallast(int nodes)
{
    void** head = static_cast<void**>(*g_ballast);
    for (int i = 0; i < nodes; i++)
    {
        void** node = static_cast<void**>(dn2cpp_alloc(64));
        *node = head;
        head = node;
    }
    *g_ballast = head;
    dn2cpp_gc_write_barrier(g_ballast);
    g_ballast_nodes += nodes;
}

// The dirty bits a cycle marks from are consumed when it starts, so this is per
// cycle, not once.
DN2CPP_NOINLINE void DirtyBallast()
{
    for (void** node = static_cast<void**>(*g_ballast); node != nullptr;
         node = static_cast<void**>(*node))
        dn2cpp_gc_write_barrier(node);
}

// Run `body` on a thread the collector never learns about, and join it. Nothing
// that thread leaves on its stack or in its registers is ever scanned, which is
// the only way to touch a heap object inside a live cycle and leave no trace.
// The body must not allocate, and nothing may drive the collector while it runs
// — the join is what guarantees the second, the callers the first.
DN2CPP_NOINLINE void RunUnregistered(void (*body)(void*), void* arg)
{
    std::thread worker([body, arg] { body(arg); });
    worker.join();
}

// Run `body` on a registered thread and join it. For bodies that allocate, and
// only where no cycle is in progress: unregistering drives one that is to
// completion, which would spend the whole window inside this call.
DN2CPP_NOINLINE void RunRegistered(void (*body)(void*), void* arg)
{
    std::thread worker([body, arg] {
        struct GC_stack_base sb;
        if (GC_get_stack_base(&sb) != GC_SUCCESS
            || GC_register_my_thread(&sb) != GC_SUCCESS)
        {
            g_thread_failed = true;
            return;
        }
        body(arg);
        GC_unregister_my_thread();
    });
    worker.join();
}

// A size class of its own: dirtiness is per block, so a holder sharing a block
// with a ballast node would be rescanned by the very dirtying that holds the
// window open.
void CreateHolder(void*)
{
    *g_anchor = dn2cpp_alloc(3000);
    dn2cpp_gc_write_barrier(g_anchor);
}

void ClearHolder(void*)
{
    void** holder = static_cast<void**>(*g_anchor);
    holder[0] = nullptr;
    holder[1] = nullptr;
}

// Allocated after the trial has settled and before its cycle opens, so the
// payload is unmarked for that whole cycle and the store is the only thing that
// can reach it.
void AllocPayload(void*)
{
    void* payload = dn2cpp_alloc(kPayloadSize);
    GC_register_finalizer_no_order(payload, OnFinalize, nullptr, nullptr, nullptr);
    g_hidden_payload = ~reinterpret_cast<uintptr_t>(payload);
}

struct StoreRequest
{
    int subject;
    GC_word cycle;
    int windowHeld;
};

void StorePayload(void* arg)
{
    StoreRequest* req = static_cast<StoreRequest*>(arg);

    // gc_no advances only where a cycle's mark completes, so an unchanged count
    // is proof that the store below lands inside the window rather than after it.
    req->windowHeld = GC_get_gc_no() == req->cycle ? 1 : 0;

    void* payload = reinterpret_cast<void*>(~g_hidden_payload);
    void** holder = static_cast<void**>(*g_anchor);
    switch (req->subject)
    {
        case PlainStore:
            holder[0] = payload;
            break;
        case BarrieredStore:
            holder[0] = payload;
            dn2cpp_gc_write_barrier(holder);
            break;
        case PlainMemmove:
            std::memmove(holder, &payload, sizeof(void*));
            break;
        case BarrieredMemmove:
            dn2cpp_gc_memmove_refs(holder, &payload, sizeof(void*));
            break;
        case ByrefStore:
            holder[1] = payload;
            dn2cpp_gc_write_barrier_if_heap(&holder[1]);
            break;
        default:
            break; // the unpublished control stores nowhere
    }
}

// Drive a fresh cycle to its end, counting the increments it takes. The count
// includes the one GC_start_incremental_collection spends itself.
DN2CPP_NOINLINE int MeasureCycleLength()
{
    GC_gcollect();
    GC_invoke_finalizers();
    DirtyBallast();

    int increments = 1;
    GC_start_incremental_collection();
    while (increments < 1000000 && GC_collect_a_little() != 0)
        increments++;
    return increments;
}

// Asked before either arm: a host that keeps an unreferenced payload alive makes
// every subject below survive for a reason that has nothing to do with the
// barrier. The incremental arm re-asks it under the trial's own cycle (the
// unpublished subject); this form is the one that also covers stop-the-world,
// where that subject's survival is by construction.
DN2CPP_NOINLINE bool UnpublishedIsCollected()
{
    g_finalized = 0;
    RunRegistered(AllocPayload, nullptr);
    for (int i = 0; i < 3 && g_finalized == 0; i++)
    {
        GC_gcollect();
        GC_invoke_finalizers();
    }
    return g_finalized != 0;
}

// One trial: settle, allocate the payload, advance a fresh cycle by `steps`
// increments, store from a thread the collector cannot see, then drive that same
// cycle to its end. Answers 1 when the payload was reclaimed, and reports through
// `windowHeld` whether the store landed inside the cycle.
DN2CPP_NOINLINE int RunOnce(int subject, int steps, int* windowHeld)
{
    RunUnregistered(ClearHolder, nullptr);
    GC_gcollect();
    GC_invoke_finalizers();
    RunRegistered(AllocPayload, nullptr);
    g_finalized = 0;

    DirtyBallast();
    StoreRequest req;
    req.subject = subject;
    req.cycle = GC_get_gc_no();
    req.windowHeld = 0;
    GC_start_incremental_collection();
    for (int i = 0; i < steps; i++)
        GC_collect_a_little();

    RunUnregistered(StorePayload, &req);
    *windowHeld = req.windowHeld;

    // Finish the cycle the store raced: GC_collect_a_little answers 0 once no
    // collection is in progress, which is past that cycle's mark.
    for (int i = 0; i < 100000 && GC_collect_a_little() != 0; i++)
    {
    }
    GC_invoke_finalizers();
    return g_finalized != 0;
}

// ---- moves in place ----

enum Move
{
    RawReverse = 0,
    ReverseRef,
    ReverseN,
    ReverseDyn,
    SpanReverseN,
    SortCmpRef,
    SortCmpN,
    SortPairKeys,
    SortPairItems,
    SortStr,
    MoveCount
};

const char* const kMoveNames[MoveCount] = {
    "raw std::reverse", "dn2cpp_array_reverse_ref", "dn2cpp_array_reverse_n",
    "dn2cpp_array_reverse_dyn", "dn2cpp_span_reverse_n", "dn2cpp_array_sort_cmp_ref",
    "dn2cpp_array_sort_cmp_n", "dn2cpp_sort_pair keys", "dn2cpp_sort_pair items",
    "dn2cpp_array_sort_str"
};

// Every move carries the payload from the first slot to the last, which is pages
// away: a helper records one address and the whole block has to be rescanned.
const int kMoveLength = 2048;

struct MovedStruct
{
    Dn2CppObject* ref;
    intptr_t tag;
};

// Uncollectable and never named by the main thread's stack, for the anchor's reason.
struct MoveArrays
{
    Dn2CppArrayRef* refs;
    Dn2CppArrayRef* items;
    Dn2CppArrayN* structs;
};
MoveArrays* g_moves;

void CreateMoveArrays(void*)
{
    const Dn2CppTypeInfo* objectArray = dn2cpp_array_ti(&dn2cpp_object_type, 1);
    g_moves->refs = dn2cpp_newarr_ref_t(kMoveLength, objectArray);
    g_moves->items = dn2cpp_newarr_ref_t(kMoveLength, objectArray);
    g_moves->structs = dn2cpp_newarr_n(kMoveLength, sizeof(MovedStruct));
    dn2cpp_gc_write_barrier(g_moves);
}

void ClearMoveArrays(void*)
{
    std::memset(g_moves->refs->data, 0, kMoveLength * sizeof(Dn2CppObject*));
    std::memset(g_moves->items->data, 0, kMoveLength * sizeof(Dn2CppObject*));
    std::memset(g_moves->structs->data, 0, kMoveLength * sizeof(MovedStruct));
}

int32_t NullFirst(void*, Dn2CppObject* x, Dn2CppObject* y)
{
    return (x != nullptr) - (y != nullptr);
}

// The elements by address: a bare reference, or a struct that starts with one.
int32_t NullFirstByAddress(void*, const void* x, const void* y)
{
    return NullFirst(nullptr, *static_cast<Dn2CppObject* const*>(x),
                     *static_cast<Dn2CppObject* const*>(y));
}

void MovePayload(void* arg)
{
    const int move = *static_cast<const int*>(arg);
    Dn2CppObject* payload = move == SortStr
        ? static_cast<Dn2CppObject*>(dn2cpp_string_from_chars(u"payload", 7))
        : static_cast<Dn2CppObject*>(dn2cpp_alloc(kPayloadSize));
    GC_register_finalizer_no_order(payload, OnFinalize, nullptr, nullptr, nullptr);

    Dn2CppArrayRef* refs = g_moves->refs;
    Dn2CppArrayN* structs = g_moves->structs;
    MovedStruct* elements = reinterpret_cast<MovedStruct*>(structs->data);
    switch (move)
    {
        case RawReverse:
            refs->data[0] = payload;
            std::reverse(refs->data, refs->data + kMoveLength);
            break;
        case ReverseRef:
            refs->data[0] = payload;
            dn2cpp_array_reverse_ref(refs, 0, kMoveLength);
            break;
        case ReverseN:
            elements[0].ref = payload;
            dn2cpp_array_reverse_n(structs, 0, kMoveLength);
            break;
        case ReverseDyn:
            refs->data[0] = payload;
            dn2cpp_array_reverse_dyn(refs, 0, kMoveLength);
            break;
        case SpanReverseN:
            refs->data[0] = payload;
            dn2cpp_span_reverse_n(refs->data, kMoveLength, sizeof(Dn2CppObject*));
            break;
        case SortCmpRef:
            refs->data[0] = payload;
            dn2cpp_array_sort_cmp_ref(refs, 0, kMoveLength, nullptr, NullFirst);
            break;
        case SortCmpN:
            elements[0].ref = payload;
            dn2cpp_array_sort_cmp_n(structs, 0, kMoveLength, nullptr, NullFirstByAddress);
            break;
        case SortPairKeys:
            refs->data[0] = payload;
            dn2cpp_sort_pair(refs->data, sizeof(Dn2CppObject*), nullptr, 0, 0, kMoveLength,
                             nullptr, NullFirstByAddress);
            break;
        case SortPairItems:
            // The key only has to sort last, and must not keep the payload alive.
            refs->data[0] = reinterpret_cast<Dn2CppObject*>(&g_moves);
            g_moves->items->data[0] = payload;
            dn2cpp_sort_pair(refs->data, sizeof(Dn2CppObject*), g_moves->items->data,
                             sizeof(Dn2CppObject*), 0, kMoveLength, nullptr, NullFirstByAddress);
            break;
        case SortStr:
            refs->data[0] = payload;
            dn2cpp_array_sort_str(refs, 0, kMoveLength);
            break;
        default:
            break;
    }
}

// The cycle in progress to its end, or a whole collection where there are no cycles.
DN2CPP_NOINLINE void FinishCollection()
{
    if (GC_is_incremental_mode() == 0)
        GC_gcollect();
    while (GC_collect_a_little() != 0)
    {
    }
}

DN2CPP_NOINLINE bool LosesMovedPayload(int move)
{
    RunUnregistered(ClearMoveArrays, nullptr);
    GC_gcollect();
    GC_invoke_finalizers();
    g_finalized = 0;
    RunRegistered(MovePayload, &move);

    GC_start_incremental_collection();
    FinishCollection();
    GC_invoke_finalizers();
    return g_finalized != 0;
}

// Fresh nodes for the array to lead to. Marking them holds a cycle open once it has
// looked into the array, and the mark of the first one says that it has.
const int kChainNodes = 1 << 15;
uintptr_t g_hidden_chain; // a complement, like g_hidden_payload

void AllocChain(void*)
{
    void** head = nullptr;
    for (int i = 0; i < kChainNodes; i++)
    {
        void** node = static_cast<void**>(dn2cpp_alloc(64));
        *node = head;
        head = node;
    }
    g_hidden_chain = ~reinterpret_cast<uintptr_t>(head);
}

void QueryChainMark(void* marked)
{
    *static_cast<bool*>(marked) = GC_is_marked(reinterpret_cast<void*>(~g_hidden_chain)) != 0;
}

void StoreChainAndPayload(void*)
{
    g_moves->refs->data[0] = reinterpret_cast<Dn2CppObject*>(~g_hidden_chain);
    g_moves->refs->data[1] = reinterpret_cast<Dn2CppObject*>(~g_hidden_payload);
}

void RecordArray(void*)
{
    dn2cpp_gc_write_barrier(g_moves->refs);
}

// Set by the sort where it stands still, and at its end; cleared by the main thread.
std::atomic<bool> g_sort_waits;
std::atomic<bool> g_sort_paused;

struct PausingSort
{
    Dn2CppObject* payload;
    bool cycleOpen;
};

// The chain sorts first, then the nulls, then the payload. The second pass of the merge
// therefore copies the chain back into the array while the payload is in the scratch alone,
// which is where a sort that no cycle is open for pauses; the other pauses at once. Either
// ends by a throw as soon as the payload is in the array again.
int32_t ComparePausing(void* arg, Dn2CppObject* x, Dn2CppObject* y)
{
    const PausingSort* sort = static_cast<const PausingSort*>(arg);
    Dn2CppObject** slots = g_moves->refs->data;
    const bool inArray = std::find(slots, slots + kMoveLength, sort->payload)
        != slots + kMoveLength;
    if (!g_sort_paused && inArray == sort->cycleOpen)
    {
        g_sort_paused = true;
        g_sort_waits = true;
        while (g_sort_waits)
            std::this_thread::yield();
    }
    if (g_sort_paused && inArray)
        throw Dn2CppException{ nullptr };
    auto rank = [sort](Dn2CppObject* p) { return p == nullptr ? 1 : p == sort->payload ? 2 : 0; };
    return rank(x) - rank(y);
}

void SortPausing(bool cycleOpen)
{
    PausingSort sort = { reinterpret_cast<Dn2CppObject*>(~g_hidden_payload), cycleOpen };
    try
    {
        dn2cpp_array_sort_cmp_ref(g_moves->refs, 0, kMoveLength, &sort, ComparePausing);
    }
    catch (const Dn2CppException&)
    {
    }
    g_sort_waits = true;
}

// With `cycleOpen`, a cycle has read the records before the sort starts and ends at the
// sort's first comparison: its last phase finds the array only through the record ahead of
// the moves. Without, a cycle opens in the middle of the sort and looks into the array,
// recorded here to that end, before the payload is back there: only the record behind the
// moves, made while the comparer's exception unwinds, takes it there again. `met` answers
// whether the cycle and the sort did meet like that.
DN2CPP_NOINLINE bool LosesSortedPayload(bool cycleOpen, bool* met)
{
    RunUnregistered(ClearMoveArrays, nullptr);
    GC_gcollect();
    GC_invoke_finalizers();
    g_finalized = 0;
    const GC_word cycle = GC_get_gc_no();

    GC_disable();
    RunRegistered(AllocPayload, nullptr);
    RunRegistered(AllocChain, nullptr);
    RunUnregistered(StoreChainAndPayload, nullptr);
    if (cycleOpen)
    {
        GC_enable();
        GC_start_incremental_collection();
        GC_disable();
    }

    g_sort_waits = false;
    g_sort_paused = false;
    std::thread sorter(SortPausing, cycleOpen);
    while (!g_sort_waits)
        std::this_thread::yield();
    GC_enable();
    *met = g_sort_paused && GC_get_gc_no() == cycle;
    if (cycleOpen)
        FinishCollection();
    else
    {
        RunUnregistered(RecordArray, nullptr);
        GC_start_incremental_collection();
        bool lookedInside = false;
        while (!lookedInside && GC_collect_a_little() != 0)
            RunUnregistered(QueryChainMark, &lookedInside);
        *met = *met && lookedInside;
    }
    g_sort_waits = false;
    sorter.join();

    FinishCollection();
    GC_invoke_finalizers();
    return g_finalized != 0;
}

} // namespace

int main()
{
    dn2cpp_runtime_init();

    const bool incremental = GC_is_incremental_mode() != 0;
    std::printf("incremental mode: %s\n", incremental ? "on" : "off");

    // A zero mark time limit is what makes the window exist at every heap size:
    // with the runtime's default the whole mark finishes inside the first
    // increment on a heap this small, and the probe would measure nothing.
    GC_set_time_limit(0);

    // Keep every trial partial. A full cycle clears the marks and rescans the
    // holder mid-cycle, so the outcome would turn on the increment count.
    GC_set_full_freq(1000000);

    g_anchor = static_cast<void**>(dn2cpp_alloc_pinned(sizeof(void*)));
    g_ballast = static_cast<void**>(dn2cpp_alloc_pinned(sizeof(void*)));
    GrowBallast(1 << 17);
    RunRegistered(CreateHolder, nullptr);
    g_moves = static_cast<MoveArrays*>(dn2cpp_alloc_pinned(sizeof(MoveArrays)));
    RunRegistered(CreateMoveArrays, nullptr);
    if (g_thread_failed)
    {
        std::fprintf(stderr, "FAIL: a probe thread could not register with the"
                             " collector, so it allocated nothing and every arm"
                             " below would be vacuous\n");
        return 1;
    }

    if (!UnpublishedIsCollected())
    {
        std::fprintf(stderr, "FAIL: an unreferenced payload was never finalized, so"
                             " this host retains it regardless of the barrier and"
                             " every arm below would survive vacuously\n");
        return 1;
    }

    // Calibrate rather than assume: the ballast sets the cycle length, but how
    // many blocks it occupies is the allocator's business. stderr, never stdout —
    // the gate diffs stdout exactly, and it must not vary with the answer.
    if (incremental)
    {
        int cycleIncrements = MeasureCycleLength();
        for (int i = 0; i < 3 && cycleIncrements < kMinCycleIncrements; i++)
        {
            GrowBallast(g_ballast_nodes);
            cycleIncrements = MeasureCycleLength();
        }
        std::fprintf(stderr, "calibration: cycle length %d increments over %d"
                             " ballast nodes\n", cycleIncrements, g_ballast_nodes);
        if (cycleIncrements < kMinCycleIncrements)
        {
            std::fprintf(stderr, "FAIL: cycle length %d increments is under the %d"
                                 " a %d-step budget needs, and growing the ballast"
                                 " did not lengthen it\n",
                         cycleIncrements, kMinCycleIncrements, kSteps);
            return 1;
        }
    }

    int windowHeldMin = kSteps;
    int windowFailedSubject = -1;
    for (int subject = 0; subject < SubjectCount; subject++)
    {
        int lost = 0;
        int windowHeld = 0;
        for (int steps = 0; steps < kSteps; steps++)
        {
            int held = 0;
            lost += RunOnce(subject, steps, &held);
            windowHeld += held;
        }
        std::printf("%s: lost %d of %d\n", kSubjectNames[subject], lost, kSteps);
        if (windowHeld < windowHeldMin)
        {
            windowHeldMin = windowHeld;
            windowFailedSubject = subject;
        }
    }

    // Stop-the-world has no window by construction, so the count is reported only
    // where it means something.
    if (incremental)
    {
        std::printf("window held: %d of %d\n", windowHeldMin, kSteps);
        if (windowHeldMin < kSteps)
        {
            std::fprintf(stderr, "FAIL: the mark cycle completed before the store in %d"
                                 " of %d trials of '%s', so those trials tested nothing\n",
                         kSteps - windowHeldMin, kSteps, kSubjectNames[windowFailedSubject]);
            return 1;
        }
    }

    for (int move = 0; move < MoveCount; move++)
        std::printf("%s: %s\n", kMoveNames[move], LosesMovedPayload(move) ? "lost" : "kept");

    bool endMet = false;
    bool startMet = false;
    std::printf("cycle ends inside a sort: %s\n", LosesSortedPayload(true, &endMet) ? "lost" : "kept");
    std::printf("cycle starts inside a sort: %s\n",
                LosesSortedPayload(false, &startMet) ? "lost" : "kept");

    // A host thread leaves registration to the entry hook. Collect before
    // another thread can reuse its ID and hide a stale collector entry.
    std::thread([] {
        dn2cpp_gc_ensure_thread_registered();
        if (!GC_thread_is_registered())
        {
            g_thread_failed = true;
            return;
        }
        dn2cpp_alloc(64);
    }).join();
    GC_gcollect();

    if (g_thread_failed)
    {
        std::fprintf(stderr, "FAIL: a probe thread could not register with the"
                             " collector, so its payload was never allocated\n");
        return 1;
    }
    if (incremental && !(endMet && startMet))
    {
        std::fprintf(stderr, "FAIL: the cycle that was to %s inside a sort missed it, so"
                             " that sort tested nothing\n", endMet ? "start" : "end");
        return 1;
    }
    std::puts("collection after host thread exit: ok");
    return 0;
}
