using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private readonly Dictionary<ClassInfo, uint> _attributeUsageFlags = new();

    // Zero is AttributeUsage's default: inherited, with one instance per type.
    internal uint AttributeUsageFlags(ClassInfo attribute)
    {
        if (_attributeUsageFlags.TryGetValue(attribute, out uint flags))
            return flags;
        // CLR reads usage from this definition, not from its attribute base class.
        if (!attribute.Handle.IsNil)
        {
            var reader = attribute.Module.Reader;
            foreach (var handle in reader.GetTypeDefinition(attribute.Handle).GetCustomAttributes())
            {
                var row = reader.GetCustomAttribute(handle);
                if (AttributeTypeName(reader, row) != "System.AttributeUsageAttribute")
                    continue;
                var usage = row.DecodeValue(AttrProvider);
                foreach (var argument in usage.NamedArguments)
                {
                    if (argument.Name == "Inherited" && argument.Value is false)
                        flags |= 1;
                    if (argument.Name == "AllowMultiple" && argument.Value is true)
                        flags |= 2;
                }
                _attributeUsageFlags.Add(attribute, flags);
                return flags;
            }
        }
        _attributeUsageFlags.Add(attribute, flags);
        return flags;
    }

    // The walk at run time reads the overridden member's row, which the trim must keep.
    // Framework members carry no recorded attributes, so their rows add nothing.
    private void ListAttributeBaseRow(REntity member)
    {
        if (IsUserModule(member.Owner!.Module))
            NoteListedRows(new List<REntity> { member });
    }

    private MethodInfo? ListAttributeBaseMethod(MethodInfo method)
    {
        var overridden = AttributeBaseMethod(method);
        if (overridden is not null)
            ListAttributeBaseRow(new REntity
            {
                Kind = REntityKind.Method, Method = overridden, Owner = overridden.DeclaringClass,
            });
        return overridden;
    }

    /// <summary>The property or event <paramref name="member"/> inherits attributes from: the
    /// nearest one with a method that its getter, else its setter, or its add method
    /// overrides.</summary>
    private (ClassInfo Class, EntityHandle Handle)? AttributeBaseMember(ClassInfo owner, EntityHandle member)
    {
        bool property = member.Kind == HandleKind.PropertyDefinition;
        var reader = owner.Module.Reader;
        MethodDefinitionHandle accessor;
        if (property)
        {
            var declared = reader.GetPropertyDefinition((PropertyDefinitionHandle)member).GetAccessors();
            accessor = declared.Getter.IsNil ? declared.Setter : declared.Getter;
        }
        else
            accessor = reader.GetEventDefinition((EventDefinitionHandle)member).GetAccessors().Adder;
        if (accessor.IsNil)
            return null;
        var declaredAccessor = MethodOf(owner, accessor);
        // The caller lists the member found, which keeps its accessors' rows too.
        for (var method = declaredAccessor is null ? null : AttributeBaseMethod(declaredAccessor);
            method is not null; method = AttributeBaseMethod(method))
        {
            var level = method.DeclaringClass;
            var metadata = level.Module.Reader;
            var definition = metadata.GetTypeDefinition(level.Handle);
            if (property)
                foreach (var handle in definition.GetProperties())
                {
                    var candidate = metadata.GetPropertyDefinition(handle).GetAccessors();
                    if (candidate.Getter == method.Handle || candidate.Setter == method.Handle)
                        return (level, handle);
                }
            else
                foreach (var handle in definition.GetEvents())
                    if (metadata.GetEventDefinition(handle).GetAccessors().Adder == method.Handle)
                        return (level, handle);
        }
        return null;
    }

    private MethodInfo? AttributeBaseMethod(MethodInfo method)
    {
        if (!method.IsVirtual || method.IsNewSlot || method.DeclaringClass.IsInterface)
            return null;
        string signature = ReflectionOverrideSignature(method);
        for (var level = EnsureShape(method.DeclaringClass).BaseClass; level is not null;
            level = EnsureShape(level).BaseClass)
        {
            EnsureCompleted(level);
            foreach (var candidate in LookupMethods(level))
                if (candidate.IsVirtual && candidate.Name == method.Name
                    && (method.VtableSlot >= 0 && candidate.VtableSlot >= 0
                        ? candidate.VtableSlot == method.VtableSlot
                        : ReflectionOverrideSignature(candidate) == signature))
                    return candidate;
        }
        return null;
    }
}
