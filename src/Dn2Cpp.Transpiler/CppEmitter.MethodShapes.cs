namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    // The token holds the shape id; every field containing a local pointer or a
    // closed signature stays in the original row.
    private const ulong MethodShapeFields =
        (1UL << (int)MethodColumn.Name) | (1UL << (int)MethodColumn.ParamCount)
        | (1UL << (int)MethodColumn.VtableSlot) | (1UL << (int)MethodColumn.IlAttrs)
        | (1UL << (int)MethodColumn.IlImplAttrs) | (1UL << (int)MethodColumn.MetadataToken)
        | (1UL << (int)MethodColumn.GenericParamCount) | (1UL << (int)MethodColumn.ReturnCustomModifiersKnown);
    private readonly Dictionary<string, int> _methodShapeIds = new(System.StringComparer.Ordinal);
    private readonly List<MethodShape> _methodShapes = new();

    private readonly struct MethodShape
    {
        internal readonly int Name, Token, Slot, Flags, ImplFlags, Parameters, Arity, ModifiersKnown;

        internal MethodShape(int name, MetadataValue[] row)
        {
            Name = name;
            Token = (int)row[(int)MethodColumn.MetadataToken].SignedNumber;
            Slot = (int)row[(int)MethodColumn.VtableSlot].SignedNumber;
            Flags = (int)row[(int)MethodColumn.IlAttrs].SignedNumber;
            ImplFlags = (int)row[(int)MethodColumn.IlImplAttrs].SignedNumber;
            Parameters = (int)row[(int)MethodColumn.ParamCount].SignedNumber;
            Arity = (int)row[(int)MethodColumn.GenericParamCount].SignedNumber;
            ModifiersKnown = (int)row[(int)MethodColumn.ReturnCustomModifiersKnown].SignedNumber;
        }

        internal string Initializer => $"{(long)Name * 2 + ModifiersKnown}u, {Token}, {Slot}, {Flags}, {ImplFlags}, {Parameters}, {Arity}";

        internal void Expand(ulong[] values)
        {
            values[(int)MethodColumn.Name] = (ulong)Name;
            values[(int)MethodColumn.ParamCount] = MetadataValue.Signed(Parameters).Encoded;
            values[(int)MethodColumn.VtableSlot] = MetadataValue.Signed(Slot).Encoded;
            values[(int)MethodColumn.IlAttrs] = MetadataValue.Signed(Flags).Encoded;
            values[(int)MethodColumn.IlImplAttrs] = MetadataValue.Signed(ImplFlags).Encoded;
            values[(int)MethodColumn.MetadataToken] = MetadataValue.Signed(Token).Encoded;
            values[(int)MethodColumn.GenericParamCount] = MetadataValue.Signed(Arity).Encoded;
            values[(int)MethodColumn.ReturnCustomModifiersKnown] = MetadataValue.Signed(ModifiersKnown).Encoded;
        }
    }

    private int InternRepeatedMethodShape(MetadataValue[] row)
    {
        if (row[(int)MethodColumn.Name].StringValue is not { } name || row[(int)MethodColumn.MetadataToken].SignedNumber <= 0
            || (ulong)row[(int)MethodColumn.IlAttrs].SignedNumber > ushort.MaxValue
            || (ulong)row[(int)MethodColumn.IlImplAttrs].SignedNumber > ushort.MaxValue
            || (ulong)row[(int)MethodColumn.ParamCount].SignedNumber > ushort.MaxValue
            || (ulong)row[(int)MethodColumn.GenericParamCount].SignedNumber > ushort.MaxValue
            || (ulong)row[(int)MethodColumn.ReturnCustomModifiersKnown].SignedNumber > 1)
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
