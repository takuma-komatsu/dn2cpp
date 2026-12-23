namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private ClassInfo? _timedSemaphoreWaiterNode;
    internal ClassInfo RequireTimedSemaphoreWaiterNode()
    {
        if (_timedSemaphoreWaiterNode is not null) return _timedSemaphoreWaiterNode;
        var factory = FindClassByFullName("System.Threading.SemaphoreSlim")?.EnsureMembers().Methods.FirstOrDefault(
            m => m.Name == "CreateAndAddAsyncWaiter" && CoreIntrinsics.IsThreadingPrivate(m));
        if (factory is null)
            throw new NotSupportedException("SemaphoreSlim.WaitAsync(int) requires the CoreLib async waiter layout");
        return _timedSemaphoreWaiterNode = RequireSemaphoreWaiterNode(factory);
    }

    internal ClassInfo RequireSemaphoreWaiterNode(MethodInfo method)
    {
        method.EnsureSignature();
        var node = (method.Name == "CreateAndAddAsyncWaiter"
            ? method.Signature.ReturnType : method.Signature.ParameterTypes[0]).Class
            ?? throw new InvalidOperationException("Semaphore waiter declaration has no node type");
        // The runtime directly reads Prev/Next: an identity-only shell would
        // neither inherit the task header nor contain those two links.
        NoteForceEmit(node);
        NoteReferencedType(node);
        EnsureCompleted(node);
        if (method.Name == "CreateAndAddAsyncWaiter")
        {
            ReachAllocatedType(node);
            DrainReachability();
        }
        return node.EnsureMembers();
    }
}
