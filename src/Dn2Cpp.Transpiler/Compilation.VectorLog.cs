using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal void RejectVectorLogMethodSpecification(Module module, MethodSpecificationHandle handle, GenericContext context)
    {
        var specification = module.Reader.GetMethodSpecification(handle);
        string? operation = MethodSpecMethodName(module, specification);
        if (operation is not ("Log" or "Log2")) return;
        if (MethodSpecParentTypeName(module, specification) is { } name && CoreIntrinsics.IsVectorEstimateOwnerName(name))
            throw new NotSupportedException($"Vector {operation} requires a nongeneric floating-point declaration");
        if (specification.Method.Kind == HandleKind.MemberReference)
        {
            var reference = module.Reader.GetMemberReference((MemberReferenceHandle)specification.Method);
            if (reference.Parent.Kind != HandleKind.TypeSpecification) return;
            var type = module.Reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).DecodeSignature(SigProvider, context);
            while (type.Element is { } element) type = element;
            if (type.Class is { } owner && CoreIntrinsics.IsVectorEstimateOwnerName(owner.FullName))
                throw new NotSupportedException($"Vector {operation} requires an unmodified nongeneric declaration");
        }
    }

    internal MethodInfo? TryResolveVectorLogReference(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        string operation = reader.GetString(reference.Name);
        if (operation is not ("Log" or "Log2")) return null;
        if (!HasFloatingPointVectorParent(module, handle, context, reference.Parent, operation)) return null;

        // Reject malformed logarithm signatures before resolving the owner or decoding the reference.
        if (!CoreIntrinsics.IsFloatingPointVectorRawSignature(reader.GetBlobReader(reference.Signature), arity: 1))
            throw InvalidFloatingPointVectorReference(operation);
        var owner = ResolveFloatingPointVectorOwner(module, reference.Parent, operation);
        var signature = reference.DecodeMethodSignature(SigProvider, GenericContext.Empty);
        return ResolveFloatingPointVectorOverload(owner, operation, signature, arity: 1, CoreIntrinsics.IsVectorLog);
    }
}
