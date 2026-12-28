using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private void EmitRuntimeIL(StringBuilder sb, string manifest)
    {
        if (_c.RuntimeConverter is not { } converter)
            return;
        sb.AppendLine("#include \"dn2cpp_runtime_il.h\"");
        void Bytes(string name, byte[] bytes)
        {
            sb.AppendLine($"static const uint8_t {name}[] = {{");
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append((int)bytes[i]).Append(',');
                if ((i & 31) == 31)
                    sb.AppendLine();
            }
            sb.AppendLine("};");
        }
        Bytes("runtime_il_manifest", Encoding.UTF8.GetBytes(manifest));
        var rows = new List<string>();
        foreach (var root in _c.RuntimeDefinitions)
        {
            var module = _c.Modules.Single(m => m.AssemblyName == root.Assembly);
            string owner;
            string shared = "nullptr";
            if (root.Method.Length == 0)
            {
                owner = "&" + _genericDefSyms[_c.GenericDefinitionKey(module, root.Handle)];
            }
            else
            {
                var cls = module.ClassMap[root.Handle];
                owner = TypeInfoRef(cls, "--retain-il");
                // Only the sharing pass can prove that a body is independent
                // of the concrete arguments. A forwarder carrying its donor's
                // rgctx would give the new method the wrong type identities.
                foreach (var method in _c.Reachable.Order)
                {
                    if (method.DeclaringClass != cls || method.Name != root.Method
                        || method.SharedImpl is not { RgctxUses: false, RgctxParam: false } body
                        || body.Context.MethodArgs.Length == 0
                        || !body.Context.MethodArgs.All(t => t.IsCanonPlaceholder && t.IsObject))
                        continue;
                    // Headerless culture arguments and results need a type-specific
                    // wrapper even when the method body is reference-canonical.
                    if (MethodCompiler.IsNfiCppType(CppTypes.Of(method.Signature.ReturnType))
                        || method.Signature.ParameterTypes.Any(t => MethodCompiler.IsNfiCppType(CppTypes.Of(t))))
                        continue;
                    shared = CppUtf8Literal(AbiContract.ImportShape(method.Signature, method.Context.MethodArgs));
                    break;
                }
            }
            string name = "runtime_il_source_" + rows.Count;
            Bytes(name, root.Image);
            rows.Add($"{{ {owner}, {CppUtf8Literal(root.Method)}, {root.FirstMethod}, {root.FirstField}, {name}, sizeof({name}), {shared} }}");
        }
        if (rows.Count != 0)
            sb.AppendLine("static const Dn2CppRetainedIL runtime_il_sources[] = {\n" + string.Join(",\n", rows) + "\n};");
        sb.AppendLine("void dn2cpp_install_runtime_il() {");
        sb.AppendLine($"    dn2cpp_runtime_il_install(&{converter.Emittable.CppName}, runtime_il_manifest, sizeof(runtime_il_manifest),");
        sb.AppendLine($"        {(rows.Count == 0 ? "nullptr" : "runtime_il_sources")}, {rows.Count});");
        sb.AppendLine("}");
    }
}
