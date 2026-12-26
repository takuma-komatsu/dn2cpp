using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace StringComparisonCall;

internal static class PatchStringCalls
{
    internal static void Apply(string[] args)
    {
        string path = Path.GetFullPath(args.Single());
        using var assembly = AssemblyDefinition.ReadAssembly(path, new ReaderParameters { InMemory = true });
        var module = assembly.MainModule;
        var type = module.GetType("StringComparisonCall.Program");
        var equals = type.Methods.Single(m => m.Name == "DirectEquals");
        equals.Body.Instructions.Single(i => i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference
            { Name: "Equals", DeclaringType.FullName: "System.String" }).OpCode = OpCodes.Call;

        // Roslyn binds overrides through Object and does not expose these three span
        // methods in the reference assembly. Use the exact definitions in the CoreLib
        // that will also execute the oracle.
        Rewrite("DirectObjectEquals", "Equals", typeof(object));
        Rewrite("DirectToString", "ToString");
        Rewrite("DirectTrim", "Trim", typeof(ReadOnlySpan<char>));
        Rewrite("DirectTrimStart", "TrimStart", typeof(ReadOnlySpan<char>));
        Rewrite("DirectTrimEnd", "TrimEnd", typeof(ReadOnlySpan<char>));
        RewriteLegacyFixed();

        // The staged oracle and native fixture only contain the test entry point.
        module.EntryPoint = type.Methods.Single(m => m.Name == "Run");
        type.Methods.Remove(type.Methods.Single(m => m.Name == "Main"));
        module.Types.Remove(module.GetType("StringComparisonCall.PatchStringCalls"));
        module.AssemblyReferences.Remove(module.AssemblyReferences.Single(r => r.Name == "Mono.Cecil"));

        string temporary = path + ".tmp";
        try
        {
            assembly.Write(temporary, new WriterParameters { Timestamp = 0, DeterministicMvid = true });
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }

        void Rewrite(string fixture, string target, params Type[] parameters)
        {
            var source = type.Methods.Single(m => m.Name == fixture);
            var method = typeof(string).GetMethod(target, parameters)
                ?? throw new InvalidOperationException($"String.{target} is absent in the pinned CoreLib");
            source.Body = new MethodBody(source);
            var il = source.Body.GetILProcessor();
            foreach (var parameter in source.Parameters)
                il.Emit(OpCodes.Ldarg, parameter);
            il.Emit(OpCodes.Call, module.ImportReference(method));
            il.Emit(OpCodes.Ret);
        }

        // netstandard2.0 lowers fixed (char* p = value) through a pinned string
        // and a guarded byte offset. Modern targets use GetPinnableReference.
        void RewriteLegacyFixed()
        {
            var source = type.Methods.Single(m => m.Name == "LegacyFixed");
            source.Body = new MethodBody(source) { InitLocals = true };
            source.Body.Variables.Add(new VariableDefinition(new PointerType(module.TypeSystem.Char)));
            source.Body.Variables.Add(new VariableDefinition(new PinnedType(module.TypeSystem.String)));
            var il = source.Body.GetILProcessor();
            var check = Instruction.Create(OpCodes.Ldloc_0);
            var read = Instruction.Create(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stloc_1);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Conv_U);
            il.Emit(OpCodes.Stloc_0);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Brfalse_S, check);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Call, module.ImportReference(typeof(RuntimeHelpers).GetMethod("get_OffsetToStringData")));
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc_0);
            il.Append(check);
            il.Emit(OpCodes.Brtrue_S, read);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Ret);
            il.Append(read);
            il.Emit(OpCodes.Ldind_U2);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stloc_1);
            il.Emit(OpCodes.Ret);
        }
    }
}
