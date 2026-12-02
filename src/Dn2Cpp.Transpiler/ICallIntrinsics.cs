namespace Dn2Cpp;

/// <summary>Translates specific managed calls into target-specific C++ directly
/// at the call site, bypassing the normal managed-call path. Consulted by
/// <see cref="MethodCompiler"/> before its default handling, so the core
/// compiler carries no knowledge of any particular target API.</summary>
internal interface ICallIntrinsics
{
    /// <summary>The lowering shared by direct calls and callable bodies. A null
    /// result selects ordinary managed dispatch. Selecting a lowering neither emits
    /// nor throws: reachability asks it for every address, delegate and reflection
    /// target, and a non-null answer makes the lowering that member's own body.</summary>
    Action<MethodCompiler>? ResolveCall(MethodInfo callee, bool isCallvirt);

    /// <summary>Why a direct call to <paramref name="callee"/> is rejected, or null.
    /// An address of it is rejected with the same reason; reflection leaves it
    /// without an invoker.</summary>
    string? RefuseCall(MethodInfo callee) => null;

    bool TryEmitCall(MethodCompiler mc, MethodInfo callee, bool isCallvirt)
    {
        if (ResolveCall(callee, isCallvirt) is { } emit)
        {
            emit(mc);
            return true;
        }
        if (RefuseCall(callee) is { } reason)
            throw new NotSupportedException(reason);
        return false;
    }

    /// <summary>Attempts to emit a `newobj` (object construction) as an intrinsic.
    /// Returns true when fully handled (ctor args consumed, managed allocation +
    /// any target-specific construction done, result pushed); false to fall
    /// through to the normal generic newobj lowering.</summary>
    bool TryEmitNewobj(MethodCompiler mc, MethodInfo ctor);
}
