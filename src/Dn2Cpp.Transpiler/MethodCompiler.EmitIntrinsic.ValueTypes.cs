using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private static bool IsDecimal(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.Decimal" };

    private static bool IsGCHandle(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.Runtime.InteropServices.GCHandle" };

    /// <summary>A decimal value/pointer operand as a Dn2CppDecimal rvalue (deref a
    /// managed pointer; pass a struct value through).</summary>
    private string DecVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppDecimal*)({e.Expr}))" : e.Expr;

    // A negative zero still compares equal to zero.
    private string DecimalSign(StackEntry value) =>
        $"dn2cpp_decimal_cmp({DecVal(value)}, dn2cpp_decimal_from_i4(0))";

    /// <summary>Builds the C++ expression for a decimal value from a single numeric
    /// scalar argument (the widening ctors and to-decimal conversions).</summary>
    private string DecimalFromScalar(StackEntry a, TypeDesc t)
    {
        if (IsDecimal(t)) return DecVal(a);
        if (t.Kind != TypeKind.Primitive)
            throw new NotSupportedException($"{Method.DeclaringClass.FullName}.{Method.Name}: decimal from {t} is not supported");
        return t.Primitive switch
        {
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.SByte
                => $"dn2cpp_decimal_from_i4((int32_t)({a.Expr}))",
            PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Char
                => $"dn2cpp_decimal_from_u4((uint32_t)({a.Expr}))",
            PrimitiveTypeCode.Int64 => $"dn2cpp_decimal_from_i8((int64_t)({a.Expr}))",
            PrimitiveTypeCode.UInt64 => $"dn2cpp_decimal_from_u8((uint64_t)({a.Expr}))",
            PrimitiveTypeCode.Single => $"dn2cpp_decimal_from_float((float)({a.Expr}))",
            PrimitiveTypeCode.Double => $"dn2cpp_decimal_from_double((double)({a.Expr}))",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: decimal from {t.Primitive} is not supported"),
        };
    }

    /// <summary>Pops a Decimal ctor's args (pushed left-to-right) and returns the
    /// C++ expression constructing the Dn2CppDecimal — the (lo,mid,hi,isNeg,scale)
    /// bit-pattern ctors and the numeric-widening single-arg ctors.</summary>
    private string EmitDecimalCtorExpr(MethodSignature<TypeDesc> sig, EntityHandle site)
    {
        var ps = sig.ParameterTypes;
        if (ps.Length == 4)
        {
            // A nil site is the synthesized address-taken body of the constructor
            // itself. Refuse before popping.
            var ctor = site.IsNil ? _method
                : Comp.ResolveMethodHandle(_module, site, _method.Context, _method.DeclaringClass);
            if (ctor is null || !CoreIntrinsics.IsDecimalBinaryConstructor(ctor)
                || sig.Header.RawValue != 0x20 || sig.GenericParameterCount != 0
                || sig.RequiredParameterCount != 4
                || sig.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void }
                || ps.Any(p => p is not { Kind: TypeKind.Primitive,
                    Primitive: PrimitiveTypeCode.Int32, IsCanonPlaceholder: false }))
                throw new NotSupportedException("Decimal four-word construction requires its exact CoreLib constructor");
        }
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--)
            args[i] = Pop();
        if (ps.Length == 4)
            return "([&]() -> Dn2CppDecimal { int32_t words[4] = { "
                + string.Join(", ", args.Select(a => $"(int32_t)({a.Expr})"))
                + " }; return dn2cpp_decimal_from_bits(words, 4); })()";
        if (ps.Length == 5)
            return $"dn2cpp_decimal_from_parts((int32_t)({args[0].Expr}), (int32_t)({args[1].Expr}), " +
                   $"(int32_t)({args[2].Expr}), (int32_t)({args[3].Expr}), (int32_t)({args[4].Expr}))";
        if (ps.Length == 1)
        {
            if (ps[0] is { Kind: TypeKind.SZArray, Element.Primitive: PrimitiveTypeCode.Int32 })
                return $"dn2cpp_decimal_from_bits_array({Cast(args[0], "Dn2CppArrayI4*")})";
            if (IsSpanOf(ps[0], PrimitiveTypeCode.Int32))
            {
                string span = SpanValue(args[0], CppTypes.Of(ps[0]));
                return $"dn2cpp_decimal_from_bits((const int32_t*){span}.f__reference, {span}.f__length)";
            }
            return DecimalFromScalar(args[0], ps[0]);
        }
        throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: decimal ctor with {ps.Length} args is not supported");
    }

    /// <summary>Integer results here are unchecked for the generic-math TryConvert
    /// approximation. Explicit casts check the destination before stack promotion.</summary>
    private string DecimalToScalarExpr(string v, TypeDesc t)
    {
        return t.Primitive switch
        {
            PrimitiveTypeCode.Double => $"dn2cpp_decimal_to_double({v})",
            PrimitiveTypeCode.Single => $"dn2cpp_decimal_to_float({v})",
            PrimitiveTypeCode.Int64 => $"dn2cpp_decimal_to_i8({v})",
            PrimitiveTypeCode.UInt64 => $"dn2cpp_decimal_to_u8({v})",
            PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.SByte
                => $"(int32_t)dn2cpp_decimal_to_i8({v})",
            PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Char
                => $"(uint32_t)dn2cpp_decimal_to_u8({v})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: decimal conversion to {t.Primitive} is not supported"),
        };
    }

    /// <summary>Decimal.ToX and explicit casts check the declared integer
    /// width after truncation, even in an unchecked expression.</summary>
    private void PushDecimalToScalar(string v, TypeDesc ret)
    {
        switch (ret.Primitive)
        {
            case PrimitiveTypeCode.Double: Push(StackKind.R8, "double", DecimalToScalarExpr(v, ret)); break;
            case PrimitiveTypeCode.Single: Push(StackKind.R8, "float", DecimalToScalarExpr(v, ret)); break;
            case PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64:
                Push(StackKind.I8, "int64_t", $"(int64_t)dn2cpp_decimal_to_integer<{CppTypes.StorageOf(ret)}>({v})");
                break;
            case PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int16
                or PrimitiveTypeCode.UInt16 or PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Char:
                Push(StackKind.I4, "int32_t", $"(int32_t)dn2cpp_decimal_to_integer<{CppTypes.StorageOf(ret)}>({v})");
                break;
            default:
                throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: decimal conversion to {ret.Primitive} is not supported");
        }
    }

    /// <summary>Lowers a generic-math TryConvertFrom/To{Checked,Truncating,Saturating} with
    /// the intrinsic decimal on at least one side and a primitive (or decimal) on the other
    /// — the INumberBase&lt;T&gt; static-abstract conversions. Deliberate divergence: the
    /// checked/saturating range semantics collapse to a truncating approximation (the same
    /// overflow carve-out as the primitive generic-math lowering) and the boolean result is
    /// always success. Returns false for any other member or parameter shape.</summary>
    private bool TryEmitDecimalTryConvert(string name, MethodSignature<TypeDesc> sig)
    {
        if (name is not ("TryConvertFromChecked" or "TryConvertFromTruncating" or "TryConvertFromSaturating"
                or "TryConvertToChecked" or "TryConvertToTruncating" or "TryConvertToSaturating")
            || sig.ParameterTypes is not [{ } src, { Kind: TypeKind.ByRef, Element: { } dst }]
            || !(IsDecimal(src) || IsDecimal(dst))
            || !(IsDecimal(src) || src.Kind == TypeKind.Primitive)
            || !(IsDecimal(dst) || dst.Kind == TypeKind.Primitive))
            return false;
        var outPtr = Pop(); // out result (managed pointer, top of stack)
        var val = Pop();    // value
        if (IsDecimal(dst))
            Emit($"*({Cast(outPtr, "Dn2CppDecimal*")}) = {DecimalFromScalar(val, src)};");
        else
        {
            // Storage width plus the promoted-slot fixup: the byref is the caller's, so it
            // is as likely a packed element or a field as a slot (MethodCompiler.Call.cs's
            // all-primitive arm states the convention).
            string dstSt = CppTypes.StorageOf(dst);
            Emit($"*({Cast(outPtr, dstSt + "*")}) = ({dstSt}){DecimalToScalarExpr(DecVal(val), dst)};");
            NoteByRefSlotFixup(outPtr, sig.ParameterTypes[1]);
            EmitByRefSlotFixups();
        }
        Push(StackKind.I4, "int32_t", "1");
        return true;
    }

    /// <summary>Lowers a System.Decimal member (ctor/operator/conversion/ToString/
    /// static) to its Dn2CppDecimal runtime helper. Returns false if unmapped so the
    /// caller reports a clear unsupported-member error.</summary>
    private bool TryEmitDecimalIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        if (!sig.Header.IsInstance && name == "ToOACurrency"
            && ps is [var currencyValue] && IsDecimal(currencyValue)
            && sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 })
        {
            var value = Pop();
            Push(StackKind.I8, "int64_t", $"dn2cpp_decimal_to_oa_currency({DecVal(value)})");
            return true;
        }
        if (!sig.Header.IsInstance && name == "FromOACurrency"
            && ps is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 }]
            && IsDecimal(sig.ReturnType))
        {
            var value = Pop();
            Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_from_oa_currency({Cast(value, "int64_t")})");
            return true;
        }
        if (name == "IsValid" && ps is
                [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }]
            && sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean })
        {
            var method = Comp.ReachIntrinsicStaticMethod("System.Decimal", name,
                m => m.Signature.ParameterTypes is
                    [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }]
                    && m.Signature.ReturnType is
                        { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean });
            var flags = Pop();
            Push(StackKind.I4, "int32_t", $"{DirectCallSym(method)}({Cast(flags, "int32_t")})");
            return true;
        }

        //.ctor — the ldloca+call (address-init) form. The newobj expression form is
        // handled in TranslateNewobj. Args are above the `this` pointer on the stack.
        if (name == ".ctor")
        {
            string expr = EmitDecimalCtorExpr(sig,
                _callSiteToken == 0 ? default : SRME.EntityHandle(_callSiteToken));
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppDecimal*")}) = {expr};");
            return true;
        }

        // Binary arithmetic operators / static equivalents (decimal, decimal) -> decimal.
        string? binOp = (name, ps.Length) switch
        {
            ("op_Addition", 2) or ("Add", 2) => "dn2cpp_decimal_add",
            ("op_Subtraction", 2) or ("Subtract", 2) => "dn2cpp_decimal_sub",
            ("op_Multiply", 2) or ("Multiply", 2) => "dn2cpp_decimal_mul",
            ("op_Division", 2) or ("Divide", 2) => "dn2cpp_decimal_div",
            ("op_Modulus", 2) or ("Remainder", 2) => "dn2cpp_decimal_rem",
            _ => null,
        };
        if (binOp is not null && IsDecimal(ps[0]) && IsDecimal(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.Struct, "Dn2CppDecimal", $"{binOp}({DecVal(a)}, {DecVal(b)})");
            return true;
        }

        // Unary operators.
        switch (name)
        {
            case "op_UnaryNegation" or "Negate" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_neg({DecVal(a)})"); return true; }
            case "op_UnaryPlus" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", DecVal(a)); return true; }
            case "op_Increment" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_add({DecVal(a)}, dn2cpp_decimal_from_i4(1))"); return true; }
            case "op_Decrement" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_sub({DecVal(a)}, dn2cpp_decimal_from_i4(1))"); return true; }
        }

        // Comparison operators (decimal, decimal) -> bool.
        string? cmpOp = name switch
        {
            "op_Equality" or "Equals" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (cmpOp is not null && ps.Length == 2 && IsDecimal(ps[0]) && IsDecimal(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)}) {cmpOp} ? 1 : 0)");
            return true;
        }

        if (!sig.Header.IsInstance && ps.Length == 1 && IsDecimal(ps[0])
            && (IsIntegerConversion(name) || name is "ToSingle" or "ToDouble"))
        {
            PushDecimalToScalar(DecVal(Pop()), sig.ReturnType);
            return true;
        }

        // Conversions: op_Implicit/op_Explicit either into or out of decimal.
        if ((name == "op_Implicit" || name == "op_Explicit") && ps.Length == 1)
        {
            if (IsDecimal(sig.ReturnType))   // numeric -> decimal
            {
                var a = Pop();
                Push(StackKind.Struct, "Dn2CppDecimal", DecimalFromScalar(a, ps[0]));
                return true;
            }
            if (IsDecimal(ps[0]))            // decimal -> numeric
            {
                var a = Pop();
                PushDecimalToScalar(DecVal(a), sig.ReturnType);
                return true;
            }
        }

        // Static rounding / conversion helpers (decimal -> decimal).
        switch (name)
        {
            case "Truncate" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_truncate({DecVal(a)})"); return true; }
            case "Floor" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_floor({DecVal(a)})"); return true; }
            case "Ceiling" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_ceiling({DecVal(a)})"); return true; }
            case "Abs" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_abs({DecVal(a)})"); return true; }
            case "Min" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"(dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)}) <= 0 ? {DecVal(a)} : {DecVal(b)})"); return true; }
            case "Max" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"(dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)}) >= 0 ? {DecVal(a)} : {DecVal(b)})"); return true; }
            // The INumberBase<decimal> magnitude selectors (the *Number twins are identical —
            // decimal has no NaN): |x| vs |y| with the BCL tie-break (Max prefers the
            // non-negative operand, Min the negative one; equal-sign ties keep x for Max,
            // y for Min).
            case "MaxMagnitude" or "MaxMagnitudeNumber" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_max_magnitude({DecVal(a)}, {DecVal(b)})"); return true; }
            case "MinMagnitude" or "MinMagnitudeNumber" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_min_magnitude({DecVal(a)}, {DecVal(b)})"); return true; }
            case "Round":
            {
                // Round(d) / Round(d, int digits) / Round(d, MidpointRounding) /
                // Round(d, int, MidpointRounding). The mode (enum -> int on the
                // stack) selects the rounding at runtime; an invalid mode raises
                // the BCL's catchable ArgumentException inside the helper.
                string mode = "0", digits = "0";
                if (ps.Length == 3) { var m = Pop(); mode = Cast(m, "int32_t"); var dg = Pop(); digits = $"(int32_t)({dg.Expr})"; }
                else if (ps.Length == 2)
                {
                    var p1 = Pop();
                    if (IsMidpointRounding(ps[1])) mode = Cast(p1, "int32_t");
                    else digits = $"(int32_t)({p1.Expr})";
                }
                var a = Pop();
                Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_round({DecVal(a)}, {digits}, {mode})");
                return true;
            }
            case "Clamp" when ps.Length == 3:
            {
                // Math.Clamp(decimal value, decimal min, decimal max): min > max
                // raises the BCL's catchable ArgumentException; otherwise the
                // comparison chain over dn2cpp_decimal_cmp. Every operand is
                // spilled once — each appears more than once across the checks.
                var hi = Pop(); var lo = Pop(); var v = Pop();
                string vt = NewTemp("Dn2CppDecimal"), lot = NewTemp("Dn2CppDecimal"), hit = NewTemp("Dn2CppDecimal");
                Emit($"{vt} = {DecVal(v)};");
                Emit($"{lot} = {DecVal(lo)};");
                Emit($"{hit} = {DecVal(hi)};");
                Emit($"if (dn2cpp_decimal_cmp({hit}, {lot}) < 0) "
                    + $"dn2cpp_throw_min_max(dn2cpp_decimal_to_string({lot}), dn2cpp_decimal_to_string({hit}));");
                Push(StackKind.Struct, "Dn2CppDecimal",
                    $"(dn2cpp_decimal_cmp({vt}, {lot}) < 0 ? {lot} : (dn2cpp_decimal_cmp({vt}, {hit}) > 0 ? {hit} : {vt}))");
                return true;
            }
        }

        // Comparison / equality helpers returning int / bool.
        switch (name)
        {
            case "Compare" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)})"); return true; }
            case "CompareTo" when ps.Length == 1 && IsDecimal(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsDecimal(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"(dn2cpp_decimal_cmp({DecVal(a)}, {DecVal(b)}) == 0 ? 1 : 0)"); return true; }
            case "GetTypeCode" when sig.Header.IsInstance && ps.Length == 0:
                Pop(); Push(StackKind.I4, "int32_t", "15"); return true; // TypeCode.Decimal
            // The runtime helper, not a field mix: equal decimals must hash equal, and
            // trailing zeros are significant in the representation but not in the value,
            // so the canonicalization has to happen. The boxed Object virtual already
            // routes here — a second rule would have the two disagree.
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_decimal_hash({DecVal(a)})"); return true; }
        }

        // The INumberBase<decimal> category predicates (the plainly-named public statics the
        // constrained resolver finds, and the explicit impls the generic-math table delegates
        // here). A decimal is always finite and real, never NaN/infinite/complex/subnormal;
        // IsZero tests the mantissa (a negatively signed zero IS zero), the sign predicates
        // read the sign flag (that same -0m IS negative-signed, where a compare would say
        // otherwise), and IsInteger compares against the truncation like the BCL body.
        if (ps.Length == 1 && IsDecimal(ps[0]))
        {
            switch (name)
            {
                case "IsFinite" or "IsRealNumber":
                    Pop();
                    Push(StackKind.I4, "int32_t", "1");
                    return true;
                case "IsNaN" or "IsInfinity" or "IsPositiveInfinity" or "IsNegativeInfinity"
                    or "IsComplexNumber" or "IsImaginaryNumber" or "IsSubnormal":
                    Pop();
                    Push(StackKind.I4, "int32_t", "0");
                    return true;
                case "Sign":
                    Push(StackKind.I4, "int32_t", DecimalSign(Pop()));
                    return true;
                case "IsZero":
                    Push(StackKind.I4, "int32_t", $"({DecimalSign(Pop())} == 0 ? 1 : 0)");
                    return true;
                case "IsNegative":
                {
                    var a = Pop();
                    Push(StackKind.I4, "int32_t", $"({DecVal(a)}.sign() != 0 ? 1 : 0)");
                    return true;
                }
                case "IsPositive":
                {
                    var a = Pop();
                    Push(StackKind.I4, "int32_t", $"({DecVal(a)}.sign() == 0 ? 1 : 0)");
                    return true;
                }
                case "IsInteger":
                {
                    var a = Pop();
                    string t = NewTemp("Dn2CppDecimal");
                    Emit($"{t} = {DecVal(a)};");
                    Push(StackKind.I4, "int32_t",
                        $"(dn2cpp_decimal_cmp({t}, dn2cpp_decimal_truncate({t})) == 0 ? 1 : 0)");
                    return true;
                }
                // Representation-sensitive canonicality and the integer-parity pair, matching
                // the BCL bodies: 0.50m is not canonical, 2.00m is an even integer, 2.5m is
                // neither even nor odd.
                case "IsCanonical":
                {
                    var a = Pop();
                    Push(StackKind.I4, "int32_t", $"dn2cpp_decimal_is_canonical({DecVal(a)})");
                    return true;
                }
                case "IsEvenInteger" or "IsOddInteger":
                {
                    var a = Pop();
                    string fn = name == "IsEvenInteger"
                        ? "dn2cpp_decimal_is_even_integer"
                        : "dn2cpp_decimal_is_odd_integer";
                    Push(StackKind.I4, "int32_t", $"{fn}({DecVal(a)})");
                    return true;
                }
            }
        }

        // Parsing — string, UTF-16 or UTF-8 span input, in the plain /
        // (NumberStyles) / (IFormatProvider) / (NumberStyles, IFormatProvider)
        // shapes and their TryParse out-forms, routed to the runtime
        // NumberStyles engine (default style: NumberStyles.Number; a
        // null/absent provider parses invariant).
        if (name is "Parse" or "TryParse"
            && ps.Length >= 1 && (ps[0].IsString || IsReadOnlyCharSpan(ps[0]) || IsReadOnlyByteSpan(ps[0])))
        {
            bool isTry = name == "TryParse";
            int valueArgs = isTry ? ps.Length - 1 : ps.Length;
            bool shapeOk = valueArgs is >= 1 and <= 3
                && (!isTry || (ps.Length >= 2 && ps[^1].Kind == TypeKind.ByRef));
            bool hasStyles = false, hasProvider = false;
            for (int i = 1; shapeOk && i < valueArgs; i++)
            {
                if (i == 1 && IsNumberStyles(ps[i]))
                    hasStyles = true;
                else if (i == valueArgs - 1 && IsFormatProvider(ps[i]))
                    hasProvider = true;
                else
                    shapeOk = false;
            }
            if (shapeOk)
            {
                string? outRef = isTry ? Pop().Expr : null;
                string nfiExpr = hasProvider ? CastNumberFormatProvider(Pop()) : "nullptr";
                string stylesExpr = hasStyles ? $"(int32_t)({Pop().Expr})" : "111"; // NumberStyles.Number
                string args, suffix;
                if (ps[0].IsString)
                {
                    string text = Cast(Pop(), "Dn2CppString*");
                    if (hasProvider)
                    {
                        // The provider is queried only after Parse has rejected a
                        // null string and the style has been validated.
                        string value = NewTemp("Dn2CppString*");
                        Emit($"{value} = {text};");
                        text = value;
                        if (!isTry) Emit($"if ({value} == nullptr) dn2cpp_throw_argument_null_param(\"s\");");
                        if (hasStyles) Emit($"dn2cpp_parse_validate_decimal_styles({stylesExpr});");
                    }
                    args = $"{text}, {stylesExpr}, {nfiExpr}";
                    suffix = "str";
                }
                else
                {
                    string sp = SpanValue(Pop(), CppTypes.Of(ps[0]));
                    bool utf8 = IsReadOnlyByteSpan(ps[0]);
                    if (hasStyles && hasProvider)
                        Emit($"dn2cpp_parse_validate_decimal_styles({stylesExpr});");
                    args = $"(const {(utf8 ? "char" : "char16_t")}*){sp}.f__reference, {sp}.f__length, {stylesExpr}, {nfiExpr}";
                    suffix = utf8 ? "utf8" : "chars";
                }
                if (isTry)
                    Push(StackKind.I4, "int32_t",
                        $"dn2cpp_decimal_tryparse_styles_{suffix}({args}, (Dn2CppDecimal*)({outRef}))");
                else
                    Push(StackKind.Struct, "Dn2CppDecimal", $"dn2cpp_decimal_parse_styles_{suffix}({args})");
                return true;
            }
        }

        // ToString — default / format / culture variants.
        if (name == "ToString")
        {
            string? fmt = null, prov = null;
            if (sig.ParameterTypes is [{ IsString: true }, _]) { var p = Pop(); prov = CastNumberFormatProvider(p); var f = Pop(); fmt = Cast(f, "Dn2CppString*"); }
            else if (sig.ParameterTypes is [{ IsString: true }]) { var f = Pop(); fmt = Cast(f, "Dn2CppString*"); }
            else if (sig.ParameterTypes is [_]) { var p = Pop(); prov = CastNumberFormatProvider(p); }
            var recv = Pop();
            string expr = (fmt, prov) switch
            {
                (null, null) => $"dn2cpp_decimal_to_string({DecVal(recv)})",
                (not null, null) => $"dn2cpp_decimal_format({DecVal(recv)}, {fmt})",
                (null, not null) => $"dn2cpp_decimal_format_c({DecVal(recv)}, nullptr, {prov})",
                _ => $"dn2cpp_decimal_format_c({DecVal(recv)}, {fmt}, {prov})",
            };
            Push(StackKind.Ref, "Dn2CppString*", expr);
            return true;
        }

        // Decimal.GetBits(decimal) -> int[4] and GetBits(decimal, Span<int>) -> int:
        // the .NET bit layout { lo32, mid32, hi32, flags }, where lo32|mid32<<32 is the
        // low 64 mantissa bits, hi32 the high 32, and flags packs scale (bits 16..23)
        // and sign (bit 31). Extracted in the runtime from the Dn2CppDecimal fields.
        if (name == "GetBits" && ps.Length == 1 && IsDecimal(ps[0]))
        {
            var a = Pop();
            // int[] lowers to Dn2CppArrayI4* — the exact type the runtime helper returns.
            Push(StackKind.Ref, CppTypes.Of(sig.ReturnType),
                $"dn2cpp_decimal_get_bits({DecVal(a)}, {PrimArrayTypeInfoExpr(PrimitiveTypeCode.Int32)})");
            return true;
        }
        if (name == "GetBits" && ps is [var gbD, var gbS] && IsDecimal(gbD) && IsSpanOfPrimitive(gbS, PrimitiveTypeCode.Int32))
        {
            string sp = SpanValue(Pop(), CppTypes.Of(ps[1])); // Span<int> destination
            var a = Pop();
            Push(StackKind.I4, "int32_t",
                $"dn2cpp_decimal_get_bits_span({DecVal(a)}, (int32_t*){sp}.f__reference, {sp}.f__length)");
            return true;
        }
        if (name == "TryGetBits" && ps is [var tgD, var tgS, { Kind: TypeKind.ByRef }]
            && IsDecimal(tgD) && IsSpanOfPrimitive(tgS, PrimitiveTypeCode.Int32))
        {
            var written = Pop();
            string sp = SpanValue(Pop(), CppTypes.Of(ps[1]));
            var a = Pop();
            Push(StackKind.I4, "int32_t",
                $"dn2cpp_decimal_try_get_bits({DecVal(a)}, (int32_t*){sp}.f__reference, {sp}.f__length, (int32_t*)({written.Expr}))");
            return true;
        }

        if (sig.Header.IsInstance && name == "get_Scale" && ps.Length == 0
            && sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Byte })
        {
            var a = Pop();
            Push(StackKind.I4, "int32_t", $"({DecVal(a)}).scale()");
            return true;
        }

        // Decimal.get_High — the internal `uint High` accessor: the high 32 mantissa
        // bits, straight off the runtime field.
        if (name == "get_High" && ps.Length == 0)
        {
            var a = Pop();
            Push(StackKind.I4, "int32_t", $"(int32_t)({DecVal(a)}._hi32)");
            return true;
        }

        // Decimal.get_Low64 — the internal `ulong Low64` accessor: the low 64 mantissa bits.
        // Dn2CppDecimal stores exactly that as its 64-bit `_lo64` field (the .NET lo32|mid32<<32
        // pair already fused), so it is a straight read.
        if (name == "get_Low64" && ps.Length == 0)
        {
            var a = Pop();
            Push(StackKind.I8, "int64_t", $"(int64_t)({DecVal(a)}._lo64)");
            return true;
        }

        // Decimal.get_Low / get_Mid — the internal `uint Low` / `uint Mid` accessors: the low
        // and high halves of the 64-bit `_lo64` mantissa field (the .NET lo32 and mid32 words).
        if (name == "get_Low" && ps.Length == 0)
        {
            var a = Pop();
            Push(StackKind.I4, "int32_t", $"(int32_t)(uint32_t)({DecVal(a)}._lo64)");
            return true;
        }
        if (name == "get_Mid" && ps.Length == 0)
        {
            var a = Pop();
            Push(StackKind.I4, "int32_t", $"(int32_t)(uint32_t)(({DecVal(a)}._lo64) >> 32)");
            return true;
        }

        if (name is "VarHalfFromDec" or "VarBFloat16FromDec"
            && sig.Header.RawValue == 0 && sig.GenericParameterCount == 0
            && ps is [{ Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Class, Class: {
                FullName: "System.Decimal", Module.AssemblyName: "System.Private.CoreLib" } source } }]
            && sig.ReturnType is { Kind: TypeKind.Class, Class: { IsValueType: true } target }
            && target.Module == source.Module
            && target.FullName == (name == "VarHalfFromDec" ? "System.Half" : "System.Numerics.BFloat16"))
        {
            // A foreign type named System.Decimal can still take the CoreLib decimal by reference.
            var declaring = _callSiteToken == 0
                ? (Method.DeclaringClass.Module, Method.DeclaringClass.Handle)
                : Comp.DeclaringDefinitionOf(Module, SRME.EntityHandle(_callSiteToken));
            if (declaring is not { } owner || owner.Module != source.Module || owner.Handle != source.Handle)
                return false;
            string helper = name == "VarHalfFromDec" ? "dn2cpp_decimal_to_half_bits" : "dn2cpp_decimal_to_bfloat16_bits";
            string value = Cast(Pop(), "const Dn2CppDecimal*");
            NoteBuiltStructLayout(sig.ReturnType);
            string resultType = CppTypes.Of(sig.ReturnType);
            Push(StackKind.Struct, resultType, $"{resultType}{{ {helper}(*dn2cpp_null_check({value})) }}");
            return true;
        }

        // Decimal.TryFormat(Span<char/byte> dest, out int charsWritten, ReadOnlySpan<char>
        // format, IFormatProvider): render into the destination span (fits -> copy + count
        // + true; too short -> false). An empty/default format takes the "G" round-trip
        // (preserves scale); a standard specifier routes through dn2cpp_decimal_format_c,
        // which throws loudly on one it does not cover. The provider routes like the
        // ToString(format, provider) arm; null keeps .NET's null-provider rule (current culture).
        if (name == "TryFormat" && ps is [var tfDest, { Kind: TypeKind.ByRef }, var tfFmt, _]
            && (IsSpanOfPrimitive(tfDest, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(tfDest, PrimitiveTypeCode.Byte))
            && IsReadOnlySpanChar(tfFmt))
        {
            bool isByte = IsSpanOfPrimitive(tfDest, PrimitiveTypeCode.Byte);
            string prov = CastNumberFormatProvider(Pop());
            string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));  // ReadOnlySpan<char> format
            string wrote = Cast(Pop(), "int32_t*");                 // out int charsWritten
            string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));       // Span destination
            var recv = Pop();
            string sv = NewTemp("Dn2CppString*");
            Emit($"{sv} = {fmtSpan}.f__length == 0 ? dn2cpp_decimal_format_c({DecVal(recv)}, nullptr, {prov}) " +
                 $": dn2cpp_decimal_format_c({DecVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length), {prov});");
            if (isByte)
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_string_try_copy_to_utf8_span({sv}, (uint8_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
            else
                Push(StackKind.I4, "int32_t",
                    $"dn2cpp_string_try_copy_to_span({sv}, (char16_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
            return true;
        }

        // Decimal's own generic-math TryConvertFrom/To* bodies (reached when the
        // constrained static-virtual dispatch resolves the INumberBase<decimal>
        // conversion to Decimal's implementing method).
        if (TryEmitDecimalTryConvert(name, sig))
            return true;

        return false;
    }

    // ===== System.TimeSpan / System.DateTime =====

    private static bool IsTimeSpan(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.TimeSpan" };

    /// <summary>True for a blocking-call timeout parameter — an <c>int</c> milliseconds
    /// count or a <c>TimeSpan</c> (the two shapes accepted by Wait/WaitOne/TryEnter/Join
    /// timeout overloads).</summary>
    private static bool IsTimeoutParam(TypeDesc t) =>
        t is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } || IsTimeSpan(t);

    /// <summary>Converts and validates a TimeSpan before the wait's own checks.</summary>
    private string TimeoutMs(StackEntry arg, TypeDesc paramType,
        string fromTicks = "dn2cpp_timeout_ms_from_ticks") =>
        paramType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
            ? arg.Expr
            : IsTimeSpan(paramType)
                ? $"{fromTicks}(({TSVal(arg)}).ticks)"
                : throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: unsupported timeout " +
                    $"parameter type '{paramType}'");

    /// <summary>Preserves Timer's TotalMilliseconds rounding and unsigned infinity.</summary>
    private string TimerMs(StackEntry arg, TypeDesc paramType) => paramType switch
    {
        { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } => $"(int64_t)({arg.Expr})",
        { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 } => arg.Expr,
        { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.UInt32 } =>
            $"((uint32_t)({arg.Expr}) == 0xFFFFFFFFu ? (int64_t)-1 : (int64_t)(uint32_t)({arg.Expr}))",
        _ when IsTimeSpan(paramType) => $"(int64_t)dn2cpp_timespan_total({TSVal(arg)}, 10000LL)",
        _ => throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: unsupported Timer " +
            $"dueTime/period parameter type '{paramType}'"),
    };

    /// <summary>A Timer overload's (dueTime, period) as int64 millisecond temps, checked as
    /// that overload family checks them (<c>dn2cpp_timer_require_*</c>). A <c>uint</c> pair
    /// is unchecked.</summary>
    private (string Due, string Period) CheckedTimerMs(StackEntry dueTime, StackEntry period,
        TypeDesc dueType, TypeDesc periodType)
    {
        string due = TimerMs(dueTime, dueType);
        string per = TimerMs(period, periodType);
        string? family = dueType switch
        {
            { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } => "int",
            { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 } => "long",
            _ when IsTimeSpan(dueType) => "span",
            _ => null,
        };
        if (family is null)
            return (due, per);
        string d = NewTemp("int64_t");
        string p = NewTemp("int64_t");
        Emit($"{d} = {due};");
        Emit($"{p} = {per};");
        Emit($"dn2cpp_timer_require_{family}({d}, {p});");
        return (d, p);
    }
    private static bool IsDateTime(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.DateTime" };
    private static bool IsDateTimeOffset(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.DateTimeOffset" };
    private bool IsReadOnlySpanChar(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class: { } cls }
        && Comp.GenericDefFullName(cls) == "System.ReadOnlySpan"
        && cls.Context.TypeArgs is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }];
    private static bool IsDateOnly(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.DateOnly" };
    private static bool IsTimeOnly(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class.FullName: "System.TimeOnly" };
    private static bool IsDateTimeKind(TypeDesc t) =>
        (t.Kind == TypeKind.Class && t.Class?.FullName == "System.DateTimeKind")
        || (t.Kind == TypeKind.External && t.ExternalName == "System.DateTimeKind");

    /// <summary>A TimeSpan/DateTime value/pointer operand as a struct rvalue (deref a
    /// managed pointer from <c>ldloca</c>; pass a struct value through).</summary>
    private string TSVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppTimeSpan*)({e.Expr}))" : e.Expr;
    private string DTVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppDateTime*)({e.Expr}))" : e.Expr;
    private string DTOVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppDateTimeOffset*)({e.Expr}))" : e.Expr;
    private string DOnlyVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppDateOnly*)({e.Expr}))" : e.Expr;
    private string TOnlyVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppTimeOnly*)({e.Expr}))" : e.Expr;

    /// <summary>Pushes an intrinsic value-type static-field constant (Decimal/TimeSpan/
    /// DateTime — e.g. TimeSpan.Zero, DateTime.MaxValue), which have no emitted storage,
    /// either as a value (<c>ldsfld</c>) or, with <paramref name="wantAddress"/>,
    /// materialized into a temp whose address is pushed (<c>ldsflda</c>, for an instance
    /// call on the constant). Returns false if the declaring type isn't one.</summary>
    private bool TryIntrinsicStaticField(FieldInfo fld, bool wantAddress, int token)
    {
        if (!wantAddress && fld.Name == "s_asyncDebuggingEnabled" && fld.DeclaringClass.FullName == "System.Threading.Tasks.Task"
            && CoreIntrinsics.IsTaskFactoryApmBody(Method))
        {
            PushI4Const(0);
            return true;
        }
        // ResourceManager has no generated field storage. Its wire-header values
        // agree with the runtime-owned reflection rows; addresses are refused at resolution.
        if (CoreIntrinsics.IsResourceManagerHeaderField(fld))
        {
            PushI4Const(fld.Name == "MagicNumber" ? unchecked((int)0xBEEFCACEu) : 1);
            return true;
        }
        if (CoreIntrinsics.IsTaskDefaultResultField(fld.DeclaringClass, fld.Name))
        {
            string slot = $"dn2cpp_task_default_result_field({TaskTypeInfo(fld.Type, token)})";
            if (wantAddress)
            {
                Push(StackKind.Ptr, "Dn2CppTask**", slot);
                Top = Top with { StaticType = TypeDesc.MakeByRef(fld.Type) };
            }
            else
            {
                Push(StackKind.Ref, "Dn2CppTask*", "*" + slot);
                Top = Top with { StaticType = fld.Type };
            }
            return true;
        }
        string cppType;
        string expr;
        // A custom async task-role type adopted as Task/ValueTask has no emitted static
        // storage either. Its one modeled field is CompletedTask; builder and awaiter roles
        // admit no fields, and every other task static is named and refused.
        if (Comp.AdoptedAsyncKey(fld.DeclaringClass) is "System.Threading.Tasks.Task"
                                                        or "System.Threading.Tasks.ValueTask")
        {
            if (fld.Name != "CompletedTask")
                throw new NotSupportedException(
                    $"{Method.DeclaringClass.FullName}.{Method.Name}: "
                    + $"{Comp.GenericDefFullName(fld.DeclaringClass)}.{fld.Name} — a custom async task "
                    + "type is adopted into dn2cpp's intrinsic Task family and so has no static "
                    + "storage; only its CompletedTask constant is modeled");
            bool byRef = fld.DeclaringClass.IntrinsicCppName == "Dn2CppTask*";
            cppType = byRef ? "Dn2CppTask*" : "Dn2CppTaskAwaiter";
            TypeDesc declaredTask = TypeDesc.MakeClass(fld.DeclaringClass);
            expr = byRef
                ? StampTask("dn2cpp_task_completed()", declaredTask, token)
                : TaskBackingType(declaredTask) is { } taskType
                    ? $"Dn2CppTaskAwaiter{{ {StampTask("dn2cpp_task_completed()", taskType, token)} }}"
                    : "Dn2CppTaskAwaiter{ dn2cpp_task_completed() }";
            if (wantAddress)
            {
                string t = NewTemp(cppType);
                Emit($"{t} = {expr};");
                Push(StackKind.Ptr, cppType + "*", $"&{t}");
            }
            else
            {
                Push(byRef ? StackKind.Ref : StackKind.Struct, cppType, expr);
            }
            return true;
        }
        switch (fld.DeclaringClass.FullName)
        {
            case "System.Decimal":
                cppType = "Dn2CppDecimal";
                expr = fld.Name switch
                {
                    "Zero" => "dn2cpp_decimal_from_i4(0)",
                    "One" => "dn2cpp_decimal_from_i4(1)",
                    "MinusOne" => "dn2cpp_decimal_from_i4(-1)",
                    "MaxValue" => "dn2cpp_decimal_from_parts(-1, -1, -1, 0, 0)",
                    "MinValue" => "dn2cpp_decimal_from_parts(-1, -1, -1, 1, 0)",
                    _ => throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: decimal static field {fld.Name} is not supported"),
                };
                break;
            case "System.TimeSpan":
                cppType = "Dn2CppTimeSpan";
                expr = fld.Name switch
                {
                    "Zero" => "dn2cpp_timespan_from_ticks(0)",
                    "MinValue" => "dn2cpp_timespan_from_ticks(-9223372036854775807LL - 1)",
                    "MaxValue" => "dn2cpp_timespan_from_ticks(9223372036854775807LL)",
                    _ => throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: TimeSpan static field {fld.Name} is not supported"),
                };
                break;
            case "System.DateTime":
                cppType = "Dn2CppDateTime";
                // Now/UtcNow/Today are static *properties* (get_*), lowered in
                // TryEmitDateTimeIntrinsic, not static fields.
                expr = fld.Name switch
                {
                    "MinValue" => "dn2cpp_datetime_from_ticks(0, 0)",
                    "MaxValue" => "dn2cpp_datetime_from_ticks(3155378975999999999LL, 0)",
                    // 1970-01-01T00:00:00Z (621355968000000000 ticks, Kind=Utc).
                    "UnixEpoch" => "dn2cpp_datetime_from_ticks(621355968000000000LL, 1)",
                    _ => throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: DateTime static field {fld.Name} is not supported"),
                };
                break;
            case "System.DateTimeOffset":
                cppType = "Dn2CppDateTimeOffset";
                // MinValue/MaxValue are at offset 0 (UTC); Now/UtcNow are get_* properties.
                expr = fld.Name switch
                {
                    "MinValue" => "dn2cpp_datetimeoffset_make(0, 0)",
                    "MaxValue" => "dn2cpp_datetimeoffset_make(3155378975999999999LL, 0)",
                    // 1970-01-01T00:00:00+00:00.
                    "UnixEpoch" => "dn2cpp_datetimeoffset_make(621355968000000000LL, 0)",
                    _ => throw new NotSupportedException(
                        $"{Method.DeclaringClass.FullName}.{Method.Name}: DateTimeOffset static field {fld.Name} is not supported"),
                };
                break;
            default:
                return false;
        }
        if (wantAddress)
        {
            string tmp = NewTemp(cppType);
            Emit($"{tmp} = {expr};");
            Push(StackKind.Ptr, cppType + "*", $"&{tmp}");
        }
        else
        {
            Push(StackKind.Struct, cppType, expr);
        }
        return true;
    }

    /// <summary>Pops a TimeSpan ctor's args (pushed left-to-right) and returns the
    /// C++ expression constructing the Dn2CppTimeSpan.</summary>
    private string EmitTimeSpanCtorExpr(MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--) args[i] = Pop();
        string I(int i) => $"(int32_t)({args[i].Expr})";
        return ps.Length switch
        {
            1 => $"dn2cpp_timespan_from_ticks((int64_t)({args[0].Expr}))",
            3 => $"dn2cpp_timespan_from_hms({I(0)}, {I(1)}, {I(2)})",
            4 => $"dn2cpp_timespan_from_dhms({I(0)}, {I(1)}, {I(2)}, {I(3)})",
            5 => $"dn2cpp_timespan_from_dhmsms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)})",
            6 => $"dn2cpp_timespan_from_dhmsms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: TimeSpan ctor with {ps.Length} args is not supported"),
        };
    }

    /// <summary>Pops a DateTime ctor's args (pushed left-to-right) and returns the
    /// C++ expression constructing the Dn2CppDateTime. A trailing DateTimeKind arg
    /// disambiguates the 7-arg (…,Kind) form from the 7-int (…,millisecond) form, and
    /// leading DateOnly/TimeOnly args the (date, time[, kind]) forms from the
    /// integer ones.</summary>
    private string EmitDateTimeCtorExpr(MethodSignature<TypeDesc> sig)
    {
        if (CoreIntrinsics.IsPotentialDateTimeManagedConstructor(sig))
            throw new NotSupportedException("DateTime private constructor requires its exact CoreLib declaration");
        var ps = sig.ParameterTypes;
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--) args[i] = Pop();
        string I(int i) => $"(int32_t)({args[i].Expr})";
        bool lastKind = ps.Length > 0 && IsDateTimeKind(ps[^1]);
        string kind = lastKind ? $"(int32_t)({args[^1].Expr})" : "0";
        int calendarIndex = ps.Length - (lastKind ? 2 : 1);
        if ((lastKind ? calendarIndex is 7 or 8 : calendarIndex is 3 or 6 or 7 or 8)
            && ps.Take(calendarIndex).All(t => t is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 })
            && ps[calendarIndex] is
            { Kind: TypeKind.Class, Class: { FullName: "System.Globalization.Calendar", Module.AssemblyName: "System.Private.CoreLib" } calendar })
        {
            var conversion = Comp.ReachManagedMethod(calendar, "ToDateTime", static p =>
                p.Length == 7 && p.All(t => t is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }),
                virtualDispatch: true)
                ?? throw new NotSupportedException("Missing CoreLib Calendar.ToDateTime");
            string receiver = NewTemp(CppTypes.Of(ps[calendarIndex]));
            Emit($"{receiver} = {Cast(args[calendarIndex], CppTypes.Of(ps[calendarIndex]))};");
            Emit($"if ({receiver} == nullptr) dn2cpp_throw_argument_null_param(\"calendar\");");
            // The microsecond overload without a Kind also uses the Kind-taking
            // millisecond overload and therefore checks millisecond before conversion.
            if (lastKind || calendarIndex == 8)
            {
                Emit($"dn2cpp_datetime_check_millisecond({I(6)});");
                if (lastKind)
                    Emit($"(void)dn2cpp_datetime_from_ticks(0, {kind});");
            }
            Push(StackKind.Ref, CppTypes.Of(ps[calendarIndex]), receiver);
            for (int i = 0; i < 7; ++i)
                Push(StackKind.I4, "int32_t", i < calendarIndex ? I(i) : "0");
            EmitManagedCall(conversion, isCallvirt: true);
            string converted = DTVal(Pop());
            return calendarIndex == 8
                ? $"dn2cpp_datetime_add_constructor_microseconds({converted}, {I(7)}, {kind})"
                : $"dn2cpp_datetime_from_ticks(({converted}).ticks(), {kind})";
        }
        bool dateAndTime = ps.Length >= 2 && IsDateOnly(ps[0]) && IsTimeOnly(ps[1]);
        string DateAndTimeTicks() =>
            $"(int64_t)({DOnlyVal(args[0])}).dayNumber * 864000000000LL + ({TOnlyVal(args[1])}).ticks";
        return (ps.Length, lastKind) switch
        {
            (1, _) => $"dn2cpp_datetime_from_ticks((int64_t)({args[0].Expr}), 0)",
            (2, false) when dateAndTime => $"dn2cpp_datetime_from_ticks({DateAndTimeTicks()}, 0)",
            (2, true) => $"dn2cpp_datetime_from_ticks((int64_t)({args[0].Expr}), {kind})",
            (3, true) when dateAndTime => $"dn2cpp_datetime_from_ticks({DateAndTimeTicks()}, {kind})",
            (3, false) => $"dn2cpp_datetime_ymd({I(0)}, {I(1)}, {I(2)}, 0)",
            (6, _) => $"dn2cpp_datetime_ymdhms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, 0)",
            (7, true) => $"dn2cpp_datetime_ymdhms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {kind})",
            (7, false) when ps[6] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } =>
                $"dn2cpp_datetime_ymdhmsms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {I(6)}, 0)",
            (8, true) when ps[6] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } => $"dn2cpp_datetime_ymdhmsms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {I(6)}, {kind})",
            (8, false) when ps[7] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } =>
                $"dn2cpp_datetime_ymdhmsmsus({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {I(6)}, {I(7)}, 0)",
            (9, true) when ps[7] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } =>
                $"dn2cpp_datetime_ymdhmsmsus({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {I(6)}, {I(7)}, {kind})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: DateTime ctor with {ps.Length} args is not supported"),
        };
    }

    /// <summary>Lowers a System.TimeSpan member to its Dn2CppTimeSpan runtime helper.
    /// Returns false if unmapped so the caller reports a clear error.</summary>
    private bool TryEmitTimeSpanIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;

        //.ctor — the ldloca+call (address-init) form (newobj form is in TranslateNewobj).
        if (name == ".ctor")
        {
            string expr = EmitTimeSpanCtorExpr(sig);
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppTimeSpan*")}) = {expr};");
            return true;
        }

        switch (name)
        {
            case "FromTicks" when ps is [{ Primitive: PrimitiveTypeCode.Int64 }]:
                Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks({Pop().Expr})");
                return true;
            case "FromDays" or "FromHours" or "FromMinutes" or "FromSeconds"
                or "FromMilliseconds" or "FromMicroseconds":
            {
                var (ticks, parts) = name switch
                {
                    "FromDays" => ("864000000000LL", 6),
                    "FromHours" => ("36000000000LL", 5),
                    "FromMinutes" => ("600000000LL", 4),
                    "FromSeconds" => ("10000000LL", 3),
                    "FromMilliseconds" => ("10000LL", 2),
                    _ => ("10LL", 1),
                };
                if (ps is [{ Primitive: PrimitiveTypeCode.Double }])
                {
                    Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_unit({Pop().Expr}, {ticks})");
                    return true;
                }

                // Integral overloads take one unit or the suffix through microseconds.
                // Days and hours are Int32, the remaining components are Int64.
                if (ps.Length != 1 && ps.Length != parts)
                    return false;
                for (int i = 0; i < ps.Length; i++)
                    if (ps[i].Primitive != (parts - i >= 5 ? PrimitiveTypeCode.Int32 : PrimitiveTypeCode.Int64))
                        return false;
                if (ps.Length == 1)
                {
                    Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_integer({Cast(Pop(), CppTypes.Of(ps[0]))}, {ticks})");
                    return true;
                }
                string[] args = ["0", "0", "0", "0", "0", "0"];
                for (int i = args.Length - 1; i >= args.Length - parts; i--)
                    args[i] = Pop().Expr;
                Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_parts({string.Join(", ", args)})");
                return true;
            }
            case "Compare" when ps.Length == 2:
            {
                var b = Pop(); var a = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_cmp({TSVal(a)}, {TSVal(b)})");
                return true;
            }
        }

        // Parse / TryParse / ParseExact — static, string overloads only (the
        // ReadOnlySpan<char> and format-array overloads stay carve-outs). The trailing
        // IFormatProvider / TimeSpanStyles args are dropped (invariant); the out result
        // is the last param (a ByRef).
        if (name == "Parse" && ps.Length >= 1 && ps[0].IsString)
        {
            for (int x = ps.Length - 1; x >= 1; x--) Pop();
            var s = Pop();
            Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_parse({Cast(s, "Dn2CppString*")})");
            return true;
        }
        if (name == "ParseExact" && ps.Length >= 2 && ps[0].IsString && ps[1].IsString)
        {
            for (int x = ps.Length - 1; x >= 2; x--) Pop(); // provider [, styles]
            var f = Pop(); var s = Pop();
            Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")})");
            return true;
        }
        if (name == "TryParse" && ps.Length >= 2 && ps[0].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 1; x--) Pop(); // provider, if present
            var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_try_parse({Cast(s, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppTimeSpan*")})");
            return true;
        }
        if (name == "TryParseExact" && ps.Length >= 3 && ps[0].IsString && ps[1].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 2; x--) Pop(); // provider [, styles]
            var f = Pop(); var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_try_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppTimeSpan*")})");
            return true;
        }
        // Span overloads (ReadOnlySpan<char> input + single format span): materialize both
        // spans to strings and reuse the string parser. TimeZoneInfo.TZif_ParseOffsetString
        // (POSIX TZ offset parsing) is the reachable caller; provider/styles dropped (invariant).
        // Mirrors the DateTimeOffset span TryParseExact arm below.
        if (name == "TryParseExact" && ps.Length >= 3 && IsReadOnlySpanChar(ps[0]) && IsReadOnlySpanChar(ps[1]))
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 2; x--) Pop(); // provider [, styles]
            string fPtr = SpanPtr(Pop(), CppTypes.Of(ps[1]));
            string f = NewTemp("Dn2CppString*");
            Emit($"{f} = dn2cpp_string_from_chars((const char16_t*){fPtr}->f__reference, {fPtr}->f__length);");
            string sPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
            string sv = NewTemp("Dn2CppString*");
            Emit($"{sv} = dn2cpp_string_from_chars((const char16_t*){sPtr}->f__reference, {sPtr}->f__length);");
            Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_try_parse_exact({sv}, {f}, {Cast(outAddr, "Dn2CppTimeSpan*")})");
            return true;
        }

        // Property getters.
        switch (name)
        {
            case "get_Ticks": { var r = Pop(); Push(StackKind.I8, "int64_t", $"({TSVal(r)}).ticks"); return true; }
            case "get_Days": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_days({TSVal(r)})"); return true; }
            case "get_Hours": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_hours({TSVal(r)})"); return true; }
            case "get_Minutes": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_minutes({TSVal(r)})"); return true; }
            case "get_Seconds": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_seconds({TSVal(r)})"); return true; }
            case "get_Milliseconds": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_milliseconds({TSVal(r)})"); return true; }
            case "get_Microseconds": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({TSVal(r)}).ticks / 10 % 1000)"); return true; }
            case "get_Nanoseconds": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({TSVal(r)}).ticks % 10 * 100)"); return true; }
            case "get_TotalDays": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 864000000000LL)"); return true; }
            case "get_TotalHours": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 36000000000LL)"); return true; }
            case "get_TotalMinutes": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 600000000LL)"); return true; }
            case "get_TotalSeconds": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 10000000LL)"); return true; }
            case "get_TotalMilliseconds": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 10000LL)"); return true; }
            case "get_TotalMicroseconds": { var r = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_total({TSVal(r)}, 10LL)"); return true; }
            case "get_TotalNanoseconds": { var r = Pop(); Push(StackKind.R8, "double", $"(double)({TSVal(r)}).ticks * 100.0"); return true; }
        }

        // The scalar overloads round to ticks. Dividing two spans returns an
        // IEEE ratio, including infinities and NaN for a zero denominator.
        switch (name)
        {
            case "Multiply" or "Divide" when ps is [{ Primitive: PrimitiveTypeCode.Double }]:
            case "op_Multiply" or "op_Division" when ps is [var left, { Primitive: PrimitiveTypeCode.Double }] && IsTimeSpan(left):
            case "op_Multiply" when ps is [{ Primitive: PrimitiveTypeCode.Double }, var right] && IsTimeSpan(right):
            {
                var b = Pop(); var a = Pop();
                if (ps.Length == 2 && IsTimeSpan(ps[1]))
                    (a, b) = (b, a);
                string helper = name is "Multiply" or "op_Multiply" ? "dn2cpp_timespan_mul" : "dn2cpp_timespan_div";
                Push(StackKind.Struct, "Dn2CppTimeSpan", $"{helper}({TSVal(a)}, {b.Expr})");
                return true;
            }
            case "Divide" when ps.Length == 1 && IsTimeSpan(ps[0]):
            case "op_Division" when ps.Length == 2 && IsTimeSpan(ps[0]) && IsTimeSpan(ps[1]):
            { var b = Pop(); var a = Pop(); Push(StackKind.R8, "double", $"dn2cpp_timespan_ratio({TSVal(a)}, {TSVal(b)})"); return true; }
            case "Add" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_add({TSVal(a)}, {TSVal(b)})"); return true; }
            case "Subtract" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_sub({TSVal(a)}, {TSVal(b)})"); return true; }
            case "Negate" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_neg({TSVal(a)})"); return true; }
            case "Duration" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_duration({TSVal(a)})"); return true; }
            case "CompareTo" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_cmp({TSVal(a)}, {TSVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsTimeSpan(ps[0]):
            case "Equals" when ps.Length == 2 && IsTimeSpan(ps[0]) && IsTimeSpan(ps[1]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"(dn2cpp_timespan_cmp({TSVal(a)}, {TSVal(b)}) == 0 ? 1 : 0)"); return true; }
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timespan_hash({TSVal(a)})"); return true; }
            case "ToString" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timespan_to_string({TSVal(a)})"); return true; }
            // ToString(format) / ToString(format, IFormatProvider) — invariant.
            case "ToString" when ps is [{ IsString: true }]:
            { var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timespan_format({TSVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
            case "ToString" when ps is [{ IsString: true }, _]:
            { Pop(); var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timespan_format({TSVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
            case "TryFormat" when ps is [var d0, { Kind: TypeKind.ByRef }, var d2, _]
                && (IsSpanOfPrimitive(d0, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte))
                && IsReadOnlySpanChar(d2):
            {
                bool isByte = IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte);
                Pop();                     // IFormatProvider — dropped: the timespan formatter takes no culture
                string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));
                string wrote = Cast(Pop(), "int32_t*");
                string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
                var recv = Pop();
                string sv = NewTemp("Dn2CppString*");
                Emit($"{sv} = {fmtSpan}.f__length == 0 ? dn2cpp_timespan_to_string({TSVal(recv)}) " +
                     $": dn2cpp_timespan_format({TSVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length));");
                if (isByte)
                    Push(StackKind.I4, "int32_t",
                        $"dn2cpp_string_try_copy_to_utf8_span({sv}, (uint8_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                else
                    Push(StackKind.I4, "int32_t",
                        $"dn2cpp_string_try_copy_to_span({sv}, (char16_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                return true;
            }
        }

        // Operators.
        string? bin = name switch
        {
            "op_Addition" => "dn2cpp_timespan_add",
            "op_Subtraction" => "dn2cpp_timespan_sub",
            _ => null,
        };
        if (bin is not null && ps.Length == 2 && IsTimeSpan(ps[0]) && IsTimeSpan(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.Struct, "Dn2CppTimeSpan", $"{bin}({TSVal(a)}, {TSVal(b)})");
            return true;
        }
        switch (name)
        {
            case "op_UnaryNegation" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_neg({TSVal(a)})"); return true; }
            case "op_UnaryPlus" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", TSVal(a)); return true; }
        }
        string? cmp = name switch
        {
            "op_Equality" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (cmp is not null && ps.Length == 2 && IsTimeSpan(ps[0]) && IsTimeSpan(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_timespan_cmp({TSVal(a)}, {TSVal(b)}) {cmp} ? 1 : 0)");
            return true;
        }

        return false;
    }

    // Keep the invariant provider subset while forwarding styles for the native
    // parser to apply the supported flags.
    private string PopDateTimeParseStyles(ImmutableArray<TypeDesc> ps, int first, int last)
    {
        string styles = "0";
        for (int x = last; x >= first; x--)
        {
            var arg = Pop();
            if (ps[x] is { Kind: TypeKind.Class, Class.FullName: "System.Globalization.DateTimeStyles" }
                or { Kind: TypeKind.External, ExternalName: "System.Globalization.DateTimeStyles" })
                styles = $"(int32_t)({arg.Expr})";
        }
        return styles;
    }

    private string DateTimeParseText(StackEntry input, TypeDesc type)
    {
        if (type.IsString) return Cast(input, "Dn2CppString*");
        string sp = SpanPtr(input, CppTypes.Of(type));
        return $"dn2cpp_string_from_charspan((const char16_t*){sp}->f__reference, {sp}->f__length)";
    }

    private bool TryEmitDateTimeFormatArrayParse(string name, MethodSignature<TypeDesc> sig, bool offset)
    {
        var ps = sig.ParameterTypes;
        bool isTry = name == "TryParseExact";
        if (sig.Header.IsInstance || (name != "ParseExact" && !isTry)
            || ps.Length != (isTry ? 5 : 4)
            || (!ps[0].IsString && !IsReadOnlySpanChar(ps[0]))
            || ps[1] is not { Kind: TypeKind.SZArray, Element.IsString: true }
            || !IsFormatProvider(ps[2])
            || ps[3] is not ({ Kind: TypeKind.Class, Class.FullName: "System.Globalization.DateTimeStyles" }
                or { Kind: TypeKind.External, ExternalName: "System.Globalization.DateTimeStyles" })
            || (isTry && (ps[4] is not { Kind: TypeKind.ByRef, Element: { } result }
                || !(offset ? IsDateTimeOffset(result) : IsDateTime(result)))))
            return false;
        var outAddr = isTry ? Pop() : default;
        string styles = PopDateTimeParseStyles(ps, 2, 3);
        var formats = Pop();
        string value = DateTimeParseText(Pop(), ps[0]);

        string formatsPtr = Cast(formats, "Dn2CppArrayRef*");
        string nativeType = offset ? "Dn2CppDateTimeOffset" : "Dn2CppDateTime";
        string helper = offset ? "dn2cpp_datetimeoffset" : "dn2cpp_datetime";
        if (isTry)
        {
            string destination = Cast(outAddr!, nativeType + "*");
            Push(StackKind.I4, "int32_t",
                $"{helper}_try_parse_exact_multi({value}, {formatsPtr}, {destination}, {styles})");
        }
        else
            Push(StackKind.Struct, nativeType, $"{helper}_parse_exact_multi({value}, {formatsPtr}, {styles})");
        return true;
    }

    /// <summary>Lowers a System.DateTime member to its Dn2CppDateTime runtime helper.
    /// Returns false if unmapped so the caller reports a clear error.</summary>
    private bool TryEmitDateTimeIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        const string TPD = "864000000000LL";

        if (name == ".ctor")
        {
            string expr = EmitDateTimeCtorExpr(sig);
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppDateTime*")}) = {expr};");
            return true;
        }

        // Static wall-clock properties. These are get_* statics — no receiver to
        // pop — so they must precede the instance property getters below. Now/Today read
        // local time (Kind=Local), UtcNow reads UTC (Kind=Utc).
        switch (name)
        {
            case "get_Now" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateTime", "dn2cpp_datetime_now()"); return true;
            case "get_UtcNow" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateTime", "dn2cpp_datetime_utc_now()"); return true;
            case "get_Today" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateTime", "dn2cpp_datetime_today()"); return true;
        }

        // Static helpers.
        switch (name)
        {
            case "FromOADate" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_oadate((double)({a.Expr}))"); return true; }
            case "ToOADate" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.R8, "double", $"dn2cpp_datetime_to_oadate({DTVal(a)})"); return true; }
            case "Equals" when !sig.Header.IsInstance && ps.Length == 2 && IsDateTime(ps[0]) && IsDateTime(ps[1]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_cmp({DTVal(a)}, {DTVal(b)}) == 0"); return true; }
            case "FromBinary" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_binary((int64_t)({a.Expr}))"); return true; }
            case "ToBinary" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetime_to_binary({DTVal(a)})"); return true; }
            case "IsLeapYear" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_is_leap_year((int32_t)({a.Expr}))"); return true; }
            case "DaysInMonth" when ps.Length == 2:
            { var m = Pop(); var y = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_days_in_month((int32_t)({y.Expr}), (int32_t)({m.Expr}))"); return true; }
            case "Compare" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_cmp({DTVal(a)}, {DTVal(b)})"); return true; }
            case "SpecifyKind" when ps.Length == 2:
            { var k = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_ticks(({DTVal(a)}).ticks(), (int32_t)({k.Expr}))"); return true; }
            // Windows FILETIME (100ns intervals since 1601-01-01 UTC) -> Utc DateTime.
            // dn2cpp_datetime_from_file_time_utc validates fileTime's range
            // (ArgumentOutOfRangeException), matching the real BCL.
            case "FromFileTimeUtc" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_file_time_utc((int64_t)({a.Expr}))"); return true; }
            case "FromFileTime" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_to_local(dn2cpp_datetime_from_file_time_utc((int64_t)({a.Expr})))"); return true; }
        }

        if (TryEmitDateTimeFormatArrayParse(name, sig, offset: false))
            return true;
        // Parse / TryParse / ParseExact share string and character-span parsers.
        // Provider is ignored (invariant); the out result is the last param (a ByRef).
        if (name == "Parse" && ps.Length >= 1 && (ps[0].IsString || IsReadOnlySpanChar(ps[0])))
        {
            string styles = PopDateTimeParseStyles(ps, 1, ps.Length - 1);
            var s = Pop();
            string value;
            if (ps[0].IsString)
                value = Cast(s, "Dn2CppString*");
            else
            {
                string sp = SpanPtr(s, CppTypes.Of(ps[0]));
                value = $"dn2cpp_string_from_chars((const char16_t*){sp}->f__reference, {sp}->f__length)";
            }
            Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_parse({value}, {styles})");
            return true;
        }
        if (name == "TryParse" && ps.Length >= 2 && (ps[0].IsString || IsReadOnlySpanChar(ps[0])))
        {
            var outAddr = Pop();
            string styles = PopDateTimeParseStyles(ps, 1, ps.Length - 2);
            var s = Pop();
            string value;
            if (ps[0].IsString)
                value = Cast(s, "Dn2CppString*");
            else
            {
                string sp = SpanPtr(s, CppTypes.Of(ps[0]));
                value = $"dn2cpp_string_from_chars((const char16_t*){sp}->f__reference, {sp}->f__length)";
            }
            Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_try_parse({value}, {Cast(outAddr, "Dn2CppDateTime*")}, {styles})");
            return true;
        }
        if (name is "ParseExact" or "TryParseExact" && ps.Length >= 2
            && (ps[0].IsString || IsReadOnlySpanChar(ps[0]))
            && (ps[1].IsString || IsReadOnlySpanChar(ps[1])))
        {
            bool isTry = name == "TryParseExact";
            var outAddr = isTry ? Pop() : default;
            string styles = PopDateTimeParseStyles(ps, 2, ps.Length - (isTry ? 2 : 1));
            string[] values = new string[2];
            for (int x = 1; x >= 0; x--)
            {
                var value = Pop();
                if (ps[x].IsString)
                    values[x] = Cast(value, "Dn2CppString*");
                else
                {
                    string sp = SpanPtr(value, CppTypes.Of(ps[x]));
                    values[x] = NewTemp("Dn2CppString*");
                    Emit($"{values[x]} = dn2cpp_string_from_chars((const char16_t*){sp}->f__reference, {sp}->f__length);");
                }
            }
            if (isTry)
                Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_try_parse_exact({values[0]}, {values[1]}, {Cast(outAddr!, "Dn2CppDateTime*")}, {styles})");
            else
                Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_parse_exact({values[0]}, {values[1]}, {styles})");
            return true;
        }

        // Property getters.
        switch (name)
        {
            case "get_Ticks": { var r = Pop(); Push(StackKind.I8, "int64_t", $"({DTVal(r)}).ticks()"); return true; }
            case "get_Year": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_year({DTVal(r)})"); return true; }
            case "get_Month": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_month({DTVal(r)})"); return true; }
            case "get_Day": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_day({DTVal(r)})"); return true; }
            case "get_Hour": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_hour({DTVal(r)})"); return true; }
            case "get_Minute": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_minute({DTVal(r)})"); return true; }
            case "get_Second": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_second({DTVal(r)})"); return true; }
            case "get_Millisecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_millisecond({DTVal(r)})"); return true; }
            case "get_Microsecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({DTVal(r)}).ticks() / 10 % 1000)"); return true; }
            case "get_Nanosecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({DTVal(r)}).ticks() % 10 * 100)"); return true; }
            case "get_DayOfWeek": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_dayofweek({DTVal(r)})"); return true; }
            case "get_DayOfYear": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_dayofyear({DTVal(r)})"); return true; }
            case "get_Kind": { var r = Pop(); Push(StackKind.I4, "int32_t", $"({DTVal(r)}).kind()"); return true; }
            case "get_Date":
            {
                var r = Pop(); string t = NewTemp("Dn2CppDateTime"); Emit($"{t} = {DTVal(r)};");
                Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_dt_word({t}.ticks() - ({t}.ticks() % {TPD}), (uint64_t){t}._dateData >> 62)");
                return true;
            }
            case "get_TimeOfDay":
            { var r = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(({DTVal(r)}).ticks() % {TPD})"); return true; }
        }

        // Add<Unit>(double) — truncates value*ticks toward zero (no millisecond rounding).
        string? addUnit = name switch
        {
            "AddDays" => "864000000000LL", "AddHours" => "36000000000LL",
            "AddMinutes" => "600000000LL", "AddSeconds" => "10000000LL",
            "AddMilliseconds" => "10000LL", "AddMicroseconds" => "10LL", _ => null,
        };
        if (addUnit is not null && ps.Length == 1)
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_unit({DTVal(a)}, (double)({b.Expr}), {addUnit})");
            return true;
        }

        // Other instance methods.
        switch (name)
        {
            case "IsDaylightSavingTime" when ps.Length == 0:
            {
                var methods = Comp.ReachLocalDaylightSavingTime();
                if (methods is null)
                    return false;
                var receiver = Pop();
                string value = NewTemp("Dn2CppDateTime");
                Emit($"{value} = {DTVal(receiver)};");
                // Utc is always false; TimeZoneInfo's public overload also tolerates invalid clocks.
                Push(StackKind.I4, "int32_t", $"{value}.kind() != 1 && "
                    + $"{DirectCallSym(methods.Value.Daylight, ReceiverFact.NonNull)}({DirectCallSym(methods.Value.Local)}(), {value})");
                return true;
            }
            case "AddTicks" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_ticks({DTVal(a)}, (int64_t)({b.Expr}), \"value\")"); return true; }
            case "AddMonths" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_months({DTVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "AddYears" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_years({DTVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "Add" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_ticks({DTVal(a)}, ({TSVal(b)}).ticks, \"value\")"); return true; }
            case "Subtract" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_subtract_ticks({DTVal(a)}, ({TSVal(b)}).ticks, \"value\")"); return true; }
            case "Subtract" when ps.Length == 1 && IsDateTime(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(({DTVal(a)}).ticks() - ({DTVal(b)}).ticks())"); return true; }
            case "CompareTo" when ps.Length == 1 && IsDateTime(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_cmp({DTVal(a)}, {DTVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsDateTime(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"(dn2cpp_datetime_cmp({DTVal(a)}, {DTVal(b)}) == 0 ? 1 : 0)"); return true; }
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_hash({DTVal(a)})"); return true; }
            case "CompareTo" or "Equals" when sig.Header.IsInstance && ps is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object }]:
            {
                var other = Pop(); var self = Pop();
                string helper = name == "CompareTo" ? "dn2cpp_datetime_compare_object" : "dn2cpp_datetime_equals_object";
                Push(StackKind.I4, "int32_t", $"{helper}({DTVal(self)}, {Cast(other, "Dn2CppObject*")})");
                return true;
            }
            case "GetTypeCode" when ps.Length == 0:
                Pop(); Push(StackKind.I4, "int32_t", "16"); return true; // TypeCode.DateTime
            case "Deconstruct" when ps is [{ Kind: TypeKind.ByRef, Element: { } date }, { Kind: TypeKind.ByRef, Element: { } time }]
                && IsDateOnly(date) && IsTimeOnly(time):
            {
                var t = Pop(); var d = Pop(); var self = Pop();
                string ticks = NewTemp("int64_t");
                Emit($"{ticks} = ({DTVal(self)}).ticks();");
                Emit($"*({Cast(d, "Dn2CppDateOnly*")}) = Dn2CppDateOnly{{(int32_t)({ticks} / {TPD})}};");
                Emit($"*({Cast(t, "Dn2CppTimeOnly*")}) = Dn2CppTimeOnly{{{ticks} % {TPD}}};");
                return true;
            }
            case "GetDate" or "Deconstruct" when ps.Length == 3 && ps.All(p => p is
                { Kind: TypeKind.ByRef, Element: { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } }):
            {
                var d = Pop(); var m = Pop(); var y = Pop(); var a = Pop();
                Emit($"dn2cpp_datetime_get_date({DTVal(a)}, {Cast(y, "int32_t*")}, {Cast(m, "int32_t*")}, {Cast(d, "int32_t*")});");
                return true;
            }
            case "GetTime" when ps.Length == 3:
            {
                var s = Pop(); var mi = Pop(); var h = Pop(); var a = Pop();
                Emit($"dn2cpp_datetime_get_time({DTVal(a)}, {Cast(h, "int32_t*")}, {Cast(mi, "int32_t*")}, {Cast(s, "int32_t*")});");
                return true;
            }
            case "GetTime" when ps.Length == 4:
            {
                var ms = Pop(); var s = Pop(); var mi = Pop(); var h = Pop(); var a = Pop();
                Emit($"dn2cpp_datetime_get_time_ms({DTVal(a)}, {Cast(h, "int32_t*")}, {Cast(mi, "int32_t*")}, {Cast(s, "int32_t*")}, {Cast(ms, "int32_t*")});");
                return true;
            }
            case "GetTimePrecise" when ps.Length == 4:
            {
                var tick = Pop(); var s = Pop(); var mi = Pop(); var h = Pop(); var a = Pop();
                Emit($"dn2cpp_datetime_get_time_precise({DTVal(a)}, {Cast(h, "int32_t*")}, {Cast(mi, "int32_t*")}, {Cast(s, "int32_t*")}, {Cast(tick, "int32_t*")});");
                return true;
            }
            // The repeated daylight hour carries both kind bits, even though Kind is Local.
            case "IsAmbiguousDaylightSavingTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"((uint64_t)({DTVal(a)})._dateData >> 62) == 3"); return true; }
            // Time-zone conversion against the host's local zone. Utc/Unspecified
            // -> Local and Local/Unspecified -> Utc; an already-matching Kind is a no-op.
            case "ToLocalTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_to_local({DTVal(a)})"); return true; }
            case "ToUniversalTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_to_universal({DTVal(a)})"); return true; }
            // Windows FILETIME round trip (inverse of FromFileTime[Utc] above).
            // ToFileTimeUtc converts a Local value to universal first (Unspecified passes
            // through as-is — see dn2cpp_datetime_to_file_time_utc's comment); ToFileTime
            // always goes through ToUniversalTime first (Unspecified treated as Local there),
            // matching the real BCL's own composition.
            case "ToFileTimeUtc" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetime_to_file_time_utc({DTVal(a)})"); return true; }
            case "ToFileTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetime_to_file_time_utc(dn2cpp_datetime_to_universal({DTVal(a)}))"); return true; }
            // ISpanFormattable.TryFormat(Span<char>, out charsWritten, ROS<char> format,
            // IFormatProvider): render into the destination span (fits -> copy + count +
            // true; too short -> false). An empty/default format takes the invariant
            // default representation; a standard format string routes through
            // dn2cpp_datetime_format (which throws loudly on one it does not cover).
            case "TryFormat" when ps is [var d0, { Kind: TypeKind.ByRef }, var d2, _]
                && (IsSpanOfPrimitive(d0, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte))
                && IsReadOnlySpanChar(d2):
            {
                bool isByte = IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte);
                Pop();                     // IFormatProvider — dropped: the datetime formatter takes no culture
                string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));
                string wrote = Cast(Pop(), "int32_t*");
                string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
                var recv = Pop();
                string sv = NewTemp("Dn2CppString*");
                Emit($"{sv} = {fmtSpan}.f__length == 0 ? dn2cpp_datetime_to_string({DTVal(recv)}) " +
                     $": dn2cpp_datetime_format({DTVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length));");
                if (isByte)
                    Push(StackKind.I4, "int32_t",
                        $"dn2cpp_string_try_copy_to_utf8_span({sv}, (uint8_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                else
                    Push(StackKind.I4, "int32_t",
                        $"dn2cpp_string_try_copy_to_span({sv}, (char16_t*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                return true;
            }
            case "GetDateTimeFormats" when ps.Length == 0
                || (ps.Length == 1 && (ps[0].Primitive == PrimitiveTypeCode.Char || IsFormatProvider(ps[0])))
                || (ps.Length == 2 && ps[0].Primitive == PrimitiveTypeCode.Char && IsFormatProvider(ps[1])):
            {
                // Follow the existing DateTime formatter's invariant-culture policy.
                if (ps.Length != 0 && IsFormatProvider(ps[^1])) Pop();
                bool withFormat = ps.Length != 0 && ps[0].Primitive == PrimitiveTypeCode.Char;
                string format = withFormat ? $"(int32_t)({Pop().Expr})" : "-1";
                var value = Pop();
                string arrayType = PreciseArrayTypeInfoExpr(sig.ReturnType.Element!);
                Push(StackKind.Ref, "Dn2CppArrayRef*", $"dn2cpp_datetime_get_formats({DTVal(value)}, {format}, {arrayType})");
                return true;
            }
            case "ToShortDateString" or "ToLongDateString" or "ToShortTimeString" or "ToLongTimeString" when ps.Length == 0:
            {
                string format = name switch { "ToShortDateString" => "d", "ToLongDateString" => "D", "ToShortTimeString" => "t", _ => "T" };
                var a = Pop();
                Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetime_format({DTVal(a)}, {Literals.GetOrAdd(format)})");
                return true;
            }
            case "ToString":
            {
                // default + provider (invariant) adds the format string.
                if (ps.Length == 0)
                { var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetime_to_string({DTVal(a)})"); return true; }
                if (ps is [{ IsString: true }]) // ToString(string format) -> invariant
                { var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetime_format({DTVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: true }, _]) // ToString(string format, IFormatProvider)
                { Pop(); var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetime_format({DTVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: false }]) // ToString(IFormatProvider) -> invariant default
                { Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetime_to_string({DTVal(a)})"); return true; }
                return false;
            }
        }

        // Operators.
        if (name == "op_Addition" && ps.Length == 2 && IsDateTime(ps[0]) && IsTimeSpan(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_add_ticks({DTVal(a)}, ({TSVal(b)}).ticks, \"t\")"); return true; }
        if (name == "op_Subtraction" && ps.Length == 2 && IsDateTime(ps[0]) && IsTimeSpan(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_subtract_ticks({DTVal(a)}, ({TSVal(b)}).ticks, \"t\")"); return true; }
        if (name == "op_Subtraction" && ps.Length == 2 && IsDateTime(ps[0]) && IsDateTime(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(({DTVal(a)}).ticks() - ({DTVal(b)}).ticks())"); return true; }
        string? dtCmp = name switch
        {
            "op_Equality" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (dtCmp is not null && ps.Length == 2 && IsDateTime(ps[0]) && IsDateTime(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_datetime_cmp({DTVal(a)}, {DTVal(b)}) {dtCmp} ? 1 : 0)");
            return true;
        }

        return false;
    }

    /// <summary>Pops a DateOnly ctor's args (pushed left-to-right) and returns the C++
    /// expression constructing the Dn2CppDateOnly. Only (year, month, day) is supported;
    /// the Calendar overload is a carve-out (NotSupported).</summary>
    private string EmitDateOnlyCtorExpr(MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--) args[i] = Pop();
        string I(int i) => $"(int32_t)({args[i].Expr})";
        return ps.Length switch
        {
            3 => $"dn2cpp_dateonly_ymd({I(0)}, {I(1)}, {I(2)})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: DateOnly ctor with {ps.Length} args is not supported"),
        };
    }

    /// <summary>Lowers a System.DateOnly member to its Dn2CppDateOnly runtime helper.
    /// Returns false if unmapped so the caller reports a clear error.</summary>
    private bool TryEmitDateOnlyIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;

        //.ctor — the ldloca+call (address-init) form (the newobj form is in TranslateNewobj).
        if (name == ".ctor")
        {
            string expr = EmitDateOnlyCtorExpr(sig);
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppDateOnly*")}) = {expr};");
            return true;
        }

        // Statics (no receiver to pop) — must precede the instance getters below. MinValue /
        // MaxValue are static *properties* on DateOnly (unlike DateTime's static fields):
        // MinValue = 0001-01-01 (dayNumber 0), MaxValue = 9999-12-31 (dayNumber 3652058).
        switch (name)
        {
            case "get_MinValue" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateOnly", "dn2cpp_dateonly_from_daynum(0)"); return true;
            case "get_MaxValue" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateOnly", "dn2cpp_dateonly_from_daynum(3652058)"); return true;
            case "FromDayNumber" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_from_daynum((int32_t)({a.Expr}))"); return true; }
            case "FromDateTime" when ps.Length == 1 && IsDateTime(ps[0]):
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_from_datetime({DTVal(a)})"); return true; }
        }

        // Parse / TryParse / ParseExact / TryParseExact — static, string overloads only (the
        // ReadOnlySpan<char> / format-array overloads stay carve-outs). The trailing
        // IFormatProvider / DateTimeStyles args are dropped (invariant); the out result of
        // the Try* forms is the last param (a ByRef).
        if (name == "Parse" && ps.Length >= 1 && ps[0].IsString)
        {
            for (int x = ps.Length - 1; x >= 1; x--) Pop();
            var s = Pop();
            Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_parse({Cast(s, "Dn2CppString*")})");
            return true;
        }
        if (name == "ParseExact" && ps.Length >= 2 && ps[0].IsString && ps[1].IsString)
        {
            for (int x = ps.Length - 1; x >= 2; x--) Pop(); // provider [, styles]
            var f = Pop(); var s = Pop();
            Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")})");
            return true;
        }
        if (name == "TryParse" && ps.Length >= 2 && ps[0].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 1; x--) Pop(); // provider [, styles]
            var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_try_parse({Cast(s, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppDateOnly*")})");
            return true;
        }
        if (name == "TryParseExact" && ps.Length >= 3 && ps[0].IsString && ps[1].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 2; x--) Pop(); // provider [, styles]
            var f = Pop(); var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_try_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppDateOnly*")})");
            return true;
        }

        // Property getters (pop the receiver).
        switch (name)
        {
            case "get_Year": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_year({DOnlyVal(r)})"); return true; }
            case "get_Month": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_month({DOnlyVal(r)})"); return true; }
            case "get_Day": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_day({DOnlyVal(r)})"); return true; }
            case "get_DayOfWeek": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_dayofweek({DOnlyVal(r)})"); return true; }
            case "get_DayOfYear": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_dayofyear({DOnlyVal(r)})"); return true; }
            case "get_DayNumber": { var r = Pop(); Push(StackKind.I4, "int32_t", $"({DOnlyVal(r)}).dayNumber"); return true; }
        }

        // Instance methods.
        switch (name)
        {
            case "AddDays" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_add_days({DOnlyVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "AddMonths" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_add_months({DOnlyVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "AddYears" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateOnly", $"dn2cpp_dateonly_add_years({DOnlyVal(a)}, (int32_t)({b.Expr}))"); return true; }
            // ToDateTime(TimeOnly[, DateTimeKind]) — combine the date and time at dayNumber*TPD
            // + time ticks. The kind defaults to Unspecified (0).
            case "ToDateTime" when ps.Length == 1 && IsTimeOnly(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_ticks((int64_t)({DOnlyVal(a)}).dayNumber * 864000000000LL + ({TOnlyVal(b)}).ticks, 0)"); return true; }
            case "ToDateTime" when ps.Length == 2 && IsTimeOnly(ps[0]) && IsDateTimeKind(ps[1]):
            { var k = Pop(); var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_ticks((int64_t)({DOnlyVal(a)}).dayNumber * 864000000000LL + ({TOnlyVal(b)}).ticks, (int32_t)({k.Expr}))"); return true; }
            case "CompareTo" when ps.Length == 1 && IsDateOnly(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_cmp({DOnlyVal(a)}, {DOnlyVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsDateOnly(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"(dn2cpp_dateonly_cmp({DOnlyVal(a)}, {DOnlyVal(b)}) == 0 ? 1 : 0)"); return true; }
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_dateonly_hash({DOnlyVal(a)})"); return true; }
            // TryFormat(Span<char>, out charsWritten, ROS<char> format, IFormatProvider) —
            // render into the span (too short -> false); empty format is the invariant
            // default, a standard format routes through dn2cpp_dateonly_format.
            case "TryFormat" when ps is [var d0, { Kind: TypeKind.ByRef }, var d2, _]
                && (IsSpanOfPrimitive(d0, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte)) && IsReadOnlySpanChar(d2):
            {
                Pop();                                            // IFormatProvider — invariant
                string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));
                string wrote = Cast(Pop(), "int32_t*");
                string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
                var recv = Pop();
                string sv = NewTemp("Dn2CppString*");
                Emit($"{sv} = {fmtSpan}.f__length == 0 ? dn2cpp_dateonly_to_string({DOnlyVal(recv)}) " +
                     $": dn2cpp_dateonly_format({DOnlyVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length));");
                Push(StackKind.I4, "int32_t",
                    $"{(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "dn2cpp_string_try_copy_to_utf8_span" : "dn2cpp_string_try_copy_to_span")}({sv}, ({(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "uint8_t" : "char16_t")}*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                return true;
            }
            case "ToString":
            {
                if (ps.Length == 0)
                { var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_dateonly_to_string({DOnlyVal(a)})"); return true; }
                if (ps is [{ IsString: true }]) // ToString(string format) -> invariant
                { var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_dateonly_format({DOnlyVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: true }, _]) // ToString(string format, IFormatProvider)
                { Pop(); var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_dateonly_format({DOnlyVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: false }]) // ToString(IFormatProvider) -> invariant default
                { Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_dateonly_to_string({DOnlyVal(a)})"); return true; }
                return false;
            }
        }

        // Operators (DateOnly defines comparison operators only — no arithmetic operators).
        string? doCmp = name switch
        {
            "op_Equality" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (doCmp is not null && ps.Length == 2 && IsDateOnly(ps[0]) && IsDateOnly(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_dateonly_cmp({DOnlyVal(a)}, {DOnlyVal(b)}) {doCmp} ? 1 : 0)");
            return true;
        }

        return false;
    }

    /// <summary>Pops a TimeOnly ctor's args and returns the C++ expression constructing the
    /// Dn2CppTimeOnly from ticks or clock components through microseconds.</summary>
    private string EmitTimeOnlyCtorExpr(MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--) args[i] = Pop();
        string I(int i) => $"(int32_t)({args[i].Expr})";
        return ps.Length switch
        {
            1 => $"dn2cpp_timeonly_from_ticks((int64_t)({args[0].Expr}))",
            2 => $"dn2cpp_timeonly_hms({I(0)}, {I(1)}, 0)",
            3 => $"dn2cpp_timeonly_hms({I(0)}, {I(1)}, {I(2)})",
            4 => $"dn2cpp_timeonly_hmsms({I(0)}, {I(1)}, {I(2)}, {I(3)})",
            5 => $"dn2cpp_timeonly_hmsms({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)})",
            _ => throw new NotSupportedException(
                $"{Method.DeclaringClass.FullName}.{Method.Name}: TimeOnly ctor with {ps.Length} args is not supported"),
        };
    }

    /// <summary>Lowers a System.TimeOnly member to its Dn2CppTimeOnly runtime helper.
    /// Returns false if unmapped so the caller reports a clear error.</summary>
    private bool TryEmitTimeOnlyIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;

        //.ctor — the ldloca+call (address-init) form (the newobj form is in TranslateNewobj).
        if (name == ".ctor")
        {
            string expr = EmitTimeOnlyCtorExpr(sig);
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppTimeOnly*")}) = {expr};");
            return true;
        }

        // Statics (no receiver to pop) — must precede the instance getters below. MinValue /
        // MaxValue are static properties: MinValue = 00:00 (ticks 0), MaxValue = 23:59:59.9999999
        // (ticks 863999999999 = ticks-per-day - 1).
        switch (name)
        {
            case "get_MinValue" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppTimeOnly", "dn2cpp_timeonly_from_ticks(0)"); return true;
            case "get_MaxValue" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppTimeOnly", "dn2cpp_timeonly_from_ticks(863999999999LL)"); return true;
            case "FromTimeSpan" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeOnly", $"dn2cpp_timeonly_from_timespan({TSVal(a)})"); return true; }
            case "FromDateTime" when ps.Length == 1 && IsDateTime(ps[0]):
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeOnly", $"dn2cpp_timeonly_from_datetime({DTVal(a)})"); return true; }
        }

        // Parse / TryParse / ParseExact / TryParseExact — static, string overloads only. Trailing
        // IFormatProvider / DateTimeStyles args are dropped (invariant); the Try* out is last.
        if (name == "Parse" && ps.Length >= 1 && ps[0].IsString)
        {
            for (int x = ps.Length - 1; x >= 1; x--) Pop();
            var s = Pop();
            Push(StackKind.Struct, "Dn2CppTimeOnly", $"dn2cpp_timeonly_parse({Cast(s, "Dn2CppString*")})");
            return true;
        }
        if (name == "ParseExact" && ps.Length >= 2 && ps[0].IsString && ps[1].IsString)
        {
            for (int x = ps.Length - 1; x >= 2; x--) Pop();
            var f = Pop(); var s = Pop();
            Push(StackKind.Struct, "Dn2CppTimeOnly", $"dn2cpp_timeonly_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")})");
            return true;
        }
        if (name == "TryParse" && ps.Length >= 2 && ps[0].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 1; x--) Pop();
            var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_try_parse({Cast(s, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppTimeOnly*")})");
            return true;
        }
        if (name == "TryParseExact" && ps.Length >= 3 && ps[0].IsString && ps[1].IsString)
        {
            var outAddr = Pop();
            for (int x = ps.Length - 2; x >= 2; x--) Pop();
            var f = Pop(); var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_try_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppTimeOnly*")})");
            return true;
        }

        // Property getters (pop the receiver).
        switch (name)
        {
            case "get_Ticks": { var r = Pop(); Push(StackKind.I8, "int64_t", $"({TOnlyVal(r)}).ticks"); return true; }
            case "get_Hour": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_hour({TOnlyVal(r)})"); return true; }
            case "get_Minute": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_minute({TOnlyVal(r)})"); return true; }
            case "get_Second": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_second({TOnlyVal(r)})"); return true; }
            case "get_Millisecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_millisecond({TOnlyVal(r)})"); return true; }
            // Microsecond = (int)((Ticks / TicksPerMicrosecond) % 1000), TicksPerMicrosecond = 10.
            case "get_Microsecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)((({TOnlyVal(r)}).ticks / 10) % 1000)"); return true; }
            case "get_Nanosecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({TOnlyVal(r)}).ticks % 10 * 100)"); return true; }
        }

        string? addUnit = name switch { "AddHours" => "36000000000LL", "AddMinutes" => "600000000LL", _ => null };
        if ((ps.Length == 1 || ps is [_, { Kind: TypeKind.ByRef, Element.Primitive: PrimitiveTypeCode.Int32 }])
            && (name == "Add" && IsTimeSpan(ps[0]) || addUnit is not null && ps[0].Primitive == PrimitiveTypeCode.Double))
        {
            var wrapped = ps.Length == 2 ? Pop() : null;
            var b = Pop(); var a = Pop();
            string? days = wrapped is null ? null : NewTemp("int32_t");
            string output = days is null ? "" : $", &{days}";
            Push(StackKind.Struct, "Dn2CppTimeOnly", addUnit is null
                ? $"dn2cpp_timeonly_add({TOnlyVal(a)}, ({TSVal(b)}).ticks{output})"
                : $"dn2cpp_timeonly_add_unit({TOnlyVal(a)}, {b.Expr}, {addUnit}{output})");
            // The out argument can be a packed field or alias the receiver.
            if (wrapped is not null)
                Emit($"std::memcpy(dn2cpp_null_check((void*)({wrapped.Expr})), &{days}, sizeof({days}));");
            return true;
        }

        // Instance methods.
        switch (name)
        {
            case "IsBetween" when ps.Length == 2 && IsTimeOnly(ps[0]) && IsTimeOnly(ps[1]):
            {
                var end = Pop(); var start = Pop(); var time = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_is_between({TOnlyVal(time)}, {TOnlyVal(start)}, {TOnlyVal(end)})");
                return true;
            }
            case "ToTimeSpan" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(({TOnlyVal(a)}).ticks)"); return true; }
            // The internal 0-arg ToDateTime: day one at the same ticks, Kind Unspecified.
            case "ToDateTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_ticks(({TOnlyVal(a)}).ticks, 0)"); return true; }
            case "CompareTo" when ps.Length == 1 && IsTimeOnly(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_cmp({TOnlyVal(a)}, {TOnlyVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsTimeOnly(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"(dn2cpp_timeonly_cmp({TOnlyVal(a)}, {TOnlyVal(b)}) == 0 ? 1 : 0)"); return true; }
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_timeonly_hash({TOnlyVal(a)})"); return true; }
            // TryFormat(Span<char>, out charsWritten, ROS<char> format, IFormatProvider) —
            // render into the span (too short -> false); empty format is the invariant
            // default, a standard format routes through dn2cpp_timeonly_format.
            case "TryFormat" when ps is [var d0, { Kind: TypeKind.ByRef }, var d2, _]
                && (IsSpanOfPrimitive(d0, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte)) && IsReadOnlySpanChar(d2):
            {
                Pop();                                            // IFormatProvider — invariant
                string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));
                string wrote = Cast(Pop(), "int32_t*");
                string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
                var recv = Pop();
                string sv = NewTemp("Dn2CppString*");
                Emit($"{sv} = {fmtSpan}.f__length == 0 ? dn2cpp_timeonly_to_string({TOnlyVal(recv)}) " +
                     $": dn2cpp_timeonly_format({TOnlyVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length));");
                Push(StackKind.I4, "int32_t",
                    $"{(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "dn2cpp_string_try_copy_to_utf8_span" : "dn2cpp_string_try_copy_to_span")}({sv}, ({(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "uint8_t" : "char16_t")}*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                return true;
            }
            case "ToString":
            {
                if (ps.Length == 0)
                { var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timeonly_to_string({TOnlyVal(a)})"); return true; }
                if (ps is [{ IsString: true }]) // ToString(string format) -> invariant
                { var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timeonly_format({TOnlyVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: true }, _]) // ToString(string format, IFormatProvider)
                { Pop(); var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timeonly_format({TOnlyVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: false }]) // ToString(IFormatProvider) -> invariant default
                { Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_timeonly_to_string({TOnlyVal(a)})"); return true; }
                return false;
            }
        }

        // TimeOnly - TimeOnly = the wrapped elapsed TimeSpan ((a-b+day)%day).
        if (name == "op_Subtraction" && ps.Length == 2 && IsTimeOnly(ps[0]) && IsTimeOnly(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timeonly_diff({TOnlyVal(a)}, {TOnlyVal(b)})"); return true; }

        // Comparison operators.
        string? toCmp = name switch
        {
            "op_Equality" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (toCmp is not null && ps.Length == 2 && IsTimeOnly(ps[0]) && IsTimeOnly(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_timeonly_cmp({TOnlyVal(a)}, {TOnlyVal(b)}) {toCmp} ? 1 : 0)");
            return true;
        }

        return false;
    }

    /// <summary>Builds the C++ expression for a System.DateTimeOffset constructor,
    /// popping the args. The clock ticks come from the date/time
    /// components (or a DateTime/ticks operand). The full TimeSpan reaches runtime
    /// validation before its whole-minute offset is stored.</summary>
    private string EmitDateTimeOffsetCtorExpr(MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        var args = new StackEntry[ps.Length];
        for (int i = ps.Length - 1; i >= 0; i--) args[i] = Pop();
        string I(int i) => $"(int32_t)({args[i].Expr})";
        // new DateTimeOffset(DateTime) — the offset is derived from the DateTime's Kind.
        if (ps.Length == 1 && IsDateTime(ps[0]))
            return $"dn2cpp_datetimeoffset_from_datetime({DTVal(args[0])})";
        // new DateTimeOffset(DateTime, TimeSpan)
        if (ps.Length == 2 && IsDateTime(ps[0]) && IsTimeSpan(ps[1]))
            return $"dn2cpp_datetimeoffset_from_dt_offset({DTVal(args[0])}, {TSVal(args[1])})";
        // new DateTimeOffset(long ticks, TimeSpan)
        if (ps.Length == 2 && ps[0] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int64 } && IsTimeSpan(ps[1]))
            return $"dn2cpp_datetimeoffset_from_ticks((int64_t)({args[0].Expr}), {TSVal(args[1])})";
        // new DateTimeOffset(year, month, day, hour, minute, second, TimeSpan)
        if (ps.Length == 7 && IsTimeSpan(ps[6]))
            return $"dn2cpp_datetimeoffset_from_parts({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, 0, 0, {TSVal(args[6])})";
        // new DateTimeOffset(year, month, day, hour, minute, second, millisecond, TimeSpan)
        if (ps.Length == 8 && ps[6] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 } && IsTimeSpan(ps[7]))
            return $"dn2cpp_datetimeoffset_from_parts({I(0)}, {I(1)}, {I(2)}, {I(3)}, {I(4)}, {I(5)}, {I(6)}, 1, {TSVal(args[7])})";
        throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: DateTimeOffset ctor with {ps.Length} args is not supported");
    }

    /// <summary>Lowers a System.DateTimeOffset member to its Dn2CppDateTimeOffset runtime
    /// helper. Returns false if unmapped so the caller reports a clear error.</summary>
    private bool TryEmitDateTimeOffsetIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        const string TPD = "864000000000LL";

        //.ctor — the ldloca+call (address-init) form (the newobj form is in TranslateNewobj).
        if (name == ".ctor")
        {
            string expr = EmitDateTimeOffsetCtorExpr(sig);
            var addr = Pop();
            Emit($"*({Cast(addr, "Dn2CppDateTimeOffset*")}) = {expr};");
            return true;
        }

        // Statics (no receiver to pop) — must precede the instance getters below.
        switch (name)
        {
            case "ValidateOffset" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var offset = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_validate_offset({TSVal(offset)})"); return true; }
            case "ValidateDate" when ps.Length == 2 && IsDateTime(ps[0]) && IsTimeSpan(ps[1]):
            {
                var offset = Pop(); var clock = Pop();
                Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetimeoffset_validate_date({DTVal(clock)}, {TSVal(offset)})");
                return true;
            }
            // Wall clock. Now = local clock + host offset; UtcNow = UTC instant at offset 0.
            case "get_Now" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateTimeOffset", "dn2cpp_datetimeoffset_now()"); return true;
            case "get_UtcNow" when ps.Length == 0:
                Push(StackKind.Struct, "Dn2CppDateTimeOffset", "dn2cpp_datetimeoffset_utc_now()"); return true;
            case "FromUnixTimeSeconds" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_from_unix_seconds((int64_t)({a.Expr}))"); return true; }
            case "FromUnixTimeMilliseconds" when ps.Length == 1:
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_from_unix_millis((int64_t)({a.Expr}))"); return true; }
            // DateTimeOffset.FromFileTime = ToLocalTime(DateTime.FromFileTimeUtc(fileTime), true)
            // in the real BCL: the FILETIME instant projected onto the host's local wall clock,
            // carrying that clock's offset (dn2cpp_datetimeoffset_from_datetime computes the
            // offset for a Local-kind DateTime the same way `new DateTimeOffset(DateTime)` does).
            case "FromFileTime" when ps.Length == 1:
            {
                var a = Pop();
                Push(StackKind.Struct, "Dn2CppDateTimeOffset",
                    $"dn2cpp_datetimeoffset_from_datetime(dn2cpp_datetime_to_local("
                    + $"dn2cpp_datetime_from_file_time_utc((int64_t)({a.Expr}))))");
                return true;
            }
            case "Compare" when ps.Length == 2:
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_cmp({DTOVal(a)}, {DTOVal(b)})"); return true; }
            case "op_Implicit" when ps.Length == 1 && IsDateTime(ps[0]):
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_from_datetime({DTVal(a)})"); return true; }
        }

        if (TryEmitDateTimeFormatArrayParse(name, sig, offset: true))
            return true;
        // Parsing uses invariant formats; TryParseExact accepts string/span inputs and
        // single/array formats. Providers are ignored; the exact parser rejects NoCurrentDateDefault.
        // The out result of the Try* forms is the last param (a ByRef).
        if (!sig.Header.IsInstance && name is "Parse" or "TryParse" && ps.Length > 0
            && (ps[0].IsString || IsReadOnlySpanChar(ps[0])))
        {
            bool isTry = name == "TryParse";
            int inputs = ps.Length - (isTry ? 1 : 0);
            if (inputs is < 1 or > 3 || (inputs >= 2 && !IsFormatProvider(ps[1]))
                || (inputs == 3 && ps[2] is not ({ Kind: TypeKind.Class, Class.FullName: "System.Globalization.DateTimeStyles" }
                    or { Kind: TypeKind.External, ExternalName: "System.Globalization.DateTimeStyles" }))
                || (isTry && (ps[^1] is not { Kind: TypeKind.ByRef, Element: { } result } || !IsDateTimeOffset(result))))
                return false;
            var destination = isTry ? Pop() : default;
            string styles = PopDateTimeParseStyles(ps, 1, inputs - 1);
            string value = DateTimeParseText(Pop(), ps[0]);
            if (isTry)
                Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_try_parse({value}, {Cast(destination!, "Dn2CppDateTimeOffset*")}, {styles})");
            else
                Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_parse({value}, {styles})");
            return true;
        }
        if (name == "ParseExact" && ps.Length >= 2 && ps[0].IsString && ps[1].IsString)
        {
            string styles = PopDateTimeParseStyles(ps, 2, ps.Length - 1);
            var f = Pop(); var s = Pop();
            Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")}, {styles})");
            return true;
        }
        if (name == "TryParseExact" && ps.Length >= 3 && ps[0].IsString && ps[1].IsString)
        {
            var outAddr = Pop();
            string styles = PopDateTimeParseStyles(ps, 2, ps.Length - 2);
            var f = Pop(); var s = Pop();
            Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_try_parse_exact({Cast(s, "Dn2CppString*")}, {Cast(f, "Dn2CppString*")}, {Cast(outAddr, "Dn2CppDateTimeOffset*")}, {styles})");
            return true;
        }
        // Span overloads (ReadOnlySpan<char> input + single format span): materialize both
        // spans to strings and reuse the string parser.
        if (name == "TryParseExact" && ps.Length >= 3 && IsReadOnlySpanChar(ps[0]) && IsReadOnlySpanChar(ps[1]))
        {
            var outAddr = Pop();
            string styles = PopDateTimeParseStyles(ps, 2, ps.Length - 2);
            string fPtr = SpanPtr(Pop(), CppTypes.Of(ps[1]));
            string f = NewTemp("Dn2CppString*");
            Emit($"{f} = dn2cpp_string_from_chars((const char16_t*){fPtr}->f__reference, {fPtr}->f__length);");
            string sPtr = SpanPtr(Pop(), CppTypes.Of(ps[0]));
            string sv = NewTemp("Dn2CppString*");
            Emit($"{sv} = dn2cpp_string_from_chars((const char16_t*){sPtr}->f__reference, {sPtr}->f__length);");
            Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_try_parse_exact({sv}, {f}, {Cast(outAddr, "Dn2CppDateTimeOffset*")}, {styles})");
            return true;
        }

        // Property getters (pop the receiver). Component properties read the clock; ordering
        // properties (UtcTicks) read the UTC instant.
        switch (name)
        {
            case "get_Ticks": { var r = Pop(); Push(StackKind.I8, "int64_t", $"({DTOVal(r)}).ticks"); return true; }
            case "get_UtcTicks": { var r = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetimeoffset_utc_ticks({DTOVal(r)})"); return true; }
            case "get_Offset": { var r = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_datetimeoffset_offset({DTOVal(r)})"); return true; }
            case "get_TotalOffsetMinutes": { var r = Pop(); Push(StackKind.I4, "int32_t", $"({DTOVal(r)}).offsetMinutes"); return true; }
            case "get_DateTime" or "get_ClockDateTime": { var r = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetimeoffset_clock({DTOVal(r)})"); return true; }
            case "get_UtcDateTime": { var r = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetimeoffset_utc({DTOVal(r)})"); return true; }
            case "get_LocalDateTime": { var r = Pop(); Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_to_local(dn2cpp_datetimeoffset_utc({DTOVal(r)}))"); return true; }
            case "get_Year": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_year(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Month": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_month(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Day": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_day(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Hour": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_hour(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Minute": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_minute(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Second": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_second(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Millisecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_millisecond(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Microsecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({DTOVal(r)}).ticks / 10 % 1000)"); return true; }
            case "get_Nanosecond": { var r = Pop(); Push(StackKind.I4, "int32_t", $"(int32_t)(({DTOVal(r)}).ticks % 10 * 100)"); return true; }
            case "get_DayOfWeek": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_dayofweek(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_DayOfYear": { var r = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetime_dayofyear(dn2cpp_datetimeoffset_clock({DTOVal(r)}))"); return true; }
            case "get_Date":
            {
                var r = Pop(); string t = NewTemp("Dn2CppDateTime"); Emit($"{t} = dn2cpp_datetimeoffset_clock({DTOVal(r)});");
                Push(StackKind.Struct, "Dn2CppDateTime", $"dn2cpp_datetime_from_ticks({t}.ticks() - ({t}.ticks() % {TPD}), 0)");
                return true;
            }
            case "get_TimeOfDay":
            { var r = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(({DTOVal(r)}).ticks % {TPD})"); return true; }
        }

        // Instance methods.
        switch (name)
        {
            // ToFileTime = UtcDateTime.ToFileTimeUtc() in the real BCL: dn2cpp_datetimeoffset_utc
            // already yields a Kind=Utc DateTime, so no further Local/Unspecified handling is
            // needed here (unlike DateTime.ToFileTime, which must go through ToUniversalTime).
            case "ToFileTime" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetime_to_file_time_utc(dn2cpp_datetimeoffset_utc({DTOVal(a)}))"); return true; }
            case "ToUnixTimeSeconds" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetimeoffset_to_unix_seconds({DTOVal(a)})"); return true; }
            case "ToUnixTimeMilliseconds" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I8, "int64_t", $"dn2cpp_datetimeoffset_to_unix_millis({DTOVal(a)})"); return true; }
            case "ToOffset" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_to_offset({DTOVal(a)}, {TSVal(b)})"); return true; }
            case "ToLocalTime" when sig.Header.RawValue == 0x20 && ps.Length == 0
                                    && IsDateTimeOffset(sig.ReturnType):
            { var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_to_local({DTOVal(a)})"); return true; }
            // CoreLib keeps the stored UTC instant and replaces the offset with zero.
            case "ToUniversalTime" when sig.Header.RawValue == 0x20 && ps.Length == 0
                                         && IsDateTimeOffset(sig.ReturnType):
            {
                var a = Pop();
                Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_to_offset({DTOVal(a)}, dn2cpp_timespan_from_ticks(0))");
                return true;
            }
            case "CompareTo" when ps.Length == 1 && IsDateTimeOffset(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_cmp({DTOVal(a)}, {DTOVal(b)})"); return true; }
            case "Equals" when ps.Length == 1 && IsDateTimeOffset(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_equals({DTOVal(a)}, {DTOVal(b)})"); return true; }
            case "EqualsExact" when ps.Length == 1 && IsDateTimeOffset(ps[0]):
            {
                string b = DTOVal(Pop()); string a = DTOVal(Pop());
                Push(StackKind.I4, "int32_t", $"(({a}).ticks == ({b}).ticks && ({a}).offsetMinutes == ({b}).offsetMinutes)");
                return true;
            }
            case "GetHashCode" when ps.Length == 0:
            { var a = Pop(); Push(StackKind.I4, "int32_t", $"dn2cpp_datetimeoffset_hash({DTOVal(a)})"); return true; }
            // ISpanFormattable.TryFormat(Span<char> dest, out charsWritten, ROS<char> format,
            // IFormatProvider): format into a UTF-16 or UTF-8 destination, using
            // the same invariant formatter as ToString.
            case "TryFormat" when ps is [var d0, { Kind: TypeKind.ByRef }, var d2, _]
                && (IsSpanOfPrimitive(d0, PrimitiveTypeCode.Char) || IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte))
                && IsReadOnlySpanChar(d2):
            {
                Pop();                                  // IFormatProvider — invariant
                string fmtSpan = SpanValue(Pop(), CppTypes.Of(ps[2]));
                string wrote = Cast(Pop(), "int32_t*"); // out int charsWritten
                string dPtr = SpanPtr(Pop(), CppTypes.Of(ps[0])); // Span<char> destination
                var recv = Pop();
                string sv = NewTemp("Dn2CppString*");
                Emit($"{sv} = dn2cpp_datetimeoffset_format({DTOVal(recv)}, dn2cpp_string_from_chars((const char16_t*){fmtSpan}.f__reference, {fmtSpan}.f__length));");
                Push(StackKind.I4, "int32_t",
                    $"{(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "dn2cpp_string_try_copy_to_utf8_span" : "dn2cpp_string_try_copy_to_span")}({sv}, ({(IsSpanOfPrimitive(d0, PrimitiveTypeCode.Byte) ? "uint8_t" : "char16_t")}*){dPtr}->f__reference, {dPtr}->f__length, {wrote})");
                return true;
            }
            // Arithmetic — keep the offset, act on the clock value.
            case "AddTicks" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_ticks({DTOVal(a)}, (int64_t)({b.Expr}), \"value\")"); return true; }
            case "AddMonths" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_months({DTOVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "AddYears" when ps.Length == 1:
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_years({DTOVal(a)}, (int32_t)({b.Expr}))"); return true; }
            case "Add" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_ticks({DTOVal(a)}, ({TSVal(b)}).ticks, \"value\")"); return true; }
            case "Subtract" when ps.Length == 1 && IsTimeSpan(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_subtract_ticks({DTOVal(a)}, ({TSVal(b)}).ticks, \"value\")"); return true; }
            case "Subtract" when ps.Length == 1 && IsDateTimeOffset(ps[0]):
            { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppTimeSpan", $"dn2cpp_timespan_from_ticks(dn2cpp_datetimeoffset_utc_ticks({DTOVal(a)}) - dn2cpp_datetimeoffset_utc_ticks({DTOVal(b)}))"); return true; }
            case "ToString":
            {
                if (ps.Length == 0) // default invariant "MM/dd/yyyy HH:mm:ss zzz"
                { var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetimeoffset_to_string({DTOVal(a)})"); return true; }
                if (ps is [{ IsString: true }]) // ToString(string format) -> invariant
                { var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetimeoffset_format({DTOVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: true }, _]) // ToString(string format, IFormatProvider)
                { Pop(); var f = Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetimeoffset_format({DTOVal(a)}, {Cast(f, "Dn2CppString*")})"); return true; }
                if (ps is [{ IsString: false }]) // ToString(IFormatProvider) -> invariant default
                { Pop(); var a = Pop(); Push(StackKind.Ref, "Dn2CppString*", $"dn2cpp_datetimeoffset_to_string({DTOVal(a)})"); return true; }
                return false;
            }
        }

        string? dtoAddUnit = name switch
        {
            "AddDays" => "864000000000LL", "AddHours" => "36000000000LL",
            "AddMinutes" => "600000000LL", "AddSeconds" => "10000000LL",
            "AddMilliseconds" => "10000LL", "AddMicroseconds" => "10LL", _ => null,
        };
        if (dtoAddUnit is not null && ps.Length == 1)
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_unit({DTOVal(a)}, (double)({b.Expr}), {dtoAddUnit})");
            return true;
        }

        // Operators. DateTimeOffset - DateTimeOffset -> TimeSpan (UTC-instant difference);
        // DTO +/- TimeSpan keeps the offset; comparison is by the UTC instant.
        if (name == "op_Addition" && ps.Length == 2 && IsDateTimeOffset(ps[0]) && IsTimeSpan(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_add_ticks({DTOVal(a)}, ({TSVal(b)}).ticks, \"t\")"); return true; }
        if (name == "op_Subtraction" && ps.Length == 2 && IsDateTimeOffset(ps[0]) && IsTimeSpan(ps[1]))
        { var b = Pop(); var a = Pop(); Push(StackKind.Struct, "Dn2CppDateTimeOffset", $"dn2cpp_datetimeoffset_subtract_ticks({DTOVal(a)}, ({TSVal(b)}).ticks, \"t\")"); return true; }
        if (name == "op_Subtraction" && ps.Length == 2 && IsDateTimeOffset(ps[0]) && IsDateTimeOffset(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.Struct, "Dn2CppTimeSpan",
                $"dn2cpp_timespan_from_ticks(dn2cpp_datetimeoffset_utc_ticks({DTOVal(a)}) - dn2cpp_datetimeoffset_utc_ticks({DTOVal(b)}))");
            return true;
        }
        string? dtoCmp = name switch
        {
            "op_Equality" => "== 0", "op_Inequality" => "!= 0",
            "op_LessThan" => "< 0", "op_GreaterThan" => "> 0",
            "op_LessThanOrEqual" => "<= 0", "op_GreaterThanOrEqual" => ">= 0",
            _ => null,
        };
        if (dtoCmp is not null && ps.Length == 2 && IsDateTimeOffset(ps[0]) && IsDateTimeOffset(ps[1]))
        {
            var b = Pop(); var a = Pop();
            Push(StackKind.I4, "int32_t", $"(dn2cpp_datetimeoffset_cmp({DTOVal(a)}, {DTOVal(b)}) {dtoCmp} ? 1 : 0)");
            return true;
        }

        return false;
    }

    /// <summary>A GCHandle value/pointer operand as a struct rvalue (deref a managed
    /// pointer from <c>ldloca</c>/<c>ldflda</c> — a handle held in a field reaches
    /// Free/AddrOfPinnedObject as Ptr; pass a struct value through). Internal so a backend's
    /// call intrinsics can reuse it — a target whose interop layer wraps GCHandle must
    /// forward to the same lowering rather than restate it.</summary>
    internal string GCHVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppGCHandle*)({e.Expr}))" : e.Expr;

    /// <summary>The data address a pinned <paramref name="value"/> exposes via
    /// AddrOfPinnedObject. When the static C++ rep is known at the Alloc site it is
    /// captured directly: an array yields &amp;element[0]
    /// (= MemoryMarshal.GetArrayDataReference), a string the first char
    /// (= String.GetRawStringData). When the value is statically typed `object` / an
    /// interface / a base class the rep is NOT known, so the address is discovered from the
    /// RUNTIME type via dn2cpp_pinned_data_addr — a fixed `header + 1` would read an array's
    /// length field as data. The heap is non-moving, so the address is stable for the
    /// handle's lifetime.</summary>
    private static string GCHandleDataAddr(StackEntry value) => value.CppType switch
    {
        "Dn2CppArrayI4*" => $"(void*)(&((Dn2CppArrayI4*)({value.Expr}))->data[0])",
        "Dn2CppArrayRef*" => $"(void*)(&((Dn2CppArrayRef*)({value.Expr}))->data[0])",
        "Dn2CppArrayN*" => $"(void*)(&((Dn2CppArrayN*)({value.Expr}))->data[0])",
        "Dn2CppString*" => $"(void*)(((Dn2CppString*)({value.Expr}))->chars)",
        _ => $"dn2cpp_pinned_data_addr({Cast(value, "Dn2CppObject*")})",
    };

    /// <summary>The Dn2CppGCHandle a GCHandle.Alloc / new GCHandle(...) lowers to. Shared
    /// by TryEmitGCHandleIntrinsic, TranslateNewobj, and any backend call intrinsic that
    /// forwards a target's own GCHandle wrapper here, so the Alloc entry points cannot
    /// drift. <paramref name="handleTypeExpr"/> is the GCHandleType as an int32 C++
    /// expression (Normal = "2" for the type-less overload); the runtime uses it to pick
    /// strong vs weak-table storage.</summary>
    internal static string EmitGCHandleAlloc(StackEntry value, string handleTypeExpr) =>
        $"dn2cpp_gchandle_alloc({Cast(value, "Dn2CppObject*")}, {GCHandleDataAddr(value)}, {handleTypeExpr})";

    /// <summary>The runtime trap call a <c>System.ThrowHelper.Throw*</c> closure lowers to.
    /// The name selects the matching catchable managed exception so a typed <c>catch</c>
    /// resolves correctly; both the generic and non-generic ThrowHelper paths share this.
    /// More specific names must precede less specific ones (ArgumentNull /
    /// ArgumentOutOfRange before Argument).
    ///
    /// <para><b>The default is where a wrong type hides.</b> A fall-through is invisible
    /// exactly when the real exception type DERIVES from InvalidOperationException (as
    /// ObjectDisposedException does): everything catching the base keeps working, and only
    /// the precise <c>catch</c> — the one case that matters — silently fails to match. A
    /// helper whose exception type is not a subtype of InvalidOperationException belongs in
    /// an arm of its own, not in the default.</para></summary>
    private static string ThrowHelperTrap(string name) =>
        name.Contains("IndexOutOfRange") ? "dn2cpp_throw_index_out_of_range();"
        : name.Contains("ArgumentOutOfRange") ? "dn2cpp_throw_argument_out_of_range();"
        : name.Contains("ArgumentNull") ? "dn2cpp_throw_argument_null();"
        : name.Contains("Argument") ? "dn2cpp_throw_argument();"
        : name.Contains("KeyNotFound") ? "dn2cpp_throw_key_not_found();"
        : name.Contains("ObjectDisposed") ? "dn2cpp_throw_object_disposed();"
        : name.Contains("PlatformNotSupported") ? $"dn2cpp_throw_platform_not_supported(\"{name}\");"
        : name.Contains("NotSupported") ? "dn2cpp_throw_not_supported();"
        : "dn2cpp_throw_invalid_operation();";

    /// <summary>The argument-family trap of <see cref="ThrowHelperTrap"/> naming
    /// <paramref name="paramName"/>, over the type's default sentence; null for a name that
    /// method maps outside the family. Same arm order as that method.</summary>
    private static string? ThrowHelperNamedTrap(string name, string paramName) =>
        name.Contains("IndexOutOfRange") ? null
        : name.Contains("ArgumentOutOfRange")
            ? $"dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ARGUMENT_OUT_OF_RANGE, \"{CppLiteralBody(paramName)}\");"
        : name.Contains("ArgumentNull") ? $"dn2cpp_throw_argument_null_param(\"{CppLiteralBody(paramName)}\");"
        : name.Contains("Argument")
            ? $"dn2cpp_throw_argument_param(DN2CPP_SR_ARGUMENT, \"{CppLiteralBody(paramName)}\");"
        : null;

    /// <summary>The runtime type-info handle the same name selects, for the message-carrying
    /// trap. Kept beside <see cref="ThrowHelperTrap"/> and in the same order for the reason
    /// stated there — a name that lands on the wrong arm here lands on the wrong catch.</summary>
    private static string ThrowHelperTypeInfo(string name) =>
        name.Contains("IndexOutOfRange") ? "dn2cpp_index_out_of_range_exception_type"
        : name.Contains("ArgumentOutOfRange") ? "dn2cpp_argument_out_of_range_exception_type"
        : name.Contains("ArgumentNull") ? "dn2cpp_argument_null_exception_type"
        : name.Contains("Argument") ? "dn2cpp_argument_exception_type"
        : name.Contains("KeyNotFound") ? "dn2cpp_key_not_found_exception_type"
        : name.Contains("ObjectDisposed") ? "dn2cpp_object_disposed_exception_type"
        : name.Contains("PlatformNotSupported") ? "dn2cpp_platform_not_supported_exception_type"
        : name.Contains("NotSupported") ? "dn2cpp_not_supported_exception_type"
        : "dn2cpp_invalid_operation_exception_type";

    /// <summary>Lowers a <c>System.ThrowHelper.Throw*</c> SINK, recovering the message real
    /// .NET raises when the call site states it. Most of the family names its resource in
    /// the ARGUMENTS — <c>ThrowInvalidOperationException(ExceptionResource
    /// .InvalidOperation_EmptyStack)</c> — so the constant is on our own evaluation stack
    /// here, and the enum member's NAME is the SR key, resolved against the ThrowHelper
    /// copy's own module (the type is a per-assembly polyfill, and so is its SR). A sibling
    /// <c>ExceptionArgument</c> operand is the paramName: the runtime stores it as
    /// ParamName, which ArgumentException.Message appends. The other half bakes its
    /// resource into its own body, which
    /// <see cref="ThrowHelperResources"/> reads off the metadata. A sink that passes only the
    /// argument (<c>ThrowArgumentNullException(ExceptionArgument.array)</c>) raises the
    /// type's default message with the paramName appended. Otherwise an unrecovered resource
    /// keeps the bare trap, whose message is the exception type's real .NET default. An
    /// Exception operand is the inner exception the sink's constructor receives.</summary>
    private void EmitThrowHelperSink(string name, MethodSignature<TypeDesc> sig)
    {
        if (name == "ArgumentOutOfRangeException_Enum_Value" && sig.ParameterTypes.Length == 0)
        {
            Emit("dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ENUM_OUT_OF_RANGE, \"value\");");
            return;
        }
        if (name == "ThrowFormatIndexOutOfRange" && sig.ParameterTypes.Length == 0)
        {
            Emit("dn2cpp_throw_sr0(&dn2cpp_format_exception_type, DN2CPP_SR_FORMAT_INDEX_OUT_OF_RANGE);");
            return;
        }
        int n = sig.ParameterTypes.Length;
        var popped = new StackEntry[n];
        for (int i = n - 1; i >= 0; i--)
            popped[i] = Pop();
        // Its sentence formats the comparer, which only the run time holds.
        if (name == "ThrowArgumentException_BadComparer" && n == 1)
        {
            Emit($"dn2cpp_throw_bad_comparer({Cast(popped[0], "Dn2CppObject*")});");
            return;
        }
        string? inner = null;
        for (int i = 0; i < n && inner is null; i++)
            if (IsExceptionType(sig.ParameterTypes[i]))
                inner = Cast(popped[i], "Dn2CppObject*");
        var (resSrc, argSrc, argumentOnly, directKey) = ThrowHelperResources.Sources(Module, name, n);
        string? key = ValueOf(resSrc, popped) is { } rv
            ? ThrowHelperResources.ResourceKey(Module, rv) : directKey;
        string? text = key is null ? null : Comp.SrResourceText(Module, key);
        if (inner is not null)
        {
            string msg = text is null ? "nullptr" : $"\"{CppLiteralBody(text)}\"";
            Emit($"dn2cpp_throw_of_msg_inner(&{ThrowHelperTypeInfo(name)}, {msg}, {inner});");
            return;
        }
        // An exception built from the paramName alone carries its type's default message,
        // which CoreLib's constructor supplies whichever assembly's ThrowHelper raised it.
        string? defaultKey = (argumentOnly, ThrowHelperTypeInfo(name)) switch
        {
            ("System.ArgumentNullException", "dn2cpp_argument_null_exception_type") => "ArgumentNull_Generic",
            ("System.ArgumentOutOfRangeException", "dn2cpp_argument_out_of_range_exception_type")
                => "Arg_ArgumentOutOfRangeException",
            _ => null,
        };
        if (text is null && defaultKey is not null)
            text = Comp.CoreLibSrText(defaultKey);
        if (text is null)
        {
            // The type's default sentence still names the parameter the call site states.
            string? named = ValueOf(argSrc, popped) is { } nv
                && ThrowHelperResources.ArgumentName(Module, nv) is { } np
                ? ThrowHelperNamedTrap(name, np) : null;
            Emit(named ?? ThrowHelperTrap(name));
            return;
        }
        string ti = ThrowHelperTypeInfo(name);
        if (ValueOf(argSrc, popped) is { } av
            && ThrowHelperResources.ArgumentName(Module, av) is { } paramName)
        {
            // An argument exception names the parameter as its constructor would: the
            // runtime stores it in ParamName, and the Message override appends it.
            if (ti is "dn2cpp_argument_exception_type" or "dn2cpp_argument_null_exception_type"
                or "dn2cpp_argument_out_of_range_exception_type")
            {
                Emit($"dn2cpp_throw_argument_text(&{ti}, \"{CppLiteralBody(text)}\", \"{CppLiteralBody(paramName)}\");");
                return;
            }
            if ((Comp.CoreLibSrText("Arg_ParamName_Name") ?? Comp.SrResourceText(Module, "Arg_ParamName_Name")) is { } tail)
                text += " " + tail.Replace("{0}", paramName);
        }
        else if (name == "ThrowArgumentOutOfRangeException" && argSrc is { IsConst: false, ArgIndex: 0 }
            && sig.ParameterTypes is [{ Class.FullName: "System.ExceptionArgument" }, { Class.FullName: "System.ExceptionResource" }])
        {
            // A range check can select its parameter at a branch join.
            _literals.ExceptionArgumentModules.Add(Module);
            string lookup = ThrowHelperResources.ArgumentLookup(Module);
            Emit($"dn2cpp_throw_argument_text(&{ti}, \"{CppLiteralBody(text)}\", {lookup}({popped[0].Expr}));");
            return;
        }
        Emit($"dn2cpp_throw_of_msg(&{ti}, \"{CppLiteralBody(text)}\");");
    }

    /// <summary>Whether a sink parameter is an exception, which its sink wraps as the
    /// inner exception.</summary>
    private static bool IsExceptionType(TypeDesc t)
    {
        for (var c = t.Kind == TypeKind.Class ? t.Class : null; c is not null; c = c.BaseClass)
            if (c.FullName == "System.Exception")
                return true;
        return false;
    }

    /// <summary>The int a source names: its own constant, or the constant the call site
    /// pushed for the sink's argument it points at (null when that operand was not one).</summary>
    private int? ValueOf(ThrowHelperResources.Source? s, StackEntry[] popped) => s switch
    {
        { IsConst: true } c => c.Value,
        { ArgIndex: var i } when i >= 0 && i < popped.Length => ConstIntOf(popped[i]),
        _ => null,
    };

    /// <summary>Body of a C++ narrow string literal (resource text carries quotes and,
    /// rarely, newlines).</summary>
    private static string CppLiteralBody(string s) => s
        .Replace("\\", "\\\\").Replace("\"", "\\\"")
        .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    /// <summary>System.Runtime.InteropServices.GCHandle. Non-moving heap => Normal/Pinned
    /// pinning is identity. The Dn2CppGCHandle struct is one pointer to a shared,
    /// uncollectable-but-scanned cell (the equivalent of real .NET's handle-table slot):
    /// the cell roots a Normal/Pinned target even when only a native-side ToIntPtr value
    /// survives, Free clears the cell so it propagates to every copy, and ToIntPtr returns
    /// the stable cell address. Weak/WeakTrackResurrection delegate to the low-level weak
    /// table (dn2cpp_gchandle_internal_*) so a weak handle is really weak. Like real .NET,
    /// AddrOfPinnedObject throws on a non-Pinned handle and FromIntPtr(0) throws; the .ctor
    /// newobj form is handled in TranslateNewobj. Unmodeled members raise
    /// NotSupportedException (no silent carve-out).</summary>
    private bool TryEmitGCHandleIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        switch (name)
        {
            // Alloc(object value [, GCHandleType type]) — static factory returning a
            // GCHandle by value. Forward the GCHandleType so the runtime picks strong
            // (Normal/Pinned) vs weak-table (Weak/WeakTrackResurrection) storage; the
            // 1-arg overload is Alloc(value, Normal) = 2.
            case "Alloc" when ps.Length is 1 or 2:
            {
                var handleType = ps.Length == 2 ? $"(int32_t)({Pop().Expr})" : "2";
                var value = Pop();
                Push(StackKind.Struct, "Dn2CppGCHandle", EmitGCHandleAlloc(value, handleType));
                return true;
            }
            // get_Target / Free / AddrOfPinnedObject / get_IsAllocated — instance members.
            case "get_Target":
            {
                var r = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_gchandle_target({GCHVal(r)})");
                return true;
            }
            case "set_Target":
            {
                // Writes the shared cell, so the new target is visible through every
                // copy of the handle; on a Pinned handle the runtime re-pins (the data
                // address is rediscovered from the new referent's runtime type).
                var value = Pop();
                var r = Pop();
                Emit($"dn2cpp_gchandle_set_target({GCHVal(r)}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            case "AddrOfPinnedObject":
            {
                var r = Pop();
                Push(StackKind.I8, "intptr_t", $"(intptr_t)dn2cpp_gchandle_addr({GCHVal(r)})");
                return true;
            }
            case "Free" or "Dispose":
            {
                var r = Pop();
                // A local/field receiver arrives by address (ldloca/ldflda) — free
                // through the pointer so the write-back (cell -> null) sticks and a
                // second Free through THIS copy throws; an rvalue receiver has no
                // storage to zero, but the shared cell is still cleared either way,
                // which is what invalidates every other copy.
                Emit(r.Kind == StackKind.Ptr
                    ? $"dn2cpp_gchandle_free((Dn2CppGCHandle*)({r.Expr}));"
                    : $"dn2cpp_gchandle_free_value({r.Expr});");
                return true;
            }
            case "get_IsAllocated":
            {
                var r = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_gchandle_is_allocated({GCHVal(r)})");
                return true;
            }
            // GetHashCode: hashes the handle's IntPtr — here the shared cell's address
            // (dn2cpp_gchandle_to_intptr; 0 for a zeroed handle) — folded 64->32 as
            // low ^ high like IntPtr.GetHashCode, so two copies of one handle hash equally
            // and default(GCHandle) hashes to 0.
            case "GetHashCode" when ps.Length == 0:
            {
                var r = Pop();
                string h = NewTemp("uint64_t");
                Emit($"{h} = (uint64_t)dn2cpp_gchandle_to_intptr({GCHVal(r)});");
                Push(StackKind.I4, "int32_t", $"(int32_t)(({h}) ^ (({h}) >> 32))");
                return true;
            }
            // ToIntPtr/FromIntPtr (and the equivalent explicit cast operators) — an
            // opaque IntPtr the handle can round-trip through. to_intptr returns the
            // shared cell's address (stable across calls and collections, and the
            // uncollectable cell roots the target even when only this integer
            // survives); from_intptr wraps it back (0 throws, like real .NET).
            case "ToIntPtr" when ps.Length == 1:
            {
                var r = Pop();
                Push(StackKind.I8, "intptr_t", $"dn2cpp_gchandle_to_intptr({GCHVal(r)})");
                return true;
            }
            case "FromIntPtr" when ps.Length == 1:
            {
                var v = Pop();
                Push(StackKind.Struct, "Dn2CppGCHandle",
                    $"dn2cpp_gchandle_from_intptr((intptr_t)({v.Expr}))");
                return true;
            }
            // (IntPtr)handle / (GCHandle)ptr — disambiguated by direction: a GCHandle
            // return type is the IntPtr->GCHandle operator (FromIntPtr), else it is the
            // GCHandle->IntPtr operator (ToIntPtr).
            case "op_Explicit" when ps.Length == 1 && IsGCHandle(sig.ReturnType):
            {
                var v = Pop();
                Push(StackKind.Struct, "Dn2CppGCHandle",
                    $"dn2cpp_gchandle_from_intptr((intptr_t)({v.Expr}))");
                return true;
            }
            case "op_Explicit" when ps.Length == 1 && IsGCHandle(ps[0]):
            {
                var r = Pop();
                Push(StackKind.I8, "intptr_t", $"dn2cpp_gchandle_to_intptr({GCHVal(r)})");
                return true;
            }
            // Raw handle tokens are shared by WeakReference, WeakGCHandle<T> and
            // PinnedGCHandle<T>. Nobody frees the token of a WeakReference: .NET's
            // collector does that itself.
            case "InternalAlloc" when ps.Length == 2:
            {
                var handleType = Pop();
                var value = Pop();
                string alloc = Comp.GenericDefFullName(Method.DeclaringClass) == "System.WeakReference"
                    ? "dn2cpp_weakslot_alloc" : "dn2cpp_gchandle_internal_alloc";
                Push(StackKind.I8, "intptr_t",
                    $"{alloc}((Dn2CppObject*)({value.Expr}), (int32_t)({handleType.Expr}))");
                return true;
            }
            case "InternalGet":
            {
                var h = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_gchandle_internal_get((intptr_t)({h.Expr}))");
                return true;
            }
            case "InternalSet":
            {
                var value = Pop();
                var h = Pop();
                Emit($"dn2cpp_gchandle_internal_set((intptr_t)({h.Expr}), (Dn2CppObject*)({value.Expr}));");
                return true;
            }
            case "InternalFree":
            {
                var h = Pop();
                Emit($"dn2cpp_gchandle_internal_free((intptr_t)({h.Expr}));");
                return true;
            }
            case "InternalCompareExchange":
            {
                var oldValue = Pop();
                var value = Pop();
                var h = Pop();
                Push(StackKind.Ref, "Dn2CppObject*",
                    $"dn2cpp_gchandle_internal_compare_exchange((intptr_t)({h.Expr}), "
                    + $"(Dn2CppObject*)({value.Expr}), (Dn2CppObject*)({oldValue.Expr}))");
                return true;
            }
        }
        throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: GCHandle::{name} "
            + "is not modeled (supported: Alloc/Free/AddrOfPinnedObject/Target get+set/"
            + "IsAllocated/GetHashCode/ToIntPtr/FromIntPtr/op_Explicit)");
    }

    /// <summary>A DependentHandle value/pointer operand as a struct rvalue (deref a
    /// managed pointer from <c>ldloca</c>/<c>ldflda</c> — ConditionalWeakTable calls
    /// every member on the <c>depHnd</c> field's address; pass a struct value
    /// through).</summary>
    private string DHVal(StackEntry e) =>
        e.Kind == StackKind.Ptr ? $"(*(Dn2CppDependentHandle*)({e.Expr}))" : e.Expr;

    /// <summary>System.Runtime.DependentHandle — the ephemeron primitive behind
    /// ConditionalWeakTable, whose real members are InternalCalls over the CLR handle table.
    /// Lowered to the Dn2CppDependentHandle cell model: the target is a real Boehm weak link
    /// (dn2cpp_gchandle_internal_*), the dependent a strong reference conditioned on the
    /// target still being alive at read time (CoreIntrinsics states the
    /// ephemeron-approximation bound). Only the surface ConditionalWeakTable drives is
    /// modeled; the .ctor newobj form is in TranslateNewobj, and an unmodeled member throws
    /// (no silent carve-out).</summary>
    private bool TryEmitDependentHandleIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        switch (name)
        {
            case "get_IsAllocated" when ps.Length == 0:
            {
                var r = Pop();
                Push(StackKind.I4, "int32_t", $"dn2cpp_dependenthandle_is_allocated({DHVal(r)})");
                return true;
            }
            // object? UnsafeGetTarget() — null once the target was collected or
            // UnsafeSetTargetToNull ran (the free-entry probe in CWT's resize scan).
            case "UnsafeGetTarget" when ps.Length == 0:
            {
                var r = Pop();
                Push(StackKind.Ref, "Dn2CppObject*", $"dn2cpp_dependenthandle_target({DHVal(r)})");
                return true;
            }
            // object? UnsafeGetTargetAndDependent(out object? dependent) — the
            // TryGetValue read: both halves in one shot, the dependent handed out
            // only while the target is still alive.
            case "UnsafeGetTargetAndDependent" when ps is [{ Kind: TypeKind.ByRef }]:
            {
                var dep = Pop(); // out object? dependent
                var r = Pop();
                string t = NewTemp("Dn2CppObject*");
                Emit($"{t} = dn2cpp_dependenthandle_target_and_dependent({DHVal(r)}, (Dn2CppObject**)({dep.Expr}));");
                Push(StackKind.Ref, "Dn2CppObject*", t);
                return true;
            }
            // void UnsafeSetTargetToNull() — CWT's Remove: retire the entry without
            // freeing the cell (the container's resize/finalizer disposes it later).
            case "UnsafeSetTargetToNull" when ps.Length == 0:
            {
                var r = Pop();
                Emit($"dn2cpp_dependenthandle_set_target_null({DHVal(r)});");
                return true;
            }
            // void UnsafeSetDependent(object? dependent) — CWT's AddOrUpdate on an
            // existing key.
            case "UnsafeSetDependent" when ps.Length == 1:
            {
                var value = Pop();
                var r = Pop();
                Emit($"dn2cpp_dependenthandle_set_dependent({DHVal(r)}, {Cast(value, "Dn2CppObject*")});");
                return true;
            }
            case "Dispose" when ps.Length == 0:
            {
                var r = Pop();
                // A field/local receiver arrives by address (ldflda/ldloca) — free
                // through the pointer so the write-back (_handle -> 0) sticks; an
                // rvalue receiver has no storage to zero, but the cell is still
                // retired either way.
                Emit(r.Kind == StackKind.Ptr
                    ? $"dn2cpp_dependenthandle_free((Dn2CppDependentHandle*)({r.Expr}));"
                    : $"dn2cpp_dependenthandle_free_value({r.Expr});");
                return true;
            }
        }
        throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: DependentHandle::{name} "
            + "is not modeled (supported: IsAllocated/UnsafeGetTarget/"
            + "UnsafeGetTargetAndDependent/UnsafeSetTargetToNull/UnsafeSetDependent/Dispose)");
    }

    // Intrinsic calls bypass managed call emission, so guard the reference receiver here.
    private string MmfVal(StackEntry e) => $"((Dn2CppMappedFile*)dn2cpp_null_check({Cast(e, "Dn2CppMappedFile*")}))";
    // View handles can arrive by value or through a managed pointer.
    private string MmvRef(StackEntry e) => $"((Dn2CppMappedViewObject*)dn2cpp_null_check({Cast(e, "Dn2CppMappedViewObject*")}))";
    private string MmvVal(StackEntry e) => $"dn2cpp_mmap_view_data({MmvRef(e)}, true)";

    // An accessor call's receiver and position, spilled in IL order; the receiver is
    // null-checked where the call uses it, after every argument.
    private (string View, string Position) MmvSpill(StackEntry view, StackEntry position)
    {
        string vt = NewTemp("Dn2CppMappedViewObject*");
        Emit($"{vt} = {Cast(view, "Dn2CppMappedViewObject*")};");
        string pt = NewTemp("int64_t");
        Emit($"{pt} = {Cast(position, "int64_t")};");
        return ($"((Dn2CppMappedViewObject*)dn2cpp_null_check({vt}))", pt);
    }

    /// <summary>The packed C++ storage type a MemoryMappedViewAccessor named primitive
    /// reader (ReadInt32/ReadByte/…) loads from, keyed on the type suffix, or null when the
    /// suffix is not a modeled primitive (ReadDecimal and the generic Read/ReadArray fall
    /// through — Decimal is a carve-out; the generics are MethodSpecs handled elsewhere). The
    /// non-generic writes are one overloaded Write distinguished by the value param's type.</summary>
    private static string? MmapPrimStorage(string suffix) => suffix switch
    {
        "Byte" => "uint8_t",
        "SByte" => "int8_t",
        "Boolean" => "uint8_t",
        "Int16" => "int16_t",
        "UInt16" => "uint16_t",
        "Char" => "char16_t",
        "Int32" => "int32_t",
        "UInt32" => "uint32_t",
        "Int64" => "int64_t",
        "UInt64" => "uint64_t",
        "Single" => "float",
        "Double" => "double",
        _ => null,
    };

    /// <summary>System.IO.MemoryMappedFiles file-backed map subset (POSIX mmap).
    /// Files and views have managed reference identity; SafeBuffer uses real BCL IL.
    /// The view's Read*/Write* primitive accessors are typed loads/stores over the
    /// mapped bytes behind .NET's position checks. The generic Read/Write/ReadArray/WriteArray&lt;T&gt;
    /// forms are handled in TranslateGenericIntrinsic. Unmodeled members (named maps,
    /// CreateViewStream, ReadDecimal, the CreateNew/Truncate file modes, …) raise
    /// NotSupportedException.</summary>
    private bool TryEmitMemoryMappedFileIntrinsic(string declType, string name, MethodSignature<TypeDesc> sig)
    {
        var ps = sig.ParameterTypes;
        switch (declType)
        {
            case "System.IO.MemoryMappedFiles.MemoryMappedFile":
                switch (name)
                {
                    case "CreateFromFile" when ps.Length == 6
                        && ps[0] is { Kind: TypeKind.Class, Class.FullName:
                            "System.IO.FileStream" or "Microsoft.Win32.SafeHandles.SafeFileHandle" }:
                        return TryEmitMemoryMappedHandleFactory(ps[0]);
                    // CreateFromFile(path, mode): the default access is ReadWrite (0),
                    // capacity 0 (= file size), no named map.
                    case "CreateFromFile" when ps.Length == 2:
                    {
                        var mode = Pop();
                        var path = Pop();
                        _c.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedFile");
                        Push(StackKind.Ref, "Dn2CppMappedFile*",
                            $"dn2cpp_mmap_create_from_file({Cast(path, "Dn2CppString*")}, nullptr, {mode.Expr}, 0, 0)");
                        return true;
                    }
                    // CreateFromFile(path, mode, mapName, capacity, access): a non-null
                    // mapName throws NotSupportedException in the runtime (named maps carve-out).
                    case "CreateFromFile" when ps.Length == 5:
                    {
                        var access = Pop();
                        var capacity = Pop();
                        var mapName = Pop();
                        var mode = Pop();
                        var path = Pop();
                        _c.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedFile");
                        Push(StackKind.Ref, "Dn2CppMappedFile*",
                            $"dn2cpp_mmap_create_from_file({Cast(path, "Dn2CppString*")}, "
                            + $"{Cast(mapName, "Dn2CppString*")}, {mode.Expr}, {access.Expr}, {Cast(capacity, "int64_t")})");
                        return true;
                    }
                    // Overloads without an access argument request ReadWrite.
                    case "CreateViewAccessor" when ps.Length == 0:
                    {
                        var file = Pop();
                        string ft = NewTemp("Dn2CppMappedFile*");
                        Emit($"{ft} = {MmfVal(file)};");
                        Comp.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedViewAccessor");
                        EmitMappedViewFactory(
                            $"dn2cpp_mmap_view_object_new(dn2cpp_mmap_create_view({ft}, 0, 0, 0))");
                        return true;
                    }
                    case "CreateViewAccessor" when ps.Length == 2: // (offset, size)
                    {
                        var size = Pop();
                        var offset = Pop();
                        var file = Pop();
                        string ft = NewTemp("Dn2CppMappedFile*");
                        Emit($"{ft} = {MmfVal(file)};");
                        Comp.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedViewAccessor");
                        EmitMappedViewFactory(
                            $"dn2cpp_mmap_view_object_new(dn2cpp_mmap_create_view({ft}, {Cast(offset, "int64_t")}, {Cast(size, "int64_t")}, 0))");
                        return true;
                    }
                    case "CreateViewAccessor" when ps.Length == 3: // (offset, size, access)
                    {
                        var access = Pop();
                        var size = Pop();
                        var offset = Pop();
                        var file = Pop();
                        Comp.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedViewAccessor");
                        EmitMappedViewFactory(
                            $"dn2cpp_mmap_view_object_new(dn2cpp_mmap_create_view({MmfVal(file)}, {Cast(offset, "int64_t")}, {Cast(size, "int64_t")}, {access.Expr}))");
                        return true;
                    }
                    case "Dispose" when ps.Length == 0:
                    {
                        var file = Pop();
                        Emit($"dn2cpp_mmap_file_dispose({MmfVal(file)});");
                        return true;
                    }
                }
                break;

            // The view's typed accessors (Read*/Write*/Capacity/Dispose) are declared on
            // the UnmanagedMemoryAccessor base; Flush/SafeMemoryMappedViewHandle on the
            // MemoryMappedViewAccessor itself. Both carry the same view object.
            case "System.IO.MemoryMappedFiles.MemoryMappedViewAccessor":
            case "System.IO.UnmanagedMemoryAccessor":
                switch (name)
                {
                    case "get_Capacity" when ps.Length == 0:
                    {
                        var view = Pop();
                        Push(StackKind.I8, "int64_t", $"({MmvRef(view)}->view).capacity");
                        return true;
                    }
                    case "get_PointerOffset" when ps.Length == 0:
                    {
                        var view = Pop();
                        string vt = NewTemp("Dn2CppMappedView");
                        Emit($"{vt} = {MmvRef(view)}->view;");
                        Push(StackKind.I8, "int64_t", $"(int64_t)({vt}.addr - {vt}.mapBase)");
                        return true;
                    }
                    case "Flush" when ps.Length == 0:
                    {
                        var view = Pop();
                        Emit($"dn2cpp_mmap_view_flush({MmvVal(view)});");
                        return true;
                    }
                    case "Dispose" when ps.Length == 0:
                    {
                        var view = Pop();
                        Emit($"dn2cpp_mmap_view_object_dispose({MmvRef(view)});");
                        return true;
                    }
                    case "get_SafeMemoryMappedViewHandle" when ps.Length == 0:
                    {
                        var view = Pop();
                        PushEntry(EmitMappedViewSafeHandle(view));
                        return true;
                    }
                }
                // Read<suffix>(long position) — a checked typed load over the mapped bytes.
                if (name.StartsWith("Read", StringComparison.Ordinal)
                    && MmapPrimStorage(name.Substring(4)) is { } rst && ps.Length == 1)
                {
                    var pos = Pop();
                    var (vt, pt) = MmvSpill(Pop(), pos);
                    string vbase = NewTemp("uint8_t*");
                    Emit($"{vbase} = dn2cpp_mmap_view_at({vt}, {pt}, (int32_t)sizeof({rst}), false, false);");
                    var (kind, type, load) = name.Substring(4) == "Boolean"
                        ? (StackKind.I4, "int32_t", $"((*(uint8_t*){vbase}) != 0 ? 1 : 0)")
                        : rst is "int64_t" or "uint64_t"
                            ? (StackKind.I8, "int64_t", $"(int64_t)(*({rst}*){vbase})")
                            : rst is "float" or "double"
                                ? (StackKind.R8, rst, $"*({rst}*){vbase}")
                                : (StackKind.I4, "int32_t", $"(int32_t)(*({rst}*){vbase})");
                    string value = NewTemp(type);
                    Emit($"{value} = {load};");
                    Push(kind, type, value);
                    return true;
                }
                // Write(long position, <prim> value) — an inline typed store. The non-generic
                // writes are a single overloaded `Write` distinguished by the value param's
                // primitive type (the generic Write<T>(long, ref T) form is a MethodSpec
                // handled in TranslateGenericIntrinsic).
                if (name == "Write" && ps is [{ Kind: TypeKind.Primitive }, { Kind: TypeKind.Primitive } vp])
                {
                    string wst = CppTypes.StorageOf(vp);
                    var value = Pop();
                    var pos = Pop();
                    var (vt, pt) = MmvSpill(Pop(), pos);
                    string rhs = NewTemp(wst);
                    Emit(vp.Primitive == PrimitiveTypeCode.Boolean
                        ? $"{rhs} = (uint8_t)(({value.Expr}) != 0 ? 1 : 0);"
                        : $"{rhs} = ({wst})({value.Expr});");
                    Emit($"*({wst}*)dn2cpp_mmap_view_at({vt}, {pt}, (int32_t)sizeof({wst}), true, false) = {rhs};");
                    return true;
                }
                break;

        }
        throw new NotSupportedException(
            $"{Method.DeclaringClass.FullName}.{Method.Name}: {declType}::{name} "
            + "is not modeled (file-backed MemoryMappedFile subset: CreateFromFile/CreateViewAccessor/"
            + "Read*/Write*/Capacity/Flush/Dispose + AcquirePointer/ReleasePointer/ByteLength/DangerousGetHandle; "
            + "named maps / CreateViewStream / CreateNew are carve-outs)");
    }

    private void EmitMappedViewFactory(string expression)
    {
        string result = NewTemp("Dn2CppMappedViewObject*");
        Emit($"{result} = {expression};");
        var view = new StackEntry(result, StackKind.Ref, "Dn2CppMappedViewObject*");
        EmitMappedViewSafeHandle(view);
        PushEntry(view);
    }

    private StackEntry EmitMappedViewSafeHandle(StackEntry view)
    {
        var ctor = Comp.ReachManagedMethod("Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle", ".ctor",
            static ps => ps.Length == 0, allocates: true)
            ?? throw new InvalidOperationException("SafeMemoryMappedViewHandle constructor is unavailable");
        var initialize = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeBuffer", "Initialize",
            static ps => ps is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.UInt64 }])
            ?? throw new InvalidOperationException("SafeBuffer::Initialize is unavailable");
        var setHandle = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "SetHandle",
            static ps => ps.Length == 1)
            ?? throw new InvalidOperationException("SafeHandle::SetHandle is unavailable");
        var dispose = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "Dispose",
            static ps => ps.Length == 0)
            ?? throw new InvalidOperationException("SafeHandle::Dispose is unavailable");
        var isClosed = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "get_IsClosed",
            static ps => ps.Length == 0)
            ?? throw new InvalidOperationException("SafeHandle::IsClosed is unavailable");
        var cls = ctor.DeclaringClass;
        string owner = NewTemp("Dn2CppMappedViewObject*");
        string handle = NewTemp(cls.CppStructName + "*");
        Emit($"{owner} = {MmvRef(view)};");
        Emit("{");
        Emit($"Dn2CppMonitorGuard guard({owner}->sync);");
        Emit($"{handle} = ({cls.CppStructName}*){owner}->safeHandle;");
        Emit($"if ({handle} == nullptr) {{");
        Emit($"{handle} = ({cls.CppStructName}*)dn2cpp_alloc(sizeof({cls.CppStructName}));");
        Emit($"{handle}->type = &{cls.CppTypeInfoName};");
        if (Compilation.EffectiveFinalize(cls) is { } fin && Comp.Reachable.Contains(fin))
            Emit($"dn2cpp_register_finalizer((Dn2CppObject*){handle});");
        Emit($"{DirectCall(ctor, new List<string> { handle })};");
        Emit($"{DirectCall(initialize, new List<string> { "(" + initialize.DeclaringClass.CppStructName + "*)" + handle,
            "(uint64_t)(" + owner + "->view.capacity + (" + owner + "->view.addr - " + owner + "->view.mapBase))" })};");
        // Transfer the mapping only after the finalizable SafeBuffer is initialized.
        Emit($"{DirectCall(setHandle, new List<string> { "(" + setHandle.DeclaringClass.CppStructName + "*)" + handle,
            "(intptr_t)" + owner + "->view.mapBase" })};");
        Emit($"dn2cpp_gc_store_ref(&{owner}->safeHandle, (Dn2CppObject*){handle});");
        Emit($"{owner}->disposeHandle = +[](Dn2CppObject* source) {{ {DirectCall(dispose,
            new List<string> { "(" + dispose.DeclaringClass.CppStructName + "*)source" })}; }};");
        Emit($"{owner}->isHandleClosed = +[](Dn2CppObject* source) {{ return {DirectCall(isClosed,
            new List<string> { "(" + isClosed.DeclaringClass.CppStructName + "*)source" })} != 0; }};");
        Emit("}");
        Emit("}");
        return new StackEntry(handle, StackKind.Ref, cls.CppStructName + "*", StaticType: TypeDesc.MakeClass(cls));
    }

    private bool TryEmitMemoryMappedHandleFactory(TypeDesc sourceType)
    {
        bool streamSource = sourceType.Class!.FullName == "System.IO.FileStream";
        var addRef = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "DangerousAddRef",
            static ps => ps.Length == 1);
        var release = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "DangerousRelease",
            static ps => ps.Length == 0);
        var getHandle = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "DangerousGetHandle",
            static ps => ps.Length == 0);
        var dispose = Comp.ReachManagedMethod("System.Runtime.InteropServices.SafeHandle", "Dispose",
            static ps => ps.Length == 0);
        if (addRef is null || release is null || getHandle is null || dispose is null)
            return false;
        var leaveOpen = Pop();
        var inheritability = Pop();
        var access = Pop();
        var capacity = Pop();
        var mapName = Pop();
        var source = Pop();
        string sourceName = streamSource ? "fileStream" : "fileHandle";
        string named = NewTemp("Dn2CppString*");
        Emit($"{named} = {Cast(mapName, "Dn2CppString*")};");
        Emit($"dn2cpp_mmap_validate_create({Cast(source, "Dn2CppObject*")}, \"{sourceName}\", "
            + $"{named}, {Cast(capacity, "int64_t")}, {access.Expr});");
        StackEntry handle = source;
        string validationLength = streamSource ? NewTemp("int64_t") : "0";
        if (streamSource)
        {
            // Flush and expose the real handle through virtual BCL methods; a path
            // reopen loses buffered writes and fails for renamed or handle-only files.
            foreach (string member in new[] { "get_Length", "Flush", "get_SafeFileHandle" })
            {
                var method = Comp.ReachManagedMethod("System.IO.FileStream", member,
                    static ps => ps.Length == 0, virtualDispatch: true)
                    ?? throw new InvalidOperationException($"FileStream::{member} is unavailable");
                Push(source.Kind, source.CppType, source.Expr);
                EmitManagedCall(method, isCallvirt: true);
                // Length rejects a closed stream; empty-file and inheritability checks
                // precede Flush, while the remaining capacity checks follow it.
                if (member == "get_Length")
                {
                    Emit($"{validationLength} = (int64_t)({Pop().Expr});");
                    Emit($"dn2cpp_mmap_validate_stream_prerequisites({validationLength}, "
                        + $"{Cast(capacity, "int64_t")}, {inheritability.Expr});");
                }
                else if (member == "get_SafeFileHandle")
                    handle = Pop();
            }
            Emit($"dn2cpp_mmap_validate_named_stream({named}, {validationLength}, "
                + $"{Cast(capacity, "int64_t")}, {access.Expr}, {inheritability.Expr});");
        }

        string safe = NewTemp(getHandle.DeclaringClass.CppStructName + "*");
        Emit($"{safe} = {Cast(handle, getHandle.DeclaringClass.CppStructName + "*")};");
        string added = NewTemp("uint8_t");
        Emit($"{added} = 0;");
        Emit(DirectCall(addRef, new List<string> { safe, "&" + added }) + ";");
        string result = NewTemp("Dn2CppMappedFile*");
        Emit("try {");
        Emit($"{result} = dn2cpp_mmap_create_from_handle((intptr_t){DirectCall(getHandle, new List<string> { safe })}, {named}, {access.Expr}, {Cast(capacity, "int64_t")}, {inheritability.Expr}, {validationLength}, {(streamSource ? 1 : 0)});");
        Emit("} catch (...) {");
        Emit($"if ({added}) {DirectCall(release, new List<string> { safe })};");
        Emit("throw;");
        Emit("}");
        Emit($"if ({added}) {DirectCall(release, new List<string> { safe })};");
        Emit($"dn2cpp_gc_store_ref(&{result}->sourceHandle, (Dn2CppObject*){safe});");
        Emit($"if (!{leaveOpen.Expr}) {result}->disposeSource = +[](Dn2CppObject* source) {{ {DirectCall(dispose, new List<string> { "(" + dispose.DeclaringClass.CppStructName + "*)source" })}; }};");
        Comp.NoteIntrinsicInterfaces("System.IO.MemoryMappedFiles.MemoryMappedFile");
        Push(StackKind.Ref, "Dn2CppMappedFile*", result);
        return true;
    }
}
