using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private string? _staticDelegatePointerHelper;
    private HashSet<int>? _staticDelegatePointerStarts;
    private HashSet<int>? _staticDelegatePointerTail;

    private void PrepareStaticDelegatePointerChains(List<Instruction> insns, MethodBodyBlock body)
    {
        _staticDelegatePointerHelper = _backend?.DirectStaticDelegatePointerHelper(_method);
        if (_staticDelegatePointerHelper is null || body.ExceptionRegions.Length != 0)
            return;

        // The address operand must be a compiler spill, not an observable handle.
        // Reject a spill that has any use outside one of these five-instruction windows.
        var matches = new List<(int Start, int Local)>();
        var uses = new Dictionary<int, int>();
        for (int i = 0; i < insns.Count; i++)
        {
            if (ILDecoder.LocalIndex(insns[i]) is int used)
                uses[used] = uses.GetValueOrDefault(used) + 1;
            if (i + 4 >= insns.Count
                || insns[i].OpCode != ILOpCode.Callvirt
                || insns[i + 1].OpCode != ILOpCode.Callvirt
                || !ILDecoder.IsStoreLocal(insns[i + 2].OpCode)
                || ILDecoder.LocalIndex(insns[i + 2]) is not int slot
                || (uint)slot >= (uint)_locals.Count
                || _locals[slot].Type?.Class?.FullName != "System.RuntimeMethodHandle"
                || insns[i + 3].OpCode is not (ILOpCode.Ldloca or ILOpCode.Ldloca_s)
                || ILDecoder.LocalIndex(insns[i + 3]) != slot
                || insns[i + 4].OpCode != ILOpCode.Call)
                continue;

            bool separateEntry = false;
            for (int j = i + 1; j <= i + 4; j++)
                if (_labels.Contains(insns[j].Offset)
                    || _liveness?.LiveAt(insns[j].Offset) == false || _liveness?.ElidedAt(insns[j].Offset) == true)
                    separateEntry = true;
            if (separateEntry || _liveness?.LiveAt(insns[i].Offset) == false
                || _liveness?.ElidedAt(insns[i].Offset) == true
                || !IsCoreCall(insns[i], "System.Delegate", "get_Method")
                || !IsCoreCall(insns[i + 1], "System.Reflection.MethodBase", "get_MethodHandle")
                || !IsCoreCall(insns[i + 4], "System.RuntimeMethodHandle", "GetFunctionPointer"))
                continue;

            matches.Add((i, slot));
        }

        foreach (var group in matches.GroupBy(match => match.Local))
        {
            if (uses[group.Key] != 2 * group.Count())
                continue;
            _staticDelegatePointerStarts ??= new();
            _staticDelegatePointerTail ??= new();
            foreach (var (start, _) in group)
            {
                _staticDelegatePointerStarts.Add(insns[start].Offset);
                for (int j = start + 1; j <= start + 4; j++)
                    _staticDelegatePointerTail.Add(insns[j].Offset);
            }
        }
    }

    private bool IsCoreCall(Instruction instruction, string owner, string name)
    {
        var handle = SRME.EntityHandle(instruction.Token);
        if (handle.Kind != HandleKind.MemberReference)
            return false;
        var member = _reader.GetMemberReference((MemberReferenceHandle)handle);
        if (!_reader.StringComparer.Equals(member.Name, name) || member.Parent.Kind != HandleKind.TypeReference)
            return false;
        var type = _reader.GetTypeReference((TypeReferenceHandle)member.Parent);
        int separator = owner.LastIndexOf('.');
        if (!_reader.StringComparer.Equals(type.Namespace, owner.Substring(0, separator))
            || !_reader.StringComparer.Equals(type.Name, owner.Substring(separator + 1)))
            return false;
        var method = ResolveMethodHandle(handle, "static delegate pointer");
        return method.Module.AssemblyName == "System.Private.CoreLib"
            && method.DeclaringClass.FullName == owner && !method.IsStatic
            && method.Signature.ParameterTypes.Length == 0;
    }
}
