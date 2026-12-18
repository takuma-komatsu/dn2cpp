using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

// Match the CoreLib titlecase body and the scalar backend used by TextInfo.
internal static class TextInfoCasingContract
{
    internal const string Owner = "System.Globalization.TextInfo";

    internal static bool IsBodyName(string? owner, string name) => owner == Owner
        && name is "ToTitleCase" or "AddTitlecaseLetter" or "AddNonLetter" or "IsWordSeparator" or "IsLetterCategory";

    internal static bool MayBeEntryReference(BlobReader blob)
    {
        if (StringSignature(blob, 0x20))
            return true;
        // MemberRefs encode Rune as a TypeRef in caller assemblies. This is
        // only a shape prefilter; the resolved CoreLib definition is checked below.
        return ReadByte(ref blob, 0x20) && ReadByte(ref blob, 1)
            && ReadByte(ref blob, 0x11) && blob.TryReadCompressedInteger(out int result)
            && ReadByte(ref blob, 0x11) && blob.TryReadCompressedInteger(out int value)
            && result != 0 && result == value && blob.RemainingBytes == 0;
    }

    internal static bool IsBody(MetadataReader reader, MethodDefinitionHandle handle, string name)
    {
        if (handle.IsNil || !IsCoreLib(reader) || !IsBodyName(Owner, name))
            return false;
        var method = reader.GetMethodDefinition(handle);
        if (!IsNamedType(reader, method.GetDeclaringType(), "System.Globalization", "TextInfo")
            || !reader.StringComparer.Equals(method.Name, name) || !HasBody(method))
            return false;

        var blob = reader.GetBlobReader(method.Signature);
        if (name == "ToTitleCase")
            return HasAccess(method, MethodAttributes.Public) && StringSignature(blob, 0x20);

        bool instance = name == "AddTitlecaseLetter";
        if (!HasAccess(method, MethodAttributes.Private | (instance ? 0 : MethodAttributes.Static)))
            return false;
        if (name is "IsWordSeparator" or "IsLetterCategory")
            return ReadByte(ref blob, 0) && ReadByte(ref blob, 1) && ReadByte(ref blob, 2)
                && ReadType(reader, ref blob, 0x11, "System.Globalization", "UnicodeCategory")
                && blob.RemainingBytes == 0;

        return ReadByte(ref blob, instance ? (byte)0x20 : (byte)0)
            && ReadByte(ref blob, 4) && ReadByte(ref blob, 8)
            && ReadByte(ref blob, 0x10) && ReadType(reader, ref blob, 0x12, "System.Text", "StringBuilder")
            && ReadByte(ref blob, 0x10) && ReadByte(ref blob, 0x0e)
            && ReadByte(ref blob, 8) && ReadByte(ref blob, 8) && blob.RemainingBytes == 0;
    }

    internal static bool IsCasingEntry(MetadataReader reader, MethodDefinitionHandle handle, string name, out bool rune)
    {
        rune = false;
        if (handle.IsNil || name is not ("ToUpper" or "ToLower") || !IsCoreLib(reader))
            return false;
        var method = reader.GetMethodDefinition(handle);
        if (!IsNamedType(reader, method.GetDeclaringType(), "System.Globalization", "TextInfo")
            || !reader.StringComparer.Equals(method.Name, name) || !HasBody(method)
            || !HasAccess(method, MethodAttributes.Public))
            return false;
        var signature = reader.GetBlobReader(method.Signature);
        rune = RuneSignature(reader, signature, 0x20);
        return rune || StringSignature(signature, 0x20);
    }

    // Use the input CoreLib's full-scalar invariant string and Rune casing.
    internal static MethodDefinitionHandle FindInvariantCasing(MetadataReader reader, MethodDefinitionHandle entry, string name)
    {
        if (!IsCasingEntry(reader, entry, name, out bool rune))
            return default;
        string targetNamespace = rune ? "System.Text" : "System.Globalization";
        string targetType = rune ? "Rune" : "InvariantModeCasing";
        string targetName = rune ? name + "Invariant" : name;
        var access = (rune ? MethodAttributes.Public : MethodAttributes.Assembly) | MethodAttributes.Static;
        MethodDefinitionHandle result = default;
        foreach (var type in reader.TypeDefinitions)
        {
            if (!IsNamedType(reader, type, targetNamespace, targetType))
                continue;
            foreach (var handle in reader.GetTypeDefinition(type).GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                var signature = reader.GetBlobReader(method.Signature);
                if (!reader.StringComparer.Equals(method.Name, targetName)
                    || !(rune ? RuneSignature(reader, signature, 0) : StringSignature(signature, 0)))
                    continue;
                if (!result.IsNil || !HasBody(method) || !HasAccess(method, access))
                    return default;
                result = handle;
            }
        }
        return result;
    }

    private static bool IsCoreLib(MetadataReader reader) => reader.IsAssembly
        && reader.StringComparer.Equals(reader.GetAssemblyDefinition().Name, "System.Private.CoreLib");

    private static bool IsNamedType(MetadataReader reader, TypeDefinitionHandle handle, string ns, string name)
    {
        var type = reader.GetTypeDefinition(handle);
        return type.GetDeclaringType().IsNil && type.GetGenericParameters().Count == 0
            && reader.StringComparer.Equals(type.Namespace, ns) && reader.StringComparer.Equals(type.Name, name);
    }

    private static bool HasBody(MethodDefinition method) => method.RelativeVirtualAddress != 0
        && method.GetGenericParameters().Count == 0 && (method.Attributes & MethodAttributes.PinvokeImpl) == 0
        && (method.ImplAttributes & (MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask
            | MethodImplAttributes.InternalCall)) == MethodImplAttributes.IL;

    private static bool HasAccess(MethodDefinition method, MethodAttributes expected) =>
        (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) == expected;

    private static bool StringSignature(BlobReader blob, byte convention) => blob.RemainingBytes == 4
        && blob.ReadByte() == convention && blob.ReadByte() == 1 && blob.ReadByte() == 0x0e && blob.ReadByte() == 0x0e;

    private static bool RuneSignature(MetadataReader reader, BlobReader blob, byte convention) =>
        ReadByte(ref blob, convention) && ReadByte(ref blob, 1)
        && ReadType(reader, ref blob, 0x11, "System.Text", "Rune")
        && ReadType(reader, ref blob, 0x11, "System.Text", "Rune") && blob.RemainingBytes == 0;

    private static bool ReadByte(ref BlobReader blob, byte value) => blob.RemainingBytes > 0 && blob.ReadByte() == value;

    private static bool ReadType(MetadataReader reader, ref BlobReader blob, byte tag, string ns, string name)
    {
        if (!ReadByte(ref blob, tag) || !blob.TryReadCompressedInteger(out int token)
            || (token & 3) != 0 || token / 4 == 0 || token / 4 > reader.TypeDefinitions.Count)
            return false;
        return IsNamedType(reader, System.Reflection.Metadata.Ecma335.MetadataTokens.TypeDefinitionHandle(token / 4), ns, name);
    }
}
