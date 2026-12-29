using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    /// <summary>Compiles the glue call that replaces a Reflection.Emit member's body.</summary>
    internal string CompileRuntimeEmitBody(CoreIntrinsics.RuntimeEmitBody body)
    {
        if (Comp.RuntimeEmitTarget(Method, body) is { } target)
        {
            var args = new List<string>();
            for (int i = 0; i < Method.Signature.ParameterTypes.Length + (Method.IsStatic ? 0 : 1); i++)
                args.Add($"a{i}");
            if (Comp.RuntimeEmitFirst(Method, body) is { } first)
            {
                NoteDispatchSignatureTypes(first);
                args.Add($"(({FnPtrType(first)})(a0->type->vtable[{ClassSlotOperand(first)}]))(a0)");
            }
            var types = target.Signature.ParameterTypes;
            for (int i = 0; i < args.Count; i++)
                if (CppTypes.Of(types[i]) is var cpp && cpp.EndsWith('*'))
                    args[i] = $"({cpp})({args[i]})";
            string call = GuardEnteredCall(target,
                $"{DirectCallSym(target)}({ArgsWithRgctx(string.Join(", ", args), target)})");
            var result = Method.Signature.ReturnType;
            Emit(result.IsVoid ? $"{call};"
                : CppTypes.Of(result) is var returned && returned.EndsWith('*') ? $"return ({returned})({call});"
                : $"return {call};");
        }
        return RenderWrapperBody("Reflection.Emit over the runtime converter");
    }

    /// <summary>The native half of Reflection.Emit, which only the glue names.</summary>
    private bool TryEmitEmitRuntimeIntrinsic(string name, MethodSignature<TypeDesc> sig)
    {
        if (!Comp.RuntimeIL)
            throw new NotSupportedException($"Dn2Cpp.EmitRuntime.{name} requires --runtime-il");
        switch (name)
        {
            case "Manifest":
                Push(StackKind.Ref, "Dn2CppString*", "dn2cpp_emit_manifest()");
                return true;
            case "AbiHash":
                Push(StackKind.I8, "int64_t", "static_cast<int64_t>(dn2cpp_emit_abi_hash())");
                return true;
            case "MakeGenericType":
            {
                var arguments = Pop();
                Push(StackKind.Ref, "Dn2CppType*", $"dn2cpp_type_make_generic({Cast(Pop(), "Dn2CppType*")}, {Cast(arguments, "Dn2CppArrayRef*")}, true)");
                return true;
            }
            case "Declare":
                Push(StackKind.Ref, "Dn2CppType*", $"reinterpret_cast<Dn2CppType*>(dn2cpp_emit_declare({Cast(Pop(), "Dn2CppString*")}))");
                return true;
            case "Load":
            {
                var declared = Pop();
                var names = Pop();
                var types = Pop();
                var fields = Pop();
                var bindings = Pop();
                var image = Pop();
                PushReflectionMemberArray($"dn2cpp_emit_load({Cast(image, "Dn2CppArrayN*")}, {Cast(bindings, "Dn2CppArrayRef*")}, "
                    + $"{Cast(fields, "Dn2CppArrayI4*")}, {Cast(types, "Dn2CppArrayI4*")}, {Cast(names, "Dn2CppArrayRef*")}, "
                    + $"{Cast(declared, "Dn2CppArrayRef*")}, &{DirectCallSym(Comp.RuntimeEmitResolver)})", sig.ReturnType);
                return true;
            }
            case "SetIdentity":
            {
                var identity = Pop();
                var live = Pop();
                Emit($"dn2cpp_emit_set_identity({Cast(live, "Dn2CppMethodRef*")}, {Cast(identity, "Dn2CppObject*")});");
                return true;
            }
        }
        return false;
    }
}
