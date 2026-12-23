using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private void ValidateInteger128CheckedSpec(Module module, MethodSpecification specification, MethodInfo method)
    {
        if (method.Name != "CreateChecked") return;
        var owner = method.DeclaringClass;
        bool interfaceForm = CoreIntrinsics.IsInteger128CheckedInterfaceDefinition(owner);
        // Validate the owner before a closed-method predicate can decline it and
        // let ordinary static-interface dispatch select a different factory.
        if (interfaceForm && (owner.Module.Reader.GetTypeDefinition(owner.Handle).GetGenericParameters().Count != 1
                || owner.Context.TypeArgs.Length != 1))
            throw new NotSupportedException("INumberBase.CreateChecked requires exactly one owner type argument");
        var target = interfaceForm ? owner.Context.TypeArgs[0].Class : owner;
        if (target is null || !CoreIntrinsics.IsInteger128CheckedType(target)
            || method.Context.MethodArgs is not [var source]
            || !CoreIntrinsics.IsInteger128CheckedSource(source, target))
            return;
        var reader = module.Reader;
        string name = target.Name;
        bool exact = interfaceForm
            ? CoreIntrinsics.Integer128CheckedInterfaceTarget(method) == target
            : CoreIntrinsics.IsInteger128Checked(method);
        if (!exact || !CoreIntrinsics.IsInteger128CheckedInstantiation(reader, specification.Signature))
            throw new NotSupportedException($"{name}.CreateChecked requires its exact closed integer MethodSpec signature");
        if (specification.Method.Kind != HandleKind.MemberReference) return;
        var reference = reader.GetMemberReference((MemberReferenceHandle)specification.Method);
        var signature = reference.DecodeMethodSignature(SigProvider,
            new GenericContext(owner.Context.TypeArgs, method.Context.MethodArgs));
        if (!CoreIntrinsics.IsInteger128CheckedSignature(reader, reader.GetBlobReader(reference.Signature), interfaceForm)
            || !CoreIntrinsics.IsInteger128CheckedDecodedSignature(signature, target, source))
            throw new NotSupportedException($"{name}.CreateChecked requires its exact MethodSpec MemberRef signature");
        if (reference.Parent.Kind == HandleKind.TypeSpecification)
        {
            var parent = reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).Signature;
            if (!(interfaceForm ? CoreIntrinsics.IsInteger128CheckedOwnerSignature(reader, parent)
                    : CoreIntrinsics.IsInteger128CheckedTypeSignature(reader, parent)))
                throw new NotSupportedException($"{name}.CreateChecked requires an unmodified exact owner TypeSpec");
        }
    }

    internal MethodInfo ResolveInteger128CheckedInterface(Module module, EntityHandle constrainedHandle,
        ClassInfo constrained, ClassInfo target, TypeDesc[] methodArgs)
    {
        // The declared TSelf owns the diagnostic, even when the constrained operand names the other integer.
        if (constrained != target)
            throw new NotSupportedException($"{target.Name}.CreateChecked requires its exact constrained interface signature");
        var reader = target.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(target.Handle).GetMethods())
        {
            var definition = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(definition.Name, "CreateChecked")) continue;
            var concrete = InstantiateMethodOnClass(target, target.Module, handle, methodArgs);
            if (!CoreIntrinsics.IsInteger128Checked(concrete)) continue;
            if (constrainedHandle.Kind == HandleKind.TypeSpecification
                && !CoreIntrinsics.IsInteger128CheckedTypeSignature(module.Reader,
                    module.Reader.GetTypeSpecification((TypeSpecificationHandle)constrainedHandle).Signature))
                throw new NotSupportedException($"{target.Name}.CreateChecked requires an unmodified constrained TypeSpec");
            return concrete;
        }
        throw new NotSupportedException($"{target.Name}.CreateChecked concrete integer factory is unavailable");
    }
}
