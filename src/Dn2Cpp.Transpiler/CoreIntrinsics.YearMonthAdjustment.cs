using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    private static bool IsDateTimeFormatInfoParserFlagGetterSignature(BlobReader blob) =>
        blob.RemainingBytes == 3 && blob.ReadByte() == 0x20 && blob.ReadByte() == 0
        && blob.ReadByte() == 0x02;

    private static bool IsDateTimeFormatInfoParserFlagGetterDecodedSignature(MethodSignature<TypeDesc> signature) =>
        signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
        && signature.ParameterTypes.Length == 0
        && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };

    private static bool IsDateTimeFormatInfoYearMonthAdjustmentSignature(BlobReader blob) =>
        blob.RemainingBytes == 8 && blob.ReadByte() == 0x20 && blob.ReadByte() == 3
        && blob.ReadByte() == 0x02 && blob.ReadByte() == 0x10 && blob.ReadByte() == 0x08
        && blob.ReadByte() == 0x10 && blob.ReadByte() == 0x08 && blob.ReadByte() == 0x02;

    private static bool IsDateTimeFormatInfoYearMonthAdjustmentDecodedSignature(MethodSignature<TypeDesc> signature) =>
        signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
        && signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }
        && signature.ParameterTypes is [
            { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } },
            { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } },
            { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }];
}
