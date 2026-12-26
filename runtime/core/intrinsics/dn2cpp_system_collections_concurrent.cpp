#include "dn2cpp_metadata_native.h"
// dn2cpp_system_collections_concurrent.cpp — System.Collections.Concurrent
// intrinsics. Currently: BlockingCollection<T>, a producer/consumer blocking queue
// backed by a real mutex + condition variables. One per-namespace intrinsic unit
// (see runtime/core/intrinsics/).
//
// Element storage is GC-safe by construction: each queued element lives in a
// GC-allocated node (dn2cpp_alloc) hung off the GC-allocated collection object, so
// the boxed/reference values are reachable from the GC heap and never collected out
// from under a blocked consumer — unlike a std::deque, whose nodes live in unscanned
// malloc memory. The blocking state (mutex/condvars/counters) lives in a separately
// `new`-ed control block that holds NO managed pointers, so the GC need not scan it;
// it is never freed (a small bounded per-collection leak, like the monitor table).
#include "dn2cpp_core.h"
#include "dn2cpp_wait_condition.h"

#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <memory>
#include <mutex>

// The blocking/bounding state + sync primitives. `new`-ed (NOT GC-allocated): it
// holds non-trivial std::mutex/std::condition_variable members and no managed
// pointers. The collection object below points at it with a raw pointer; the GC sees
// that pointer but, as it does not address the GC heap, ignores it.
struct Dn2CppBlockingControl
{
    std::mutex mtx;                    // guards every field below + the node list
    Dn2CppWaitCondition notEmpty; // signaled on Add / CompleteAdding
    Dn2CppWaitCondition notFull;  // signaled on Take (bounded only)
    int32_t boundedCapacity;          // 0 => unbounded
    int32_t count;                    // current element count
    bool addingCompleted;             // CompleteAdding() has been called
    bool disposed;                    // Dispose is idempotent; later operations fail
};

// One queued element. GC-allocated and scanned, so `value` (a boxed value-type
// element or a reference element held directly) stays reachable while enqueued.
struct Dn2CppBlockingNode : Dn2CppObject
{
    Dn2CppObject* value;
    Dn2CppBlockingNode* next;
};

// The collection handle. GC-allocated: its head/tail keep the whole FIFO node chain
// (and thus every queued value) GC-reachable. The element type is irrelevant here —
// the call site boxes/unboxes by T's kind, so one storage shape serves every T.


// Each static type-info bakes its interned Type companion in (lock-free typeof/GetType).
// Non-const and externally visible: the generated init prologue installs its IDisposable
// dispatch row, whose entry names program-specific emitted type-info.
extern const Dn2CppType dn2cpp_blockingcollection_type_obj;
Dn2CppTypeInfo dn2cpp_blockingcollection_type =
    dn2cpp_ti_with_typeobject({ "System.Collections.Concurrent.BlockingCollection`1", nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppBlockingCollection), 0, 0, 0, 0, 0, dn2cpp_default_ctor_reflection }, &dn2cpp_blockingcollection_type_obj);
const Dn2CppType dn2cpp_blockingcollection_type_obj = { { &dn2cpp_type_type }, &dn2cpp_blockingcollection_type };
extern const Dn2CppType dn2cpp_blockingnode_type_obj;
static const Dn2CppTypeInfo dn2cpp_blockingnode_type =
    dn2cpp_ti_with_typeobject({ "System.Collections.Concurrent.BlockingCollection`1+Node", nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppBlockingNode), 0, 0, 0, 0, 0, nullptr }, &dn2cpp_blockingnode_type_obj);
const Dn2CppType dn2cpp_blockingnode_type_obj = { { &dn2cpp_type_type }, &dn2cpp_blockingnode_type };

