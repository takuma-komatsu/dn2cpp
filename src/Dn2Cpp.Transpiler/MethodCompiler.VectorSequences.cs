using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private bool TryEmitVectorSequences(string vecCpp, int widthBytes, TypeDesc elem, string name,
        MethodSignature<TypeDesc> sig, TypeDesc[]? methodArgs, MethodSpecificationHandle specification)
    {
        string? factory = name switch
        {
            "CreateSequence" => "create_sequence",
            "CreateAlternatingSequence" => "create_alternating_sequence",
            "CreateGeometricSequence" => "create_geometric_sequence",
            "CreateHarmonicSequence" => "create_harmonic_sequence",
            _ => null,
        };
        bool constant = name is "get_E" or "get_Pi" or "get_Tau" or "get_Epsilon" or "get_NaN"
            or "get_PositiveInfinity" or "get_NegativeInfinity" or "get_NegativeZero"
            or "get_NegativeOne" or "get_SignSequence";
        bool pair = name is "Zip" or "Unzip";
        if (factory is null && !constant && !pair && name is not ("Reverse"
            or "ZipLower" or "ZipUpper" or "UnzipEven" or "UnzipOdd"
            or "ConcatLowerLower" or "ConcatLowerUpper" or "ConcatUpperLower" or "ConcatUpperUpper"))
            return false;

        var target = specification.IsNil ? Method : Comp.ResolveMethodSpec(Module, specification, Method.Context);
        if (!CoreIntrinsics.IsVectorEstimateOwner(target.DeclaringClass)
            || target.DeclaringClass.IntrinsicCppName != vecCpp || target.Module != target.DeclaringClass.Module
            || target.Handle.IsNil || !target.IsStatic || target.Name != name)
            throw new NotSupportedException($"Vector {name} requires the corresponding CoreLib vector facade");

        var ps = sig.ParameterTypes;
        var vector = pair && ps.Length > 0 ? ps[0] : sig.ReturnType;
        bool SameElement(TypeDesc t) => CoreIntrinsics.IsVectorNumericElement(t) && t.Primitive == elem.Primitive;
        bool SameVector(TypeDesc t) => t is { Kind: TypeKind.Class, IsCanonPlaceholder: false } && t.Class == vector.Class;
        NotSupportedException InvalidShape() => new($"Vector {name} requires its exact closed numeric CoreLib signature");
        if (sig.Header.RawValue != 0x10 || sig.GenericParameterCount != 1 || sig.RequiredParameterCount != ps.Length
            || methodArgs is not [var argument] || !SameElement(argument)
            || !CoreIntrinsics.IsVectorValueType(vector) || VecCppName(vector) != vecCpp
            || VecElem(vector) is not { } lane || !SameElement(lane))
            throw InvalidShape();

        string et = VecLaneCpp(elem);
        string types = $"{et}, {widthBytes}";
        bool Result(string expr)
        {
            Push(StackKind.Struct, CppTypes.Of(sig.ReturnType), expr);
            Top = Top with { StaticType = sig.ReturnType };
            return true;
        }

        if (factory is not null)
        {
            if (ps is not [var first, var second] || !SameElement(first) || !SameElement(second))
                throw InvalidShape();
            string b = Cast(Pop(), et);
            string a = Cast(Pop(), et);
            return Result($"dn2cpp_vec_{factory}<{types}>({a}, {b})");
        }
        if (constant)
        {
            bool signed = name is "get_NegativeOne" or "get_SignSequence";
            if (ps.Length != 0 || elem.Primitive is not (PrimitiveTypeCode.Single or PrimitiveTypeCode.Double)
                && !(signed && elem.Primitive is PrimitiveTypeCode.SByte or PrimitiveTypeCode.Int16
                    or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.IntPtr))
                throw InvalidShape();
            if (name == "get_SignSequence")
                return Result($"dn2cpp_vec_create_alternating_sequence<{types}>(1, -1)");
            string value = name switch
            {
                "get_E" => CppTypes.FloatLiteral(double.E),
                "get_Pi" => CppTypes.FloatLiteral(double.Pi),
                "get_Tau" => CppTypes.FloatLiteral(double.Tau),
                "get_Epsilon" => $"std::numeric_limits<{et}>::denorm_min()",
                "get_PositiveInfinity" => $"std::numeric_limits<{et}>::infinity()",
                "get_NegativeInfinity" => $"-std::numeric_limits<{et}>::infinity()",
                "get_NegativeZero" => "-0.0",
                "get_NegativeOne" => "-1",
                // The sign of the CoreLib NaN constant is observable through AsInt32/64.
                "get_NaN" => et == "float" ? "dn2cpp_bits_r4(0xFFC00000u)" : "dn2cpp_bits_r8(UINT64_C(0xFFF8000000000000))",
                _ => throw new InvalidOperationException("Unknown vector constant"),
            };
            return Result($"dn2cpp_vec_create_broadcast<{types}>(({et}){value})");
        }
        if (name == "Reverse")
        {
            if (ps is not [var source] || !SameVector(source))
                throw InvalidShape();
            return Result($"dn2cpp_vec_reverse<{types}>({Cast(Pop(), vecCpp)})");
        }
        if (ps is not [var leftType, var rightType] || !SameVector(leftType) || !SameVector(rightType))
            throw InvalidShape();
        if (pair)
        {
            if (sig.ReturnType is not { Kind: TypeKind.Class, IsCanonPlaceholder: false,
                    Class: { IsValueType: true, GenericArity: 2 } tuple }
                || tuple.Module != vector.Class!.Module || Comp.GenericDefFullName(tuple) != "System.ValueTuple"
                || tuple.Context.TypeArgs is not [var first, var second] || !SameVector(first) || !SameVector(second))
                throw InvalidShape();
            Comp.EnsureCompleted(tuple);
            var item1 = tuple.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "Item1");
            var item2 = tuple.Fields.FirstOrDefault(f => !f.IsStatic && f.Name == "Item2");
            if (item1 is null || item2 is null || !SameVector(item1.Type) || !SameVector(item2.Type))
                throw InvalidShape();
            NoteBuiltStructLayout(sig.ReturnType);
            var b = Pop();
            var a = Pop();
            string x = NewTemp(vecCpp), y = NewTemp(vecCpp);
            Emit($"{x} = {Cast(a, vecCpp)};");
            Emit($"{y} = {Cast(b, vecCpp)};");
            string result = NewTemp(CppTypes.Of(sig.ReturnType));
            string operation = name == "Zip" ? "zip" : "unzip";
            Emit($"{result}.{item1.CppName} = dn2cpp_vec_{operation}<{types}, false>({x}, {y});");
            Emit($"{result}.{item2.CppName} = dn2cpp_vec_{operation}<{types}, true>({x}, {y});");
            return Result(result);
        }
        string helper = name switch
        {
            "ZipLower" => $"zip<{types}, false>",
            "ZipUpper" => $"zip<{types}, true>",
            "UnzipEven" => $"unzip<{types}, false>",
            "UnzipOdd" => $"unzip<{types}, true>",
            "ConcatLowerLower" => "concat<false, false>",
            "ConcatLowerUpper" => "concat<false, true>",
            "ConcatUpperLower" => "concat<true, false>",
            "ConcatUpperUpper" => "concat<true, true>",
            _ => throw new InvalidOperationException("Unknown vector rearrangement"),
        };
        string right = Cast(Pop(), vecCpp);
        string left = Cast(Pop(), vecCpp);
        return Result($"dn2cpp_vec_{helper}({left}, {right})");
    }
}
