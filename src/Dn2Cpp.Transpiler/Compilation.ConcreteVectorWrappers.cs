using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal MethodInfo? TryResolveConcreteVectorWrapperReference(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        string name = reader.GetString(reference.Name);
        if (CoreIntrinsics.ConcreteVectorWrapperOwner(name) is not { } ownerName) return null;
        if (reference.Parent.Kind == HandleKind.TypeSpecification)
        {
            var type = reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).DecodeSignature(SigProvider, context);
            while (type.Element is { } element) type = element;
            if (type.Class?.FullName == ownerName
                && CoreIntrinsics.IsConcreteVectorWrapperCandidate(name, reference.DecodeMethodSignature(SigProvider, context)))
                throw ConcreteVectorWrapperUnsupported(name);
            return null;
        }
        if (MemberRefParentTypeName(module, handle) != ownerName) return null;
        var signature = reference.DecodeMethodSignature(SigProvider, GenericContext.Empty);
        if (!CoreIntrinsics.IsConcreteVectorWrapperCandidate(name, signature))
        {
            if (CoreIntrinsics.IsConcreteVectorWrapperCandidate(name, reference.DecodeMethodSignature(SigProvider, context)))
                throw ConcreteVectorWrapperUnsupported(name);
            return null;
        }
        // Raw validation precedes all general caches and never uses caller substitutions.
        ClassInfo? owner = reference.Parent.Kind == HandleKind.TypeReference
            ? ResolveTypeRef(module, (TypeReferenceHandle)reference.Parent)?.Class
            : reference.Parent.Kind == HandleKind.TypeDefinition
                ? ResolveTypeDefMemberRefClass(module, (TypeDefinitionHandle)reference.Parent) : null;
        if (owner is null || owner.FullName != ownerName || !CoreIntrinsics.IsVectorEstimateOwner(owner))
            throw ConcreteVectorWrapperUnsupported(name);
        if (signature.ParameterTypes.Length != 0 && signature.ParameterTypes[0].Class is { } operand) EnsureShape(operand);
        if (!CoreIntrinsics.IsConcreteVectorWrapperSignature(name, signature, owner.Module, reader.GetBlobReader(reference.Signature)))
            throw ConcreteVectorWrapperUnsupported(name);
        EnsureShape(owner);
        if (owner.MethodsNamed(name) is { } methods)
            foreach (var method in methods)
                if (CoreIntrinsics.IsConcreteVectorWrapper(method)
                    && signature.ParameterTypes.Length == method.Signature.ParameterTypes.Length
                    && SameTypeArg(signature.ParameterTypes[0], method.Signature.ParameterTypes[0])) return method;
        throw ConcreteVectorWrapperUnsupported(name);
    }

    internal void RejectConcreteVectorWrapperMethodSpecification(Module module, MethodSpecificationHandle handle, GenericContext context)
    {
        var specification = module.Reader.GetMethodSpecification(handle);
        string? name = MethodSpecMethodName(module, specification);
        if (name is null || CoreIntrinsics.ConcreteVectorWrapperOwner(name) is not { } ownerName) return;
        if (specification.Method.Kind == HandleKind.MemberReference)
        {
            if (TryResolveConcreteVectorWrapperReference(module, (MemberReferenceHandle)specification.Method, context) is not null)
                throw ConcreteVectorWrapperUnsupported(name);
        }
        else if (specification.Method.Kind == HandleKind.MethodDefinition && MethodSpecParentTypeName(module, specification) == ownerName)
        {
            var definition = module.Reader.GetMethodDefinition((MethodDefinitionHandle)specification.Method);
            if (CoreIntrinsics.IsConcreteVectorWrapperCandidate(name, definition.DecodeSignature(SigProvider, context)))
                throw ConcreteVectorWrapperUnsupported(name);
        }
    }

    private static NotSupportedException ConcreteVectorWrapperUnsupported(string name) =>
        new(CoreIntrinsics.IsConcreteVectorReductionName(name)
            ? "Concrete vector reduction requires an exact nongeneric CoreLib declaration and unmodified reference"
            : $"Vector {name} requires an exact nongeneric CoreLib declaration and unmodified reference");
}
