namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal MethodInfo? FormatProviderGetFormat { get; private set; }
    internal MethodInfo? FormattableDispatch { get; private set; }
    internal MethodInfo? CustomFormatterDispatch { get; private set; }

    // A handler with a user provider asks for ICustomFormatter even if all
    // holes have a built-in format or the formatter lives on another object.
    internal void ReachCustomFormatterDispatch()
    {
        if (CustomFormatterDispatch is not null)
            return;
        var itf = FindClassByFullName("System.ICustomFormatter")
            ?? throw new NotSupportedException("Custom interpolation requires ICustomFormatter");
        EnsureCompleted(itf);
        var slot = itf.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "Format"
            && m.Signature.ReturnType.IsString && m.Signature.ParameterTypes is
                [{ IsString: true }, { IsObject: true }, { Kind: TypeKind.Class, Class.FullName: "System.IFormatProvider" }])
            ?? throw new NotSupportedException("ICustomFormatter.Format has no supported slot");
        CustomFormatterDispatch = slot;
        ReachFormatProviderGetFormat();
        NoteReferencedType(itf);
        ReachUsedVirtual(slot);
        DrainIfIdle();
    }

    private MethodInfo? FormattableSlot()
    {
        if (FormattableDispatch is { } slot)
            return slot;
        if (FindClassByFullName("System.IFormattable") is not { } itf)
            return null;
        EnsureCompleted(itf);
        return itf.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "ToString"
            && m.Signature.ReturnType.IsString && m.Signature.ParameterTypes is
                [{ IsString: true }, { Kind: TypeKind.Class, Class.FullName: "System.IFormatProvider" }])
            ?? throw new NotSupportedException("IFormattable.ToString(string, IFormatProvider) has no supported slot");
    }

    // A boxed hole dispatches the slot on any allocated implementer. A typed
    // struct hole instead reaches just its own implementation, without boxing.
    internal void ReachFormattableDispatch()
    {
        if (FormattableDispatch is not null || FormattableSlot() is not { } slot)
            return;
        FormattableDispatch = slot;
        NoteReferencedType(slot.DeclaringClass);
        ReachUsedVirtual(slot);
        DrainIfIdle();
    }

    internal MethodInfo? InterpolationFormatter(ClassInfo c)
    {
        if (c.IsEnum || c.IntrinsicCppName is not null || CoreIntrinsics.IsIntrinsicType(c.FullName)
            || FormattableSlot() is not { } slot || !ImplementsInterface(c, slot.DeclaringClass))
            return null;
        return ResolveItfImplOrNull(c, slot);
    }

    // A formatting intrinsic can synthesize the only box of a struct or
    // the only use of an enum's runtime identity.
    internal void ReachFormatBox(TypeDesc type)
    {
        if (type is not { Kind: TypeKind.Class, Class: { } cls })
            return;
        // IsEnum and IsValueType describe distinct base types in the model.
        if (EnsureShape(cls).IsEnum)
            NoteTypeIdentityClosure(type, keepSeed: false);
        else if (cls.IsValueType && cls.IntrinsicCppName is null && !CoreIntrinsics.IsIntrinsicType(cls.FullName))
        {
            ReachValueBox(cls);
            DrainIfIdle();
        }
    }

    internal static bool RuntimeFormatProviderConsumer(MethodInfo method) =>
        (method.DeclaringClass.FullName is "System.IFormattable"
            or "System.ISpanFormattable" or "System.IUtf8SpanFormattable"
            || method.DeclaringClass.FullName == "System.IConvertible" && method.Name == "ToType"
            || RuntimeDateTimeProviderConsumer(method))
        && method.Signature.ParameterTypes.Length > 0
        && method.Signature.ParameterTypes[^1] is
            { Kind: TypeKind.Class, Class.FullName: "System.IFormatProvider" };

    /// <summary>Reaches the interface slot used when a formatting intrinsic consumes
    /// a managed provider; merely storing or returning that provider creates no edge.</summary>
    internal MethodInfo ReachFormatProviderGetFormat()
    {
        var provider = FindClassByFullName("System.IFormatProvider")
            ?? throw new InvalidOperationException("IFormatProvider is not loaded");
        EnsureCompleted(provider);
        var getFormat = provider.Methods.FirstOrDefault(m => !m.IsStatic && m.Name == "GetFormat"
            && m.Signature.ParameterTypes is
                [{ Kind: TypeKind.Class, Class.FullName: "System.Type" }])
            ?? throw new NotSupportedException("IFormatProvider.GetFormat(Type) has no supported slot");
        ReachUsedVirtual(getFormat);
        NoteReferencedType(provider);
        FormatProviderGetFormat = getFormat;
        return getFormat;
    }

    internal ClassInfo? ConvertDateTimeFormat { get; private set; }

    internal void ReachConvertDateTimeFormat()
    {
        if (ConvertDateTimeFormat is not null)
            return;
        ConvertDateTimeFormat = FindClassByFullName("System.Globalization.DateTimeFormatInfo")
            ?? throw new NotSupportedException("DateTime provider dispatch requires DateTimeFormatInfo");
        NoteReferencedType(ConvertDateTimeFormat);
    }

    internal static bool RuntimeDateTimeProviderConsumer(MethodInfo method) =>
        method.DeclaringClass.FullName == "System.IConvertible" && method.Name == "ToString"
        || CoreIntrinsics.IsConvertObjectToString(method);

    // An address or reflection invocation has no known provider at the call site.
    internal void ReachIndirectFormatProvider(MethodInfo method)
    {
        if (!RuntimeFormatProviderConsumer(method))
            return;
        if (RuntimeDateTimeProviderConsumer(method))
            ReachConvertDateTimeFormat();
        ReachFormatProviderGetFormat();
    }
}
