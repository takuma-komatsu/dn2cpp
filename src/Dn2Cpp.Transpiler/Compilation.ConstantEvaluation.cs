using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

// The IL stack has widths, not signedness. Each opcode chooses how to read the bits.
internal readonly struct ConstValue
{
    internal readonly StackKind Kind;
    internal readonly long Bits;
    internal readonly string? Text;

    private ConstValue(StackKind kind, long bits, string? text = null)
    {
        Kind = kind;
        Bits = bits;
        Text = text;
    }

    internal static ConstValue I4(long bits) => new(StackKind.I4, unchecked((int)bits));
    internal static ConstValue I8(long bits) => new(StackKind.I8, bits);
    internal static ConstValue String(string? text) => new(StackKind.Ref, 0, text);
    internal ulong Unsigned => Kind == StackKind.I4 ? unchecked((uint)Bits) : unchecked((ulong)Bits);
    internal bool IsTrue => Kind == StackKind.Ref ? Text is not null : Bits != 0;
}

internal sealed partial class Compilation
{
    internal static bool TryReadConstLiteral(Module module, Instruction insn, out ConstValue value)
    {
        switch (insn.OpCode)
        {
            case >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8:
                value = ConstValue.I4((int)insn.OpCode - (int)ILOpCode.Ldc_i4_0);
                break;
            case ILOpCode.Ldc_i4_s or ILOpCode.Ldc_i4:
                value = ConstValue.I4(insn.Operand);
                break;
            case ILOpCode.Ldc_i8:
                value = ConstValue.I8(insn.Operand);
                break;
            case ILOpCode.Ldstr:
                value = ConstValue.String(module.Reader.GetUserString(SRME.UserStringHandle(insn.Token)));
                break;
            case ILOpCode.Ldnull:
                value = ConstValue.String(null);
                break;
            default:
                value = default;
                return false;
        }
        return true;
    }

    internal static bool TryConvertConstant(ILOpCode op, ConstValue input, out ConstValue value)
    {
        value = default;
        if (input.Kind == StackKind.Ref)
            return false;
        long bits = input.Bits;
        switch (op)
        {
            case ILOpCode.Conv_i1: value = ConstValue.I4(unchecked((sbyte)bits)); break;
            case ILOpCode.Conv_u1: value = ConstValue.I4(unchecked((byte)bits)); break;
            case ILOpCode.Conv_i2: value = ConstValue.I4(unchecked((short)bits)); break;
            case ILOpCode.Conv_u2: value = ConstValue.I4(unchecked((ushort)bits)); break;
            case ILOpCode.Conv_i4 or ILOpCode.Conv_u4: value = ConstValue.I4(bits); break;
            case ILOpCode.Conv_i8: value = ConstValue.I8(bits); break;
            case ILOpCode.Conv_u8: value = ConstValue.I8(unchecked((long)input.Unsigned)); break;
            default: return false;
        }
        return true;
    }

    internal bool TryEvaluateConstant(MethodInfo callee, ConstValue[] args, out ConstValue result, out string reason)
    {
        var evaluator = new ConstantEvaluator(this);
        try
        {
            result = evaluator.Execute(callee, args, 0);
        }
        catch (NotSupportedException e) when (!IsMustEscape(e))
        {
            result = default;
            reason = e.Message;
            return false;
        }
        // Only a successful evaluation replaces the normal reachability scan. Contract
        // errors must still escape even when the caller permits a runtime fallback.
        NoteFoldedMethodUse(callee);
        if (evaluator.Helpers is { } helpers)
            foreach (var method in helpers)
                NoteFoldedMethodUse(method);
        reason = "";
        return true;
    }

    // Never load or invoke input assemblies on the host. Only the executed path needs to
    // stay within this subset, so a guard can leave a runtime-only path in a ConstExpr.
    private sealed class ConstantEvaluator(Compilation compilation)
    {
        // One budget per call site, shared by all helper calls. Charge frame and decode
        // costs as well as instructions so a short loop cannot allocate unbounded frames.
        private int _remaining = 1_000_000;
        private readonly Dictionary<(Module, int), ConstValue> _strings = new();
        private HashSet<MethodInfo>? _seenHelpers;
        internal List<MethodInfo>? Helpers { get; private set; }

