using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal void RejectVectorLerpMethodSpecification(Module module, MethodSpecificationHandle handle, GenericContext context)
    {
        var specification = module.Reader.GetMethodSpecification(handle);
        if (MethodSpecMethodName(module, specification) != "Lerp") return;
        if (MethodSpecParentTypeName(module, specification) is { } name && CoreIntrinsics.IsVectorEstimateOwnerName(name))
            throw new NotSupportedException("Vector Lerp requires a nongeneric floating-point declaration");
        if (specification.Method.Kind == HandleKind.MemberReference)
        {
            var reference = module.Reader.GetMemberReference((MemberReferenceHandle)specification.Method);
            if (reference.Parent.Kind != HandleKind.TypeSpecification) return;
            var type = module.Reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).DecodeSignature(SigProvider, context);
            while (type.Element is { } element) type = element;
            if (type.Class is { } owner && CoreIntrinsics.IsVectorEstimateOwnerName(owner.FullName))
                throw new NotSupportedException("Vector Lerp requires an unmodified nongeneric declaration");
        }
    }

    internal MethodInfo? TryResolveVectorEstimateReference(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        string operation = reader.GetString(reference.Name);
        if (operation is not ("MultiplyAddEstimate" or "Lerp")) return null;
        if (!HasFloatingPointVectorParent(module, handle, context, reference.Parent, operation)) return null;

        // Decode without caller substitutions. A generic reference must never
        // fall through to a concrete overload during address resolution.
        var signature = reference.DecodeMethodSignature(SigProvider, GenericContext.Empty);
        var owner = ResolveFloatingPointVectorOwner(module, reference.Parent, operation);
        if (!CoreIntrinsics.IsFloatingPointVectorRawSignature(reader.GetBlobReader(reference.Signature), arity: 3))
            throw InvalidFloatingPointVectorReference(operation);
        return ResolveFloatingPointVectorOverload(owner, operation, signature, arity: 3,
            CoreIntrinsics.IsVectorFloatingPointTernary);
    }

    private bool HasFloatingPointVectorParent(Module module, MemberReferenceHandle handle, GenericContext context,
        EntityHandle parent, string operation)
    {
        if (parent.Kind == HandleKind.TypeSpecification)
        {
            var type = module.Reader.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(SigProvider, context);
            while (type.Element is { } element) type = element;
            if (type.Class is { } candidate && CoreIntrinsics.IsVectorEstimateOwnerName(candidate.FullName))
                throw new NotSupportedException($"Vector {operation} requires an unmodified declaring type");
            return false;
        }
        return MemberRefParentTypeName(module, handle) is { } name && CoreIntrinsics.IsVectorEstimateOwnerName(name);
    }

    private ClassInfo ResolveFloatingPointVectorOwner(Module module, EntityHandle parent, string operation)
    {
        ClassInfo? owner = parent.Kind == HandleKind.TypeReference
            ? ResolveTypeRef(module, (TypeReferenceHandle)parent)?.Class
            : parent.Kind == HandleKind.TypeDefinition
                ? ResolveTypeDefMemberRefClass(module, (TypeDefinitionHandle)parent) : null;
        if (owner is null || !CoreIntrinsics.IsVectorEstimateOwner(owner))
            throw InvalidFloatingPointVectorReference(operation);
        return owner;
    }

    private static NotSupportedException InvalidFloatingPointVectorReference(string operation) =>
        new($"Vector {operation} requires its exact floating-point CoreLib reference");

    // Call and address resolution share identity without extending the owner's method catalog.
    private readonly Dictionary<(ClassInfo Owner, MethodDefinitionHandle Definition), MethodInfo> _floatingPointVectorMethods = new();

    private MethodInfo ResolveFloatingPointVectorOverload(ClassInfo owner, string operation,
        MethodSignature<TypeDesc> signature, int arity, Func<MethodInfo, bool> matches)
    {
        // Direct MemberRef decoding does not drain freshly minted vector shapes.
        if (signature.ReturnType.Class is { } vector) EnsureShape(vector);
        if (!CoreIntrinsics.IsFloatingPointVectorSignature(signature, owner, arity))
            throw InvalidFloatingPointVectorReference(operation);

        var reader = owner.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetMethods())
        {
            var definition = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(definition.Name, operation) || definition.GetGenericParameters().Count != 0)
                continue;
            var key = (owner, handle);
            if (!_floatingPointVectorMethods.TryGetValue(key, out var method))
            {
                method = CreateShellMethod(owner, handle, definition, operation);
                _floatingPointVectorMethods.Add(key, method);
            }
            if (matches(method) && SameTypeArg(signature.ReturnType, method.Signature.ReturnType))
                return method;
        }
        throw new NotSupportedException($"Vector {operation} requires its exact floating-point CoreLib declaration");
    }
}
