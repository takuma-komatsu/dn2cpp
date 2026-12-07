namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    // The token holds the shape id; every field containing a local pointer or a
    // closed signature stays in the original row.
    private const ulong MethodShapeFields = 1UL | (1UL << 4) | (1UL << 6) | (1UL << 12)
        | (1UL << 13) | (1UL << 14) | (1UL << 15) | (1UL << 22);
    private readonly Dictionary<string, int> _methodShapeIds = new(System.StringComparer.Ordinal);
    private readonly List<MethodShape> _methodShapes = new();

    private readonly struct MethodShape
    {
        internal readonly int Name, Token, Slot, Flags, ImplFlags, Parameters, Arity, ModifiersKnown;

        internal MethodShape(int name, MetadataValue[] row)
        {
            Name = name;
            Token = (int)row[14].SignedNumber;
            Slot = (int)row[6].SignedNumber;
            Flags = (int)row[12].SignedNumber;
            ImplFlags = (int)row[13].SignedNumber;
            Parameters = (int)row[4].SignedNumber;
            Arity = (int)row[15].SignedNumber;
            ModifiersKnown = (int)row[22].SignedNumber;
        }

        internal string Initializer => $"{(long)Name * 2 + ModifiersKnown}u, {Token}, {Slot}, {Flags}, {ImplFlags}, {Parameters}, {Arity}";

        internal void Expand(ulong[] values)
        {
            values[0] = (ulong)Name;
            values[4] = MetadataValue.Signed(Parameters).Encoded;
            values[6] = MetadataValue.Signed(Slot).Encoded;
            values[12] = MetadataValue.Signed(Flags).Encoded;
            values[13] = MetadataValue.Signed(ImplFlags).Encoded;
            values[14] = MetadataValue.Signed(Token).Encoded;
            values[15] = MetadataValue.Signed(Arity).Encoded;
            values[22] = MetadataValue.Signed(ModifiersKnown).Encoded;
        }
    }

    private int InternRepeatedMethodShape(MetadataValue[] row)
    {
        if (row[0].StringValue is not { } name || row[14].SignedNumber <= 0
            || (ulong)row[12].SignedNumber > ushort.MaxValue || (ulong)row[13].SignedNumber > ushort.MaxValue
            || (ulong)row[4].SignedNumber > ushort.MaxValue || (ulong)row[15].SignedNumber > ushort.MaxValue
            || (ulong)row[22].SignedNumber > 1)
            return -1;
        var shape = new MethodShape(1 + InternMetadataNameId(name), row);
        string key = shape.Initializer;
        if (!_methodShapeIds.TryGetValue(key, out int id))
        {
            // Most small programs never repeat a shape. Only repeated keys earn a table entry.
            _methodShapeIds.Add(key, -1);
            return -1;
        }
        if (id < 0)
        {
            id = _methodShapes.Count;
            _methodShapes.Add(shape);
            _methodShapeIds[key] = id;
        }
        return id;
    }

    private void EmitMethodShapes(CppOutput output)
    {
        _metadataHeader.AppendLine("extern const Dn2CppPackedMethodShape md_method_shapes[];");
        var sb = output.BeginDataBlock();
        sb.AppendLine("extern const Dn2CppPackedMethodShape md_method_shapes[] = {");
        foreach (var shape in _methodShapes)
            sb.AppendLine("    { " + shape.Initializer + " },");
        sb.AppendLine("};");
    }
}
