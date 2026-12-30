using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private (string Sym, int Count)? _runtimeInterfaceMaps;
    private const string InterfaceMethodTablesSymbol = "dn2cpp_image_interface_method_tables";
    private readonly List<string> _interfaceMethodTables = new();

    private static (string Row, string Targets) InterfaceRow(string itf, string slots, string targets) =>
        ($"{{ {itf}, {slots} }}", targets);

    private static string? InterfaceTargetsInitializer(IReadOnlyList<(string Row, string Targets)> rows) =>
        rows.Any(r => r.Targets != "nullptr") ? string.Join(", ", rows.Select(r => r.Targets)) : null;

    private string EmitInterfaceTable(StringBuilder sb, string name,
        IReadOnlyList<(string Row, string Targets)> rows, bool external = false) =>
        EmitInterfaceTable(sb, name, string.Join(", ", rows.Select(r => r.Row)), rows.Count,
            InterfaceTargetsInitializer(rows), external);

    // Use a plain array if no row has method identities. Otherwise put that
    // column in the same object and publish its address for cold lookups.
    private string EmitInterfaceTable(StringBuilder sb, string name, string entries, int count,
        string? targets, bool external)
    {
        if (targets is null)
        {
            if (external)
                _metadataHeader.AppendLine($"extern const Dn2CppInterfaceEntry {name}[];");
            sb.AppendLine($"{(external ? "extern" : "static")} const Dn2CppInterfaceEntry {name}[] = {{ {entries} }};");
            return name;
        }
        string type = $"Dn2CppInterfaceTableWithMethods<{count}>";
        _metadataHeader.AppendLine($"extern const {type} {name};");
        sb.AppendLine($"extern const {type} {name} = {{ {{ {entries} }}, {{ {targets} }} }};");
        _interfaceMethodTables.Add($"{{ {name}.entries, {name}.targets, {count} }}");
        return $"{name}.entries";
    }

    private void EmitInterfaceMethodTables(CppOutput output)
    {
        if (_interfaceMethodTables.Count == 0)
            return;
        output.Header.AppendLine($"extern const Dn2CppInterfaceMethodTable {InterfaceMethodTablesSymbol}[];");
        var sb = output.BeginDataBlock();
        sb.AppendLine($"extern const Dn2CppInterfaceMethodTable {InterfaceMethodTablesSymbol}[] = {{");
        foreach (var table in _interfaceMethodTables)
            sb.AppendLine($"    {table},");
        sb.AppendLine("};");
    }

    private static string? ClosedIntrinsicMapPrototype(ClassInfo c) => c.IntrinsicCppName switch {
        "Dn2CppThreadLocal*" => "dn2cpp_threadlocal_type",
        "Dn2CppBlockingCollection*" => "dn2cpp_blockingcollection_type",
        _ => null,
    };

    private void EmitRuntimeInterfaceMaps(StringBuilder sb)
    {
        int sequence = 0;
        var maps = new List<string>();
        var mapped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in _c.RuntimeInterfaceBindings
            .Where(b => _emit.Contains(b.Interface))
            .GroupBy(b => TypeInfoRef(b.Receiver, "runtime interface receiver"))
            .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var entries = new List<(string Row, string Targets)>();
            var aliases = new HashSet<ClassInfo>();
            string? shared = ClosedIntrinsicMapPrototype(group.First().Receiver);
            var existing = _intrinsicItfMaps.FirstOrDefault(m => "&" + m.TypeInfoSym == group.Key
                || m.TypeInfoSym == shared);
            if (existing.Sym is not null)
                for (int i = 0; i < existing.Count; i++)
                    entries.Add(($"{existing.Sym}[{i}]", "nullptr"));
            foreach (var interfaceGroup in group.GroupBy(b => b.Interface))
            {
                var itf = interfaceGroup.Key;
                int count = itf.Methods.Count;
                var slots = Enumerable.Repeat("(const void*)&dn2cpp_itf_slot_missing_anon", count).ToArray();
                foreach (var binding in interfaceGroup)
                {
                    var declaration = binding.Declaration;
                    var target = binding.Target.Emittable;
                    if (!_c.Reachable.Contains(binding.Target) || declaration.VtableSlot < 0)
                        continue;
                    string thunk = $"runtime_itf_thunk_{sequence++}";
                    string ret = declaration.Signature.ReturnType.IsVoid ? "void" : CppTypes.Of(declaration.Signature.ReturnType);
                    var parameters = new List<string> { $"{itf.CppStructName}* self" };
                    var args = new List<string>();
                    string receiverType = MethodCompiler.ReceiverCppType(target.DeclaringClass);
                    string receiver = target.DeclaringClass.IsValueType
                        ? "((Dn2CppObject*)self + 1)"
                        : MethodCompiler.IsNfiCppType(receiverType)
                            ? MethodCompiler.NfiUnwrapExpr("self", receiverType) : "self";
                    args.Add($"({receiverType})({receiver})");
                    for (int i = 0; i < declaration.Signature.ParameterTypes.Length; i++)
                    {
                        parameters.Add($"{CppTypes.Of(declaration.Signature.ParameterTypes[i])} a{i}");
                        args.Add(SlotArg(declaration.Signature.ParameterTypes[i], target.Signature.ParameterTypes[i], $"a{i}"));
                    }
                    string call = $"{target.CppName}({string.Join(", ", args)})";
                    string body = declaration.Signature.ReturnType.IsVoid ? call + ";" : "return " + call + ";";
                    sb.AppendLine($"static {ret} {thunk}({string.Join(", ", parameters)}) {{ {body} }}");
                    slots[declaration.VtableSlot] = $"(const void*)&{thunk}";
                }
                string table = $"runtime_itf_slots_{sequence++}";
                sb.AppendLine($"static const void* {table}[] = {{ {string.Join(", ", slots)} }};");
                string methods = EmitInterfaceMethodTargets(sb, $"runtime_itf_methods_{sequence++}", count,
                    interfaceGroup.Select(b => (b.Declaration, b.Target)).ToList());
                entries.Add(InterfaceRow(TypeInfoRef(itf, "runtime interface map"), table, methods));
                aliases.Add(itf);
                if (_c.SharedGenericsEnabled && _c.CanonicalInterfaceOf(itf) is { } canonical
                    && HasCanonicalAliasRows(canonical) && aliases.Add(canonical))
                    entries.Add(InterfaceRow(TypeInfoRef(canonical, "runtime interface canonical alias"), table, methods));
                NoteRuntimeMapInterface(group.Key, itf);
            }
            string map = EmitInterfaceTable(sb, $"runtime_itfs_{sequence++}", entries);
            maps.Add($"{{ {group.Key}, {map}, {entries.Count} }}");
            mapped.Add(group.Key);
        }
        foreach (var c in _referencedIntrinsicTis)
        {
            string? shared = ClosedIntrinsicMapPrototype(c);
            if (shared is null || mapped.Contains("&" + c.CppTypeInfoName))
                continue;
            var existing = _intrinsicItfMaps.FirstOrDefault(m => m.TypeInfoSym == shared);
            if (existing.Sym is not null)
                maps.Add($"{{ &{c.CppTypeInfoName}, {existing.Sym}, {existing.Count} }}");
        }
        if (maps.Count == 0)
            return;
        sb.AppendLine($"static const Dn2CppRelationRows runtime_itf_maps[] = {{ {string.Join(", ", maps)} }};");
        _runtimeInterfaceMaps = ("runtime_itf_maps", maps.Count);
    }
}
