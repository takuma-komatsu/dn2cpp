using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly Dictionary<string, int> _metadataNameIds = new(System.StringComparer.Ordinal);
    private readonly List<string> _metadataNames = new();
    private bool _metadataHasPackedText;
    private readonly HashSet<int> _metadataNameAliases = new();

    // Packed rows name ids, not C++ symbols. Only emit aliases consumed by native
    // rows and type info in other translation units.
    private string InternMetadataName(string text)
    {
        int id = InternMetadataNameId(text);
        _metadataNameAliases.Add(id);
        return "md_name_" + id;
    }

    private int InternMetadataNameId(string text)
    {
        if (!_metadataNameIds.TryGetValue(text, out int id))
        {
            id = _metadataNames.Count;
            _metadataNames.Add(text);
            _metadataNameIds[text] = id;
        }
        return id;
    }

    private static (long[] Offsets, List<int> Roots, long Bytes) MetadataNameLayout(IReadOnlyList<string> names)
    {
        var reversed = new string[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            char[] chars = names[i].ToCharArray();
            Array.Reverse(chars);
            reversed[i] = new string(chars);
        }
        var order = Enumerable.Range(0, names.Count).OrderBy(i => reversed[i], System.StringComparer.Ordinal).ToArray();
        var offsets = new long[names.Count];
        var roots = new List<int>();
        long bytes = 0;
        int previous = -1;
        for (int i = order.Length - 1; i >= 0; i--)
        {
            int index = order[i];
            if (previous >= 0 && names[previous].EndsWith(names[index], System.StringComparison.Ordinal))
                offsets[index] = offsets[previous] + Encoding.UTF8.GetByteCount(names[previous]) - Encoding.UTF8.GetByteCount(names[index]);
            else
            {
                offsets[index] = bytes;
                bytes += Encoding.UTF8.GetByteCount(names[index]) + 1L;
                roots.Add(index);
            }
            previous = index;
        }
        return (offsets, roots, bytes);
    }

    private void FinishMetadataStrings(CppOutput output)
    {
        var layout = MetadataNameLayout(_metadataNames);
        if (layout.Bytes > int.MaxValue)
            throw new InvalidOperationException("Reflection name pool exceeds 2 GiB.");
        if (_metadataHasPackedText)
            EmitTextOffsets(output, "md_name_offsets", layout.Offsets.Select(n => (uint)n));
        if (_methodShapes.Count != 0)
            EmitMethodShapes(output);
        if (_metadataHasPackedText)
            output.Data.AppendLine("static const Dn2CppMetadataText md_image_text = { "
                + $"md_name_pool, md_name_offsets, {_metadataNames.Count}"
                + (_methodShapes.Count != 0 ? $", md_method_shapes, {_methodShapes.Count}" : "") + " };");
        ValidateMetadataNames(_metadataNames, layout.Offsets, layout.Roots, layout.Bytes);
        var aliases = new StringBuilder();
        aliases.AppendLine($"extern const char md_name_pool[{Math.Max(layout.Bytes, 1)}];");
        for (int i = 0; i < _metadataNames.Count; i++)
            if (_metadataNameAliases.Contains(i))
                aliases.AppendLine($"[[maybe_unused]] static constexpr const char* md_name_{i} = md_name_pool + {layout.Offsets[i]};");
        // Bind diagnostic fragments only after the reflection IDs and pool layout
        // are final. A name missing from metadata stays a dead-strippable literal.
        for (int i = 0; i < _slotNames.Count; i++)
        {
            string name = _slotNames[i];
            string value = _metadataNameIds.TryGetValue(name, out int id)
                ? $"(md_name_pool + {layout.Offsets[id]})" : CppUtf8Literal(name);
            aliases.AppendLine($"#define dn2cpp_slot_name_{i} {value}");
        }
        _metadataHeader.Insert(_metadataStringHeaderOffset, aliases.ToString());
        // Keep the suffix-folded pool contiguous so shared offsets remain valid.
        var pool = output.BeginDataBlock();
        pool.AppendLine("extern const char md_name_pool[] =");
        if (layout.Roots.Count == 0)
            pool.AppendLine("    \"\"");
        for (int i = 0; i < layout.Roots.Count; i++)
            pool.AppendLine("    \"" + CLiteral(_metadataNames[layout.Roots[i]])
                + (i + 1 < layout.Roots.Count ? "\\0" : "") + "\"");
        pool.AppendLine(";");
        EmitStackTraceNames(output, layout.Offsets);
    }

    private void EmitTextOffsets(CppOutput output, string symbol, IEnumerable<uint> offsets)
    {
        _metadataHeader.AppendLine($"extern const uint32_t {symbol}[];");
        var sb = output.BeginDataBlock();
        sb.AppendLine($"extern const uint32_t {symbol}[] = {{");
        int count = 0;
        foreach (uint offset in offsets)
        {
            sb.Append(offset).Append("u,");
            if ((++count & 31) == 0) sb.AppendLine();
        }
        if (count == 0) sb.Append("0");
        sb.AppendLine("};");
    }

    private int _metadataStringHeaderOffset;
}
