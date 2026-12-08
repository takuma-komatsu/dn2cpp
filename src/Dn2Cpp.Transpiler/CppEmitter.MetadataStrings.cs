using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly Dictionary<string, int> _metadataNameIds = new(System.StringComparer.Ordinal);
    private readonly List<string> _metadataNames = new();
    private readonly Dictionary<string, int> _metadataDisplayIds = new(System.StringComparer.Ordinal);
    private readonly List<string> _metadataDisplays = new();
    private int _metadataDisplayBlock = -1;

    private bool _metadataHasPackedText;
    private readonly HashSet<int> _metadataNameAliases = new();
    private readonly HashSet<int> _metadataDisplayAliases = new();

    // Packed rows name ids, not C++ symbols. Only emit aliases consumed by native
    // rows, type info and the display dictionary in other translation units.
    private string InternMetadataName(string text)
    {
        int id = InternMetadataNameId(text);
        _metadataNameAliases.Add(id);
        return "md_name_" + id;
    }

    private string InternMetadataDisplay(string text)
    {
        int id = InternMetadataDisplayId(text);
        _metadataDisplayAliases.Add(id);
        return "md_display_" + id;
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

    private int InternMetadataDisplayId(string text)
    {
        if (!_metadataDisplayIds.TryGetValue(text, out int id))
        {
            id = _metadataDisplays.Count;
            _metadataDisplays.Add(text);
            _metadataDisplayIds[text] = id;
        }
        return id;
    }

    private static bool MetadataDisplayNeedsUtf16(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\0' || ch is >= '\udc00' and <= '\udfff')
                return true;
            if (ch is >= '\ud800' and <= '\udbff')
            {
                if (i + 1 == text.Length || text[i + 1] is < '\udc00' or > '\udfff')
                    return true;
                i++;
            }
        }
        return false;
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

    private static List<string> MetadataDisplayTokens(string display)
    {
        var tokens = new List<string>();
        int start = 0;
        for (int i = 0; i < display.Length; i++)
        {
            char ch = display[i];
            if (ch is not (' ' or ',' or '(' or ')' or '[' or ']' or '&' or '*'))
                continue;
            if (i > start)
                tokens.Add(display.Substring(start, i - start));
            tokens.Add(display.Substring(i, 1));
            start = i + 1;
        }
        if (start < display.Length)
            tokens.Add(display.Substring(start));
        return tokens;
    }

    private sealed class MetadataDisplayRow
    {
        internal readonly int[] Tokens;

        internal MetadataDisplayRow(int[] tokens) => Tokens = tokens;
    }

    private void FinishMetadataStrings(CppOutput output)
    {
        var tokenIds = new Dictionary<string, int>(System.StringComparer.Ordinal);
        var tokens = new List<string>();
        var tokenRows = new List<MetadataDisplayRow>();
        var compressed = new bool[_metadataDisplays.Count];
        var utf16 = new bool[_metadataDisplays.Count];
        int dictionaryBlock = _metadataBlockCount;
        for (int i = 0; i < _metadataDisplays.Count; i++)
        {
            utf16[i] = MetadataDisplayNeedsUtf16(_metadataDisplays[i]);
            if (utf16[i])
            {
                tokenRows.Add(new MetadataDisplayRow(Array.Empty<int>()));
                continue;
            }
            var words = MetadataDisplayTokens(_metadataDisplays[i]);
            var row = new int[words.Count];
            int cost = 1 + MetadataUnsignedLength((ulong)dictionaryBlock) + MetadataUnsignedLength((ulong)row.Length);
            for (int j = 0; j < words.Count; j++)
            {
                if (!tokenIds.TryGetValue(words[j], out int id))
                {
                    id = tokens.Count;
                    tokenIds[words[j]] = id;
                    tokens.Add(words[j]);
                }
                row[j] = id;
                cost += MetadataUnsignedLength((ulong)id);
            }
            tokenRows.Add(new MetadataDisplayRow(row));
            compressed[i] = cost < Encoding.UTF8.GetByteCount(_metadataDisplays[i]) + 1;
        }
        // The dictionary is charged in full, including tokens from rejected rows.
        // Charge pointers plus relocation entries as well as UTF-8 suffix storage.
        // NUL and unpaired surrogates cannot enter the UTF-8 name or token pool.
        var rawNames = _metadataNames.Concat(_metadataDisplays.Where((_, index) => !utf16[index]))
            .Distinct(System.StringComparer.Ordinal).ToArray();
        var packedNames = _metadataNames.Concat(tokens)
            .Concat(_metadataDisplays.Where((_, index) => !utf16[index] && !compressed[index]))
            .Distinct(System.StringComparer.Ordinal).ToArray();
        long packedBytes = MetadataNameLayout(packedNames).Bytes + tokens.Count * 32L + 48;
        for (int i = 0; i < compressed.Length; i++)
            if (compressed[i])
                packedBytes += 1 + MetadataUnsignedLength((ulong)dictionaryBlock)
                    + MetadataUnsignedLength((ulong)tokenRows[i].Tokens.Length)
                    + tokenRows[i].Tokens.Sum(id => MetadataUnsignedLength((ulong)id));
        bool useDictionary = compressed.Any(value => value) && packedBytes < MetadataNameLayout(rawNames).Bytes;
        if (useDictionary)
        {
            _metadataDisplayBlock = _metadataBlockCount++;
            var pointers = new List<string>();
            foreach (string token in tokens)
                pointers.Add(InternMetadataName(token));
            // The private dictionary is referenced by the primary metadata block registry.
            output.Data.AppendLine($"static const char* const md_display_tokens[] = {{ {string.Join(", ", pointers)} }};");
        }
        // Packed fields carry a global one-based id. Offsets are measured by the emitter
        // within their own arrays; no linker-relative subtraction or dynamic initialization.
        var displayOffsets = new uint[_metadataDisplays.Count];
        var rawDisplayNames = new int[_metadataDisplays.Count];
        long displaySize = 0;
        StringBuilder? displayPool = null;
        for (int i = 0; i < _metadataDisplays.Count; i++)
        {
            List<byte>? bytes = null;
            if (utf16[i])
            {
                bytes = new List<byte> { 0xfe };
                WriteMetadataUnsigned(bytes, (ulong)_metadataDisplays[i].Length);
                foreach (char ch in _metadataDisplays[i])
                {
                    bytes.Add((byte)ch);
                    bytes.Add((byte)(ch >> 8));
                }
                ValidateMetadataUtf16Display(bytes, _metadataDisplays[i]);
            }
            else if (useDictionary && compressed[i])
            {
                bytes = new List<byte> { 0xff };
                WriteMetadataUnsigned(bytes, (ulong)_metadataDisplayBlock);
                WriteMetadataUnsigned(bytes, (ulong)tokenRows[i].Tokens.Length);
                foreach (int id in tokenRows[i].Tokens)
                    WriteMetadataUnsigned(bytes, (ulong)id);
                ValidateMetadataDisplay(bytes, _metadataDisplayBlock, tokens, _metadataDisplays[i]);
            }
            if (bytes is not null)
            {
                if (displayPool is null)
                {
                    displayPool = output.BeginDataBlock();
                    displayPool.AppendLine("extern const char md_display_bytes[] = {");
                }
                if (displaySize + bytes.Count > int.MaxValue)
                    throw new InvalidOperationException("Encoded reflection display pool exceeds 2 GiB.");
                if (_metadataDisplayAliases.Contains(i))
                    _metadataHeader.AppendLine($"[[maybe_unused]] static constexpr const char* md_display_{i} = md_display_bytes + {displaySize};");
                displayOffsets[i] = 0x80000000u | (uint)displaySize;
                displaySize += bytes.Count;
                var sb = displayPool;
                sb.Append("    ");
                for (int j = 0; j < bytes.Count; j++)
                {
                    if (j != 0) sb.Append(", ");
                    sb.Append("(char)").Append(bytes[j]);
                }
                sb.AppendLine(",");
            }
            else
            {
                rawDisplayNames[i] = InternMetadataNameId(_metadataDisplays[i]);
                if (_metadataDisplayAliases.Contains(i))
                {
                    _metadataNameAliases.Add(rawDisplayNames[i]);
                    _metadataHeader.AppendLine($"[[maybe_unused]] static constexpr const char* md_display_{i} = md_name_{rawDisplayNames[i]};");
                }
            }
        }
        displayPool?.AppendLine("};");
        var layout = MetadataNameLayout(_metadataNames);
        if (layout.Bytes > int.MaxValue)
            throw new InvalidOperationException("Reflection name pool exceeds 2 GiB.");
        if (_metadataHasPackedText)
        {
            for (int i = 0; i < displayOffsets.Length; i++)
                if ((displayOffsets[i] & 0x80000000u) == 0)
                    displayOffsets[i] = (uint)layout.Offsets[rawDisplayNames[i]];
            EmitTextOffsets(output, "md_name_offsets", layout.Offsets.Select(n => (uint)n));
            EmitTextOffsets(output, "md_display_offsets", displayOffsets);
        }
        if (_methodShapes.Count != 0)
            EmitMethodShapes(output);
        // Image block zero owns the descriptor; the dictionary block shares it.
        if (_metadataHasPackedText || useDictionary)
            output.Data.AppendLine("static const Dn2CppMetadataText md_image_text = { "
                + (useDictionary ? "md_display_tokens" : "nullptr") + ", md_name_pool, "
                + (displayPool is null ? "nullptr" : "md_display_bytes") + ", "
                + (_metadataHasPackedText ? $"md_name_offsets, {_metadataNames.Count}, md_display_offsets, {_metadataDisplays.Count}" : "nullptr, 0, nullptr, 0")
                + (_methodShapes.Count != 0 ? $", md_method_shapes, {_methodShapes.Count}" : "") + " };");
        ValidateMetadataNames(_metadataNames, layout.Offsets, layout.Roots, layout.Bytes);
        var aliases = new StringBuilder();
        aliases.AppendLine($"extern const char md_name_pool[{Math.Max(layout.Bytes, 1)}];");
        if (displaySize != 0)
            aliases.AppendLine($"extern const char md_display_bytes[{displaySize}];");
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
