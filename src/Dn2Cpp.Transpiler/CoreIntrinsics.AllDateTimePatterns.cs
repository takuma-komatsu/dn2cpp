using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    private static bool IsDateTimeFormatInfoAllDateTimePatternsSignature(BlobReader blob)
    {
        int count = blob.RemainingBytes - 4;
        return count is 0 or 1 && blob.ReadByte() == 0x20 && blob.ReadByte() == count
            && blob.ReadByte() == 0x1D && blob.ReadByte() == 0x0E
            && (count == 0 || blob.ReadByte() == 0x03);
    }

    private static bool IsDateTimeFormatInfoAllDateTimePatternsDecodedSignature(MethodSignature<TypeDesc> signature) =>
        signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
        && signature.ReturnType is { Kind: TypeKind.SZArray,
            Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }
        && (signature.ParameterTypes.Length == 0
            || signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }]);

    private static bool IsDateTimeFormatInfoPatternCombinatorSignature(BlobReader blob, bool combined) =>
        blob.RemainingBytes == (combined ? 9 : 7) && blob.ReadByte() == 0
        && blob.ReadByte() == (combined ? 3 : 2)
        && blob.ReadByte() == 0x1D && blob.ReadByte() == 0x0E
        && blob.ReadByte() == 0x1D && blob.ReadByte() == 0x0E
        && (!combined || (blob.ReadByte() == 0x1D && blob.ReadByte() == 0x0E))
        && blob.ReadByte() == 0x0E;

    private static bool IsDateTimeFormatInfoPatternCombinatorDecodedSignature(MethodSignature<TypeDesc> signature, bool combined) =>
        signature.Header.RawValue == 0 && signature.GenericParameterCount == 0
        && signature.ReturnType is { Kind: TypeKind.SZArray,
            Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }
        && signature.ParameterTypes.Length == (combined ? 3 : 2)
        && signature.ParameterTypes[0] is { Kind: TypeKind.SZArray,
            Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }
        && (!combined || signature.ParameterTypes[1] is { Kind: TypeKind.SZArray,
            Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } })
        && signature.ParameterTypes[^1] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String };
}
