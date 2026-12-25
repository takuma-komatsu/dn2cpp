using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // Only fold a single use in the same straight-line window. A joined or
    // duplicated reference must still have its normal object representation.
    private bool TryEmitNonescapingBox(List<Instruction> insns, int index, out int consumed)
    {
        consumed = 0;
        if (index + 1 >= insns.Count || !CanConsumeBoxInstruction(insns[index + 1]))
            return false;

        var use = insns[index + 1];
        var length = 1;
        if (use.OpCode == ILOpCode.Ldnull)
        {
            if (index + 2 >= insns.Count || !CanConsumeBoxInstruction(insns[index + 2]))
                return false;
            use = insns[index + 2];
            if (use.OpCode is not (ILOpCode.Ceq or ILOpCode.Cgt_un))
                return false;
            length = 2;
        }
        else if (use.OpCode is not (ILOpCode.Pop or ILOpCode.Brtrue or ILOpCode.Brtrue_s
            or ILOpCode.Brfalse or ILOpCode.Brfalse_s))
            return false;

        int token = insns[index].Token;
        var boxed = ResolveTypeToken(token);
        if (boxed.Kind is not (TypeKind.Primitive or TypeKind.Class)
            || boxed.IsVoid || boxed.Class?.IsByRefLike == true
            || boxed is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference }
            || Compilation.ContainsCanonAny(boxed))
            return false;

        var kind = CppTypes.KindOf(boxed);
        if (kind is StackKind.Ref or StackKind.Ptr || _stack.Count == 0 || Top.Kind != kind)
            return false;

        var nullable = NullableLayout(boxed);
        // Keep the existing type-info validation, shared slots and conservative
        // roots even when this site will not materialize the object. No code reads
        // such a slot, so it does not make the body load its generic context.
        bool usedRgctx = _usedRgctx;
        if (nullable is { Underlying: var element })
        {
            _ = TypeArg0TypeInfoExpr(element, token)
                ?? throw new NotSupportedException($"box of {boxed} is not supported yet");
            _c.AddConservativeArraySearchType(element);
        }
        else
        {
            _ = TypeInfoExpr(boxed, token)
                ?? throw new NotSupportedException($"box of {boxed} is not supported yet");
            _c.AddConservativeArraySearchType(boxed);
        }
        _usedRgctx = usedRgctx;

        var cppType = CppTypes.Of(boxed);
        string operand = Cast(Pop(), cppType);
        string? hasValue = null;
        if (nullable is { HasValueField: var field } && use.OpCode != ILOpCode.Pop)
        {
            string storage = NewTemp(cppType);
            Emit($"{storage} = {operand};");
            hasValue = $"{storage}.{field}";
        }
        else
        {
            // Retain the evaluation of the original operand and its conversion.
            Emit($"(void)({operand});");
        }

        switch (use.OpCode)
        {
            case ILOpCode.Ceq:
            case ILOpCode.Cgt_un:
                bool nonNull = use.OpCode == ILOpCode.Cgt_un;
                if (hasValue is null)
                    PushI4Const(nonNull ? 1 : 0);
                else
                    Push(StackKind.I4, "int32_t", $"({hasValue} {(nonNull ? "!=" : "==")} 0) ? 1 : 0");
                break;
            case ILOpCode.Brtrue:
            case ILOpCode.Brtrue_s:
            case ILOpCode.Brfalse:
            case ILOpCode.Brfalse_s:
                bool whenNonNull = use.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
                if (hasValue is not null)
                    BranchTo((int)use.Operand, emitGoto: true, $"{hasValue} {(whenNonNull ? "!=" : "==")} 0");
                else if (whenNonNull)
                {
                    BranchTo((int)use.Operand, emitGoto: true);
                    _unreachable = true;
                }
                break;
        }

        consumed = length;
        return true;
    }

    // Enum.HasFlag compares bits when both operands are values of one enum, boxed by the
    // same token in the straight line that ends at the call. Such a box leaves its value on
    // the stack. The stack is empty wherever an exception region starts or ends, so the box
    // and the call are in the same one.
    private bool TryKeepHasFlagOperand(List<Instruction> insns, int index)
    {
        if (_async is not null || _stack.Count == 0 || Top.Kind is not (StackKind.I4 or StackKind.I8))
            return false;
        int call = CppEmitter.ConsumerOf(_reader, insns, index, out int above);
        if (call < 0 || !IsEnumHasFlagCall(insns[call]))
            return false;

        int token = insns[index].Token;
        var beforeCall = insns[call - 1];
        bool paired = above switch
        {
            // The receiver, below the flag's box.
            1 => beforeCall.OpCode == ILOpCode.Box && beforeCall.Token == token,
            // The flag, above an address of the same type or a receiver kept here.
            0 => beforeCall.OpCode == ILOpCode.Constrained ? beforeCall.Token == token
                : _stack.Count > 1 && Peek(2).Kind is StackKind.I4 or StackKind.I8,
            _ => false,
        };
        if (!paired)
            return false;
        for (int i = index + 1; i <= call; i++)
            if (!CanConsumeBoxInstruction(insns[i]))
                return false;

        var boxed = ResolveTypeToken(token);
        if (Compilation.ContainsCanonAny(boxed) || CppTypes.KindOf(boxed) != Top.Kind)
            return false;
        _ = TypeInfoExpr(boxed, token)
            ?? throw new NotSupportedException($"box of {boxed} is not supported yet");
        _c.AddConservativeArraySearchType(boxed);
        string cppType = CppTypes.Of(boxed);
        Push(CppTypes.KindOf(boxed), cppType, Cast(Pop(), cppType));
        return true;
    }

    private bool IsEnumHasFlagCall(Instruction insn) =>
        insn.OpCode is ILOpCode.Call or ILOpCode.Callvirt
        && SRME.EntityHandle(insn.Token) is { Kind: HandleKind.MemberReference } handle
        && IsEnumHasFlagCall((MemberReferenceHandle)handle);

    /// <summary>Enum.HasFlag: a bit test on the operands <see cref="TryKeepHasFlagOperand"/>
    /// left unboxed, else the runtime's check of the two objects. A <c>constrained.</c>
    /// receiver is an address, read at the call as .NET does.</summary>
    private void EmitEnumHasFlag()
    {
        var flag = Pop();
        var self = Pop();
        bool unboxed = flag.Kind != StackKind.Ref;
        string receiver = _constrained is not { } type ? self.Expr
            : unboxed || CppTypes.KindOf(type) == StackKind.Ref ? ConstrainedReceiverValue(type, self)
            : BoxedConstrainedReceiver(type, self);
        _constrained = null;
        Push(StackKind.I4, "int32_t", unboxed
            ? $"({receiver} & {flag.Expr}) == {flag.Expr} ? 1 : 0"
            : $"dn2cpp_enum_has_flag((Dn2CppObject*)({receiver}), (Dn2CppObject*)({flag.Expr}))");
    }

    private bool CanConsumeBoxInstruction(Instruction insn) =>
        !_labels.Contains(insn.Offset) && _staticDelegatePointerTail?.Contains(insn.Offset) != true
        && _nullReceiverDictionaryChecks?.Contains(insn.Offset) != true
        && (_liveness is null || (_liveness.LiveAt(insn.Offset)
            && !_liveness.ElidedAt(insn.Offset) && _liveness.VerdictAt(insn.Offset) is null));
}