        private void Spend(int amount)
        {
            if (amount > _remaining)
                throw new NotSupportedException("constant evaluation exceeded its instruction budget");
            _remaining -= amount;
        }

        private MethodBodyBlock CheckMethod(MethodInfo method)
        {
            var owner = method.DeclaringClass;
            if (!method.IsStatic || method.IsVirtual || method.Name == ".cctor" || method.Rva == 0
                || method.Context.MethodArgs.Length != 0 || owner.GenericArity != 0
                || method.Signature.Header.RawValue != 0 || method.IsRuntimeAsync
                || method.IsSynchronized || method.IsUnmanagedCallersOnly)
                throw new NotSupportedException("constant evaluation requires an ordinary static non-generic IL method");
            if (compilation.BodyEntryInitializer(method) is not null)
                throw new NotSupportedException($"calling {owner.FullName}.{method.Name} triggers a type initializer");
            if (method.InlineCppBody is not null || method.IsObfuscationTarget || method.FeatureGuardValue is not null
                || owner.IntrinsicCppName is not null || CoreIntrinsics.IsIntrinsicType(owner.FullName)
                || compilation.IsBoundedMethod(owner.FullName, method.Name) || compilation.LowersBackendCall(method)
                || compilation.RefusesBackendCall(method) || compilation._backend?.ShouldSkipMethodBody(owner, method) == true
                || CoreIntrinsics.TryFindCallableRow(method, owner.FullName, out _, out _, out _))
                throw new NotSupportedException($"the IL body of {owner.FullName}.{method.Name} is replaced at runtime");
            var body = method.Module.PE.GetMethodBody(method.Rva);
            if (!body.ExceptionRegions.IsEmpty)
                throw new NotSupportedException("exception regions are unsupported during constant evaluation");
            return body;
        }

        private static ConstValue Store(PrimitiveTypeCode type, ConstValue value)
        {
            if (value.Kind == StackKind.I4)
            {
                switch (type)
                {
                    case PrimitiveTypeCode.Boolean or PrimitiveTypeCode.Byte:
                        return ConstValue.I4(unchecked((byte)value.Bits));
                    case PrimitiveTypeCode.SByte: return ConstValue.I4(unchecked((sbyte)value.Bits));
                    case PrimitiveTypeCode.Int16: return ConstValue.I4(unchecked((short)value.Bits));
                    case PrimitiveTypeCode.Char or PrimitiveTypeCode.UInt16:
                        return ConstValue.I4(unchecked((ushort)value.Bits));
                    case PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32: return value;
                }
            }
            if (value.Kind == StackKind.I8 && type is PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
                || value.Kind == StackKind.Ref && type == PrimitiveTypeCode.String)
                return value;
            throw new NotSupportedException("expected a fixed-width integer or string of the declared type");
        }

        private static PrimitiveTypeCode[] LocalTypes(Module module, MethodBodyBlock body)
        {
            if (body.LocalSignature.IsNil)
                return Array.Empty<PrimitiveTypeCode>();
            // Only bare primitives are admissible. Decoding arbitrary local types would
            // instantiate unrelated types while speculating on a call.
            var signature = module.Reader.GetStandaloneSignature(body.LocalSignature);
            var blob = module.Reader.GetBlobReader(signature.Signature);
            if (!body.LocalVariablesInitialized || blob.ReadSignatureHeader().Kind != SignatureKind.LocalVariables)
                throw new NotSupportedException("constant evaluation requires initialized locals");
            int count = blob.ReadCompressedInteger();
            if (count > 1024 || count != blob.RemainingBytes)
                throw new NotSupportedException("expected a bounded set of primitive locals");
            var types = new PrimitiveTypeCode[count];
            for (int i = 0; i < count; i++)
                types[i] = (PrimitiveTypeCode)blob.ReadByte();
            return types;
        }

