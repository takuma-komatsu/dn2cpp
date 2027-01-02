using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private sealed partial class TypeMetadataEmitter
    {
        private readonly HashSet<string> _notedDefinitionMembers = new(StringComparer.Ordinal);

        private void NoteGenericDefinitionMemberTypes()
        {
            while (true)
            {
                var pending = _constraintDefinitions.Where(p => p.Key.StartsWith("generic:", StringComparison.Ordinal)
                    && !_notedDefinitionMembers.Contains(p.Key)).ToList();
                if (pending.Count == 0)
                    break;
                foreach (var pair in pending)
                {
                    _notedDefinitionMembers.Add(pair.Key);
                    var owner = pair.Value;
                    var reader = owner.Module.Reader;
                    var definition = reader.GetTypeDefinition(owner.Handle);
                    var provider = new ConstraintProvider(_c);
                    foreach (var handle in definition.GetMethods())
                    {
                        var method = reader.GetMethodDefinition(handle);
                        var signature = method.DecodeSignature(provider, null);
                        NoteConstraintSignature(signature.ReturnType);
                        foreach (var parameter in signature.ParameterTypes)
                            NoteConstraintSignature(parameter);
                        foreach (var parameter in method.GetGenericParameters())
                            foreach (var constraint in ConstraintTypes(owner.Module, parameter))
                                NoteConstraintSignature(constraint);
                    }
                    foreach (var handle in definition.GetFields())
                        NoteConstraintSignature(reader.GetFieldDefinition(handle).DecodeSignature(provider, null));
                    foreach (var handle in definition.GetEvents())
                        NoteConstraintSignature(provider.Decode(owner.Module, reader.GetEventDefinition(handle).Type));
                }
            }
        }

        // Nested declarations are definition identities even on a closed owner.
        // Only already-retained handles enter the table; no member body is admitted here.
        private (string Expr, int Count) NestedTypeTable(Module module, TypeDefinitionHandle handle, string stem)
        {
            var entries = new List<string>();
            foreach (var nestedHandle in module.Reader.GetTypeDefinition(handle).GetNestedTypes())
            {
                var definition = module.Reader.GetTypeDefinition(nestedHandle);
                if (definition.GetGenericParameters().Count != 0)
                {
                    string name = _c.GenericDefinitionKey(module, nestedHandle);
                    if (_c.TypeofOpenGenericDefs.ContainsKey(name) || _e._genericDefSyms.ContainsKey(name)
                        || _e.TopoOrder().Where(c => !c.IsEnum).Concat(_emittedEnums).Any(c => c.Module == module
                            && c.Handle == nestedHandle && !_e.IsCanonicalWorld(c) && _e.GenericDefInfo(c) is not null))
                        entries.Add("&gendef_" + CppNaming.GenericDefinitionStem(name));
                }
                else if (module.ClassMap.TryGetValue(nestedHandle, out var nested)
                    && (nested.IsEnum ? _emittedEnums.Contains(nested) : _e._emit.Contains(nested)))
                    entries.Add(_e.TypeInfoRef(nested, "nested-type table row"));
            }
            if (entries.Count == 0)
                return ("nullptr", 0);
            // The TypeInfo entries carry identity, so identical tables can share storage.
            var pool = _unit.NestedTypeTables;
            string initializer = string.Join(", ", entries);
            if (pool.TryGetValue(initializer, out string? pooled))
                return (pooled, entries.Count);
            string symbol = "nested_" + stem;
            _sb.AppendLine($"static const Dn2CppTypeInfo* const {symbol}[] = {{ {initializer} }};");
            pool.Add(initializer, symbol);
            return (symbol, entries.Count);
        }

        private TypeMetadata GenericDefinitionMembers(TypeMetadata data)
        {
            string key = data.DefinitionKey ?? data.Name!;
            var owner = _constraintDefinitions.GetValueOrDefault("generic:" + key);
            bool available = owner is not null && !_e._strippedGenericMetadata.Contains(key);
            if (_c.OpenGenericDefHandleByName(key) is { } nestedOwner)
            {
                string nestedStem = "gendef_" + CppNaming.GenericDefinitionStem(key);
                (data.NestedTypes, data.NestedCount) = NestedTypeTable(nestedOwner.Module, nestedOwner.Handle, nestedStem);
                if (Compilation.EnumStorage(nestedOwner.Module, nestedOwner.Handle) is { } storage)
                {
                    bool native = _e._metadataNativeRows;
                    _e._metadataNativeRows = data.Native;
                    (data.EnumUnderlying, data.EnumMembers, data.EnumMemberCount) =
                        RenderEnumMembers(nestedOwner.Module, nestedOwner.Handle, storage, nestedStem);
                    _e._metadataNativeRows = native;
                    data.Flags = "(" + data.Flags + " | DN2CPP_TF_ENUM | DN2CPP_TF_VALUETYPE"
                        + (EnumHasFlagsAttribute(nestedOwner.Module, nestedOwner.Handle) ? " | DN2CPP_TF_FLAGS)" : ")");
                }
                // The definition's flags and attributes survive even when only its identity
                // is retained.
                bool context = _c.IsNullableContextEnclosure(key);
                bool read = _c.ReadsAttributes && _c.IsUserModule(nestedOwner.Module);
                var pseudo = Compilation.PseudoAttributesOf((System.Reflection.TypeAttributes)data.IlAttrs)
                    & _c.DemandedPseudoAttributes;
                if (!available && (read || context || pseudo != Compilation.PseudoAttributes.None
                    && _c.KeepsTypeAttributeMetadata(nestedOwner.Module, nestedOwner.Handle)))
                {
                    var type = nestedOwner.Module.Reader.GetTypeDefinition(nestedOwner.Handle);
                    bool native = _e._metadataNativeRows;
                    _e._metadataNativeRows = data.Native;
                    (data.CustomAttrs, data.CustomAttrCount) = _e.BuildAttrTable(_sb, "context_" + CppNaming.GenericDefinitionStem(key),
                        nestedOwner.Module, read || context ? type.GetCustomAttributes() : null,
                        read ? Compilation.AttributeRows.All : Compilation.AttributeRows.NullableContext, pseudo);
                    _e._metadataNativeRows = native;
                    data.IlAttrs = (uint)type.Attributes;
                    data.MetadataToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(nestedOwner.Handle);
                    if (context && owner is null && _c.TrimsReflection)
                        _e._strippedGenericMetadata.Add(key);
                }
            }
            if (owner is null)
                return data;
            var reader = owner.Module.Reader;
            var definition = reader.GetTypeDefinition(owner.Handle);
            string stem = CppNaming.GenericDefinitionStem(key);
            string declaring = "&gendef_" + stem;
            if (available)
                data.Flags = "(" + data.Flags + " | DN2CPP_TF_OBJECT_MEMBER_ROWS)";
            bool attributes = available && _c.KeepsTypeAttributeMetadata(owner.Module, owner.Handle);
            bool previousNative = _e._metadataNativeRows;
            _e._metadataNativeRows = data.Native;
            var methods = new List<MetadataRow>();
            var constructors = new List<MetadataRow>();
            var addresses = new Dictionary<MethodDefinitionHandle, string>();
            bool identityOnly = IsIdentityOnlyDefinition("generic:" + key);
            var provider = new ConstraintProvider(_c);
            var lastBareCtor = RawConstructor.LastBareDefault(reader, owner.Handle).Handle;
            foreach (var handle in definition.GetMethods())
            {
                var ctor = new RawConstructor(reader, handle);
                var method = ctor.Method;
                string name = reader.GetString(method.Name);
                bool constructor = ctor.IsInstance || ctor.IsInitializer;
                if (identityOnly && constructor)
                    data.Activation |= CtorRowsTrimmed;
                if (!available && (identityOnly || !constructor))
                    continue;
                var signature = method.DecodeSignature(provider, null);
                int genericArity = method.GetGenericParameters().Count;
                string symbol = "definition_" + stem + "_" + System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle);
                var methodAttributes = attributes ? _e.BuildAttrTable(_sb, symbol, owner.Module, method.GetCustomAttributes()) : (Expr: "nullptr", Count: 0);
                (string Expr, int Count) returnAttributes = ("nullptr", 0);
                if (attributes)
                    foreach (var parameterHandle in method.GetParameters())
                    {
                        var parameter = reader.GetParameter(parameterHandle);
                        if (parameter.SequenceNumber == 0)
                            returnAttributes = _e.BuildAttrTable(_sb, symbol + "_return", owner.Module,
                                parameter.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(parameter.Attributes));
                    }
                var parameters = method.GetParameters().Where(p => reader.GetParameter(p).SequenceNumber > 0)
                    .ToDictionary(p => reader.GetParameter(p).SequenceNumber - 1);
                var parameterRows = new List<MetadataRow>();
                for (int i = 0; i < signature.ParameterTypes.Length; i++)
                {
                    bool hasParameter = parameters.TryGetValue(i, out var parameterHandle);
                    var parameter = hasParameter ? reader.GetParameter(parameterHandle) : default;
                    string? parameterName = !hasParameter || parameter.Name.IsNil ? null : reader.GetString(parameter.Name);
                    var parameterAttributes = attributes && hasParameter ? _e.BuildAttrTable(_sb, symbol + "_param_" + i,
                        owner.Module, parameter.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(parameter.Attributes))
                        : (Expr: "nullptr", Count: 0);
                    string defaultValue = hasParameter ? RenderParameterDefault(owner.Module, parameterHandle,
                        signature.ParameterTypes[i].Primitive ?? TypeDesc.MakePrimitive(PrimitiveTypeCode.Object), symbol + "_default_" + i) : "nullptr";
                    parameterRows.Add(ParameterRow(
                        paramType: "&dn2cpp_object_type", name: parameterName,
                        customAttrs: parameterAttributes, ilAttrs: hasParameter ? (int)parameter.Attributes : 0,
                        requiredModifiers: default, optionalModifiers: default, modifiersKnown: false,
                        genericDefinitionKey: "symbolic", pass: default, defaultValue: defaultValue,
                        bindingPointeeType: null, reflectionSignature: null));
                }
                string parameterTable = parameterRows.Count == 0 ? "nullptr" : symbol + "_params";
                if (parameterRows.Count > 0)
                    _e.EmitMetadataTable(_sb, "Dn2CppParamInfo", parameterTable, parameterRows);
                string definitionSignature = RenderMethodDefinitionSignature(signature);
                var rows = constructor ? constructors : methods;
                if (!constructor)
                    addresses[handle] = rows.Count.ToString();
                int attrs = MetadataMemberAttrs((int)method.Attributes) | (genericArity == 0 ? 0 : 0x40)
                    | ((method.Attributes & System.Reflection.MethodAttributes.SpecialName) != 0 ? 0x20 : 0);
                if (ctor.IsInstance && !method.Signature.IsNil && signature.ParameterTypes.Length == 0
                    && handle != lastBareCtor)
                    attrs |= 0x8;
                rows.Add(MethodRow(
                    name: name, declaringType: declaring, returnType: "&dn2cpp_object_type",
                    parameters: (parameterTable, signature.ParameterTypes.Length), attrs: attrs,
                    vtableSlot: -1, fnPtr: null, invoker: null, customAttrs: methodAttributes, sigShape: null,
                    ilAttrs: (int)method.Attributes, ilImplAttrs: (int)method.ImplAttributes,
                    metadataToken: System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle),
                    genericParamCount: genericArity, genericArgs: null,
                    returnRequiredModifiers: default, preservable: 0,
                    returnOptionalModifiers: default, returnModifiersKnown: false,
                    genericDefinitionReturnKey: "symbolic", gvmRootDepth: 0, gvmRootToken: 0,
                    returnPassType: null,
                    genericParameters: RenderFormalParameters(owner.Module, method.GetGenericParameters(), ConstraintRecipeUse.MethodParameter),
                    returnSignatureType: null, returnBindingPointeeType: null, returnReflectionSignature: null,
                    definitionSignature: definitionSignature, initializer: null, returnCustomAttrs: returnAttributes,
                    constructorBinding: ConstructorBindingFlags(name, signature.Header,
                        signature.ParameterTypes.Length != 0 && signature.ParameterTypes[signature.ParameterTypes.Length - 1].Kind == 6,
                        reader, parameters.GetValueOrDefault(signature.ParameterTypes.Length - 1))));
            }
            if (methods.Count > 0)
                _e.EmitMetadataTable(_sb, "Dn2CppMethodInfo", data.Methods = "definition_" + stem + "_methods", methods);
            if (constructors.Count > 0)
                _e.EmitMetadataTable(_sb, "Dn2CppMethodInfo", data.Ctors = "definition_" + stem + "_ctors", constructors);
            foreach (var handle in addresses.Keys.ToList())
                addresses[handle] = _e.MetadataRowAddress(data.Methods, int.Parse(addresses[handle]));
            data.MethodCount = methods.Count;
            data.CtorCount = constructors.Count;
            var fields = new List<MetadataRow>();
            if (available)
                foreach (var handle in definition.GetFields())
                {
                    var field = reader.GetFieldDefinition(handle);
                    string name = reader.GetString(field.Name);
                    var fieldAttributes = attributes ? _e.BuildAttrTable(_sb, "definition_" + stem + "_field_" + fields.Count,
                        owner.Module, field.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(field.Attributes))
                        : (Expr: "nullptr", Count: 0);
                    var signature = field.DecodeSignature(provider, null);
                    string type = signature.Primitive is { } leaf ? _e.FieldTypeInfoExpr(leaf, _emittedEnums) : "&dn2cpp_object_type";
                    var literal = (field.Attributes & System.Reflection.FieldAttributes.Literal) != 0
                        ? RenderLiteral(owner.Module, signature.Primitive ?? TypeDesc.MakePrimitive(PrimitiveTypeCode.Object),
                            "definition_" + stem + "_constant_" + System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle), handle, type)
                        : (Get: "nullptr", Bits: 0L);
                    fields.Add(new MetadataRow(new[] {
                        MetadataValue.Text(name), MetadataValue.Ref(declaring), MetadataValue.Ref(type), MetadataValue.ExplicitSigned(MetadataFieldAttrs((int)field.Attributes)),
                        MetadataValue.Ref(literal.Get), MetadataValue.Ref("nullptr"), MetadataValue.Ref(fieldAttributes.Expr), MetadataValue.Signed(fieldAttributes.Count), MetadataValue.Signed((int)field.Attributes),
                        MetadataValue.Signed(System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle)), MetadataValue.Signed(literal.Bits),
                        MetadataValue.Ref("nullptr"), MetadataValue.Ref(RenderConstraintSignature(signature, ConstraintRecipeUse.FieldType)),
                    }));
                }
            if (fields.Count > 0)
                _e.EmitMetadataTable(_sb, "Dn2CppFieldInfo", data.Fields = "definition_" + stem + "_fields", fields);
            data.FieldCount = fields.Count;
            var properties = new List<MetadataRow>();
            if (available)
                foreach (var handle in definition.GetProperties())
                {
                    var property = reader.GetPropertyDefinition(handle);
                    var accessors = property.GetAccessors();
                    string getter = addresses.TryGetValue(accessors.Getter, out var g) ? g : "nullptr";
                    string setter = addresses.TryGetValue(accessors.Setter, out var s) ? s : "nullptr";
                    if (getter == "nullptr" && setter == "nullptr")
                        continue;
                    int attrs = PropertyAccessorAttrs(reader, accessors.Getter, accessors.Setter);
                    string name = reader.GetString(property.Name);
                    var propertyAttributes = attributes ? _e.BuildAttrTable(_sb, "definition_" + stem + "_property_" + properties.Count,
                        owner.Module, property.GetCustomAttributes()) : (Expr: "nullptr", Count: 0);
                    properties.Add(new MetadataRow(new[] {
                        MetadataValue.Text(name), MetadataValue.Ref(declaring), MetadataValue.Ref("&dn2cpp_object_type"), MetadataValue.Ref(getter), MetadataValue.Ref(setter),
                        MetadataValue.ExplicitSigned(attrs), MetadataValue.Ref(propertyAttributes.Expr), MetadataValue.Signed(propertyAttributes.Count), MetadataValue.Signed(System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(handle)),
                    }));
                }
            if (properties.Count > 0)
                _e.EmitMetadataTable(_sb, "Dn2CppPropInfo", data.Props = "definition_" + stem + "_properties", properties);
            data.PropCount = properties.Count;
            if (available)
                GenericDefinitionEvents(data, owner.Module, definition, stem, declaring, addresses, attributes);
            data.IlAttrs = (uint)definition.Attributes;
            data.MetadataToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(owner.Handle);
            data.AssemblyName = owner.Module.AssemblyName;
            data.DefaultMemberName = DefaultMemberName(owner.Module, owner.Handle);
            if (attributes)
                (data.CustomAttrs, data.CustomAttrCount) = _e.BuildAttrTable(_sb, "definition_" + stem + "_type",
                    owner.Module, definition.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(definition.Attributes));
            _e._metadataNativeRows = previousNative;
            return data;
        }
    }
}
