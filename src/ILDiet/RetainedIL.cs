using Mono.Cecil;

namespace Dn2Cpp;

// A standalone input to the patch reader, separate from both the AOT
// reachability graph and the reflection metadata kept in the base image.
internal static class RetainedIL
{
    internal static void Extract(string input, string type, string method, string output)
    {
        using var source = ModuleDefinition.ReadModule(input);
        var owner = source.GetType(type) ?? throw new NotSupportedException($"--retain-il: unknown type {type}");
        bool wholeType = method.Length == 0;
        if (owner.IsNested || owner.IsInterface || owner.IsValueType || owner.HasGenericParameters != wholeType
            || wholeType && (owner.IsAbstract || !owner.IsAutoLayout))
            throw new NotSupportedException($"--retain-il: {type} requires a concrete top-level generic class or a generic method on a non-generic class");
        var methods = owner.Methods.Where(m => wholeType || m.Name == method).ToArray();
        if (methods.Length == 0 || !wholeType && methods.Length != 1)
            throw new NotSupportedException($"--retain-il: missing or ambiguous method {type}::{method}");
        using var slice = ModuleDefinition.CreateModule("RetainedIL", ModuleKind.Dll);
        slice.Mvid = source.Mvid;
        TypeReference Import(TypeReference t)
        {
            if (t == owner || t is GenericParameter)
                return t;
            if (t is ArrayType a && a.IsVector)
                return new ArrayType(Import(a.ElementType));
            if (t is GenericInstanceType generic)
            {
                // The projected TypeDef already denotes this specialization.
                if (generic.ElementType == owner && generic.GenericArguments.SequenceEqual(owner.GenericParameters))
                    return owner;
                var instance = new GenericInstanceType(Import(generic.ElementType));
                foreach (var arg in generic.GenericArguments)
                    instance.GenericArguments.Add(Import(arg));
                return instance;
            }
            if (t is TypeSpecification)
                throw new NotSupportedException($"--retain-il: unsupported ABI {t} on {type}");
            return slice.ImportReference(t);
        }
        void Constraints(IGenericParameterProvider definition)
        {
            foreach (var parameter in definition.GenericParameters)
            {
                parameter.CustomAttributes.Clear();
                foreach (var constraint in parameter.Constraints)
                {
                    constraint.CustomAttributes.Clear();
                    constraint.ConstraintType = Import(constraint.ConstraintType);
                }
            }
        }

        // The caller still belongs to source during token resolution. Import
        // with its generic context so external !n and !!n follow it into slice.
        var importer = new DefaultMetadataImporter(slice);

        // In the closed projection the current owner's !n are already bound.
        // Preserve a direct self edge rather than importing a second copy.
        object Operand(MemberReference member, MethodDefinition caller)
        {
            if (member is TypeReference t)
                return Import(t);
            if (member.DeclaringType.GetElementType() == owner)
            {
                if (member.DeclaringType is GenericInstanceType instance
                    && !instance.GenericArguments.SequenceEqual(owner.GenericParameters))
                    throw new NotSupportedException($"--retain-il: cross-instantiation access {member}");
                if (member is FieldReference field && wholeType)
                    return field.Resolve() ?? throw new NotSupportedException($"--retain-il: unresolved {field}");
                if (member is MethodReference call && call.Resolve() is { } target && methods.Contains(target))
                {
                    if (call is GenericInstanceMethod spec && !spec.GenericArguments.SequenceEqual(caller.GenericParameters))
                        throw new NotSupportedException($"--retain-il: recursive specialization {member}");
                    return target;
                }
            }
            return member switch
            {
                FieldReference field => importer.ImportReference(field, caller),
                MethodReference call => importer.ImportReference(call, caller),
                _ => throw new NotSupportedException($"--retain-il: unsupported operand {member}")
            };
        }

        // Resolve same-module tokens while the defining module still owns
        // the rows. Other definitions become references into the AOT image.
        foreach (var m in methods)
        {
            if (!m.HasBody || m.HasGenericParameters == wholeType || m.IsPInvokeImpl
                || !wholeType && (!m.IsStatic || m.IsVirtual)
                || m.CustomAttributes.Any(a => a.AttributeType.Name is "InlineCppAttribute" or "ConstEvalAttribute"))
                throw new NotSupportedException($"--retain-il: unsupported body {m.FullName}");
            foreach (var op in m.Body.Instructions)
                if (op.Operand is MemberReference operand)
                    op.Operand = Operand(operand, m);
        }
        Constraints(owner);
        owner.BaseType = Import(owner.BaseType);
        owner.CustomAttributes.Clear();
        owner.NestedTypes.Clear();
        owner.Properties.Clear();
        owner.Events.Clear();
        if (!wholeType)
        {
            owner.Fields.Clear();
            owner.Interfaces.Clear();
            foreach (var m in owner.Methods.ToArray())
                if (m != methods[0])
                    owner.Methods.Remove(m);
        }
        foreach (var itf in owner.Interfaces)
        {
            itf.CustomAttributes.Clear();
            itf.InterfaceType = Import(itf.InterfaceType);
        }
        foreach (var field in owner.Fields)
        {
            if (field.CustomAttributes.Any(a => a.AttributeType.Name == "ThreadStaticAttribute") || field.RVA != 0)
                throw new NotSupportedException($"--retain-il: unsupported field {field.FullName}");
            field.CustomAttributes.Clear();
            field.FieldType = Import(field.FieldType);
        }
        foreach (var m in methods)
        {
            m.CustomAttributes.Clear();
            m.MethodReturnType.CustomAttributes.Clear();
            m.ReturnType = Import(m.ReturnType);
            Constraints(m);
            for (int i = 0; i < m.Overrides.Count; ++i)
                m.Overrides[i] = importer.ImportReference(m.Overrides[i], m);
            foreach (var p in m.Parameters)
            {
                p.CustomAttributes.Clear();
                p.ParameterType = Import(p.ParameterType);
            }
            foreach (var local in m.Body.Variables)
                local.VariableType = Import(local.VariableType);
            foreach (var handler in m.Body.ExceptionHandlers)
                if (handler.CatchType is not null)
                    handler.CatchType = Import(handler.CatchType);
        }
        source.Types.Remove(owner);
        slice.Types.Add(owner);
        slice.Write(output, new WriterParameters { Timestamp = 0 });
    }
}