        internal ConstValue Execute(MethodInfo method, ConstValue[] args, int depth)
        {
            if (depth >= 32)
                throw new NotSupportedException("constant evaluation exceeded its call depth limit");
            var body = CheckMethod(method);
            var module = method.Module;
            var signature = method.Signature;
            if (args.Length != signature.ParameterTypes.Length || signature.ReturnType.Kind != TypeKind.Primitive
                || signature.ReturnType.Primitive is < PrimitiveTypeCode.Boolean or > PrimitiveTypeCode.UInt64)
                throw new NotSupportedException("expected constant arguments and a fixed-width integer result");
            Spend(body.GetILReader().Length);
            Spend(body.MaxStack + args.Length);
            for (int i = 0; i < args.Length; i++)
            {
                if (signature.ParameterTypes[i].Kind != TypeKind.Primitive)
                    throw new NotSupportedException("expected fixed-width integer or string parameters");
                args[i] = Store(signature.ParameterTypes[i].Primitive, args[i]);
            }
            var types = LocalTypes(module, body);
            Spend(types.Length);
            var locals = new ConstValue[types.Length];
            for (int i = 0; i < types.Length; i++)
                locals[i] = types[i] switch
                {
                    PrimitiveTypeCode.String => ConstValue.String(null),
                    PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 => ConstValue.I8(0),
                    _ => Store(types[i], ConstValue.I4(0)),
                };
            var code = ILDecoder.TryDecode(body.GetILBytes()!.ToImmutableArrayCompat())
                ?? throw new NotSupportedException("unsupported IL encoding in constant method");
            var index = ILDecoder.IndexByOffset(code);
            var stack = new ConstValue[body.MaxStack];
            int top = 0;
            void Push(ConstValue value)
            {
                if (top == stack.Length)
                    throw new NotSupportedException("constant evaluation stack overflow");
                stack[top++] = value;
            }
            ConstValue Pop() => top > 0 ? stack[--top] : throw new NotSupportedException("missing constant operand");
            int Target(int offset) => index.TryGetValue(offset, out int target)
                ? target : throw new NotSupportedException("invalid constant branch target");

            int pc = 0;
            while (pc < code.Count)
            {
                Spend(1);
                var insn = code[pc++];
                var op = ILDecoder.CanonicalBranch(insn.OpCode);
                if (op == ILOpCode.Ldstr && _strings.TryGetValue((module, insn.Token), out var cached))
                    Push(cached);
                else if (TryReadConstLiteral(module, insn, out var literal))
                {
                    if (op == ILOpCode.Ldstr)
                        _strings.Add((module, insn.Token), literal);
                    Push(literal);
                }
                else if (ILDecoder.LocalIndex(insn) is int local && op is not (ILOpCode.Ldloca or ILOpCode.Ldloca_s))
                {
                    if ((uint)local >= (uint)locals.Length)
                        throw new NotSupportedException("invalid local index in constant method");
                    if (ILDecoder.IsStoreLocal(op))
                        locals[local] = Store(types[local], Pop());
                    else
                        Push(locals[local]);
                }
                else if (op is >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3
                    or ILOpCode.Ldarg or ILOpCode.Ldarg_s or ILOpCode.Starg or ILOpCode.Starg_s)
                {
                    int arg = op <= ILOpCode.Ldarg_3 ? (int)op - (int)ILOpCode.Ldarg_0 : (int)insn.Operand;
                    if ((uint)arg >= (uint)args.Length)
                        throw new NotSupportedException("invalid argument index in constant method");
                    if (op is ILOpCode.Starg or ILOpCode.Starg_s)
                        args[arg] = Store(signature.ParameterTypes[arg].Primitive, Pop());
                    else
                        Push(args[arg]);
                }
                else if (top > 0 && TryConvertConstant(op, stack[top - 1], out var converted))
                    stack[top - 1] = converted;
                else switch (op)
                {
                    case ILOpCode.Nop: break;
                    case ILOpCode.Pop: Pop(); break;
                    case ILOpCode.Dup:
                        var copy = Pop();
                        Push(copy);
                        Push(copy);
                        break;
                    case ILOpCode.Br:
                        pc = Target((int)insn.Operand);
                        break;
                    case ILOpCode.Brtrue or ILOpCode.Brfalse:
                        if (Pop().IsTrue == (op == ILOpCode.Brtrue))
                            pc = Target((int)insn.Operand);
                        break;
                    case ILOpCode.Switch:
                        var branch = Pop();
                        if (branch.Kind != StackKind.I4)
                            throw new NotSupportedException("expected an integer switch operand");
                        if ((uint)branch.Bits < (uint)insn.SwitchTargets!.Length)
                            pc = Target(insn.SwitchTargets[(int)branch.Bits]);
                        break;
                    case ILOpCode.Not or ILOpCode.Neg:
                        var operand = Pop();
                        if (operand.Kind == StackKind.Ref)
                            throw new NotSupportedException("expected an integer operand");
                        // The native self-host wraps addition even when signed negation would overflow.
                        long bits = op == ILOpCode.Not ? ~operand.Bits : unchecked(~operand.Bits + 1);
                        Push(operand.Kind == StackKind.I4 ? ConstValue.I4(bits) : ConstValue.I8(bits));
                        break;
                    case ILOpCode.Call or ILOpCode.Callvirt:
                        Push(Call(method, insn, stack, ref top, depth));
                        break;
                    case ILOpCode.Ret:
                        if (top != 1)
                            throw new NotSupportedException("expected one constant result");
                        return Store(signature.ReturnType.Primitive, Pop());
                    default:
                        if (top < 2)
                            throw new NotSupportedException($"unsupported instruction {op} at IL_{insn.Offset:X4}");
                        var right = Pop();
                        var result = Binary(op, Pop(), right);
                        if (!ILDecoder.IsBranch(op))
                            Push(result);
                        else if (result.IsTrue)
                            pc = Target((int)insn.Operand);
                        break;
                }
            }
            throw new NotSupportedException("constant method did not return a value");
        }

