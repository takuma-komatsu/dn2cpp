using System.Reflection.Metadata;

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
        // roots even when this site will not materialize the object.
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

    private bool CanConsumeBoxInstruction(Instruction insn) =>
        !_labels.Contains(insn.Offset) && _staticDelegatePointerTail?.Contains(insn.Offset) != true
        && _nullReceiverDictionaryChecks?.Contains(insn.Offset) != true
        && (_liveness is null || (_liveness.LiveAt(insn.Offset)
            && !_liveness.ElidedAt(insn.Offset) && _liveness.VerdictAt(insn.Offset) is null));
}
