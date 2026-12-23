using System.Reflection;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    internal static void ValidateVectorLog(MethodInfo method)
    {
        if (method.Name is "Log" or "Log2" && IsVectorEstimateOwnerName(method.DeclaringClass.FullName)
            && !IsVectorLog(method))
            throw new NotSupportedException($"Vector {method.Name} requires its exact floating-point CoreLib declaration");
    }

    internal static bool IsVectorLog(MethodInfo method) =>
        method.Name is "Log" or "Log2"
        && IsFloatingPointVectorMethodCandidate(method)
        && method.ImplAttributes == MethodImplAttributes.AggressiveInlining
        && IsFloatingPointVectorSignature(method.Signature, method.DeclaringClass, arity: 1)
        && MatchesFloatingPointVectorDefinition(method, arity: 1);
}