        private ConstValue Call(MethodInfo caller, Instruction insn, ConstValue[] stack, ref int top, int depth)
        {
            var module = caller.Module;
            var handle = SRME.EntityHandle(insn.Token);
            if (handle.Kind == HandleKind.MemberReference)
            {
                var member = module.Reader.GetMemberReference((MemberReferenceHandle)handle);
                if (member.Parent.Kind == HandleKind.TypeReference
                    && IsRuntimeSystemTypeReference(module, (TypeReferenceHandle)member.Parent, "String"))
                {
                    var signature = module.Reader.GetBlobReader(member.Signature);
                    bool indexed = module.Reader.StringComparer.Equals(member.Name, "get_Chars");
                    if ((!indexed && !module.Reader.StringComparer.Equals(member.Name, "get_Length"))
                        || signature.Length != (indexed ? 4 : 3) || signature.ReadByte() != 0x20
                        || signature.ReadByte() != (indexed ? 1 : 0)
                        || signature.ReadSignatureTypeCode() != (indexed ? SignatureTypeCode.Char : SignatureTypeCode.Int32)
                        || indexed && signature.ReadSignatureTypeCode() != SignatureTypeCode.Int32)
                        throw UnsupportedCall(module, handle, insn);
                    if (top < (indexed ? 2 : 1) || indexed && stack[top - 1].Kind != StackKind.I4)
                        throw new NotSupportedException("invalid string accessor arguments");
                    int index = indexed ? (int)stack[--top].Bits : 0;
                    if (stack[--top].Text is not { } text)
                        throw new NotSupportedException("cannot read a null string");
                    if (indexed && (uint)index >= (uint)text.Length)
                        throw new NotSupportedException("constant string index is out of range");
                    return ConstValue.I4(indexed ? text[index] : text.Length);
                }
                if (member.Parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition))
                    throw UnsupportedCall(module, handle, insn);
            }
            if (insn.OpCode != ILOpCode.Call || handle.Kind is not (HandleKind.MethodDefinition or HandleKind.MemberReference)
                || compilation.DeclaringDefinitionOf(module, handle)?.Module.ConstantModes is null
                || compilation.ResolveMethodHandle(module, handle, caller.Context) is not { } target
                || target.ConstantMode == ConstantMode.None)
                throw UnsupportedCall(module, handle, insn);
            int count = target.Signature.ParameterTypes.Length;
            if (count > top)
                throw new NotSupportedException("missing constant helper arguments");
            var args = new ConstValue[count];
            top -= count;
            Array.Copy(stack, top, args, 0, count);
            if ((_seenHelpers ??= new()).Add(target))
                (Helpers ??= new()).Add(target);
            return Execute(target, args, depth + 1);
        }

