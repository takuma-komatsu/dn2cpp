using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private sealed class TypeMetadata
    {
        internal bool Native;
        internal string? Name = "";
        internal string Base = "nullptr", Vtable = "nullptr", Interfaces = "nullptr";
        internal string ToStringFn = "nullptr", HashFn = "nullptr", EqualsFn = "nullptr";
        internal string GenericDef = "nullptr", GenericArgs = "nullptr", EnumUnderlying = "nullptr", ElementType = "nullptr";
        internal string FinalizeFn = "nullptr", Rgctx = "nullptr";
        internal string? TypeObjectOwner;
        internal string InstanceSize = "0", Flags = "0";
        internal int InterfaceCount, GenericArgCount, ArrayRank, VarianceMask;
        internal string Fields = "nullptr", Methods = "nullptr", Ctors = "nullptr", Props = "nullptr", Events = "nullptr", CustomAttrs = "nullptr";
        internal int FieldCount, MethodCount, CtorCount, PropCount, EventCount, CustomAttrCount;
        internal string EnumMembers = "nullptr", NestedTypes = "nullptr";
        internal string? AssemblyName;
        internal int EnumMemberCount, NestedCount, MetadataToken;
        internal uint IlAttrs;
        internal string? DefaultMemberName, EventSourceName, EventSourceGuid;
        internal string? GenericParamNames, DefinitionKey;
        internal string Initializer = "nullptr";
        internal ModeledSize? MarshalSize;
        internal int Activation;
        internal string EnsureInitializer = "nullptr";
    }

    private readonly Dictionary<(string GenericDef, bool Native, string Values), string> _sharedGenericTypeRows = new();
    // Only describe the exact handle we emitted. Runtime-owned aliases and writable
    // signature-template slots must still be searched in normal registry order.
    private readonly Dictionary<string, string?> _aotGenericRegistryDefinitions = new(StringComparer.Ordinal);

    private void EmitTypeInfo(StringBuilder sb, string symbol, TypeMetadata data, bool writable = false)
    {
        bool definition = data.Flags.Contains("DN2CPP_TF_GENERICDEF", StringComparison.Ordinal);
        if (!writable)
            _aotGenericRegistryDefinitions["&" + symbol] = definition || data.GenericDef == "nullptr" ? null : data.GenericDef;
        if (definition && _strippedGenericMetadata.Contains(data.DefinitionKey ?? data.Name!))
            data.Flags = "(" + data.Flags + " | DN2CPP_TF_METADATA_STRIPPED)";
        var coldValues = new List<MetadataValue> {
            MetadataValue.Ref(data.Fields), MetadataValue.Signed(data.FieldCount), MetadataValue.Ref(data.Methods), MetadataValue.Signed(data.MethodCount),
            MetadataValue.Ref(data.Ctors), MetadataValue.Signed(data.CtorCount), MetadataValue.Ref(data.Props), MetadataValue.Signed(data.PropCount),
            MetadataValue.Ref(data.CustomAttrs), MetadataValue.Signed(data.CustomAttrCount), MetadataValue.Ref(data.EnumMembers), MetadataValue.Signed(data.EnumMemberCount),
            MetadataValue.Ref(data.NestedTypes), MetadataValue.Signed(data.NestedCount), MetadataValue.Text(data.AssemblyName),
            MetadataValue.Unsigned(data.IlAttrs), MetadataValue.Signed(data.MetadataToken), MetadataValue.Text(data.DefaultMemberName),
            MetadataValue.Signed(data.MarshalSize?.Size64 ?? 0), MetadataValue.Text(data.EventSourceName), MetadataValue.Text(data.EventSourceGuid),
            MetadataValue.Text(data.GenericParamNames), MetadataValue.Ref(data.Initializer),
            MetadataValue.Ref(_genericMetadata.TryGetValue(data.Flags.Contains("DN2CPP_TF_GENERICDEF", StringComparison.Ordinal)
                ? "generic:" + (data.DefinitionKey ?? data.Name) : "type:" + symbol, out var genericMetadata) ? genericMetadata : "nullptr"),
            MetadataValue.Ref(data.Events), MetadataValue.Signed(data.EventCount),
        };
        // Trailing and unset for most types, so they are spelled only up to the last one
        // set and every other record keeps its bytes.
        if (data.Activation != 0 || data.EnsureInitializer != "nullptr")
            coldValues.Add(MetadataValue.Signed(data.Activation));
        if (data.EnsureInitializer != "nullptr")
            coldValues.Add(MetadataValue.Ref(data.EnsureInitializer));
        MetadataValue[] cold = coldValues.ToArray();
        bool hasCold = cold.Any(value => value.Pointer is not null || value.StringValue is not null || value.Encoded != 0);
        string coldHandle = hasCold
            ? $"Dn2CppMetadataHandle<Dn2CppTypeReflection>::from_raw({EmitTypeReflectionRow(sb, "refl_" + symbol, data, cold)})"
            : "nullptr";
        if (data.Name is null)
            _namelessTypeInfos.Add(symbol);
        string typeObject = "nullptr";
        if (data.TypeObjectOwner is { } owner)
        {
            if (owner == "&" + symbol)
            {
                typeObject = $"Dn2CppTypeObjectSlot::baked({owner})";
                if (!writable)
                    _c.PendingEmbeddedTypeObjects?.Remove(symbol);
            }
            else
            {
                // Startup copies this record into a runtime-owned handle. Both records
                // must name the same System.Type, not two embedded copies of it.
                sb.AppendLine($"static const Dn2CppType ty_{symbol} = {{ {{ &dn2cpp_type_type }}, {owner} }};");
                typeObject = "&ty_" + symbol;
            }
        }
        string enumOrFinalizer = data.FinalizeFn;
        if (data.EnumUnderlying != "nullptr")
        {
            if (enumOrFinalizer != "nullptr")
                throw new InvalidOperationException($"Enum {symbol} cannot have a finalizer.");
            enumOrFinalizer = $"Dn2CppEnumOrFinalizer::for_enum({data.EnumUnderlying})";
        }
        string[] hot = {
            data.Name is null ? "nullptr" : InternMetadataName(data.Name), data.Base, data.Vtable, data.Interfaces, data.ToStringFn, data.HashFn, data.EqualsFn,
            data.GenericDef, data.GenericArgs, enumOrFinalizer, data.ElementType, data.Rgctx, typeObject,
            data.InstanceSize, data.InterfaceCount.ToString(), data.Flags, data.GenericArgCount.ToString(), data.ArrayRank.ToString(), data.VarianceMask.ToString(),
            coldHandle,
        };
        string qualifier = writable ? "" : "const ";
        sb.AppendLine($"{qualifier}Dn2CppTypeInfo {symbol} = {{ {string.Join(", ", hot)} }};");
    }

    private string EmitTypeReflectionRow(StringBuilder sb, string symbol, TypeMetadata data, MetadataValue[] cold)
    {
        const string rowType = "Dn2CppTypeReflection";
        var rows = new[] { new MetadataRow(cold) };
        if (data.MarshalSize is { Size32: { } size32 } extent && size32 != extent.Size64)
        {
            sb.AppendLine("#if INTPTR_MAX == INT64_MAX");
            EmitMetadataTable(sb, rowType, symbol, rows, native: data.Native);
            sb.AppendLine("#else");
            cold[18] = MetadataValue.Signed(size32);
            EmitMetadataTable(sb, rowType, symbol, rows, native: data.Native);
            sb.AppendLine("#endif");
        }
        else if (data.GenericArgCount > 0 && data.GenericDef != "nullptr" && cold.All(value => value.Pointer is null))
        {
            // Type identity is the owning TypeInfo, not the address of its cold record.
            // Rows without local pointers can use the image root block across translation units.
            bool native = !_c.CompressMetadata || data.Native;
            var key = (data.GenericDef, native, MetadataRowsKey(rows));
            if (!_sharedGenericTypeRows.TryGetValue(key, out var address))
            {
                EmitMetadataTable(sb, rowType, symbol, rows, external: true, native: native, useRootBlock: true);
                address = MetadataRowAddress(symbol, 0);
                _sharedGenericTypeRows.Add(key, address);
            }
            return address;
        }
        else
            EmitMetadataTable(sb, rowType, symbol, rows, native: data.Native);
        return MetadataRowAddress(symbol, 0);
    }
}
