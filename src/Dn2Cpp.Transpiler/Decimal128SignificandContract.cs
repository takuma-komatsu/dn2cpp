using System.Reflection;
using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

// Shared with ILDiet: the transpiler replaces this CoreLib body, so ILDiet never
// traverses the original IL.
internal static class Decimal128SignificandContract
{
    internal const string Owner = "System.Numerics.Decimal128";
    internal const string Name =
        "System.IDecimalIeee754ParseAndFormatInfo<System.Numerics.Decimal128,System.UInt128>.NumberToSignificand";

    internal static bool IsDefinition(MetadataReader reader, MethodDefinitionHandle handle)
    {
        if (handle.IsNil || !reader.IsAssembly
            || !reader.StringComparer.Equals(reader.GetAssemblyDefinition().Name, "System.Private.CoreLib")) return false;
        var method = reader.GetMethodDefinition(handle);
        if (!reader.StringComparer.Equals(method.Name, Name) || method.RelativeVirtualAddress == 0
            || (method.Attributes & (MethodAttributes.Static | MethodAttributes.PinvokeImpl)) != MethodAttributes.Static
            || method.ImplAttributes != MethodImplAttributes.IL || method.GetGenericParameters().Count != 0
            || !BinaryIntegerEndianContract.IsNamedType(reader, method.GetDeclaringType(), "System.Numerics", "Decimal128"))
            return false;
        var signature = reader.GetBlobReader(method.Signature);
        if (signature.RemainingBytes < 2 || signature.ReadByte() != 0 || signature.ReadByte() != 2
            || !ReadValueType(reader, ref signature, out var result)
            || !BinaryIntegerEndianContract.IsNamedType(reader, result, "System", "UInt128")
            || signature.RemainingBytes < 1 || signature.ReadByte() != 0x10
            || !ReadValueType(reader, ref signature, out var buffer)) return false;
        var bufferType = reader.GetTypeDefinition(buffer);
        return reader.StringComparer.Equals(bufferType.Name, "NumberBuffer")
            && BinaryIntegerEndianContract.IsNamedType(reader, bufferType.GetDeclaringType(), "System", "Number")
            && signature.RemainingBytes == 1 && signature.ReadByte() == 0x08;
    }

    private static bool ReadValueType(MetadataReader reader, ref BlobReader signature, out TypeDefinitionHandle type)
    {
        type = default;
        if (signature.RemainingBytes < 2 || signature.ReadByte() != 0x11
            || !signature.TryReadCompressedInteger(out int coded) || (coded & 3) != 0 || coded >> 2 == 0
            || coded >> 2 > reader.TypeDefinitions.Count) return false;
        type = SRME.TypeDefinitionHandle(coded >> 2);
        return true;
    }
}
