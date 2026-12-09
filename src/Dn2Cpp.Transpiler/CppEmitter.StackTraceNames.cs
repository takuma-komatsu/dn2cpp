namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly HashSet<(string Body, ClassInfo Owner, string Method)> _strippedStackNames = new();

    private void NoteStrippedStackNames(ClassInfo cls)
    {
        // Constructor rows remain available to the stack index. Canonical
        // instantiations have no name of their own; use their real method rows.
        if (IsRuntimeTemplateLevel(cls))
            return;
        foreach (var m in cls.Methods)
        {
            if (!_c.Reachable.Contains(m) || IsRuntimeConstructor(m) || IsRuntimeInitializer(m)
                || !HasReflectableMethodArguments(m) || _c.RefusesBackendCall(m)
                || (_backend.ShouldSkipMethodBody(m.DeclaringClass, m) && !_syntheticBodies.Contains(m)))
                continue;
            string body = m.Emittable.CppName;
            if (_definedBodySymbols!.Contains(body))
                _strippedStackNames.Add((body, cls, m.Name));
        }
    }

    private void EmitStackTraceNames(CppOutput output, long[] metadataNameOffsets)
    {
        if (_strippedStackNames.Count == 0)
            return;

        const uint extraTag = 0x80000000u;
        const uint collapsedTag = 0x40000000u;
        int OwnerIndex(ClassInfo owner) => UseStructuralTypeNames && owner.Context.TypeArgs.Length != 0
            && _typeRegistryIndices.TryGetValue("&" + owner.CppTypeInfoName, out int index) ? index : -1;
        string OwnerLiteral(ClassInfo owner) => UseStructuralTypeNames && owner.Context.TypeArgs.Length != 0
            ? TypeDefinitionDiagnosticName(owner) : Compilation.ReflectionTypeName(owner);
        bool CanFoldOwner(ClassInfo owner, int index) => index < 0 || _namelessTypeInfos.Contains(owner.CppTypeInfoName);

        // Retain the original order: reflection rows still precede these, and
        // distinct symbols can acquire one address at link time.
        var rows = _strippedStackNames.OrderBy(row => row.Body, StringComparer.Ordinal)
            .ThenBy(row => row.Owner.FullName, StringComparer.Ordinal)
            .ThenBy(row => row.Owner.Module.AssemblyName, StringComparer.Ordinal)
            .ThenBy(row => row.Method, StringComparer.Ordinal).ToArray();
        var collapsed = new bool[rows.Length];
        int rowCount = 0;
        for (int first = 0; first < rows.Length; )
        {
            var representative = rows[first];
            int end = first + 1;
            while (end < rows.Length && rows[end].Body == representative.Body)
                end++;

            if (end == first + 1)
                rows[rowCount++] = representative;
            else
            {
                int representativeIndex = OwnerIndex(representative.Owner);
                bool canFold = CanFoldOwner(representative.Owner, representativeIndex);
                bool differs = false;
                string? representativeName = representativeIndex < 0 ? OwnerLiteral(representative.Owner) : null;
                // A literal compares by text; a nameless owner compares by identity.
                // Named owners can compare equal to literals while differing from
                // each other. Keep their witnesses for a reflection/ICF winner.
                for (int i = first + 1; i < end && canFold; i++)
                {
                    var alias = rows[i];
                    int index = OwnerIndex(alias.Owner);
                    canFold = CanFoldOwner(alias.Owner, index);
                    differs |= index != representativeIndex || alias.Method != representative.Method
                        || (index < 0 && OwnerLiteral(alias.Owner) != representativeName);
                }
                if (canFold)
                {
                    collapsed[rowCount] = differs;
                    rows[rowCount++] = representative;
                }
                else
                {
                    for (int i = first; i < end; i++)
                        rows[rowCount++] = rows[i];
                }
            }
            first = end;
        }

        // The extra pool is native-only and contains only the retained names.
        var extraIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var extraNames = new List<string>();
        void NoteExtraName(string name)
        {
            if (!_metadataNameIds.ContainsKey(name) && extraIds.TryAdd(name, extraNames.Count))
                extraNames.Add(name);
        }
        for (int i = 0; i < rowCount; i++)
        {
            var row = rows[i];
            if (OwnerIndex(row.Owner) < 0)
                NoteExtraName(OwnerLiteral(row.Owner));
            NoteExtraName(row.Method);
        }
        var extra = MetadataNameLayout(extraNames);
        if (extra.Bytes + _typeRegistryIndices.Count > int.MaxValue)
            throw new InvalidOperationException("Native stack names exceed the 31-bit reference range.");
        uint NameRef(string name) => _metadataNameIds.TryGetValue(name, out int id)
            ? (uint)metadataNameOffsets[id]
            : extraTag | (uint)extra.Offsets[extraIds[name]];
        uint OwnerRef(ClassInfo owner, bool hasAlias)
        {
            int index = OwnerIndex(owner);
            uint name = index < 0 ? NameRef(OwnerLiteral(owner)) : extraTag;
            long offset = index < 0 ? name & ~extraTag : extra.Bytes + index;
            if (offset >= collapsedTag)
                throw new InvalidOperationException("Native stack type name exceeds the 30-bit reference range.");
            return (name & extraTag) | (hasAlias ? collapsedTag : 0u) | (uint)offset;
        }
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
        for (int start = 0; start < rowCount; start += rowsPerBlock)
        {
            int count = Math.Min(rowsPerBlock, rowCount - start);
            string symbol = $"dn2cpp_stack_names_{start / rowsPerBlock}";
            output.Header.AppendLine($"extern const Dn2CppStackName {symbol}[];");
            var sb = output.BeginDataBlock();
            sb.AppendLine("#ifndef __EMSCRIPTEN__");
            sb.AppendLine($"extern const Dn2CppStackName {symbol}[] = {{");
            for (int i = start; i < start + count; i++)
            {
                var row = rows[i];
                sb.AppendLine($"    {{ (const void*)&{row.Body}, {OwnerRef(row.Owner, collapsed[i])}u, {NameRef(row.Method)}u }},");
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
            + $"{extraPool}, dn2cpp_image_stack_name_blocks, {blocks.Count}, {extra.Bytes}u }};");
        image.AppendLine("#endif");
    }
}
