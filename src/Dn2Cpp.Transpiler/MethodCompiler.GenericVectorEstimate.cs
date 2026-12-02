namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    /// <summary>The body of a vector member behind a managed type guard, or null.</summary>
    private string? CompileVectorGuard() =>
        CoreIntrinsics.CallableBodyOf(_method, CoreIntrinsics.VectorGuardBodies) switch
        {
            CallableBody.VectorAsGuard => CompileGuardedVectorAs(),
            CallableBody.VectorMagnitudeGuard => CompileVectorMagnitudeManagedGuard(),
            CallableBody.VectorEstimateGuard => CompileGenericVectorEstimateGuard(),
            _ => null,
        };

    private string CompileVectorMagnitudeManagedGuard()
    {
        var guard = _c.ResolveVectorMagnitudeManagedGuard(_method);
        EmitManagedCall(guard, isCallvirt: false);
        Emit($"(void)({Pop().Expr});");
        Emit("dn2cpp_fail(\"unsupported vector Count guard returned\");");
        return RenderWrapperBody("unsupported vector magnitude guard");
    }

    private string CompileGenericVectorEstimateGuard()
    {
        var guard = _c.ResolveGenericVectorEstimateGuard(_method);
        EmitManagedCall(guard, isCallvirt: false);
        Emit($"(void)({Pop().Expr});");
        Emit("dn2cpp_fail(\"unsupported vector Count guard returned\");");
        return RenderWrapperBody("unsupported vector estimate guard");
    }
}
