#pragma once

#include "dn2cpp_core.h"

// The flow of the execution context into the callbacks that generated code hands to the
// runtime. Generated code includes this file only when the image can assign an AsyncLocal:
// without one every thread holds the default context, and nothing has to follow a callback.

// Defined by the generated program over CoreLib's bodies. The capture is null while the flow
// is suppressed. The restore makes `context` (null: the default one) the calling thread's and
// raises the change notifications; no exception leaves it.
Dn2CppObject* dn2cpp_exec_ctx_capture();
void dn2cpp_exec_ctx_restore(Dn2CppObject* context);

// Runs a block under `captured`, or under the thread's own context when that is null, and puts
// the thread's context back whatever the block did to it.
class Dn2CppExecCtxScope
{
public:
    explicit Dn2CppExecCtxScope(Dn2CppObject* captured = nullptr) : previous(dn2cpp_exec_ctx_get())
    {
        if (captured != nullptr)
            dn2cpp_exec_ctx_restore(captured);
    }
    ~Dn2CppExecCtxScope()
    {
        if (dn2cpp_exec_ctx_get() != previous)
            dn2cpp_exec_ctx_restore(previous);
    }
    Dn2CppExecCtxScope(const Dn2CppExecCtxScope&) = delete;
    Dn2CppExecCtxScope& operator=(const Dn2CppExecCtxScope&) = delete;

private:
    Dn2CppObject* previous;
};

// What a suspended await registers instead of (fn, state): the same resumption, under the
// context of the suspension. An object, because a custom awaiter sees it as a delegate's target.
struct Dn2CppFlowContinuation : Dn2CppObject
{
    Dn2CppObject* context;
    void (*fn)(void*);
    void* state;
};

inline void* dn2cpp_flow_continuation(void (*fn)(void*), void* state)
{
    Dn2CppObject* context = dn2cpp_exec_ctx_capture();
    auto* flow = static_cast<Dn2CppFlowContinuation*>(dn2cpp_alloc(sizeof(Dn2CppFlowContinuation)));
    flow->type = &dn2cpp_object_type;
    flow->context = context;
    flow->fn = fn;
    flow->state = state;
    dn2cpp_gc_write_barrier(flow);
    return flow;
}

inline void dn2cpp_flow_resume(void* continuation)
{
    auto* flow = static_cast<Dn2CppFlowContinuation*>(continuation);
    Dn2CppExecCtxScope scope(flow->context);
    flow->fn(flow->state);
}

// A delegate that runs `inner` under the context captured at its creation. The runtime calls
// every delegate as method(target, arguments...), so this one stands in for any of them.
// R and A are the types of the delegate's Invoke as its method pointer spells them.
struct Dn2CppFlowDelegate : Dn2CppDelegate
{
    Dn2CppObject* context;
    Dn2CppDelegate* inner;
};

template<typename R, typename... A>
R dn2cpp_flow_invoke(Dn2CppDelegate* inner, A... args)
{
    if (inner->prev != nullptr)
        dn2cpp_flow_invoke<R, A...>(static_cast<Dn2CppDelegate*>(inner->prev), args...);
    return reinterpret_cast<R (*)(Dn2CppObject*, A...)>(inner->method)(inner->target, args...);
}

template<typename R, typename... A>
R dn2cpp_flow_thunk(Dn2CppObject* self, A... args)
{
    auto* flow = static_cast<Dn2CppFlowDelegate*>(self);
    Dn2CppExecCtxScope scope(flow->context);
    return dn2cpp_flow_invoke<R, A...>(flow->inner, args...);
}

// A null delegate stays null for the consumer to refuse, and one handed over while the flow is
// suppressed is run as it is.
template<typename R, typename... A>
Dn2CppObject* dn2cpp_flow_delegate(Dn2CppObject* inner)
{
    Dn2CppObject* context = inner != nullptr ? dn2cpp_exec_ctx_capture() : nullptr;
    if (context == nullptr)
        return inner;
    auto* flow = static_cast<Dn2CppFlowDelegate*>(dn2cpp_alloc(sizeof(Dn2CppFlowDelegate)));
    flow->type = inner->type;
    flow->target = flow;
    flow->method = reinterpret_cast<void*>(&dn2cpp_flow_thunk<R, A...>);
    flow->context = context;
    flow->inner = static_cast<Dn2CppDelegate*>(inner);
    dn2cpp_gc_write_barrier(flow);
    return flow;
}

// Parallel.Invoke's array, with every action bound.
inline Dn2CppArrayRef* dn2cpp_flow_actions(Dn2CppArrayRef* actions)
{
    if (actions == nullptr)
        return nullptr;
    auto* flows = dn2cpp_newarr_ref_t(actions->length, actions->type);
    for (int32_t i = 0; i < actions->length; i++)
        dn2cpp_gc_store_ref(&flows->data[i], dn2cpp_flow_delegate<void>(actions->data[i]));
    return flows;
}

// Thread.Start's binding. A new thread is in the default context, so from there it needs none.
inline Dn2CppObject* dn2cpp_flow_thread_start(Dn2CppObject* start, bool parameterized)
{
    if (dn2cpp_exec_ctx_get() == nullptr)
        return start;
    return parameterized ? dn2cpp_flow_delegate<void, Dn2CppObject*>(start) : dn2cpp_flow_delegate<void>(start);
}

// Installed as dn2cpp_exec_ctx_switch.
inline void dn2cpp_flow_switch(Dn2CppObject* context)
{
    if (dn2cpp_exec_ctx_get() == context)
        return;
    dn2cpp_exec_ctx_restore(context);
    // The default context is empty, whatever a change callback has assigned meanwhile.
    if (context == nullptr)
        dn2cpp_exec_ctx_set(nullptr);
}
