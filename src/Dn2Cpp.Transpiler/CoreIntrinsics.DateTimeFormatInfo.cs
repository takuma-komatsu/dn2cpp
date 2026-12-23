using System.Reflection;
using System.Reflection.Metadata;
using ManagedMember = Dn2Cpp.DateTimeFormatInfoManagedBodyContract.Member;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    // Keep the algorithms above the frozen DTFI storage boundary in CoreLib IL.
    internal static bool IsDateTimeFormatInfoManagedBody(MethodInfo method) =>
        TryGetDateTimeFormatInfoManagedBody(method, out _);

    private static bool TryGetDateTimeFormatInfoManagedBody(MethodInfo method, out ManagedMember member)
    {
        member = ManagedMember.None;
        if (method.DeclaringClass.FullName != DateTimeFormatInfoManagedBodyContract.Owner || method.Handle.IsNil
            || !DateTimeFormatInfoManagedBodyContract.TryGetDefinition(method.Module.Reader, method.Handle,
                method.Name, out member, out var attributes)
            || !IsDateTimeFormatInfoMethodOwner(method, attributes))
            return false;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        return IsDateTimeFormatInfoManagedSignature(member, reader.GetBlobReader(definition.Signature),
            method.Signature, method.Module);
    }

    private static bool IsDateTimeFormatInfoManagedSignature(ManagedMember member, BlobReader blob,
        MethodSignature<TypeDesc> signature, Module module) => member switch
    {
        ManagedMember.DayName => IsDateTimeFormatInfoDayNameSignature(blob)
            && IsDateTimeFormatInfoDayNameDecodedSignature(signature, module),
        ManagedMember.MonthName => IsDateTimeFormatInfoMonthNameSignature(blob)
            && IsDateTimeFormatInfoMonthNameDecodedSignature(signature),
        ManagedMember.InternalMonthName => IsDateTimeFormatInfoInternalMonthNameSignature(blob)
            && IsDateTimeFormatInfoInternalMonthNameDecodedSignature(signature, module),
        ManagedMember.NameArrayGetter or ManagedMember.AllPatternGetter =>
            IsDateTimeFormatInfoArraySignature(blob, hasBoolean: false)
            && IsDateTimeFormatInfoArrayDecodedSignature(signature, hasBoolean: false),
        ManagedMember.AllDateTimePatterns => IsDateTimeFormatInfoAllDateTimePatternsSignature(blob)
            && IsDateTimeFormatInfoAllDateTimePatternsDecodedSignature(signature),
        ManagedMember.CombinedPatterns or ManagedMember.MergedPatterns =>
            IsDateTimeFormatInfoPatternCombinatorSignature(blob, member == ManagedMember.CombinedPatterns)
            && IsDateTimeFormatInfoPatternCombinatorDecodedSignature(signature, member == ManagedMember.CombinedPatterns),
        ManagedMember.ParserFlagGetter => IsDateTimeFormatInfoParserFlagGetterSignature(blob)
            && IsDateTimeFormatInfoParserFlagGetterDecodedSignature(signature),
        ManagedMember.YearMonthAdjustment => IsDateTimeFormatInfoYearMonthAdjustmentSignature(blob)
            && IsDateTimeFormatInfoYearMonthAdjustmentDecodedSignature(signature),
        _ => false,
    };

    internal static bool IsDateTimeFormatInfoBoundary(MethodInfo method) =>
        IsDateTimeFormatInfoBoundary(method, out _);

    private static bool IsDateTimeFormatInfoBoundary(MethodInfo method, out DateTimeFormatArray array) =>
        TryGetDateTimeFormatInfoArray(method, out array)
        || IsDateTimeFormatInfoEraName(method)
        || IsDateTimeFormatInfoFormatFlags(method)
        || IsDateTimeFormatInfoHasForceTwoDigitYears(method)
        || IsDateTimeFormatInfoGeneralTimePattern(method)
        || IsDateTimeFormatInfoSpan(method)
        || IsDateTimeFormatInfoCalendar(method)
        || IsDateTimeFormatInfoCalendarSetter(method)
        || IsDateTimeFormatInfoTokenize(method);

    internal static bool IsDateTimeFormatInfoSupportedName(string name) =>
        DateTimeFormatInfoManagedBodyContract.Classify(name) != ManagedMember.None
        || ClassifyDateTimeFormatInfoArray(name).Kind != DateTimeFormatArrayKind.None
        || name is "GetEraName" or "GetAbbreviatedEraName" or "get_FormatFlags" or "get_HasForceTwoDigitYears"
            or "get_GeneralShortTimePattern" or "get_GeneralLongTimePattern" or "get_DateTimeOffsetPattern"
            or "get_FullTimeSpanPositivePattern" or "get_FullTimeSpanNegativePattern"
            or "get_Calendar" or "set_Calendar" or "Tokenize"
        || IsDateTimeFormatInfoSpanName(name);

    // A reference must preserve the declaration's raw calling convention and
    // decoded types before the intrinsic-mapped owner's normal fallback runs.
    internal static bool IsDateTimeFormatInfoReference(MethodInfo method,
        MethodSignature<TypeDesc> signature, BlobReader blob)
    {
        bool managed = TryGetDateTimeFormatInfoManagedBody(method, out var member);
        DateTimeFormatArray array = default;
        if ((!managed && !IsDateTimeFormatInfoBoundary(method, out array))
            || signature.Header.RawValue != method.Signature.Header.RawValue
            || signature.GenericParameterCount != method.Signature.GenericParameterCount
            || signature.ParameterTypes.Length != method.Signature.ParameterTypes.Length
            || signature.RequiredParameterCount != signature.ParameterTypes.Length)
            return false;
        if (managed)
            return IsDateTimeFormatInfoManagedSignature(member, blob, signature, method.Module);
        if (array.Kind != DateTimeFormatArrayKind.None)
            return IsDateTimeFormatInfoArraySignature(blob, array.HasBoolean)
                && IsDateTimeFormatInfoArrayDecodedSignature(signature, array.HasBoolean);
        string name = method.Name;
        if (name is "GetEraName" or "GetAbbreviatedEraName")
            return IsDateTimeFormatInfoEraNameSignature(blob)
                && IsDateTimeFormatInfoEraNameDecodedSignature(signature, method.Module);
        if (name == "get_FormatFlags")
            return IsDateTimeFormatInfoFormatFlagsSignature(blob)
                && IsDateTimeFormatInfoFormatFlagsDecodedSignature(signature, method.Module);
        if (name == "get_HasForceTwoDigitYears")
            return IsDateTimeFormatInfoHasForceTwoDigitYearsSignature(blob)
                && IsDateTimeFormatInfoHasForceTwoDigitYearsDecodedSignature(signature);
        if (name is "get_GeneralShortTimePattern" or "get_GeneralLongTimePattern" or "get_DateTimeOffsetPattern"
            or "get_FullTimeSpanPositivePattern" or "get_FullTimeSpanNegativePattern")
            return IsDateTimeFormatInfoGeneralTimePatternSignature(blob)
                && IsDateTimeFormatInfoGeneralTimePatternDecodedSignature(signature);
        if (IsDateTimeFormatInfoSpanName(name))
            return IsDateTimeFormatInfoSpanSignature(blob)
                && IsDateTimeFormatInfoSpanDecodedSignature(signature, method.Module);
        if (name == "get_Calendar")
            return IsDateTimeFormatInfoCalendarSignature(blob)
                && IsDateTimeFormatInfoCalendarDecodedSignature(signature, method.Module);
        if (name == "set_Calendar")
            return IsDateTimeFormatInfoCalendarSetterSignature(blob)
                && IsDateTimeFormatInfoCalendarSetterDecodedSignature(signature, method.Module);
        if (name == "Tokenize")
            return IsDateTimeFormatInfoTokenizeSignature(blob)
                && IsDateTimeFormatInfoTokenizeDecodedSignature(signature, method.Module);
        return false;
    }

    private static bool IsDateTimeFormatInfoMethodOwner(MethodInfo method, MethodAttributes attributes,
        int genericArity = 0)
    {
        var cls = method.DeclaringClass;
        if (cls.FullName != DateTimeFormatInfoManagedBodyContract.Owner
            || method.Module.AssemblyName != "System.Private.CoreLib" || cls.Module != method.Module
            || cls.Handle.IsNil || method.Handle.IsNil || method.IsSynthetic || cls.IsValueType || cls.IsInterface
            || cls.GenericArity != 0 || cls.Context.TypeArgs.Length != 0 || cls.Context.MethodArgs.Length != 0
            || method.Context.TypeArgs.Length != 0
            || (genericArity == 0 && method.Context.MethodArgs.Length != 0)
            || method.Attributes != attributes || method.ImplAttributes != MethodImplAttributes.IL
            || method.Rva == 0 || method.PInvoke is not null)
            return false;
        var reader = method.Module.Reader;
        var owner = reader.GetTypeDefinition(cls.Handle);
        var definition = reader.GetMethodDefinition(method.Handle);
        return owner.GetDeclaringType().IsNil && owner.GetGenericParameters().Count == 0
            && reader.StringComparer.Equals(owner.Namespace, "System.Globalization")
            && reader.StringComparer.Equals(owner.Name, "DateTimeFormatInfo")
            && definition.GetDeclaringType() == cls.Handle
            && reader.StringComparer.Equals(definition.Name, method.Name)
            && definition.GetGenericParameters().Count == genericArity
            && definition.Attributes == method.Attributes && definition.ImplAttributes == method.ImplAttributes
            && definition.RelativeVirtualAddress == method.Rva;
    }
}
