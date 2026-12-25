using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // Argument 0 is the receiver throughout: the body neither stores to its slot nor takes
    // the slot's address.
    private bool _keepsReceiver;
    private bool _receiverNeverNull;
    private HashSet<int>? _testedLoads;

    private void SetupReceiverFacts(List<Instruction> insns)
    {
        _keepsReceiver = !_method.IsStatic && !_method.DeclaringClass.IsValueType
            && !insns.Exists(static insn => insn.OpCode is ILOpCode.Starg or ILOpCode.Starg_s
                or ILOpCode.Ldarga or ILOpCode.Ldarga_s && (int)insn.Operand == 0);
        _receiverNeverNull = _keepsReceiver && _c.ReceiverNeverNull(_method);
    }

    private void PushArg(int index)
    {
        PushVar(_args[index]);
        if (index == 0 && _keepsReceiver)
            Top = Top with { Receiver = ReceiverFact.Own };
    }

    /// <summary>Whether <paramref name="obj"/> needs no null check.</summary>
    private bool NeverNull(StackEntry obj) => obj.NonNull || obj.Receiver == ReceiverFact.NonNull
        || obj.Receiver == ReceiverFact.Own && _receiverNeverNull;

    /// <summary>The loads of a local or argument which the branch before them has just found
    /// not to be null: C# tests the receiver of <c>v?.M()</c> and then loads it again.</summary>
    private HashSet<int>? TestedLoads(List<Instruction> insns, ImmutableArray<ExceptionRegion> handlers)
    {
        HashSet<int>? loads = null;
        for (int i = 1; i + 1 < insns.Count; i++)
        {
            var test = insns[i];
            bool onTrue = test.OpCode is ILOpCode.Brtrue or ILOpCode.Brtrue_s;
            if (!onTrue && test.OpCode is not (ILOpCode.Brfalse or ILOpCode.Brfalse_s)
                || LoadedSlot(insns[i - 1]) is not { } slot || _labels.Contains(test.Offset))
                continue;
            int load = onTrue ? insns.FindIndex(insn => insn.Offset == (int)test.Operand) : i + 1;
            if (load > 0 && LoadedSlot(insns[load]) == slot
                && (onTrue ? EnteredOnlyBy(test, insns, load, handlers) : !_labels.Contains(insns[load].Offset)))
                (loads ??= new()).Add(insns[load].Offset);
        }
        return loads;
    }

    /// <summary>Whether control reaches the instruction at <paramref name="index"/>, the target
    /// of <paramref name="branch"/>, in no other way: no other branch, no fallthrough and no
    /// exception handler that starts there.</summary>
    private static bool EnteredOnlyBy(Instruction branch, List<Instruction> insns, int index,
        ImmutableArray<ExceptionRegion> handlers)
    {
        int target = insns[index].Offset;
        foreach (var handler in handlers)
            if (handler.HandlerOffset == target || handler.FilterOffset == target)
                return false;
        return ILDecoder.IsUnconditionalTransfer(insns[index - 1].OpCode)
            && !insns.Exists(insn => insn.Offset != branch.Offset
                && (ILDecoder.IsBranch(insn.OpCode) && (int)insn.Operand == target
                    || insn.SwitchTargets?.Contains(target) == true));
    }

    /// <summary>The local an instruction loads, or the complement of the argument.</summary>
    private static int? LoadedSlot(Instruction insn) => insn.OpCode switch
    {
        >= ILOpCode.Ldarg_0 and <= ILOpCode.Ldarg_3 => ~(int)(insn.OpCode - ILOpCode.Ldarg_0),
        ILOpCode.Ldarg_s or ILOpCode.Ldarg => ~(int)insn.Operand,
        >= ILOpCode.Ldloc_0 and <= ILOpCode.Ldloc_3 or ILOpCode.Ldloc_s or ILOpCode.Ldloc => ILDecoder.LocalIndex(insn),
        _ => null,
    };
}
