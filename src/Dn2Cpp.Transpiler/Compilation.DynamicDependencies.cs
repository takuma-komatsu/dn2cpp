using System.Reflection;
using System.Reflection.Metadata;
using AccessedMembers = System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private readonly HashSet<(ClassInfo, EntityHandle)> _dynamicDependencySources = new();
    private readonly Queue<(ClassInfo Owner, EntityHandle Source, DynamicDependencySpec Spec)> _pendingDynamicDependencies = new();

    private void NoteDynamicDependencySource(ClassInfo owner, EntityHandle source)
    {
        if (source.IsNil || !IsUserModule(owner.Module)
            || ContainsCanonPlaceholder(owner) && !_runtimeTemplateLevels.Contains(owner)
            || ContainsGenericVar(owner) || !_dynamicDependencySources.Add((owner, source)))
            return;
        var reader = owner.Module.Reader;
        var attributes = source.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)source).GetCustomAttributes()
            : reader.GetFieldDefinition((FieldDefinitionHandle)source).GetCustomAttributes();
        foreach (var attribute in attributes)
        {
            if (!DynamicDependencyMetadata.TryRead(reader, attribute, out var decoded))
                continue;
            if (decoded is { } spec)
                _pendingDynamicDependencies.Enqueue((owner, source, spec));
            else
                WarnDynamicDependency(owner, source, "IL2034", "invalid attribute constructor or payload");
        }
    }

    private bool ApplyPendingDynamicDependencies()
    {
        if (_pendingDynamicDependencies.Count == 0)
            return false;
        while (_pendingDynamicDependencies.Count > 0)
        {
            var (owner, source, spec) = _pendingDynamicDependencies.Dequeue();
            var type = ResolveDynamicDependencyType(owner, source, spec);
            if (type is null)
                continue;
            if (spec.MemberSignature is not { } signature)
            {
                if (spec.MemberTypes == AccessedMembers.None)
                    WarnDynamicDependency(owner, source, "IL2037", "no members match the empty member mask");
                else if (type.Kind == TypeKind.Template && type.TemplateModule is { } module)
                    ReachDynamicDependencyTemplate(module, type.TemplateHandle, spec.MemberTypes, null);
                else if (type.Class is { } level && _runtimeTemplateLevels.Contains(level)
                    ? ReachDynamicDependencyRuntimeLevel(level, spec.MemberTypes, null)
                    : ReachAccessedType(type, spec.MemberTypes))
                    NoteTypeContracts(type);
                else
                    WarnDynamicDependency(owner, source, "IL2037", $"no member matches '{spec.MemberTypes}'");
                continue;
            }
            if (!DynamicDependencyMember.TryParse(signature, out var member))
            {
                WarnDynamicDependency(owner, source, "IL2037", $"invalid member signature '{signature}'");
                continue;
            }
            if (type.Kind == TypeKind.Template && type.TemplateModule is { } template)
            {
                if (!ReachDynamicDependencyTemplate(template, type.TemplateHandle, AccessedMembers.None, member))
                    WarnDynamicDependency(owner, source, "IL2037", $"no member matches '{signature}'");
                continue;
            }
            if (OwnerClass(type) is not { } target || !ReachDynamicDependencyMembers(target, member))
                WarnDynamicDependency(owner, source, "IL2037", $"no member matches '{signature}'");
            else
                NoteTypeContracts(type);
        }
        return true;
    }

    private TypeDesc? ResolveDynamicDependencyType(ClassInfo owner, EntityHandle source, DynamicDependencySpec spec)
    {
        if (spec.Target == DynamicDependencyTarget.DeclaringType)
            return TypeDesc.MakeClass(owner);
        if (spec.Target == DynamicDependencyTarget.TypeValue)
        {
            var name = Dn2Cpp.ReflectionTypeName.Parse(spec.TypeName!);
            if (name is not null && ResolveParsedTypeName(name, owner.Module, null, false,
                    out _, metadataType: true) is { } type)
                return type;
        }
        else
        {
            string assemblyName = spec.AssemblyName!;
            int comma = assemblyName.IndexOf(',');
            if (comma >= 0)
                assemblyName = assemblyName.Substring(0, comma).Trim();
            if (!Modules.Any(m => string.Equals(m.AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase)))
            {
                WarnDynamicDependency(owner, source, "IL2035", $"unresolved assembly '{spec.AssemblyName}'");
                return null;
            }
            if (AssemblyTypeResolver.ResolveDocumentationType(owner.Module, spec.AssemblyName!, spec.TypeName!, AccessorTypeCandidates) is { } target)
                return SerializedTypeDesc(target.Module, target.Type, null);
        }
        WarnDynamicDependency(owner, source, "IL2036", $"unresolved type '{spec.TypeName}'");
        return null;
    }

    private readonly Dictionary<(Module, TypeDefinitionHandle), List<(AccessedMembers, DynamicDependencyMember?)>> _dynamicDependencyTemplates = new();

    private bool ReachDynamicDependencyTemplate(Module module, TypeDefinitionHandle handle, AccessedMembers mask, DynamicDependencyMember? member)
    {
        if (member is { } selector && !DynamicDependencySignatures.Select(module.Reader, handle, selector).Any())
            return false;
        var key = (module, handle);
        if (!_dynamicDependencyTemplates.TryGetValue(key, out var rules))
            _dynamicDependencyTemplates.Add(key, rules = new());
        rules.Add((mask, member));
        // A request can select a template before the dependency's source is reached.
        if (Phase is EmitPhase.Discovery or EmitPhase.LayoutClosure or EmitPhase.Planning
            && _templateRequests.TryGetValue(GenericDefinitionKey(module, handle), out var request))
            foreach (var tuple in request.Tuples.ToList())
                if (tuple is not null && StaticReflectionType(module, handle, tuple) is { } closed)
                    NoteTypeContracts(closed);
        foreach (var type in Classes.ToList())
            if (type.Module == module && type.Handle == handle)
                ApplyDynamicDependencyTemplate(type, mask, member);
        return true;
    }

    private void ApplyDynamicDependencyTemplates(ClassInfo owner)
    {
        if (!_dynamicDependencyTemplates.TryGetValue((owner.Module, owner.Handle), out var rules))
            return;
        foreach (var (mask, member) in rules)
            ApplyDynamicDependencyTemplate(owner, mask, member);
    }

    private void ApplyDynamicDependencyTemplate(ClassInfo owner, AccessedMembers mask, DynamicDependencyMember? member)
    {
        if (_runtimeTemplateLevels.Contains(owner))
        {
            ReachDynamicDependencyRuntimeLevel(owner, mask, member);
            return;
        }
        if (ContainsCanonPlaceholder(owner) || ContainsGenericVar(owner))
            return;
        if (member is { } selector)
            ReachDynamicDependencyMembers(owner, selector);
        else
            ReachAccessedMembers(owner, mask);
    }

    private bool ReachDynamicDependencyMembers(ClassInfo owner, DynamicDependencyMember member)
    {
        if (_runtimeTemplateLevels.Contains(owner))
            return ReachDynamicDependencyRuntimeLevel(owner, AccessedMembers.None, member);
        if (owner.Handle.IsNil || ContainsCanonPlaceholder(owner) || ContainsGenericVar(owner))
            return false;
        var matches = DynamicDependencySignatures.Select(owner.Module.Reader, owner.Handle, member).ToHashSet();
        if (matches.Count == 0)
            return false;
        var selected = SelectDynamicDependencyRows(owner, member, matches);
        foreach (var row in NoteListedRows(selected))
        {
            if (row.Method is { Name: ".ctor", IsStatic: false } ctor
                && (ctor.Attributes & MethodAttributes.RTSpecialName) != 0)
                ConstructSelected(ctor);
            else if (row.Method is { } generic && IsOpenGenericMethod(generic))
            {
                if (_accessedGenericMethods.Add((generic.DeclaringClass, generic.Handle)))
                    foreach (var instance in MethodInstancesFor(generic.Module, generic.Handle).Values.ToList())
                        ReachAccessedMethodInstance(instance);
            }
            else
                InvokeSelectedMember(row, ReflectionAccessor.All, includeOtherAccessors: true);
        }
        ReachDynamicDependencyNestedTypes(owner.Module, matches);
        return true;
    }

    private List<REntity> SelectDynamicDependencyRows(ClassInfo owner, DynamicDependencyMember member, HashSet<EntityHandle> matches)
    {
        const int flags = ReflectionApis.Public | ReflectionApis.NonPublic | ReflectionApis.Instance
            | ReflectionApis.Static | ReflectionApis.DeclaredOnly;
        NoteReflectionMetadataOwner(owner);
        var rows = SelectMembers(owner, null, member.Name, flags, null, -1, includeNestedTypes: false);
        rows.RemoveAll(row => !matches.Contains(row.Method is { } method ? method.Handle
            : row.Field is { } field ? field.Handle : row.Member));
        return rows;
    }

    private void ReachDynamicDependencyNestedTypes(Module module, HashSet<EntityHandle> matches)
    {
        foreach (var match in matches)
            if (match.Kind == HandleKind.TypeDefinition)
            {
                var nested = (TypeDefinitionHandle)match;
                if (SerializedTypeDesc(module, nested, null)?.Class is { } closed)
                    ReachAccessedMembers(closed, AccessedMembers.All);
                else
                    ReachAccessedGenericDefinition(module, nested);
            }
    }

    private bool ReachDynamicDependencyRuntimeLevel(ClassInfo level, AccessedMembers mask, DynamicDependencyMember? member)
    {
        var asked = new HashSet<(int Module, MethodDefinitionHandle Method)>();
        if (!CollectDynamicDependencyTemplateRows(level, mask, member, asked))
            return false;
        if (asked.Count != 0)
            ReachAskedTemplateMembers(asked);
        return true;
    }

    private bool CollectDynamicDependencyTemplateRows(ClassInfo level, AccessedMembers mask, DynamicDependencyMember? member,
        HashSet<(int Module, MethodDefinitionHandle Method)> asked)
    {
        List<REntity> rows;
        bool foundInterface = false;
        if (member is { } selector)
        {
            var matches = DynamicDependencySignatures.Select(level.Module.Reader, level.Handle, selector).ToHashSet();
            if (matches.Count == 0)
                return false;
            rows = SelectDynamicDependencyRows(level, selector, matches);
            ReachDynamicDependencyNestedTypes(level.Module, matches);
        }
        else
        {
            NoteReflectionMetadataOwner(level);
            if ((mask & AccessedMembers.Interfaces) != 0)
                foreach (var contract in ReflectedInterfaces(level))
                {
                    foundInterface = true;
                    NoteTypeIdentityClosure(TypeDesc.MakeClass(contract), keepSeed: false);
                    if (mask == AccessedMembers.All)
                        ReachAccessedMembers(contract, mask);
                }
            rows = SelectMembers(level, null, null, 0, null, -1, accessedMembers: mask);
        }

        foreach (var row in NoteListedRows(rows))
        {
            if (row.Kind == REntityKind.Definition && row.Assembly is { } module)
                ReachAccessedGenericDefinition(module, row.Definition);
            else if (row.Type?.Class is { } nested)
                ReachAccessedMembers(nested, AccessedMembers.All);
            else if (row.Field is { } field)
                ReachReflectedField(field, reads: true);
            else if (row.Method is { } method)
                Retain(method);
            else if (row.Kind is REntityKind.Property or REntityKind.Event)
                foreach (var accessor in AccessorsOf(row, ReflectionAccessor.All, includeOtherAccessors: true))
                    Retain(accessor);
        }
        return member is not null || rows.Count != 0 || foundInterface;

        void Retain(MethodInfo method)
        {
            if (IsOpenGenericMethod(method))
                return;
            if (!_runtimeTemplateLevels.Contains(method.DeclaringClass))
            {
                if (method is { Name: ".ctor", IsStatic: false }
                    && (method.Attributes & MethodAttributes.RTSpecialName) != 0)
                    ConstructSelected(method);
                else
                    InvokeTarget(method);
            }
            else if (method.Rva == 0)
                NoteDynamicDependencySource(method.DeclaringClass, method.Handle);
            else
                asked.Add((method.Module.Index, method.Handle));
        }
    }

    private static void WarnDynamicDependency(ClassInfo owner, EntityHandle source, string code, string reason)
    {
        var reader = owner.Module.Reader;
        var name = source.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)source).Name
            : reader.GetFieldDefinition((FieldDefinitionHandle)source).Name;
        Console.Error.WriteLine($"dn2cpp: warning {code}: {owner.Module.AssemblyName} {owner.FullName}.{reader.GetString(name)}: DynamicDependency {reason}");
    }
}
