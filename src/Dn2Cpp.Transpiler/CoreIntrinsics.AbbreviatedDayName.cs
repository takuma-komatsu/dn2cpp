using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    private static bool IsDateTimeFormatInfoDayNameSignature(BlobReader blob) =>
        blob.RemainingBytes >= 5 && blob.ReadByte() == 0x20 && blob.ReadByte() == 1
        && blob.ReadByte() == (byte)SignatureTypeCode.String && blob.ReadByte() == 0x11
        && blob.TryReadCompressedInteger(out int token) && token > 0 && (token >> 2) != 0
        && (token & 3) != 3 && blob.RemainingBytes == 0;

    private static bool IsDateTimeFormatInfoDayNameDecodedSignature(MethodSignature<TypeDesc> signature, Module module)
    {
        if (signature.Header.RawValue != 0x20 || signature.GenericParameterCount != 0
            || signature.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String }
            || signature.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { FullName: "System.DayOfWeek",
                IsEnum: true, EnumUnderlying: PrimitiveTypeCode.Int32 } day }]
            || day.Module != module || day.Handle.IsNil || day.GenericArity != 0 || day.Context.TypeArgs.Length != 0)
            return false;
        var definition = module.Reader.GetTypeDefinition(day.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 0
            && module.Reader.StringComparer.Equals(definition.Namespace, "System")
            && module.Reader.StringComparer.Equals(definition.Name, "DayOfWeek");
    }
}
