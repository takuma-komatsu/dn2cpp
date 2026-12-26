namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal MethodInfo? FormatProviderGetFormat { get; private set; }
    internal MethodInfo? FormattableDispatch { get; private set; }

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

    internal static bool RuntimeNumericProviderConsumer(MethodInfo method) =>
        (method.DeclaringClass.FullName is "System.IFormattable"
            or "System.ISpanFormattable" or "System.IUtf8SpanFormattable"
            || method.DeclaringClass.FullName == "System.IConvertible" && method.Name is "ToString" or "ToType")
        && method.Signature.ParameterTypes.Length > 0
        && method.Signature.ParameterTypes[^1] is
            { Kind: TypeKind.Class, Class.FullName: "System.IFormatProvider" };

    /// <summary>Reaches the interface slot used when a numeric intrinsic consumes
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
}
