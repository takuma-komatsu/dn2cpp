using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly struct MetadataValue
    {
        internal readonly string? Pointer;
        internal readonly ulong Encoded;
        internal readonly bool Present;
        internal readonly string? StringValue;
        internal readonly bool IsSigned;
        internal readonly long SignedNumber;

        private MetadataValue(string? pointer, ulong encoded, bool present = false, string? text = null, bool isSigned = false, long signedNumber = 0)
        {
            Pointer = pointer;
            Encoded = encoded;
            Present = present;
            StringValue = text;
            IsSigned = isSigned;
            SignedNumber = signedNumber;
        }

        internal static MetadataValue Ref(string? expression) =>
            new(expression is null or "nullptr" ? null : expression, 0);
        internal static MetadataValue Signed(long value) => new(null, unchecked((ulong)(value << 1) ^ (ulong)(value >> 63)), isSigned: true, signedNumber: value);
        internal static MetadataValue ExplicitSigned(long value) => new(null, unchecked((ulong)(value << 1) ^ (ulong)(value >> 63)), true, isSigned: true, signedNumber: value);
        internal static MetadataValue Unsigned(ulong value) => new(null, value);
        internal static MetadataValue Text(string? text) => new(null, 0, text: text);
    }

    private sealed class MetadataRow
    {
        internal readonly MetadataValue[] Values;

        internal MetadataRow(MetadataValue[] values) => Values = values;
    }

    private static string MetadataRowsKey(IReadOnlyList<MetadataRow> rows)
    {
        var key = new StringBuilder();
        foreach (MetadataRow record in rows)
        {
            MetadataValue[] row = record.Values;
            key.Append(row.Length).Append(':');
            foreach (MetadataValue value in row)
            {
                string pointer = value.Pointer ?? value.StringValue ?? "";
                key.Append(pointer.Length).Append(':').Append(pointer).Append(':').Append(value.Encoded).Append(value.Present ? '!' : ';').Append(value.StringValue is not null ? 's' : 'p');
            }
        }
        return key.ToString();
    }

    private static int MetadataMemberAttrs(int ilAttrs) =>
        ((ilAttrs & 0x10) != 0 ? 1 : 0) | ((ilAttrs & 7) == 6 ? 2 : (ilAttrs & 7) == 1 ? 4 : 0);

    private static int MetadataFieldAttrs(int ilAttrs) => MetadataMemberAttrs(ilAttrs)
        | ((ilAttrs & 0x20) != 0 ? 8 : 0) | ((ilAttrs & 0x40) != 0 ? 16 : 0);

    private sealed class MetadataBlock
    {
        internal readonly int Id;
        internal readonly Dictionary<string, ulong> PointerIndices = new(System.StringComparer.Ordinal);
        internal readonly List<string> Pointers = new();

        internal MetadataBlock(int id) => Id = id;
    }

    private MetadataBlock? _metadataRootBlock;
    private MetadataBlock? _metadataActiveBlock;
    private int _metadataBlockCount;
    private bool _metadataBlockOpen;
    private bool _metadataNativeRows;
    private readonly List<(string Symbol, int Size)> _metadataMethodRanges = new();
    private readonly List<(string Symbol, int Size)> _metadataCtorRanges = new();
    private readonly Dictionary<string, string[]> _metadataRecordAddresses = new(System.StringComparer.Ordinal);

    private MetadataBlock NewMetadataBlock()
    {
        var block = new MetadataBlock(_metadataBlockCount++);
        _metadataMethodRanges.Add(("nullptr", 0));
        _metadataCtorRanges.Add(("nullptr", 0));
        return block;
    }

    private MetadataBlock RootMetadataBlock => _metadataRootBlock ??= NewMetadataBlock();

    private void BeginMetadataBlock(bool native)
    {
        if (_metadataBlockOpen)
            throw new InvalidOperationException("Nested metadata blocks.");
        _metadataBlockOpen = true;
        _metadataNativeRows = native || !_c.CompressMetadata;
    }

    private void EndMetadataBlock(StringBuilder sb)
    {
        if (!_metadataBlockOpen)
            throw new InvalidOperationException("No active metadata block.");
        if (_metadataActiveBlock is { } block)
            EmitMetadataPointers(sb, block);
        _metadataActiveBlock = null;
        _metadataBlockOpen = false;
        _metadataNativeRows = false;
    }

    private void EmitMetadataPointers(StringBuilder sb, MetadataBlock block)
    {
        string symbol = "md_ptr_" + block.Id;
        _metadataHeader.AppendLine($"extern const void* const {symbol}[];");
        var values = new List<string>();
        foreach (string pointer in block.Pointers)
            values.Add("(const void*)(" + pointer + ")");
        // The live image root makes the codec ABI check survive linker dead stripping.
        // Append after all indexed entries so their original ids do not move.
        if (block.Id == 0)
            values.Add("&dn2cpp_metadata_row_layout_v10");
        if (values.Count == 0)
            values.Add("nullptr");
        sb.AppendLine($"extern const void* const {symbol}[] = {{ {string.Join(", ", values)} }};");
    }

    private void FinishMetadataEncoding(CppOutput output)
    {
        var sb = output.Data;
        _ = RootMetadataBlock;
        FinishMetadataStrings(output);
        EmitMetadataPointers(sb, RootMetadataBlock);
        foreach (var ctors in _metadataCtorRanges)
            if (ctors.Size != 0)
                sb.AppendLine($"extern const uint8_t {ctors.Symbol}[{ctors.Size}];");
        sb.AppendLine("const void* const dn2cpp_metadata_blocks[] = {");
        for (int i = 0; i < _metadataBlockCount; i++)
            sb.AppendLine($"    md_ptr_{i},");
        sb.AppendLine("};");
        sb.AppendLine($"const std::size_t dn2cpp_metadata_block_count = {_metadataBlockCount};");
        EmitMetadataImage(sb);
    }

    // Each group indexes the actually present method/constructor extents of 16
    // blocks. Taking a rank in its mask locates a block's ranges in O(1), without
    // per-block range pointers or any dependence on linker symbol ordering.
    private void EmitMetadataImage(StringBuilder sb)
    {
        var groups = new StringBuilder();
        var extents = new StringBuilder();
        uint count = 0, mask = 0, first = 0;
        for (int i = 0; i < _metadataBlockCount; i++)
        {
            int shift = 2 * (i % 16);
            var method = _metadataMethodRanges[i];
            var ctor = _metadataCtorRanges[i];
            if (method.Size != 0)
            {
                mask |= 1u << shift;
                extents.AppendLine($"    {{ {method.Symbol}, {method.Size} }},");
                count++;
            }
            if (ctor.Size != 0)
            {
                mask |= 2u << shift;
                extents.AppendLine($"    {{ {ctor.Symbol}, {ctor.Size} }},");
                count++;
            }
            if (i % 16 == 15 || i == _metadataBlockCount - 1)
            {
                groups.AppendLine($"    {{ {first}u, {mask}u }},");
                first = count;
                mask = 0;
            }
        }
        if (count != 0)
        {
            sb.AppendLine("static const Dn2CppMetadataExtentGroup md_extent_groups[] = {");
            sb.Append(groups).AppendLine("};");
            sb.AppendLine("static const Dn2CppMetadataExtent md_extents[] = {");
            sb.Append(extents).AppendLine("};");
        }
        sb.AppendLine("const Dn2CppMetadataImage dn2cpp_metadata_image = { "
            + (_metadataHasPackedText ? "&md_image_text" : "nullptr") + ", "
            + (count != 0 ? "md_extent_groups, md_extents" : "nullptr, nullptr") + " };");
    }

    private string MetadataPointer(string expression)
    {
        if (_metadataRecordAddresses.TryGetValue(expression, out var rows))
            return rows[0];
        return expression;
    }

    private static void WriteMetadataUnsigned(List<byte> output, ulong value)
    {
        do
        {
            byte part = (byte)(value & 0x7f);
            value >>= 7;
            output.Add((byte)(part | (value != 0 ? 0x80 : 0)));
        } while (value != 0);
    }

    private static int MetadataUnsignedLength(ulong value)
    {
        int length = 1;
        while (value >= 0x80)
        {
            value >>= 7;
            length++;
        }
        return length;
    }

    private void EmitMetadataTable(StringBuilder sb, string rowType, string symbol,
        IReadOnlyList<MetadataRow> rows, bool external = false, bool? native = null,
        bool shareMethodShape = false, bool useRootBlock = false)
    {
        if (rows.Count == 0)
            throw new InvalidOperationException("An empty metadata table has no address.");
        if (!_c.CompressMetadata || (native ?? _metadataNativeRows))
        {
            // Selected-method catalogs can name method rows from another unit.
            external |= rowType == "Dn2CppMethodInfo"
                && symbol.StartsWith("methtab_", System.StringComparison.Ordinal);
            EmitNativeMetadataTable(sb, rowType, symbol, rows, external);
            return;
        }
        // An owner that emits only shared or native rows needs no registry slot.
        var root = RootMetadataBlock;
        MetadataBlock block = useRootBlock || !_metadataBlockOpen ? root : _metadataActiveBlock ??= NewMetadataBlock();
        var bytes = new List<byte>();
        var addresses = new string[rows.Count];
        string recordSymbol = "md_record_" + symbol;
        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            MetadataValue[] row = rows[rowIndex].Values;
            if (row.Length > 64)
                throw new InvalidOperationException("Metadata schema exceeds its presence mask.");
            addresses[rowIndex] = recordSymbol + " + " + bytes.Count + " + 1";
            int shape = shareMethodShape ? InternRepeatedMethodShape(row) : -1;
            ulong presence = 0;
            var payload = new List<byte>();
            for (int field = 0; field < row.Length; field++)
            {
                MetadataValue value = row[field];
                if (shape >= 0 && (MethodShapeFields & (1UL << field)) != 0)
                {
                    if (field == (int)MethodColumn.MetadataToken)
                    {
                        presence |= 1UL << field;
                        WriteMetadataUnsigned(payload, (ulong)shape * 2 + 1);
                    }
                    continue;
                }
                if (rowType == "Dn2CppFieldInfo" && field == 3)
                {
                    int ilAttrs = (int)((long)(row[8].Encoded >> 1) ^ -((long)row[8].Encoded & 1));
                    if (value.Encoded == MetadataValue.Signed(MetadataFieldAttrs(ilAttrs)).Encoded)
                        continue;
                }
                if (rowType == "Dn2CppMethodInfo" && field == (int)MethodColumn.Attrs)
                {
                    int ilAttrs = (int)row[(int)MethodColumn.IlAttrs].SignedNumber;
                    int derived = MetadataMemberAttrs(ilAttrs) | ((ilAttrs & 0x800) != 0 ? 0x20 : 0)
                        | (row[(int)MethodColumn.GenericParamCount].Encoded != 0 ? 0x40 : 0);
                    if (value.Encoded == MetadataValue.Signed(derived).Encoded)
                        continue;
                }
                ulong encoded = value.Encoded;
                if (value.StringValue is { } text)
                {
                    _metadataHasPackedText = true;
                    encoded = 1UL + (ulong)InternMetadataNameId(text);
                }
                else if (value.Pointer is { } reference)
                {
                    reference = MetadataPointer(reference);
                    if (!block.PointerIndices.TryGetValue(reference, out encoded))
                    {
                        encoded = (ulong)block.Pointers.Count + 1;
                        block.Pointers.Add(reference);
                        block.PointerIndices[reference] = encoded;
                    }
                }
                if (encoded == 0 && !value.Present)
                    continue;
                presence |= 1UL << field;
                WriteMetadataUnsigned(payload, encoded);
            }
            int bodyLength = MetadataUnsignedLength((ulong)block.Id) + MetadataUnsignedLength(presence) + payload.Count;
            int totalLength = bodyLength + 1;
            while (true)
            {
                int next = bodyLength + MetadataUnsignedLength((ulong)totalLength);
                next += next & 1;
                if (next == totalLength)
                    break;
                totalLength = next;
            }
            int start = bytes.Count;
            WriteMetadataUnsigned(bytes, (ulong)block.Id);
            WriteMetadataUnsigned(bytes, (ulong)totalLength);
            WriteMetadataUnsigned(bytes, presence);
            bytes.AddRange(payload);
            while (bytes.Count - start < totalLength)
                bytes.Add(0);
            ValidateMetadataRow(rowType, symbol, rowIndex, row, block, bytes, start);
        }
        _metadataRecordAddresses[symbol] = addresses;
        // A registered extent proves its records live as long as the image; the
        // runtime publishes invoke plans only for records inside one.
        var ranges = rowType != "Dn2CppMethodInfo" ? null
            : symbol.StartsWith("methtab_", System.StringComparison.Ordinal) ? _metadataMethodRanges
            : symbol.StartsWith("ctortab_", System.StringComparison.Ordinal) ? _metadataCtorRanges
            : null;
        if (ranges is not null)
        {
            if (ranges[block.Id].Size != 0)
                throw new InvalidOperationException("A metadata block owns one method table and one constructor table.");
            ranges[block.Id] = (recordSymbol, bytes.Count);
        }
        // Only the registry names constructor records from another unit and it
        // declares them itself, which keeps them out of the shared header.
        if (ranges == _metadataMethodRanges)
            external = true;
        if (external)
            _metadataHeader.AppendLine($"extern const uint8_t {recordSymbol}[{bytes.Count}];");
        sb.Append($"alignas(2) {(external || ranges is not null ? "extern" : "static")} const uint8_t {recordSymbol}[] = {{ ");
        for (int i = 0; i < bytes.Count; i++)
        {
            if (i != 0) sb.Append(", ");
            sb.Append(bytes[i]);
        }
        sb.AppendLine(" };");
        (external ? _metadataHeader : sb).AppendLine($"[[maybe_unused]] static constexpr auto {symbol} = Dn2CppMetadataTable<{rowType}>::from_static({recordSymbol});");
    }

    private void EmitNativeMetadataTable(StringBuilder sb, string rowType, string symbol,
        IReadOnlyList<MetadataRow> rows, bool external)
    {
        string recordSymbol = "md_native_" + symbol;
        var addresses = new string[rows.Count];
        if (external)
            _metadataHeader.AppendLine($"extern const {rowType} {recordSymbol}[{rows.Count}];");
        sb.AppendLine($"{(external ? "extern" : "static")} const {rowType} {recordSymbol}[] = {{");
        for (int i = 0; i < rows.Count; i++)
        {
            addresses[i] = recordSymbol + " + " + i;
            var fields = new List<string>();
            for (int field = 0; field < rows[i].Values.Length; field++)
            {
                var value = rows[i].Values[field];
                string expression;
                if (value.StringValue is { } text)
                    expression = InternMetadataName(text);
                else if (value.Pointer is { } pointer)
                    expression = (rowType == "Dn2CppPropInfo" && field is 3 or 4)
                        || (rowType == "Dn2CppEventInfo" && field is 3 or 4 or 5)
                        ? $"Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({pointer})"
                        : pointer;
                else if (value.IsSigned)
                    expression = value.SignedNumber == long.MinValue
                        ? "(-9223372036854775807LL - 1)" : value.SignedNumber + "LL";
                else
                    expression = value.Encoded == 0 ? "0" : value.Encoded + "ULL";
                fields.Add(expression);
            }
            sb.AppendLine("    { " + string.Join(", ", fields) + " },");
        }
        sb.AppendLine("};");
        _metadataRecordAddresses[symbol] = addresses;
        (external ? _metadataHeader : sb).AppendLine($"[[maybe_unused]] static constexpr Dn2CppMetadataTable<{rowType}> {symbol}{{ {recordSymbol} }};");
    }

    private string MetadataTableKey(IReadOnlyList<MetadataRow> rows) =>
        (!_c.CompressMetadata || _metadataNativeRows ? "native:" : "packed:") + MetadataRowsKey(rows);

    private string MetadataRowAddress(string symbol, int row) => _metadataRecordAddresses[symbol][row];
}
