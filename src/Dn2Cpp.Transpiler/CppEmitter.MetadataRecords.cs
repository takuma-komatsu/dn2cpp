using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    // Ordinals follow the packed schemas in dn2cpp_metadata.cpp and the native
    // aggregate initializers. Both ordinary and open definition rows use them.
    private enum ParameterColumn
    {
        ParamType, Name, CustomAttrs, CustomAttrCount, IlAttrs,
        RequiredCustomModifiers, RequiredCustomModifierCount,
        OptionalCustomModifiers, OptionalCustomModifierCount, CustomModifiersKnown,
        GenericDefinitionKey, PassKind, PassType, DefaultValue, BindingPointeeType,
        ReflectionSignature, Count,
    }

    private enum MethodColumn
    {
        Name, DeclaringType, ReturnType, Parameters, ParamCount, Attrs, VtableSlot,
        FnPtr, Invoker, CustomAttrs, CustomAttrCount, SigShape, IlAttrs, IlImplAttrs,
        MetadataToken, GenericParamCount, GenericArgs,
        ReturnRequiredCustomModifiers, ReturnRequiredCustomModifierCount, Preservable,
        ReturnOptionalCustomModifiers, ReturnOptionalCustomModifierCount, ReturnCustomModifiersKnown,
        GenericDefinitionReturnKey, GvmRootDepth, GvmRootToken, ReturnPassType, GenericParameters,
        ReturnSignatureType, ReturnBindingPointeeType, ReturnReflectionSignature, DefinitionSignature,
        Initializer, ReturnCustomAttrs, ReturnCustomAttrCount, ConstructorBinding, Count,
    }

    private static MetadataRow ParameterRow(string paramType, string? name,
        (string Expr, int Count) customAttrs, int ilAttrs,
        (string? Expr, int Count) requiredModifiers, (string? Expr, int Count) optionalModifiers,
        bool modifiersKnown, string? genericDefinitionKey, (int Kind, string? Type) pass,
        string defaultValue, string? bindingPointeeType, string? reflectionSignature)
    {
        var row = new MetadataValue[(int)ParameterColumn.Count];
        row[(int)ParameterColumn.ParamType] = MetadataValue.Ref(paramType);
        row[(int)ParameterColumn.Name] = MetadataValue.Text(name);
        row[(int)ParameterColumn.CustomAttrs] = MetadataValue.Ref(customAttrs.Expr);
        row[(int)ParameterColumn.CustomAttrCount] = MetadataValue.Signed(customAttrs.Count);
        row[(int)ParameterColumn.IlAttrs] = MetadataValue.Signed(ilAttrs);
        row[(int)ParameterColumn.RequiredCustomModifiers] = MetadataValue.Ref(requiredModifiers.Expr);
        row[(int)ParameterColumn.RequiredCustomModifierCount] = MetadataValue.Signed(requiredModifiers.Count);
        row[(int)ParameterColumn.OptionalCustomModifiers] = MetadataValue.Ref(optionalModifiers.Expr);
        row[(int)ParameterColumn.OptionalCustomModifierCount] = MetadataValue.Signed(optionalModifiers.Count);
        row[(int)ParameterColumn.CustomModifiersKnown] = MetadataValue.Signed(modifiersKnown ? 1 : 0);
        row[(int)ParameterColumn.GenericDefinitionKey] = MetadataValue.Text(genericDefinitionKey);
        row[(int)ParameterColumn.PassKind] = MetadataValue.Signed(pass.Kind);
        row[(int)ParameterColumn.PassType] = MetadataValue.Ref(pass.Type);
        row[(int)ParameterColumn.DefaultValue] = MetadataValue.Ref(defaultValue);
        row[(int)ParameterColumn.BindingPointeeType] = MetadataValue.Ref(bindingPointeeType);
        row[(int)ParameterColumn.ReflectionSignature] = MetadataValue.Ref(reflectionSignature);
        return new MetadataRow(row);
    }

    private static MetadataRow MethodRow(string name, string declaringType, string returnType,
        (string Expr, int Count) parameters, int attrs, int vtableSlot, string? fnPtr, string? invoker,
        (string Expr, int Count) customAttrs, string? sigShape, int ilAttrs, int ilImplAttrs,
        int metadataToken, int genericParamCount, string? genericArgs,
        (string? Expr, int Count) returnRequiredModifiers, int preservable,
        (string? Expr, int Count) returnOptionalModifiers, bool returnModifiersKnown,
        string? genericDefinitionReturnKey, int gvmRootDepth, int gvmRootToken,
        string? returnPassType, string genericParameters, string? returnSignatureType,
        string? returnBindingPointeeType, string? returnReflectionSignature, string definitionSignature,
        string? initializer, (string Expr, int Count) returnCustomAttrs, int constructorBinding)
    {
        var row = new MetadataValue[(int)MethodColumn.Count];
        row[(int)MethodColumn.Name] = MetadataValue.Text(name);
        row[(int)MethodColumn.DeclaringType] = MetadataValue.Ref(declaringType);
        row[(int)MethodColumn.ReturnType] = MetadataValue.Ref(returnType);
        row[(int)MethodColumn.Parameters] = MetadataValue.Ref(parameters.Expr);
        row[(int)MethodColumn.ParamCount] = MetadataValue.Signed(parameters.Count);
        row[(int)MethodColumn.Attrs] = MetadataValue.ExplicitSigned(attrs);
        row[(int)MethodColumn.VtableSlot] = MetadataValue.Signed(vtableSlot);
        row[(int)MethodColumn.FnPtr] = MetadataValue.Ref(fnPtr);
        row[(int)MethodColumn.Invoker] = MetadataValue.Ref(invoker);
        row[(int)MethodColumn.CustomAttrs] = MetadataValue.Ref(customAttrs.Expr);
        row[(int)MethodColumn.CustomAttrCount] = MetadataValue.Signed(customAttrs.Count);
        row[(int)MethodColumn.SigShape] = MetadataValue.Text(sigShape);
        row[(int)MethodColumn.IlAttrs] = MetadataValue.Signed(ilAttrs);
        row[(int)MethodColumn.IlImplAttrs] = MetadataValue.Signed(ilImplAttrs);
        row[(int)MethodColumn.MetadataToken] = MetadataValue.Signed(metadataToken);
        row[(int)MethodColumn.GenericParamCount] = MetadataValue.Signed(genericParamCount);
        row[(int)MethodColumn.GenericArgs] = MetadataValue.Ref(genericArgs);
        row[(int)MethodColumn.ReturnRequiredCustomModifiers] = MetadataValue.Ref(returnRequiredModifiers.Expr);
        row[(int)MethodColumn.ReturnRequiredCustomModifierCount] = MetadataValue.Signed(returnRequiredModifiers.Count);
        row[(int)MethodColumn.Preservable] = MetadataValue.Signed(preservable);
        row[(int)MethodColumn.ReturnOptionalCustomModifiers] = MetadataValue.Ref(returnOptionalModifiers.Expr);
        row[(int)MethodColumn.ReturnOptionalCustomModifierCount] = MetadataValue.Signed(returnOptionalModifiers.Count);
        row[(int)MethodColumn.ReturnCustomModifiersKnown] = MetadataValue.Signed(returnModifiersKnown ? 1 : 0);
        row[(int)MethodColumn.GenericDefinitionReturnKey] = MetadataValue.Text(genericDefinitionReturnKey);
        row[(int)MethodColumn.GvmRootDepth] = MetadataValue.Signed(gvmRootDepth);
        row[(int)MethodColumn.GvmRootToken] = MetadataValue.Signed(gvmRootToken);
        row[(int)MethodColumn.ReturnPassType] = MetadataValue.Ref(returnPassType);
        row[(int)MethodColumn.GenericParameters] = MetadataValue.Ref(genericParameters);
        row[(int)MethodColumn.ReturnSignatureType] = MetadataValue.Ref(returnSignatureType);
        row[(int)MethodColumn.ReturnBindingPointeeType] = MetadataValue.Ref(returnBindingPointeeType);
        row[(int)MethodColumn.ReturnReflectionSignature] = MetadataValue.Ref(returnReflectionSignature);
        row[(int)MethodColumn.DefinitionSignature] = MetadataValue.Ref(definitionSignature);
        row[(int)MethodColumn.Initializer] = MetadataValue.Ref(initializer);
        row[(int)MethodColumn.ReturnCustomAttrs] = MetadataValue.Ref(returnCustomAttrs.Expr);
        row[(int)MethodColumn.ReturnCustomAttrCount] = MetadataValue.Signed(returnCustomAttrs.Count);
        row[(int)MethodColumn.ConstructorBinding] = MetadataValue.Signed(constructorBinding);
        return new MetadataRow(row);
    }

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
