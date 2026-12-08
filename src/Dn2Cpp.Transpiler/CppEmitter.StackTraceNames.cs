namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly HashSet<(string Body, string Owner, string Method)> _strippedStackNames = new();

    private void NoteStrippedStackNames(ClassInfo cls)
    {
        // Constructor rows remain available to the stack index. Canonical
        // instantiations have no name of their own; use their real method rows.
        if (IsRuntimeTemplateLevel(cls))
            return;
        string owner = Compilation.ReflectionTypeName(cls);
        foreach (var m in cls.Methods)
        {
            if (!_c.Reachable.Contains(m) || IsRuntimeConstructor(m) || IsRuntimeInitializer(m)
                || !HasReflectableMethodArguments(m) || _c.RefusesBackendCall(m)
                || (_backend.ShouldSkipMethodBody(m.DeclaringClass, m) && !_syntheticBodies.Contains(m)))
                continue;
            string body = m.Emittable.CppName;
            if (_definedBodySymbols!.Contains(body))
                _strippedStackNames.Add((body, owner, m.Name));
        }
    }

    private void EmitStackTraceNames(CppOutput output, long[] metadataNameOffsets)
    {
        if (_strippedStackNames.Count == 0)
            return;

        // Keep aliases of shared bodies: the runtime sorts by address and
        // chooses the same deterministic representative as with member rows.
        var rows = _strippedStackNames.OrderBy(row => row.Body, StringComparer.Ordinal)
            .ThenBy(row => row.Owner, StringComparer.Ordinal)
            .ThenBy(row => row.Method, StringComparer.Ordinal).ToArray();
        // Wasm cannot resolve native entries. Do not add the names it would
        // never use to the shared reflection pool or its packed name offsets.
        var extraIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var extraNames = new List<string>();
        void NoteExtraName(string name)
        {
            if (!_metadataNameIds.ContainsKey(name) && extraIds.TryAdd(name, extraNames.Count))
                extraNames.Add(name);
        }
        foreach (var row in rows)
        {
            NoteExtraName(row.Owner);
            NoteExtraName(row.Method);
        }
        var extra = MetadataNameLayout(extraNames);
        if (extra.Bytes > int.MaxValue)
            throw new InvalidOperationException("Native stack name pool exceeds 2 GiB.");
        uint NameRef(string name) => _metadataNameIds.TryGetValue(name, out int id)
            ? (uint)metadataNameOffsets[id]
            : 0x80000000u | (uint)extra.Offsets[extraIds[name]];
        output.Header.AppendLine("#ifndef __EMSCRIPTEN__");
        if (extraNames.Count != 0)
        {
            output.Header.AppendLine("extern const char dn2cpp_stack_name_pool[];");
            var pool = output.BeginDataBlock();
            pool.AppendLine("#ifndef __EMSCRIPTEN__");
            pool.AppendLine("extern const char dn2cpp_stack_name_pool[] =");
            for (int i = 0; i < extra.Roots.Count; i++)
                pool.AppendLine("    \"" + CLiteral(extraNames[extra.Roots[i]])
                    + (i + 1 < extra.Roots.Count ? "\\0" : "") + "\"");
            pool.AppendLine(";");
            pool.AppendLine("#endif");
        }

        const int rowsPerBlock = 512;
        var blocks = new List<(string Symbol, int Count)>();
        for (int start = 0; start < rows.Length; start += rowsPerBlock)
        {
            int count = Math.Min(rowsPerBlock, rows.Length - start);
            string symbol = $"dn2cpp_stack_names_{start / rowsPerBlock}";
            output.Header.AppendLine($"extern const Dn2CppStackName {symbol}[];");
            var sb = output.BeginDataBlock();
            sb.AppendLine("#ifndef __EMSCRIPTEN__");
            sb.AppendLine($"extern const Dn2CppStackName {symbol}[] = {{");
            for (int i = start; i < start + count; i++)
            {
                var row = rows[i];
                sb.AppendLine($"    {{ (const void*)&{row.Body}, {NameRef(row.Owner)}u, {NameRef(row.Method)}u }},");
            }
            sb.AppendLine("};");
            sb.AppendLine("#endif");
            blocks.Add((symbol, count));
        }
        output.Header.AppendLine("#endif");
        var image = output.Data;
        image.AppendLine("#ifndef __EMSCRIPTEN__");
        image.AppendLine("static const Dn2CppStackNameBlock dn2cpp_image_stack_name_blocks[] = {");
        foreach (var (symbol, count) in blocks)
            image.AppendLine($"    {{ {symbol}, {count} }},");
        image.AppendLine("};");
        string extraPool = extraNames.Count != 0 ? "dn2cpp_stack_name_pool" : "nullptr";
        image.AppendLine("static const Dn2CppStackNameImage dn2cpp_image_stack_names = { md_name_pool, "
            + $"{extraPool}, dn2cpp_image_stack_name_blocks, {blocks.Count} }};");
        image.AppendLine("#endif");
    }
}
