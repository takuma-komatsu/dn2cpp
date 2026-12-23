using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private void TaintCanonicalFixedVectorValueOwner(ClassInfo owner, bool isEquals)
    {
        if (CoreIntrinsics.IsFixedVectorValueOwner(owner))
            TaintIfCanonical(owner, "fixed-vector-value-element");
        else if (isEquals && owner.Context.TypeArgs is [{ Class: { } vector }]
            && CoreIntrinsics.IsFixedVectorValueEquatableCandidate(owner, vector))
            TaintIfCanonical(vector, "fixed-vector-value-element");
    }

    private static bool IsFixedVectorFacade(ClassInfo owner)
    {
        if (owner.Handle.IsNil || owner.Module.AssemblyName != "System.Private.CoreLib") return false;
        var reader = owner.Module.Reader;
        var definition = reader.GetTypeDefinition(owner.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 0
            && reader.StringComparer.Equals(definition.Namespace, "System.Runtime.Intrinsics")
            && (reader.StringComparer.Equals(definition.Name, "Vector64")
                || reader.StringComparer.Equals(definition.Name, "Vector128")
                || reader.StringComparer.Equals(definition.Name, "Vector256")
                || reader.StringComparer.Equals(definition.Name, "Vector512"));
    }

    private void TaintCanonicalFixedVectorValueOperation(ClassInfo owner, bool isEquals, MethodSpecification? specification)
    {
        TaintCanonicalFixedVectorValueOwner(owner, isEquals);
        if (specification is { } spec && IsFixedVectorFacade(owner))
            foreach (var argument in spec.DecodeSignature(_c.SigProvider, _method.Context))
                TaintIfCanonical(argument, "fixed-vector-element");
    }
}
