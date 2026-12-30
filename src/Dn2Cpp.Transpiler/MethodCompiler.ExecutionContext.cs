using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    /// <summary>CoreLib keeps the execution and the synchronization context of a thread in two
    /// fields of <c>Thread</c>, and touches them on the current thread only. The runtime's
    /// thread is no emitted struct: both live in a cell of the current thread, so the receiver
    /// is not needed.</summary>
    private bool TryThreadContextField(FieldInfo field, ILOpCode op)
    {
        if (field.Name is not ("_executionContext" or "_synchronizationContext")
            || field.DeclaringClass.FullName != "System.Threading.Thread"
            || field.DeclaringClass.Module.AssemblyName != "System.Private.CoreLib")
            return false;
        bool execution = field.Name == "_executionContext";
        if (op == ILOpCode.Stfld)
        {
            var value = Pop();
            Pop();
            if (execution)
                Emit($"dn2cpp_exec_ctx_set({Cast(value, "Dn2CppObject*")});");
            else
                EmitSyncContextStore(value, field.Type);
            return true;
        }
        Pop();
        _c.NoteReferencedType(field.Type.Class!);
        string type = CppTypes.Of(field.Type);
        Push(StackKind.Ref, type, $"(({type}){(execution ? "dn2cpp_exec_ctx_get" : "dn2cpp_sync_ctx_get")}())");
        Top = Top with { StaticType = field.Type };
        return true;
    }

    /// <summary>A delegate that the runtime is to run later or on another thread, bound to the
    /// execution context of the call that hands it over. An API's <c>Unsafe</c> twin does not
    /// flow it (<paramref name="flows"/>) and passes the delegate as it is.</summary>
    private StackEntry Flowed(StackEntry callback, TypeDesc delegateType, bool flows = true)
    {
        if (!flows || !_c.ExecutionContextFlows)
            return callback;
        var invoke = delegateType.Class?.Methods.FirstOrDefault(m => m.Name == "Invoke")
            ?? throw new InvalidOperationException($"{delegateType} has no Invoke to flow a context into");
        var signature = invoke.Signature.ParameterTypes.Select(p => NfiErasedAbi(CppTypes.Of(p)))
            .Prepend(invoke.Signature.ReturnType.IsVoid ? "void" : NfiErasedAbi(CppTypes.Of(invoke.Signature.ReturnType)));
        string flow = NewTemp("Dn2CppObject*");
        Emit($"{flow} = dn2cpp_flow_delegate<{string.Join(", ", signature)}>({Cast(callback, "Dn2CppObject*")});");
        return new StackEntry(flow, StackKind.Ref, "Dn2CppObject*");
    }

    /// <summary>The operand of <c>Parallel.Invoke</c>, with every action bound.</summary>
    private string FlowedActions(StackEntry actions)
    {
        string array = Cast(actions, "Dn2CppArrayRef*");
        return _c.ExecutionContextFlows ? $"dn2cpp_flow_actions({array})" : array;
    }

    /// <summary>The function and the state that a suspension registers for its resumption,
    /// bound to the execution context of the suspension.</summary>
    private (string Function, string State) FlowedResumption(string function, string state) =>
        _c.ExecutionContextFlows
            ? ("&dn2cpp_flow_resume", $"dn2cpp_flow_continuation((void (*)(void*)){function}, {state})")
            : (function, state);
}