// Link a value at the tail. Caller holds ctl->mtx. The node alloc may run the GC,
// which is safe: the GC does not acquire ctl->mtx, and `boxedOrRef` is live on the
// caller's stack (so it is scanned) until it is stored into the node.
static void dn2cpp_blockingcoll_enqueue_locked(Dn2CppBlockingCollection* c, Dn2CppObject* boxedOrRef)
{
    auto* node = static_cast<Dn2CppBlockingNode*>(dn2cpp_alloc(sizeof(Dn2CppBlockingNode)));
    node->type = &dn2cpp_blockingnode_type;
    dn2cpp_gc_store_ref(&node->value, boxedOrRef);
    node->next = nullptr;
    // Three separate objects hold the links, so each store dirties its own.
    if (c->tail != nullptr)
        dn2cpp_gc_store_ref(&c->tail->next, node);
    else
        dn2cpp_gc_store_ref(&c->head, node);
    dn2cpp_gc_store_ref(&c->tail, node);
    c->ctl->count++;
}

// Unlink and return the head value. Caller holds ctl->mtx and has checked count > 0.
// The returned pointer keeps the value alive on the caller's stack; the drained node
// is cleared so a stale chain cannot retain the value past consumption.
static Dn2CppObject* dn2cpp_blockingcoll_dequeue_locked(Dn2CppBlockingCollection* c)
{
    Dn2CppBlockingNode* node = c->head;
    Dn2CppObject* v = node->value;
    c->head = node->next;
    if (c->head == nullptr)
        c->tail = nullptr;
    c->ctl->count--;
    node->next = nullptr;
    node->value = nullptr;
    return v;
}

// The timeout check precedes every state check, the completed one included.
static void dn2cpp_blockingcoll_require_timeout(int32_t timeoutMs)
{
    if (timeoutMs < -1)
        dn2cpp_throw_argument_out_of_range_actual_sr1(DN2CPP_SR_BLOCKING_TIMEOUT_INVALID,
            dn2cpp_format_int(INT32_MAX, 4, nullptr), "millisecondsTimeout",
            dn2cpp_box(&dn2cpp_int32_type, &timeoutMs, sizeof(timeoutMs)),
            dn2cpp_format_int(timeoutMs, 4, nullptr));
}

static void dn2cpp_blockingcoll_require_live(Dn2CppBlockingCollection* c)
{
    if (c->ctl->disposed)
        dn2cpp_throw_object_disposed_named(c->objectName);
}

Dn2CppObject* dn2cpp_blockingcoll_new(int32_t boundedCapacity, Dn2CppString* objectName, const Dn2CppTypeInfo* type)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(dn2cpp_alloc(sizeof(Dn2CppBlockingCollection)));
    c->type = type;
    c->ctl = new Dn2CppBlockingControl();
    c->ctl->boundedCapacity = boundedCapacity;
    c->ctl->count = 0;
    c->ctl->addingCompleted = false;
    c->ctl->disposed = false;
    c->head = nullptr;
    c->tail = nullptr;
    dn2cpp_gc_store_ref(&c->objectName, objectName);
    return c;
}

// Add(item): block while a bounded collection is full; throw InvalidOperationException
// (catchable) if adding is — or becomes, while blocked — completed. The unique_lock
// releases ctl->mtx as the C++ exception unwinds the stack.
void dn2cpp_blockingcoll_add(Dn2CppObject* coll, Dn2CppObject* boxedOrRef)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    auto* ctl = c->ctl;
    std::unique_lock<std::mutex> lk(ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    if (ctl->addingCompleted)
        dn2cpp_throw_sr0(&dn2cpp_invalid_operation_exception_type, DN2CPP_SR_BLOCKING_COMPLETED);
    if (ctl->boundedCapacity > 0)
        ctl->notFull.wait(lk, [&] { return ctl->count < ctl->boundedCapacity || ctl->addingCompleted; });
    // The lock was released only inside the wait, so a completion seen now came during it.
    if (ctl->addingCompleted)
        dn2cpp_throw_sr0(&dn2cpp_invalid_operation_exception_type, DN2CPP_SR_BLOCKING_ADD_CONCURRENT_COMPLETE);
    dn2cpp_blockingcoll_enqueue_locked(c, boxedOrRef);
    ctl->notEmpty.notify_one();
}

