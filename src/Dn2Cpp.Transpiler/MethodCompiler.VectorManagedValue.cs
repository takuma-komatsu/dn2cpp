using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // A width placeholder can denote both an enum and a supported integer. Their
    // Numerics vectors do not share storage or support/exception semantics.
    private void TaintCanonicalVectorOwner(ClassInfo owner)
    {
        if (CoreIntrinsics.IsVectorExplicitOwner(owner))
            TaintIfCanonical(owner, "numerics-vector-element");
    }

    private static bool IsNumericsVectorFacade(ClassInfo owner)
    {
        if (owner.Handle.IsNil || owner.Module.AssemblyName != "System.Private.CoreLib") return false;
        var reader = owner.Module.Reader;
        var definition = reader.GetTypeDefinition(owner.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 0
            && reader.StringComparer.Equals(definition.Namespace, "System.Numerics")
            && reader.StringComparer.Equals(definition.Name, "Vector");
    }

    private void TaintCanonicalVectorOperation(EntityHandle handle, bool includeFixed)
    {
        if (!SharedTrial) return;
        MethodSpecification? specification = null;
        if (handle.Kind == HandleKind.MethodSpecification)
        {
            specification = _reader.GetMethodSpecification((MethodSpecificationHandle)handle);
            handle = specification.Value.Method;
        }
        EntityHandle parent;
        StringHandle name;
        if (handle.Kind == HandleKind.MemberReference)
        {
            var reference = _reader.GetMemberReference((MemberReferenceHandle)handle);
            parent = reference.Parent;
            name = reference.Name;
        }
        else if (handle.Kind == HandleKind.MethodDefinition)
        {
            var definition = _reader.GetMethodDefinition((MethodDefinitionHandle)handle);
            parent = definition.GetDeclaringType();
            name = definition.Name;
        }
        else return;

        var candidate = Compilation.ClassifyVectorOwner(_module, parent, includeFacade: true, includeFixed);
        bool checkNumerics = candidate is VectorOwnerCandidate.Numerics or VectorOwnerCandidate.Contextual;
        var owner = checkNumerics ? ResolveVectorOperationOwner(parent) : null;
        if (owner is not null)
            TaintCanonicalNumericsOperation(owner, specification);
        if (!includeFixed) return;

        // A constrained receiver can taint even when the declaration is unrelated.
        // Check it before resolving a fixed-only candidate. A contextual lookup
        // already made for Numerics is final even if it yielded no class.
        bool isEquals = _reader.StringComparer.Equals(name, "Equals");
        if (_constrained?.Class is { } constrained)
            TaintCanonicalFixedVectorValueOwner(constrained, isEquals);
        if (!checkNumerics && (candidate == VectorOwnerCandidate.Fixed || isEquals))
            owner = ResolveVectorOperationOwner(parent);
        if (owner is not null)
            TaintCanonicalFixedVectorValueOperation(owner, isEquals, specification);
    }

    private ClassInfo? ResolveVectorOperationOwner(EntityHandle parent)
    {
        var type = parent.Kind switch
        {
            HandleKind.TypeSpecification => _reader.GetTypeSpecification((TypeSpecificationHandle)parent)
                .DecodeSignature(_c.SigProvider, _method.Context),
            HandleKind.TypeReference => _c.ResolveTypeRef(_module, (TypeReferenceHandle)parent),
            HandleKind.TypeDefinition => _method.DeclaringClass.Module == _module && _method.DeclaringClass.Handle == parent
                ? TypeDesc.MakeClass(_method.DeclaringClass)
                : _c.GetTypeDescForDefinition(_module, (TypeDefinitionHandle)parent),
            _ => null,
        };
        return type?.Class;
    }

    private void TaintCanonicalNumericsOperation(ClassInfo owner, MethodSpecification? specification)
    {
        TaintCanonicalVectorOwner(owner);
        if (specification is { } spec && IsNumericsVectorFacade(owner))
            foreach (var argument in spec.DecodeSignature(_c.SigProvider, _method.Context))
                TaintIfCanonical(argument, "numerics-vector-element");
    }
}