        private NotSupportedException UnsupportedCall(Module module, EntityHandle handle, Instruction insn)
        {
            string? owner = compilation.CallTargetTypeName(module, handle);
            string name = compilation.CallTargetMethodName(module, handle) ?? $"token 0x{insn.Token:X8}";
            string target = owner is null ? name : owner + "." + name;
            string rule = insn.OpCode == ILOpCode.Callvirt
                ? "constant evaluation supports callvirt only for string.Length and string[index]"
                : "constant evaluation supports string.Length, string[index] and direct calls to static "
                    + "non-generic [ConstExpr] or [ConstEval] helpers";
            return new NotSupportedException($"{target} at IL_{insn.Offset:X4}: {rule}");
        }

        private static ConstValue Binary(ILOpCode op, ConstValue left, ConstValue right)
        {
            if (left.Kind == StackKind.Ref && right.Kind == StackKind.Ref
                && op is ILOpCode.Ceq or ILOpCode.Beq or ILOpCode.Bne_un or ILOpCode.Cgt_un)
                return CompareReference(op, left, right);
            bool shift = op is ILOpCode.Shl or ILOpCode.Shr or ILOpCode.Shr_un;
            if (left.Kind == StackKind.Ref || right.Kind != (shift ? StackKind.I4 : left.Kind))
                throw new NotSupportedException($"expected integer operands for {op}");
            long a = left.Bits, b = right.Bits;
            bool narrow = left.Kind == StackKind.I4;
            if (op is ILOpCode.Div or ILOpCode.Rem or ILOpCode.Div_un or ILOpCode.Rem_un && b == 0)
                throw new NotSupportedException("division by zero in constant method");
            if (op is ILOpCode.Div or ILOpCode.Rem && b == -1 && a == (narrow ? int.MinValue : long.MinValue))
                throw new NotSupportedException("signed division overflow in constant method");
            int count = (int)b & (narrow ? 31 : 63);
            long result = unchecked(op switch
            {
                ILOpCode.Add => a + b,
                ILOpCode.Sub => a - b,
                ILOpCode.Mul => a * b,
                ILOpCode.Div => a / b,
                ILOpCode.Rem => a % b,
                ILOpCode.Div_un => (long)(left.Unsigned / right.Unsigned),
                ILOpCode.Rem_un => (long)(left.Unsigned % right.Unsigned),
                ILOpCode.And => a & b,
                ILOpCode.Or => a | b,
                ILOpCode.Xor => a ^ b,
                ILOpCode.Shl => a << count,
                ILOpCode.Shr => a >> count,
                ILOpCode.Shr_un => (long)(left.Unsigned >> count),
                ILOpCode.Beq or ILOpCode.Ceq => a == b ? 1 : 0,
                ILOpCode.Bne_un => a != b ? 1 : 0,
                ILOpCode.Blt or ILOpCode.Clt => a < b ? 1 : 0,
                ILOpCode.Bgt or ILOpCode.Cgt => a > b ? 1 : 0,
                ILOpCode.Ble => a <= b ? 1 : 0,
                ILOpCode.Bge => a >= b ? 1 : 0,
                ILOpCode.Blt_un or ILOpCode.Clt_un => left.Unsigned < right.Unsigned ? 1 : 0,
                ILOpCode.Bgt_un or ILOpCode.Cgt_un => left.Unsigned > right.Unsigned ? 1 : 0,
                ILOpCode.Ble_un => left.Unsigned <= right.Unsigned ? 1 : 0,
                ILOpCode.Bge_un => left.Unsigned >= right.Unsigned ? 1 : 0,
                _ => throw new NotSupportedException($"unsupported instruction {op} during constant evaluation"),
            });
            return narrow || op is ILOpCode.Ceq or ILOpCode.Clt or ILOpCode.Clt_un or ILOpCode.Cgt or ILOpCode.Cgt_un
                ? ConstValue.I4(result) : ConstValue.I8(result);
        }

        // String identity is not a constant property, so only null tests compare references.
        // cgt.un against null is the IL form of a not-null test.
        private static ConstValue CompareReference(ILOpCode op, ConstValue left, ConstValue right)
        {
            bool leftNull = left.Text is null, rightNull = right.Text is null;
            if (!leftNull && !rightNull)
                throw new NotSupportedException($"{op} compares string references only with null");
            bool result = op == ILOpCode.Cgt_un ? !leftNull && rightNull
                : (leftNull == rightNull) == (op != ILOpCode.Bne_un);
            return ConstValue.I4(result ? 1 : 0);
        }
    }
}
