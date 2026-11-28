using System.Reflection.Metadata;
using Mono.Cecil;
using MethodDefinition = Mono.Cecil.MethodDefinition;
using FieldDefinition = Mono.Cecil.FieldDefinition;
using PropertyDefinition = Mono.Cecil.PropertyDefinition;
using EventDefinition = Mono.Cecil.EventDefinition;
using TypeDefinition = Mono.Cecil.TypeDefinition;
using TypeReference = Mono.Cecil.TypeReference;
using MetadataTokens = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class AssemblyDiet
{
    private readonly HashSet<IMemberDefinition> _dynamicDependencySources = new();

    private void MarkDynamicDependencies(IMemberDefinition source)
    {
        if (source is not (MethodDefinition or FieldDefinition) || !source.HasCustomAttributes
            || PreservationReader.IsFrameworkAssemblyName(source.DeclaringType.Module.Assembly.Name.Name)
            || !_dynamicDependencySources.Add(source)
            || !_byModule.TryGetValue(source.DeclaringType.Module, out var assembly))
            return;
        var reader = assembly.PE.GetMetadataReader();
        int row = (int)source.MetadataToken.RID;
        if (row == 0)
            return;
        var attributes = source is MethodDefinition
            ? reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).GetCustomAttributes()
            : reader.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(row)).GetCustomAttributes();
        foreach (var handle in attributes)
        {
            Spend();
            if (!DynamicDependencyMetadata.TryRead(reader, handle, out var spec) || spec is not { } dependency)
                continue;
            foreach (var reference in DynamicDependencyTargets(source.DeclaringType, dependency))
            {
                if (dependency.MemberSignature is not { } signature)
                {
                    if (dependency.MemberTypes != 0)
                    {
                        MarkSignatureType(reference, used: true);
                        QueueDemand(reference, (Demand)((ulong)(uint)dependency.MemberTypes << AccessedMembersShift));
                    }
                    continue;
                }
                if (!DynamicDependencyMember.TryParse(signature, out var member) || Resolve(reference) is not { } target
                    || !_byModule.TryGetValue(target.Module, out var targetAssembly))
                    continue;
                var targetReader = targetAssembly.PE.GetMetadataReader();
                var targetHandle = MetadataTokens.TypeDefinitionHandle((int)target.MetadataToken.RID);
                var matches = DynamicDependencySignatures.Select(targetReader, targetHandle, member).ToList();
                if (matches.Count == 0)
                    continue;
                MarkSignatureType(reference, used: true);
                NoteCopiedListedOwner(target);
                foreach (var match in matches)
                {
                    Spend();
                    switch (target.Module.LookupToken(MetadataTokens.GetToken(match)))
                    {
                        case MethodDefinition method: MarkReflectedAccessor(method); break;
                        case FieldDefinition field:
                            MarkField(field);
                            if (!field.IsLiteral)
                            {
                                QueueDemand(field.FieldType, Demand.Boxed);
                                if (field.IsStatic) MarkPreservedInitializer(field.DeclaringType);
                            }
                            break;
                        case PropertyDefinition property:
                            MarkProperty(property, getter: true, setter: true);
                            foreach (var accessor in property.OtherMethods) MarkReflectedAccessor(accessor);
                            break;
                        case EventDefinition item: MarkEvent(item); break;
                        case TypeDefinition nested:
                            NoteCopiedListedOwner(nested);
                            NoteNamedTypeContracts(nested);
                            QueueDemand(nested, Demand.AccessedMembers);
                            break;
                    }
                }
            }
        }
    }

    private IEnumerable<TypeReference> DynamicDependencyTargets(TypeDefinition owner, DynamicDependencySpec reference)
    {
        if (reference.Target == DynamicDependencyTarget.DeclaringType)
        {
            yield return owner;
            yield break;
        }
        if (reference.Target == DynamicDependencyTarget.NamedType)
        {
            if (_byModule.TryGetValue(owner.Module, out var source)
                && AccessorTypes.ResolveDocumentationType(source, reference.AssemblyName!, reference.TypeName!, AccessorTypeCandidates) is { } target
                && target.Module.Assembly.MainModule.LookupToken(MetadataTokens.GetToken(target.Type)) is TypeDefinition type)
                yield return type;
            yield break;
        }
        var parsed = ReflectionTypeName.Parse(reference.TypeName!);
        if (parsed is null)
            yield break;
        var result = new SummaryValue();
        var scope = new SummaryValue();
        if (parsed.AssemblySimpleName is null)
            scope.Assemblies.Add(owner.Module);
        ResolveTypeName(parsed, result, scope);
        if (result.Types.Count == 0 && parsed.AssemblySimpleName is null)
            ResolveTypeName(parsed, result, new SummaryValue());
        foreach (var type in result.Types)
            yield return type;
    }
}
