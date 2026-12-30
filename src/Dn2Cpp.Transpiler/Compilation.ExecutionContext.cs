namespace Dn2Cpp;

internal sealed partial class Compilation
{
    /// <summary>Whether this image can assign an <c>AsyncLocal</c>: discovery reached
    /// <c>ExecutionContext.SetLocalValue</c>. Only then can a thread hold anything but the
    /// default execution context, so only then are CoreLib's context bodies transpiled, and
    /// only then do the lowerings that hand a callback to the runtime carry the context to it
    /// (<c>MethodCompiler.Flowed</c>). Otherwise the rows that answer for the default context
    /// apply, and the image has nothing of the flow.</summary>
    internal bool ExecutionContextFlows { get; private set; }

    /// <summary>The CoreLib bodies behind the runtime's capture and restore
    /// (<c>dn2cpp_exec_ctx.h</c>). Null until <see cref="ExecutionContextFlows"/>.</summary>
    internal MethodInfo? ExecutionContextCapture { get; private set; }
    internal MethodInfo? ExecutionContextRestore { get; private set; }

    // Without an AsyncLocal that has a change callback no context carries a notification.
    private bool _executionContextNotifies;

    // The members a row cut while it applied, reached once it no longer does.
    private readonly List<MethodInfo> _cutExecutionContextMembers = new();

    /// <summary>Whether a row that answers for the default context no longer applies.</summary>
    private bool TranspilesExecutionContextMember(string declType, string name) =>
        ExecutionContextFlows && CoreIntrinsics.IsDefaultExecutionContextBound(declType, name)
        && (_executionContextNotifies || name != "OnValuesChanged");

    /// <summary>Whether a row lowers the calls of ExecutionContext.Capture and Run.</summary>
    internal bool CutsExecutionContextCall(MethodInfo mi) =>
        !ExecutionContextFlows && CoreIntrinsics.IsExecutionContextCut(mi);

    private void NoteExecutionContextFlow(MethodInfo assignment)
    {
        if (ExecutionContextFlows || assignment.DeclaringClass.FullName != CoreIntrinsics.ExecutionContextType)
            return;
        SettleExecutionContext("an AsyncLocal assignment");
        ExecutionContextFlows = true;
        foreach (var m in assignment.DeclaringClass.EnsureMembers().Methods)
        {
            if (m.Name == "Capture")
                ExecutionContextCapture = m;
            else if (m.Name == "RestoreInternal")
                ExecutionContextRestore = m;
            else if (!CoreIntrinsics.IsExecutionContextCut(m))
                continue;
            // A row's replay owns the symbol of a member whose address was taken before.
            if (InterceptFtnTargets.Remove(m))
                Reachable.Remove(m);
            _cutExecutionContextMembers.Add(m);
        }
        if (ExecutionContextCapture is null || ExecutionContextRestore is null)
            throw new NotSupportedException("the execution context cannot flow: this CoreLib has no "
                + CoreIntrinsics.ExecutionContextType + ".Capture and RestoreInternal");
        ReachCutExecutionContextMembers();
    }

    private void NoteExecutionContextNotification(MethodInfo ctor)
    {
        if (_executionContextNotifies || ctor.DeclaringClass.GenericArity == 0
            || GenericDefFullName(ctor.DeclaringClass) != "System.Threading.AsyncLocal"
            || ctor.Signature.ParameterTypes.Length == 0)
            return;
        SettleExecutionContext("an AsyncLocal change callback");
        _executionContextNotifies = true;
        ReachCutExecutionContextMembers();
    }

    private void SettleExecutionContext(string what)
    {
        if (Phase == EmitPhase.Emission)
            throw new InvalidOperationException(
                $"emit protocol: {what} was first reached by the emission pass, after bodies were emitted without it");
    }

    private void ReachCutExecutionContextMembers()
    {
        var cut = _cutExecutionContextMembers.ToArray();
        _cutExecutionContextMembers.Clear();
        foreach (var m in cut)
            Reach(m);
    }
}