// TryAdd(item [, timeout]): like Add but bounded, returns 0 instead of blocking past
// the timeout (0 = single immediate attempt, -1 = infinite). Still throws
// InvalidOperationException when adding is completed.
int32_t dn2cpp_blockingcoll_tryadd(Dn2CppObject* coll, Dn2CppObject* boxedOrRef, int32_t timeoutMs)
{
    dn2cpp_blockingcoll_require_timeout(timeoutMs);
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    auto* ctl = c->ctl;
    std::unique_lock<std::mutex> lk(ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    if (ctl->addingCompleted)
        dn2cpp_throw_sr0(&dn2cpp_invalid_operation_exception_type, DN2CPP_SR_BLOCKING_COMPLETED);
    if (ctl->boundedCapacity > 0 && ctl->count >= ctl->boundedCapacity)
    {
        if (timeoutMs == 0)
            return 0;
        if (timeoutMs < 0)
            ctl->notFull.wait(lk, [&] { return ctl->count < ctl->boundedCapacity || ctl->addingCompleted; });
        else
            ctl->notFull.wait_for(lk, std::chrono::milliseconds(timeoutMs),
                [&] { return ctl->count < ctl->boundedCapacity || ctl->addingCompleted; });
        if (ctl->addingCompleted)
            dn2cpp_throw_sr0(&dn2cpp_invalid_operation_exception_type,
                DN2CPP_SR_BLOCKING_ADD_CONCURRENT_COMPLETE);
        if (ctl->count >= ctl->boundedCapacity)
            return 0; // timed out, still full
    }
    dn2cpp_blockingcoll_enqueue_locked(c, boxedOrRef);
    ctl->notEmpty.notify_one();
    return 1;
}

// Take(): block until an element is available; throw InvalidOperationException when
// the collection is completed and empty (drained). Returns the boxed/reference value.
Dn2CppObject* dn2cpp_blockingcoll_take(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    auto* ctl = c->ctl;
    std::unique_lock<std::mutex> lk(ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    ctl->notEmpty.wait(lk, [&] { return ctl->count > 0 || ctl->addingCompleted; });
    if (ctl->count == 0)
        dn2cpp_throw_sr0(&dn2cpp_invalid_operation_exception_type, DN2CPP_SR_BLOCKING_CANT_TAKE_WHEN_DONE);
    Dn2CppObject* v = dn2cpp_blockingcoll_dequeue_locked(c);
    ctl->notFull.notify_one();
    return v;
}

static void dn2cpp_blockingcoll_cancel_wait(Dn2CppObject*, Dn2CppObject* coll)
{
    auto* ctl = static_cast<Dn2CppBlockingCollection*>(coll)->ctl;
    // Serialize with the predicate-to-wait transition. Each consumer can have
    // a different token, so waking an arbitrary one could strand the canceled one.
    std::lock_guard<std::mutex> lk(ctl->mtx);
    ctl->notEmpty.notify_all();
}

// TryTake(out item [, timeout]): 1 + *out set on success; 0 + *out = nullptr on
// timeout or completed-empty (0 = single immediate attempt, -1 = infinite).
int32_t dn2cpp_blockingcoll_trytake(Dn2CppObject* coll, int32_t timeoutMs, Dn2CppObject** out,
                                    Dn2CppCancelSource* source)
{
    dn2cpp_blockingcoll_require_timeout(timeoutMs);
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    auto* ctl = c->ctl;
    std::unique_ptr<Dn2CppCancelReg, decltype(&dn2cpp_cts_unregister)> registration(
        nullptr, &dn2cpp_cts_unregister);
    std::unique_lock<std::mutex> lk(ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
#ifdef __EMSCRIPTEN__
    // The threadless CancelAfter poll may run arbitrary callbacks synchronously.
    if (source != nullptr)
    {
        lk.unlock();
        dn2cpp_cts_is_cancelled(source);
        lk.lock();
        dn2cpp_blockingcoll_require_live(c);
    }
#endif
    auto canceled = [source] { return source != nullptr && source->canceled.load(std::memory_order_acquire); };
    if (canceled())
        dn2cpp_throw_canceled(source);
    if (ctl->count == 0)
    {
        if (ctl->addingCompleted || timeoutMs == 0)
        {
            *out = nullptr;
            return 0;
        }
        if (source != nullptr)
        {
            static Dn2CppDelegate wake{{&dn2cpp_object_type}, nullptr,
                reinterpret_cast<void*>(&dn2cpp_blockingcoll_cancel_wait), nullptr, nullptr, nullptr, nullptr, false};
            // Registration can invoke inline. A callback already detached by Cancel
            // can outlive this call, so its state is the managed collection itself.
            lk.unlock();
            registration.reset(dn2cpp_cts_register_state(source, &wake, coll));
            lk.lock();
        }
        auto ready = [&] {
            return ctl->count > 0 || ctl->addingCompleted || canceled() || (source != nullptr && ctl->disposed);
        };
        if (timeoutMs < 0)
            ctl->notEmpty.wait(lk, ready);
        else
            ctl->notEmpty.wait_for(lk, std::chrono::milliseconds(timeoutMs), ready);
        if (source != nullptr)
        {
            dn2cpp_blockingcoll_require_live(c);
            if (canceled())
            {
                // Add may have woken only this waiter while Cancel is still running other callbacks.
                if (ctl->count > 0)
                    ctl->notEmpty.notify_one();
                dn2cpp_throw_canceled(source);
            }
        }
        if (ctl->count == 0)
        {
            *out = nullptr;
            return 0; // timed out, or completed while blocked and still empty
        }
    }
    *out = dn2cpp_blockingcoll_dequeue_locked(c);
    ctl->notFull.notify_one();
    return 1;
}

// CompleteAdding(): mark adding complete and wake every blocked producer/consumer so
// each re-evaluates its predicate (consumers drain then throw; producers throw).
void dn2cpp_blockingcoll_complete_adding(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    auto* ctl = c->ctl;
    {
        std::lock_guard<std::mutex> lk(ctl->mtx);
        dn2cpp_blockingcoll_require_live(c);
        ctl->addingCompleted = true;
    }
    ctl->notEmpty.notify_all();
    ctl->notFull.notify_all();
}

int32_t dn2cpp_blockingcoll_count(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    std::lock_guard<std::mutex> lk(c->ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    return c->ctl->count;
}

int32_t dn2cpp_blockingcoll_is_adding_completed(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    std::lock_guard<std::mutex> lk(c->ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    return c->ctl->addingCompleted ? 1 : 0;
}

int32_t dn2cpp_blockingcoll_is_completed(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    std::lock_guard<std::mutex> lk(c->ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    return (c->ctl->addingCompleted && c->ctl->count == 0) ? 1 : 0;
}

// BoundedCapacity: the unbounded sentinel (0) maps to .NET's -1.
int32_t dn2cpp_blockingcoll_bounded_capacity(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    std::lock_guard<std::mutex> lk(c->ctl->mtx);
    dn2cpp_blockingcoll_require_live(c);
    int32_t cap = c->ctl->boundedCapacity;
    return cap > 0 ? cap : -1;
}

void dn2cpp_blockingcoll_dispose(Dn2CppObject* coll)
{
    auto* c = static_cast<Dn2CppBlockingCollection*>(coll);
    std::lock_guard<std::mutex> lk(c->ctl->mtx);
    c->ctl->disposed = true;
}
