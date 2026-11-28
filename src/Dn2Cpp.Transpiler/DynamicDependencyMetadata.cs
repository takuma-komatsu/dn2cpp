using System.Reflection.Metadata;
using AccessedMembers = System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes;

namespace Dn2Cpp;

internal enum DynamicDependencyTarget : byte { DeclaringType, TypeValue, NamedType }

internal readonly record struct DynamicDependencySpec(
    string? MemberSignature, AccessedMembers MemberTypes,
    DynamicDependencyTarget Target, string? TypeName, string? AssemblyName);

/// <summary>Decodes trimming annotations without depending on a loaded attribute type.</summary>
internal static class DynamicDependencyMetadata
{
    private const string DiagnosticsNamespace = "System.Diagnostics.CodeAnalysis";
    private const string AttributeName = DiagnosticsNamespace + ".DynamicDependencyAttribute";
    private const string MemberTypesName = DiagnosticsNamespace + ".DynamicallyAccessedMemberTypes";

    // A recognized annotation with an unsupported constructor or payload is
    // distinct from an unrelated attribute, so the caller can report IL2034.
    public static bool TryRead(MetadataReader reader, CustomAttributeHandle handle, out DynamicDependencySpec? spec)
    {
        spec = null;
        var attribute = reader.GetCustomAttribute(handle);
        var constructor = attribute.Constructor;
        EntityHandle owner;
        if (constructor.Kind == HandleKind.MethodDefinition)
            owner = reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
        else if (constructor.Kind == HandleKind.MemberReference)
            owner = reader.GetMemberReference((MemberReferenceHandle)constructor).Parent;
        else
            return false;

        string? ownerName = owner.Kind switch
        {
            HandleKind.TypeDefinition => RawSignatureProvider.TypeDefinitionName(reader, (TypeDefinitionHandle)owner),
            HandleKind.TypeReference => RawSignatureProvider.TypeReferenceName(reader, (TypeReferenceHandle)owner),
            _ => null,
        };
        if (ownerName != AttributeName)
            return false;

        try
        {
            var signature = constructor.Kind == HandleKind.MethodDefinition
                ? reader.GetMethodDefinition((MethodDefinitionHandle)constructor).DecodeSignature(RawSignatureProvider.Instance, null)
                : reader.GetMemberReference((MemberReferenceHandle)constructor).DecodeMethodSignature(RawSignatureProvider.Instance, null);
            if (!signature.Header.IsInstance || signature.GenericParameterCount != 0 || signature.ReturnType != "System.Void")
                return true;
            var parameters = signature.ParameterTypes;
            var target = parameters switch
            {
                ["System.String"] => DynamicDependencyTarget.DeclaringType,
                ["System.String" or MemberTypesName, "System.Type"] => DynamicDependencyTarget.TypeValue,
                ["System.String" or MemberTypesName, "System.String", "System.String"] => DynamicDependencyTarget.NamedType,
                _ => (DynamicDependencyTarget?)null,
            };
            if (target is null)
                return true;

            var value = reader.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1)
                return true;
            bool bySignature = parameters[0] == "System.String";
            string? member = bySignature ? value.ReadSerializedString() : null;
            var members = bySignature ? AccessedMembers.None : (AccessedMembers)value.ReadInt32();
            string? type = target == DynamicDependencyTarget.DeclaringType ? null : value.ReadSerializedString();
            string? assembly = target == DynamicDependencyTarget.NamedType ? value.ReadSerializedString() : null;
            if ((bySignature && member is null)
                || (target != DynamicDependencyTarget.DeclaringType && type is null)
                || (target == DynamicDependencyTarget.NamedType && assembly is null))
                return true;

            // The legacy Condition property is not a trimming feature switch.
            // Consume it without changing the unconditional dependency.
            int named = value.ReadUInt16();
            for (int i = 0; i < named; i++)
            {
                if (value.ReadByte() != 0x54 || value.ReadByte() != (byte)SerializationTypeCode.String
                    || value.ReadSerializedString() != "Condition")
                    return true;
                _ = value.ReadSerializedString();
            }
            if (value.RemainingBytes == 0)
                spec = new DynamicDependencySpec(member, members, target.Value, type, assembly);
        }
        catch (BadImageFormatException)
        {
            // An invalid attribute payload is diagnostic, not a preservation rule.
        }
        return true;
    }
}


internal readonly record struct DynamicDependencyMember(
    string Name, int GenericArity, string[]? Parameters, string? ReturnType, bool CanNameGenericType)
{
    // Unqualified names select all non-generic overloads. Explicit () selects
    // just a parameterless member; an optional ~type distinguishes return types.
    public static bool TryParse(string text, out DynamicDependencyMember member)
    {
        member = default;
        int pos = 0;
        while (pos < text.Length && text[pos] is not ('`' or '(' or '~'))
            pos++;
        string name = text.Substring(0, pos);
        if (name.Length == 0)
            return false;
        if (name is not (".ctor" or ".cctor"))
        {
            foreach (char c in name)
                if (char.IsWhiteSpace(c) || c is ':' or '.' or ')' or '[' or ']' or '{' or '}' or ',' or '*' or '@')
                    return false;
            name = name.Replace('#', '.');
        }

        int arity = 0;
        bool genericType = false;
        if (pos < text.Length && text[pos] == '`')
        {
            pos++;
            // ILLink also accepts a single backtick for generic methods.
            genericType = pos >= text.Length || text[pos] != '`';
            if (!genericType)
                pos++;
            int start = pos;
            while (pos < text.Length && text[pos] is >= '0' and <= '9')
            {
                int digit = text[pos++] - '0';
                if (arity > (int.MaxValue - digit) / 10)
                    return false;
                arity = arity * 10 + digit;
            }
            if (pos == start || arity == 0)
                return false;
        }

        string[]? parameters = null;
        if (pos < text.Length && text[pos] == '(')
        {
            pos++;
            var items = new List<string>();
            if (pos < text.Length && text[pos] != ')')
            {
                while (true)
                {
                    if (!TryReadType(text, ref pos, out var type))
                        return false;
                    items.Add(type);
                    if (pos >= text.Length || text[pos] != ',')
                        break;
                    pos++;
                }
            }
            if (pos >= text.Length || text[pos++] != ')')
                return false;
            parameters = items.ToArray();
        }

        string? result = null;
        if (pos < text.Length && text[pos] == '~')
        {
            pos++;
            if (parameters is null || !TryReadType(text, ref pos, out var type))
                return false;
            result = type;
        }
        if (pos != text.Length)
            return false;
        member = new DynamicDependencyMember(name, arity, parameters, result, genericType && parameters is null);
        return true;
    }

    private static bool TryReadType(string text, ref int pos, out string type)
    {
        int start = pos;
        var groups = new Stack<char>();
        while (pos < text.Length)
        {
            char c = text[pos];
            if (groups.Count == 0 && c is ',' or ')')
                break;
            if (c is '{' or '[')
                groups.Push(c == '{' ? '}' : ']');
            else if (c is '}' or ']')
            {
                if (groups.Count == 0 || groups.Pop() != c)
                    break;
            }
            else if (char.IsWhiteSpace(c) || c is '(' or ')' or '~')
                break;
            pos++;
        }
        type = text.Substring(start, pos - start);
        return pos != start && groups.Count == 0;
    }
}
