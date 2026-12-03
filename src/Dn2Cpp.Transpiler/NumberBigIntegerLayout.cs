using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

// The CoreLib image records the host's word size in the scratch buffer, its
// power tables and its arithmetic. Select the narrow path in the C++ compiler.
internal sealed record NumberBigIntegerLayout(ClassInfo Number, ClassInfo Integer, ClassInfo Buffer)
{
    // CoreLib fits its longest binary mantissa and decimal digit sequence, plus two scratch blocks.
    private const int ValueBits = 1074 + 2552;
    internal const int Blocks32 = (ValueBits + 31) / 32 + 2;
    private const int Blocks64 = (ValueBits + 63) / 64 + 2;

    internal static NumberBigIntegerLayout? FromBuffer(ClassInfo buffer)
    {
        var module = buffer.Module;
        if (module.AssemblyName != "System.Private.CoreLib" || buffer.InlineArrayLength != Blocks64)
            return null;
        var reader = module.Reader;
        var bufferDef = reader.GetTypeDefinition(buffer.Handle);
        var integerHandle = bufferDef.GetDeclaringType();
        if (integerHandle.IsNil) return null;
        var integerDef = reader.GetTypeDefinition(integerHandle);
        var numberHandle = integerDef.GetDeclaringType();
        if (!reader.StringComparer.Equals(integerDef.Name, "BigInteger")
            || !BinaryIntegerEndianContract.IsNamedType(reader, numberHandle, "System", "Number"))
            return null;
        var fields = integerDef.GetFields().Where(IsInstance).ToArray();
        var elements = bufferDef.GetFields().Where(IsInstance).ToArray();
        if (fields.Length != 2 || elements.Length != 1
            || !IsNativeField(elements[0], "e0", SignatureTypeCode.UIntPtr)
            || !IsNativeField(fields[0], "_length", SignatureTypeCode.IntPtr))
            return null;
        var blocks = reader.GetFieldDefinition(fields[1]);
        var sig = reader.GetBlobReader(blocks.Signature);
        if (!reader.StringComparer.Equals(blocks.Name, "_blocks") || sig.RemainingBytes < 3 || sig.ReadByte() != 6 || sig.ReadByte() != 0x11
            || !sig.TryReadCompressedInteger(out int token) || token != SRME.GetRowNumber(buffer.Handle) * 4 || sig.RemainingBytes != 0)
            return null;
        return new(module.ClassMap[numberHandle], module.ClassMap[integerHandle], buffer);

        bool IsInstance(FieldDefinitionHandle field) =>
            (reader.GetFieldDefinition(field).Attributes & FieldAttributes.Static) == 0;
        bool IsNativeField(FieldDefinitionHandle handle, string name, SignatureTypeCode primitive)
        {
            var field = reader.GetFieldDefinition(handle);
            var blob = reader.GetBlobReader(field.Signature);
            return reader.StringComparer.Equals(field.Name, name) && blob.RemainingBytes == 2
                && blob.ReadByte() == 6 && blob.ReadByte() == (byte)primitive;
        }
    }

    internal Dictionary<int, int>? NarrowResults(MethodInfo method, List<Instruction> code)
    {
        if (!method.IsStatic || method.Name is not ("AccumulateDecimalDigitsIntoBigInteger" or "Dragon4")
            || method.Context.MethodArgs.Length != 0) return null;
        bool dragon = method.Name == "Dragon4";
        var parameters = method.Signature.ParameterTypes;
        if (dragon)
        {
            if (parameters is not [{ Primitive: PrimitiveTypeCode.UInt64 }, { Primitive: PrimitiveTypeCode.Int32 },
                { Primitive: PrimitiveTypeCode.UInt32 }, { Primitive: PrimitiveTypeCode.Boolean },
                { Primitive: PrimitiveTypeCode.Int32 }, { Primitive: PrimitiveTypeCode.Boolean }, { Class: { } span },
                { Kind: TypeKind.ByRef, Element.Primitive: PrimitiveTypeCode.Int32 },
                { Kind: TypeKind.ByRef, Element.Primitive: PrimitiveTypeCode.Boolean }]
                || method.Signature.ReturnType.Primitive != PrimitiveTypeCode.UInt32
                || span.Module != Number.Module || span.Module.Owner.GenericDefFullName(span) != "System.Span"
                || span.Context.TypeArgs is not [{ Primitive: PrimitiveTypeCode.Byte }]) return null;
        }
        else if (method.SigShape != "(NumberBuffer&,UInt32,UInt32,BigInteger&):Void"
            || parameters[3].Element?.Class != Integer) return null;

        var results = new Dictionary<int, int>();
        for (int i = 1; i < code.Count; ++i)
        {
            // The maximum decimal chunk is the second argument of Math.Min. Dragon4
            // stores it in a local before entering its digit extraction loop.
            if (IsMathMin(code[i]))
            {
                int limit = i - 1;
                if (dragon && ILDecoder.LocalIndex(code[limit]) is int local)
                {
                    while (limit > 0 && !(ILDecoder.IsStoreLocal(code[limit].OpCode)
                        && ILDecoder.LocalIndex(code[limit]) == local)) --limit;
                    --limit;
                }
                if (limit >= 0 && Constant(code[limit], 19)) results[code[limit].Offset] = 9;
            }
            // Dragon4 scales all operands by the same power of two for CoreLib's
            // quotient estimate. The exact narrow divider needs no normalization.
            if (dragon && i + 4 < code.Count && Constant(code[i], 123) && ILDecoder.LocalIndex(code[i + 1]) is not null
                && code[i + 2].OpCode == ILOpCode.Sub && Constant(code[i + 3], 64) && code[i + 4].OpCode == ILOpCode.Rem)
                results[code[i + 4].Offset] = 0;
        }
        return results;

        static bool Constant(Instruction insn, int value) =>
            insn.OpCode is ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4 && insn.Operand == value;
        bool IsMathMin(Instruction insn)
        {
            if (insn.OpCode != ILOpCode.Call || SRME.EntityHandle(insn.Token).Kind != HandleKind.MethodDefinition) return false;
            var reader = method.Module.Reader;
            var target = reader.GetMethodDefinition((MethodDefinitionHandle)SRME.EntityHandle(insn.Token));
            return reader.StringComparer.Equals(target.Name, "Min")
                && BinaryIntegerEndianContract.IsNamedType(reader, target.GetDeclaringType(), "System", "Math");
        }
    }

