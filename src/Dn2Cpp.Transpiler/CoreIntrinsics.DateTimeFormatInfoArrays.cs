using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

internal enum DateTimeFormatArrayKind
{
    None,
    DayNames,
    MonthNames,
    GenitiveMonthNames,
    UnclonedPatterns,
}

internal readonly struct DateTimeFormatArray
{
    internal readonly DateTimeFormatArrayKind Kind;
    internal readonly int Index;
    internal readonly MethodAttributes Attributes;
    internal bool HasBoolean => Kind == DateTimeFormatArrayKind.GenitiveMonthNames;

    internal DateTimeFormatArray(DateTimeFormatArrayKind kind, int index, MethodAttributes attributes)
    {
        Kind = kind;
        Index = index;
        Attributes = attributes | MethodAttributes.HideBySig;
    }
}

internal static partial class CoreIntrinsics
{
    // Indices select the runtime's shared invariant tables. Public getters clone in CoreLib IL.
    private static DateTimeFormatArray ClassifyDateTimeFormatInfoArray(string name)
    {
        const MethodAttributes getter = MethodAttributes.Private | MethodAttributes.SpecialName;
        return name switch
        {
            "InternalGetDayOfWeekNames" => new(DateTimeFormatArrayKind.DayNames, 0, MethodAttributes.Private),
            "InternalGetAbbreviatedDayOfWeekNames" => new(DateTimeFormatArrayKind.DayNames, 1, MethodAttributes.Private),
            "InternalGetSuperShortDayNames" => new(DateTimeFormatArrayKind.DayNames, 2, MethodAttributes.Private),
            "InternalGetMonthNames" => new(DateTimeFormatArrayKind.MonthNames, 0, MethodAttributes.Private),
            "InternalGetAbbreviatedMonthNames" => new(DateTimeFormatArrayKind.MonthNames, 1, MethodAttributes.Private),
            "InternalGetGenitiveMonthNames" => new(DateTimeFormatArrayKind.GenitiveMonthNames, 0, MethodAttributes.Assembly),
            "InternalGetLeapYearMonthNames" => new(DateTimeFormatArrayKind.MonthNames, 0, MethodAttributes.Assembly),
            "get_UnclonedYearMonthPatterns" => new(DateTimeFormatArrayKind.UnclonedPatterns, 0, getter),
            "get_UnclonedShortDatePatterns" => new(DateTimeFormatArrayKind.UnclonedPatterns, 1, getter),
            "get_UnclonedLongDatePatterns" => new(DateTimeFormatArrayKind.UnclonedPatterns, 2, getter),
            "get_UnclonedShortTimePatterns" => new(DateTimeFormatArrayKind.UnclonedPatterns, 3, getter),
            "get_UnclonedLongTimePatterns" => new(DateTimeFormatArrayKind.UnclonedPatterns, 4, getter),
            _ => default,
        };
    }

    internal static bool TryGetDateTimeFormatInfoArray(MethodInfo method, out DateTimeFormatArray array)
    {
        array = ClassifyDateTimeFormatInfoArray(method.Name);
        if (array.Kind == DateTimeFormatArrayKind.None || !IsDateTimeFormatInfoMethodOwner(method, array.Attributes))
            return false;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        return IsDateTimeFormatInfoArraySignature(reader.GetBlobReader(definition.Signature), array.HasBoolean)
            && IsDateTimeFormatInfoArrayDecodedSignature(method.Signature, array.HasBoolean);
    }

    private static bool IsDateTimeFormatInfoArraySignature(BlobReader blob, bool hasBoolean) =>
        blob.RemainingBytes == (hasBoolean ? 5 : 4) && blob.ReadByte() == 0x20
        && blob.ReadByte() == (hasBoolean ? 1 : 0)
        && blob.ReadByte() == 0x1D && blob.ReadByte() == 0x0E
        && (!hasBoolean || blob.ReadByte() == 0x02);

    private static bool IsDateTimeFormatInfoArrayDecodedSignature(MethodSignature<TypeDesc> signature, bool hasBoolean) =>
        signature.Header.RawValue == 0x20 && signature.GenericParameterCount == 0
        && signature.ReturnType is { Kind: TypeKind.SZArray,
            Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String } }
        && (hasBoolean
            ? signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean }]
            : signature.ParameterTypes.Length == 0);
}
