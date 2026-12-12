using System.Reflection.Metadata;
using System.Text;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    private bool _emitDelegateRegistryRow;
    private const string RegistryTarget = "registryTargets[registryFactories[registryRow]]";

    private bool TryEmitStaticDelegateRegistry(MethodBodyBlock body, List<Instruction> instructions)
    {
        if (_method.Name != ".cctor" || _c.Phase != EmitPhase.Emission || ParallelWorker || SharedTrial
            || _backend?.CompactStaticDelegateRegistry(_method) != true
            || !body.ExceptionRegions.IsEmpty || !body.LocalSignature.IsNil || _labels.Count != 0)
            return false;

        // Match the whole straight-line body. Keep the dictionary assignment and
        // first addition in place: that addition also triggers the receiver's
        // initializer at its original point between the two static field loads.
        const int first = 2, width = 6;
        var il = new List<Instruction>(instructions.Count);
        foreach (var insn in instructions)
            if (insn.OpCode != ILOpCode.Nop)
                il.Add(insn);
        if (il.Count < first + 16 * width + 1 || (il.Count - first - 1) % width != 0
            || il[0].OpCode != ILOpCode.Newobj || il[1].OpCode != ILOpCode.Stsfld
            || il[^1].OpCode != ILOpCode.Ret || _ftnOrigins.Count != 0)
            return false;
        int count = (il.Count - first - 1) / width;
        var (owner, field) = ResolveField(il[1].Token, ILOpCode.Stsfld);
        if (owner != _method.DeclaringClass || !field.IsStatic
            || field.Type.Class is not { } dictionary
            || dictionary.Module.AssemblyName != "System.Private.CoreLib"
            || _c.GenericDefFullName(dictionary) != "System.Collections.Generic.Dictionary"
            || il[first + 2].OpCode != ILOpCode.Ldsfld || il[first + 5].OpCode != ILOpCode.Callvirt)
            return false;
        var constructor = ResolveMethodHandle(SRME.EntityHandle(il[0].Token), "newobj");
        var add = ResolveMethodHandle(SRME.EntityHandle(il[first + 5].Token), "callvirt");
        var (_, receiverField) = ResolveField(il[first + 2].Token, ILOpCode.Ldsfld);
        if (constructor.DeclaringClass != dictionary || constructor.Name != ".ctor"
            || constructor.Signature.ParameterTypes.Length != 0
            || add.DeclaringClass != dictionary || add.Name != "Add" || !add.Signature.ReturnType.IsVoid
            || add.Signature.ParameterTypes is not
                [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.String },
                 { Kind: TypeKind.Class, Class: { IsDelegate: true } delegateType }]
            || !receiverField.IsStatic || receiverField.Type.Class is not { IsValueType: false } receiver
            || receiver.Module != _module)
            return false;
        MethodInfo? invoke = null;
        foreach (var method in delegateType.Methods)
            if (method.Name == "Invoke")
            {
                invoke = method;
                break;
            }
        if (invoke is null || invoke.Signature.ParameterTypes.Length != 1
            || invoke.Signature.ReturnType is not { Kind: TypeKind.Class, Class: { } resultType })
            return false;

        var targets = new List<Instruction>();
        var indices = new Dictionary<MethodInfo, int>();
        var factorySlots = new int[count - 1];
        for (int i = first; i < il.Count - 1; i += width)
        {
            if (il[i].OpCode != ILOpCode.Ldsfld || il[i].Token != il[1].Token
                || il[i + 1].OpCode != ILOpCode.Ldstr
                || il[i + 2].OpCode != ILOpCode.Ldsfld || il[i + 2].Token != il[first + 2].Token
                || il[i + 3].OpCode != ILOpCode.Ldftn
                || il[i + 4].OpCode != ILOpCode.Newobj || il[i + 4].Token != il[first + 4].Token
                || il[i + 5].OpCode != ILOpCode.Callvirt || il[i + 5].Token != il[first + 5].Token
                || !_ftnDelegateUse.TryGetValue(il[i + 3].Offset, out var constructed)
                || constructed != delegateType)
                return false;
            var address = il[i + 3];
            var factory = EffectiveLdftnTarget(address, null);
            if (factory.IsStatic || factory.IsVirtual || factory.DeclaringClass != receiver
                || factory.Handle.IsNil || factory.Rva == 0 || factory.Context.MethodArgs.Length != 0
                || BindsBoundedStub(factory, virtualBinding: false)
                || factory.Signature.ParameterTypes is not [var parameter]
                || parameter != invoke.Signature.ParameterTypes[0]
                || factory.Signature.ReturnType.Class != resultType)
                return false;
            if (i == first)
                continue;
            if (!indices.TryGetValue(factory, out int slot))
            {
                slot = targets.Count;
                indices.Add(factory, slot);
                targets.Add(address);
            }
            factorySlots[(i - first) / width - 1] = slot;
        }

        void EmitInstruction(Instruction insn)
        {
            _insnBodyStart = _body.Length;
            TranslateWithPendingReferenceBarriers(insn);
        }

        for (int i = 0; i < first + width; i++)
            EmitInstruction(il[i]);

        var keys = new int[count - 1];
        int maxKey = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            int token = il[first + (i + 1) * width + 1].Token;
            keys[i] = _literals.GetOrAddIndex(_reader.GetUserString(SRME.UserStringHandle(token)));
            maxKey = Math.Max(maxKey, keys[i]);
        }
        EmitTable("registryKeys", keys, maxKey <= ushort.MaxValue ? "uint16_t" : "uint32_t");
        EmitTable("registryFactories", factorySlots, targets.Count <= byte.MaxValue + 1
            ? "uint8_t" : targets.Count <= ushort.MaxValue + 1 ? "uint16_t" : "uint32_t");
        Emit("struct RegistryTarget { void* address; const Dn2CppDelegateMethodIdentity* identity; };");
        Emit("static const RegistryTarget registryTargets[] = {");
        for (int i = 0; i < targets.Count; i++)
        {
            string address = LowerLdftn(targets[i], out var factory);
            if (!indices.TryGetValue(factory, out int index) || index != i)
                throw new InvalidOperationException("delegate registry target changed during emission");
            Emit($"    {{ {address}, &{_c.NoteDelegateIdentity(factory, false)} }},");
        }
        Emit("};");
        Emit("for (size_t registryRow = 0; registryRow < sizeof(registryFactories) / sizeof(registryFactories[0]); ++registryRow) {");
        _emitDelegateRegistryRow = true;
        for (int i = first + width; i < first + width * 2; i++)
            EmitInstruction(il[i]);
        _emitDelegateRegistryRow = false;
        Emit("}");
        EmitInstruction(il[^1]);
        return true;
    }

    private void EmitTable(string name, int[] values, string cppType)
    {
        Emit($"static constexpr {cppType} {name}[] = {{");
        var line = new StringBuilder("    ");
        foreach (int value in values)
        {
            line.Append(value).Append(", ");
            if (line.Length < 76)
                continue;
            Emit(line.ToString());
            line.Clear().Append("    ");
        }
        if (line.Length > 4)
            Emit(line.ToString());
        Emit("};");
    }
}
