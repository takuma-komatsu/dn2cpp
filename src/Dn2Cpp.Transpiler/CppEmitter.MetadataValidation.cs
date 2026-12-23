using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private static ulong ReadMetadataUnsigned(IReadOnlyList<byte> bytes, ref int position, int limit)
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (position >= limit)
                throw new InvalidOperationException("Truncated metadata integer.");
            byte value = bytes[position++];
            if (shift == 63 && (value & 0xfe) != 0)
                throw new InvalidOperationException("Metadata integer exceeds UInt64.");
            result |= (ulong)(value & 0x7f) << shift;
            if ((value & 0x80) == 0)
                return result;
        }
        throw new InvalidOperationException("Unterminated metadata integer.");
    }

    private static long ReadMetadataSigned(ulong value) =>
        (value & 1) == 0 ? (long)(value / 2) : -1 - (long)(value / 2);

    // Validate while the source row and its pool are still live; no decoded program
    // graph survives the streaming metadata block.
    private void ValidateMetadataRow(string rowType, string symbol, int rowIndex, MetadataValue[] source,
        MetadataBlock block, IReadOnlyList<byte> bytes, int start)
    {
        InvalidOperationException Invalid(string message, int field = -1)
        {
            string column = field < 0 ? "" : rowType switch
            {
                "Dn2CppMethodInfo" => "." + ((MethodColumn)field).ToString(),
                "Dn2CppParamInfo" => "." + ((ParameterColumn)field).ToString(),
                _ => $"[{field}]",
            };
            return new InvalidOperationException($"{symbol}[{rowIndex}]{column}: {message}");
        }

        int position = start;
        ulong blockId = ReadMetadataUnsigned(bytes, ref position, bytes.Count);
        ulong length = ReadMetadataUnsigned(bytes, ref position, bytes.Count);
        if (blockId != (ulong)block.Id || length != (ulong)(bytes.Count - start) || (length & 1) != 0)
            throw Invalid("Invalid metadata record header.");
        int end = start + (int)length;
        ulong presence = ReadMetadataUnsigned(bytes, ref position, end);
        if (source.Length < 64 && (presence >> source.Length) != 0)
            throw Invalid("Metadata presence mask exceeds its schema.");
        var values = new ulong[source.Length];
        for (int field = 0; field < source.Length; field++)
            if ((presence & (1UL << field)) != 0)
                values[field] = ReadMetadataUnsigned(bytes, ref position, end);
        const int token = (int)MethodColumn.MetadataToken;
        if (rowType == "Dn2CppMethodInfo" && (values[token] & 1) != 0)
        {
            ulong shape = values[token] >> 1;
            if (shape >= (ulong)_methodShapes.Count || (presence & MethodShapeFields) != (1UL << token))
                throw Invalid("Invalid shared method metadata shape.", token);
            _methodShapes[(int)shape].Expand(values);
        }
        if (end - position > 1 || (position < end && bytes[position] != 0))
            throw Invalid("Metadata record has an invalid tail.");
        int derivedField = rowType == "Dn2CppFieldInfo" ? 3 : rowType == "Dn2CppMethodInfo" ? (int)MethodColumn.Attrs : -1;
        long derivedAttrs = 0;
        if (derivedField >= 0 && (presence & (1UL << derivedField)) == 0)
        {
            long attributes = ReadMetadataSigned(values[rowType == "Dn2CppFieldInfo" ? 8 : (int)MethodColumn.IlAttrs]);
            long access = attributes & 7;
            derivedAttrs = ((attributes & 0x10) != 0 ? 1 : 0) | (access == 6 ? 2 : access == 1 ? 4 : 0);
            if (rowType == "Dn2CppFieldInfo")
                derivedAttrs += ((attributes & 0x20) != 0 ? 8 : 0) | ((attributes & 0x40) != 0 ? 16 : 0);
            else
                derivedAttrs += ((attributes & 0x800) != 0 ? 0x20 : 0)
                    | (ReadMetadataSigned(values[(int)MethodColumn.GenericParamCount]) > 0 ? 0x40 : 0);
        }
        for (int field = 0; field < source.Length; field++)
        {
            MetadataValue expected = source[field];
            ulong value = values[field];
            bool present = (presence & (1UL << field)) != 0;
            bool derived = field == derivedField && !present;
            if (expected.Present && !present && !derived)
                throw Invalid("Metadata lost an explicit value.", field);
            if (expected.StringValue is { } text)
            {
                var strings = _metadataNames;
                if (value == 0 || value > (ulong)strings.Count || strings[(int)value - 1] != text)
                    throw Invalid("Metadata changed a string value.", field);
            }
            else if (expected.Pointer is { } pointer)
            {
                if (value == 0 || value > (ulong)block.Pointers.Count
                    || block.Pointers[(int)value - 1] != MetadataPointer(pointer))
                    throw Invalid("Metadata changed a pointer value.", field);
            }
            else if (expected.IsSigned)
            {
                if ((derived ? derivedAttrs : ReadMetadataSigned(value)) != expected.SignedNumber)
                    throw Invalid("Metadata changed a signed value.", field);
            }
            else if (value != expected.Encoded)
                throw Invalid("Metadata changed an unsigned or null value.", field);
        }
    }
    private static void ValidateMetadataNames(IReadOnlyList<string> names, long[] offsets, IReadOnlyList<int> roots, long size)
    {
        var bytes = new List<byte>();
        foreach (int root in roots)
        {
            bytes.AddRange(Encoding.UTF8.GetBytes(names[root]));
            bytes.Add(0);
        }
        if (bytes.Count != size)
            throw new InvalidOperationException("Metadata string pool has the wrong size.");
        for (int i = 0; i < names.Count; i++)
        {
            byte[] expected = Encoding.UTF8.GetBytes(names[i]);
            long offset = offsets[i];
            if (offset < 0 || offset + expected.Length >= bytes.Count || bytes[(int)offset + expected.Length] != 0)
                throw new InvalidOperationException("Metadata name has an invalid offset.");
            for (int j = 0; j < expected.Length; j++)
                if (bytes[(int)offset + j] != expected[j])
                    throw new InvalidOperationException("Metadata changed a UTF-8 name.");
        }
    }

}
