using System.Reflection.Metadata;

namespace Dn2Cpp;

internal enum ConstantMode { None, ConstExpr, ConstEval }

internal sealed partial class Compilation
{
    // Keep only successful rewrites. Planning and emission replay the same decisions
    // that removed call edges, without retaining IL or evaluating user code again.
    private Dictionary<MethodInfo, List<ConstantFold>>? _constantFolds;

    private readonly record struct ConstantFold(int Start, int Call, ILOpCode Load, long Value)
    {
        internal void Apply(List<Instruction> instructions)
        {
            // Preserve offsets for branch targets, EH regions and cached liveness.
            for (int i = Start; i < Call; i++)
                instructions[i] = instructions[i] with { OpCode = ILOpCode.Nop, Token = 0, Operand = 0 };
            instructions[Call] = instructions[Call] with { OpCode = Load, Token = 0, Operand = Value };
        }
    }

    internal void ApplyConstantFolds(MethodInfo method, List<Instruction> instructions)
    {
        if (_constantFolds is not null && _constantFolds.TryGetValue(method, out var folds))
            foreach (var fold in folds)
                fold.Apply(instructions);
    }

    private bool TryFoldConstantCall(MethodInfo caller, MethodInfo target, List<Instruction> instructions,
        int index, MethodBodyBlock body, bool constrained, ref HashSet<int>? entries, ref List<ConstantFold>? folds)
    {
        string reason;
        // Patch conversion bakes only patch-assembly bodies. Referenced library
        // bodies run natively in the base build, which folded them the same way.
        if (_hotUpdatePosture && !_hotUpdateBase && caller.Module == AppModule)
            reason = "patch methods run in the interpreter";
        else if (instructions[index].OpCode != ILOpCode.Call || constrained || !target.IsStatic)
            reason = "only direct static calls can be evaluated";
        else
        {
            entries ??= BranchLiveness.NonFallthroughEntries(instructions, body);
            var arguments = new ConstValue[target.Signature.ParameterTypes.Length];
            if (!TryConstantArguments(caller.Module, instructions, index, entries, arguments, out int start))
                reason = "arguments must be constant literals in the same basic block";
            else if (TryEvaluateConstant(target, arguments, out var value, out reason))
            {
                var load = value.Kind == StackKind.I8 ? ILOpCode.Ldc_i8 : ILOpCode.Ldc_i4;
                var fold = new ConstantFold(start, index, load, value.Bits);
                (folds ??= new()).Add(fold);
                // An enclosing constant call may consume this result as an argument.
                fold.Apply(instructions);
                return true;
            }
        }
        if (target.ConstantMode == ConstantMode.ConstEval)
            throw new MethodOptimizationException(
                $"{caller.DeclaringClass.FullName}.{caller.Name} IL_{instructions[index].Offset:X4}: "
                + $"[ConstEval] {target.DeclaringClass.FullName}.{target.Name}: {reason}");
        return false;
    }

    private static bool TryConstantArguments(Module module, List<Instruction> instructions, int call,
        HashSet<int> entries, ConstValue[] arguments, out int start)
    {
        start = call;
        for (int p = arguments.Length - 1; p >= 0; p--)
        {
            int end = start;
            do
            {
                // Entry at the first producer is fine. Any later entry could
                // supply a different argument, even if this path has a literal.
                if (start == 0 || entries.Contains(instructions[start].Offset))
                    return false;
                start--;
            }
            while (instructions[start].OpCode is ILOpCode.Nop or ILOpCode.Conv_i1 or ILOpCode.Conv_u1
                or ILOpCode.Conv_i2 or ILOpCode.Conv_u2 or ILOpCode.Conv_i4 or ILOpCode.Conv_u4
                or ILOpCode.Conv_i8 or ILOpCode.Conv_u8);
            if (!TryReadConstLiteral(module, instructions[start], out var value))
                return false;
            for (int i = start + 1; i < end; i++)
                if (instructions[i].OpCode != ILOpCode.Nop
                    && !TryConvertConstant(instructions[i].OpCode, value, out value))
                    return false;
            arguments[p] = value;
        }
        return true;
    }
}