    internal bool AppendNarrowBody(StringBuilder sb, MethodInfo method)
    {
        // The original managed body and its callees stay reachable for 64-bit code.
        // The view borrows the actual inline array, including writes through aliased out parameters.
        string? body = (method.Name, method.IsStatic) switch
        {
            ("Add", true) when method.SigShape == "(BigInteger&,BigInteger&,BigInteger&):Void" => "return w2.add(w0, w1);",
            ("Compare", true) when method.SigShape == "(BigInteger&,BigInteger&):Int32" => "return w0.compare(w1);",
            ("CountSignificantBits", true) when method.SigShape == "(BigInteger&):Int32" => "return w0.bits();",
            ("DivRem", true) when method.SigShape == "(BigInteger&,BigInteger&,BigInteger&,BigInteger&):Void" => "return w0.divide(w1, w2, w3);",
            ("HeuristicDivide", true) when method.SigShape == "(BigInteger&,BigInteger&):UInt32" => "return w0.divideDigit(w1);",
            ("Multiply", true) when method.SigShape == "(BigInteger&,UIntPtr,BigInteger&):Void" => "w2.copy(w0); return w2.multiplyAdd(a1, 0);",
            ("Multiply", true) when method.SigShape == "(BigInteger&,BigInteger&,BigInteger&):Void" => "return w2.multiply(w0, w1);",
            ("Pow2", true) when method.SigShape == "(Int32,BigInteger&):Void" => "w1.set(1); return w1.shiftLeft(a0);",
            ("Pow10", true) when method.SigShape == "(UInt32,BigInteger&):Void" => "w1.set(1); return w1.multiplyPow10(a0);",
            ("SetUInt64", true) when method.SigShape == "(BigInteger&,UInt64):Void" => "return w0.set(a1);",
            ("SetValue", true) when method.SigShape == "(BigInteger&,BigInteger&):Void" => "return w0.copy(w1);",
            ("DivRemBlock", true) when method.SigShape == "(Int32,Int32&):Int32" => "*a1 = a0 & 31; return uint32_t(a0) >> 5;",
            ("Add", false) when method.SigShape == "(UIntPtr):Void" => "return w0.multiplyAdd(1, a1);",
            ("GetBlock", false) when method.SigShape == "(Int32):UIntPtr" => "return w0.block(a1);",
            ("GetBits64", false) when method.SigShape == "(Int32):UInt64" => "return w0.bits64(a1);",
            ("HasZeroTail", false) when method.SigShape == "(Int32):Boolean" => "return w0.zeroTail(a1);",
            ("Multiply10", false) when method.SigShape == "():Void" => "return w0.multiplyAdd(10, 0);",
            ("MultiplyPow10", false) when method.SigShape == "(UInt32):Void" => "return w0.multiplyPow10(a1);",
            ("ShiftLeft", false) when method.SigShape == "(Int32):Void" => "return w0.shiftLeft(a1);",
            ("ToUInt64", false) when method.SigShape == "():UInt64" => "return w0.pair(0);",
            ("ToUInt128", false) when method.SigShape == "():System.UInt128" =>
                $"{CppTypes.Of(method.Signature.ReturnType)} result{{}}; result.f__lower = w0.pair(0); result.f__upper = w0.pair(2); return result;",
            _ => null,
        };
        if (body is null) return false;
        sb.AppendLine("#if UINTPTR_MAX == UINT32_MAX");
        int slot = 0;
        if (!method.IsStatic) AppendView(slot++);
        foreach (var parameter in method.Signature.ParameterTypes)
        {
            if (parameter.Kind == TypeKind.ByRef && parameter.Element?.Class == Integer) AppendView(slot);
            ++slot;
        }
        sb.AppendLine($"    {body}");
        sb.AppendLine("#else");
        return true;

        void AppendView(int index) => sb.AppendLine($"    Dn2CppNumberWords32 w{index}(a{index}->f__length, a{index}->f__blocks.f_e0);");
    }
}
