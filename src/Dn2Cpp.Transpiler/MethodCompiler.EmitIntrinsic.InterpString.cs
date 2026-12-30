using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // Roslyn reuses one handler local for ordinary interpolation. In a
    // straight-line body its provider is known until an address escapes
    // or a store replaces the handler (including the newobj lowering).
    private sealed class HandlerLocal(int index)
    {
        public readonly int Index = index;
        public StackEntry? Address;
        public bool Escaped;
        public bool Plain;
    }

    private HandlerLocal? _handlerLocal;

    private void LoadHandlerAddress(int index)
    {
        if (_labels.Count != 0 || _tryOpens.Count != 0 || _async is not null)
            return;
        var local = _handlerLocal ??= new HandlerLocal(index);
        if (local.Index != index)
            return;
        // An earlier ldloca not consumed as a handler receiver may have
        // exposed a writable alias. Never trust this local again.
        if (local.Address is not null)
            local.Escaped = true;
        local.Address = Top;
    }

    private bool ConsumeHandlerAddress(StackEntry receiver, bool? initializedPlain = null)
    {
        if (_handlerLocal is not { Escaped: false } local || !ReferenceEquals(receiver, local.Address))
            return false;
        local.Address = null;
        if (initializedPlain is bool plain)
            local.Plain = plain;
        return local.Plain;
    }

    // Both newobj and ldloca + call construct the same growable buffer.
    // An initial Span<char> affects storage only, the provider affects each hole.
    private string PopInterpolationHandlerCtor(int count, out bool plain)
    {
        if (count == 4)
            Pop();
        var provider = count >= 3 ? Pop() : null;
        var formattedCount = Pop();
        var literalLength = Pop();
        string args = $"{literalLength.Expr}, {formattedCount.Expr}";
        if (provider is null || provider.KnownNull)
        {
            plain = true;
            return $"dn2cpp_isb_new({args})";
        }
        plain = false;
        if (MayFormatCustom(provider))
            Comp.ReachCustomFormatterDispatch();
        return $"dn2cpp_isb_new({args}, {Cast(provider, "Dn2CppObject*")})";
    }

    // The providers of the framework answer no ICustomFormatter.
    private static bool MayFormatCustom(StackEntry provider) =>
        !provider.KnownNull && !IsNfiCppType(provider.CppType) && provider.StaticType is not
            { Kind: TypeKind.Class, Class.FullName: "System.Globalization.CultureInfo"
                or "System.Globalization.NumberFormatInfo" or "System.Globalization.DateTimeFormatInfo" };

    private void EmitFormattedInterpolationHole(StackEntry self, TypeDesc type, StackEntry value,
        string format, string? alignment)
    {
        if (ConsumeHandlerAddress(self))
        {
            EmitDirectInterpolationHole(self, type, value, format, alignment, "nullptr");
            return;
        }
        string handler = $"((Dn2CppISB*)({self.Expr}))";
        if (CppTypes.KindOf(type) == StackKind.Ref)
        {
            string text = $"dn2cpp_isb_format_hole({handler}, {Cast(value, "Dn2CppObject*")}, {format})";
            if (type.IsString)
                text = $"({handler}->hasCustomFormatter ? {text} : {Cast(value, "Dn2CppString*")})";
            else
                Comp.ReachFormattableDispatch();
            EmitInterpolationHoleAppend(self, text, alignment);
            return;
        }

        // Keep direct calls to a struct's IFormattable and the buffer writes
        // for ordinary integers and chars. A custom formatter needs a box.
        bool numeric = type.Kind == TypeKind.Primitive && type.Primitive is not
            (PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Char) || IsDecimal(type)
            || Comp.NullableUnderlying(type) is not null;
        string direct = numeric ? $"{handler}->provider == nullptr" : $"!{handler}->hasCustomFormatter";
        Emit($"if ({direct}) {{");
        EmitDirectInterpolationHole(self, type, value, format, alignment, $"{handler}->provider");
        Emit("} else {");
        string boxed = BoxFormatValue(type, value);
        EmitInterpolationHoleAppend(self, $"dn2cpp_isb_format_hole({handler}, {boxed}, {format})", alignment);
        Emit("}");
    }

    private void EmitDirectInterpolationHole(StackEntry self, TypeDesc type, StackEntry value,
        string format, string? alignment, string provider)
    {
        if (alignment is not null || format != "nullptr" || !TryEmitDirectHoleAppend(self, type, value))
            EmitInterpolationHoleAppend(self, FormatInterpolationHole(type, value, format, provider), alignment);
    }

    private void EmitInterpolationHoleAppend(StackEntry self, string value, string? alignment = null) =>
        Emit(alignment is null
            ? $"dn2cpp_isb_append_literal((Dn2CppISB*)({self.Expr}), {value});"
            : $"dn2cpp_isb_append_aligned((Dn2CppISB*)({self.Expr}), {value}, {alignment});");

    private bool TryEmitInterpStringIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        switch (declType, name)
        {

            // ---- interpolated strings ----
            // The C# compiler lowers $"..." to DefaultInterpolatedStringHandler
            // (a ref struct in System.Runtime.CompilerServices). Its real body
            // reaches Buffer.Memmove (InternalCall); we model it as the runtime
            // Dn2CppISB growable UTF-16 buffer. Non-generic members are handled
            // here; the generic AppendFormatted<T> routes through
            // TranslateGenericIntrinsic.
            // string.Create([IFormatProvider], [Span<char> initialBuffer],
            // ref DefaultInterpolatedStringHandler) — the interpolated-string factory the
            // C# compiler emits for `$"..."` used as a method argument / return value. It
            // just materializes the handler's accumulated buffer, so it maps to
            // dn2cpp_isb_to_string; any leading provider/initialBuffer args are popped and
            // discarded (the ISB owns its own growable buffer). The generic
            // string.Create<TState>(int, TState, SpanAction) overload is a MethodSpec and
            // never reaches here.
            case ("System.String", "Create")
                when sig.ParameterTypes.Length >= 1
                    && sig.ParameterTypes[^1] is { Kind: TypeKind.ByRef, Element: { } el }
                    && el.ToString() == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler":
            {
                var handlerRef = Pop(); // ref to the handler local (the ISB)
                ConsumeHandlerAddress(handlerRef);
                for (int i = sig.ParameterTypes.Length - 2; i >= 0; i--)
                    Pop(); // provider and/or initialBuffer span
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_isb_to_string((Dn2CppISB*)({handlerRef.Expr}))");
                return true;
            }

            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", ".ctor")
                when sig.ParameterTypes.Length is >= 2 and <= 4
                    && sig.ParameterTypes[0].Kind == TypeKind.Primitive
                    && sig.ParameterTypes[1].Kind == TypeKind.Primitive:
            {
                string handler = PopInterpolationHandlerCtor(sig.ParameterTypes.Length, out bool plain);
                var self = Pop();
                ConsumeHandlerAddress(self, plain);
                Emit($"*((Dn2CppISB*)({self.Expr})) = {handler};");
                return true;
            }
            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "AppendLiteral"):
            {
                var s = Pop();
                var self = Pop();
                ConsumeHandlerAddress(self);
                Emit($"dn2cpp_isb_append_literal((Dn2CppISB*)({self.Expr}), {Cast(s, "Dn2CppString*")});");
                return true;
            }
            // A span cannot be boxed for ICustomFormatter. Only alignment
            // applies to this overload.
            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "AppendFormatted")
                when sig.ParameterTypes is [{ } sp0, ..] && IsCharSpan(sp0):
            {
                string? alignExpr = null;
                for (int i = sig.ParameterTypes.Length - 1; i >= 1; i--)
                {
                    var arg = Pop();
                    if (!sig.ParameterTypes[i].IsString) // the int alignment param
                        alignExpr = arg.Expr;
                }
                string spanCt = CppTypes.Of(sig.ParameterTypes[0]);
                string sp = SpanPtr(Pop(), spanCt);
                var self = Pop();
                ConsumeHandlerAddress(self);
                string value = $"dn2cpp_string_from_chars((const char16_t*){sp}->f__reference, {sp}->f__length)";
                EmitInterpolationHoleAppend(self, value, alignExpr);
                return true;
            }
            // Strings also go through a custom formatter when one is present.
            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "AppendFormatted")
                when sig.ParameterTypes is [{ IsObject: true } or { IsString: true }, ..]:
            {
                string formatExpr = "nullptr";
                string? alignExpr = null;
                for (int i = sig.ParameterTypes.Length - 1; i >= 1; i--)
                {
                    var arg = Pop();
                    if (sig.ParameterTypes[i].IsString)
                        formatExpr = Cast(arg, "Dn2CppString*");
                    else
                        alignExpr = arg.Expr;
                }
                var val = Pop();
                var self = Pop();
                EmitFormattedInterpolationHole(self, sig.ParameterTypes[0], val, formatExpr, alignExpr);
                return true;
            }
            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "ToStringAndClear"):
            {
                var self = Pop();
                ConsumeHandlerAddress(self);
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_isb_to_string((Dn2CppISB*)({self.Expr}))");
                return true;
            }
            case ("System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", "ToString"):
            {
                var self = Pop();
                ConsumeHandlerAddress(self);
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_isb_copy_to_string((Dn2CppISB*)({self.Expr}))");
                return true;
            }

            // Unsafe.{Copy,Init}Block[Unaligned] — the non-generic block memory ops (the
            // generic Unsafe.* live in TryUnsafeIntrinsic). The real BCL bodies are
            // literally `cpblk`/`initblk`, but Unsafe is an intrinsic type so the body is
            // never transpiled — intercept by name and map to the same memmove/memset as
            // the raw opcodes. The (Un)aligned variants differ only in an alignment hint we
            // ignore. Stack:..., dest, src|value, byteCount.
            case ("System.Runtime.CompilerServices.Unsafe", "CopyBlock"):
            case ("System.Runtime.CompilerServices.Unsafe", "CopyBlockUnaligned"):
            {
                var size = Pop();
                var src = Pop();
                var dest = Pop();
                // As in cpblk, an untyped move may publish references.
                Emit($"dn2cpp_gc_memmove_refs((void*)({dest.Expr}), (const void*)({src.Expr}), (size_t)({size.Expr}));");
                return true;
            }
            case ("System.Runtime.CompilerServices.Unsafe", "InitBlock"):
            case ("System.Runtime.CompilerServices.Unsafe", "InitBlockUnaligned"):
            {
                var size = Pop();
                var val = Pop();
                var dest = Pop();
                Emit($"std::memset((void*)({dest.Expr}), (int)({val.Expr}), (size_t)({size.Expr}));");
                // Untyped destination: barrier conservatively (see CopyBlock above).
                Emit($"dn2cpp_gc_write_barrier_if_heap((void*)({dest.Expr}));");
                return true;
            }

            default:
                return false;
        }
    }
}
