using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private readonly Dictionary<string, string> _genericMetadata = new(StringComparer.Ordinal);
    private readonly HashSet<string> _strippedGenericMetadata = new(StringComparer.Ordinal);

    private sealed partial class TypeMetadataEmitter
    {
        private sealed class ConstraintSignature
        {
            internal int Kind, Value;
            internal string? Name;
            internal TypeDesc? Primitive;
            internal ConstraintSignature[] Children = Array.Empty<ConstraintSignature>();
        }

        // Decode symbolic trees without creating ClassInfo specializations or layouts.
        private sealed class ConstraintProvider : ISignatureTypeProvider<ConstraintSignature, object?>
        {
            private readonly Compilation _c;
            internal ConstraintProvider(Compilation compilation) => _c = compilation;
            public ConstraintSignature GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                new() { Kind = 8, Name = RawSignatureProvider.TypeDefinitionName(reader, handle),
                    Primitive = _c.GetTypeDescForDefinition(_c.ModuleOf(reader), handle) };
            public ConstraintSignature GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            {
                var resolved = _c.ResolveTypeRef(_c.ModuleOf(reader), handle);
                // An unloaded scope must not bind to another assembly's same-named type.
                return new() { Kind = 8, Name = resolved is not null ? RawSignatureProvider.TypeReferenceName(reader, handle) : null,
                    Primitive = resolved };
            }
            public ConstraintSignature GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind) =>
                reader.GetTypeSpecification(handle).DecodeSignature(this, context);
            public ConstraintSignature GetPrimitiveType(PrimitiveTypeCode code) => new() { Primitive = TypeDesc.MakePrimitive(code) };
            public ConstraintSignature GetGenericTypeParameter(object? context, int index) =>
                context is ConstraintSignature[] arguments && index < arguments.Length
                    ? arguments[index] : new() { Kind = 5, Value = index };
            public ConstraintSignature GetGenericMethodParameter(object? context, int index) => new() { Kind = 9, Value = index };
            public ConstraintSignature GetGenericInstantiation(ConstraintSignature genericType, ImmutableArray<ConstraintSignature> arguments) =>
                new() { Kind = 4, Name = genericType.Name, Primitive = genericType.Primitive, Children = arguments.ToArray() };
            private static ConstraintSignature Wrap(int kind, ConstraintSignature element, int value = 0) =>
                new() { Kind = kind, Value = value, Children = new[] { element } };
            public ConstraintSignature GetArrayType(ConstraintSignature element, ArrayShape shape) => Wrap(7, element, shape.Rank);
            public ConstraintSignature GetSZArrayType(ConstraintSignature element) => Wrap(6, element);
            public ConstraintSignature GetByReferenceType(ConstraintSignature element) => Wrap(2, element);
            public ConstraintSignature GetPointerType(ConstraintSignature element) => Wrap(1, element);
            public ConstraintSignature GetFunctionPointerType(MethodSignature<ConstraintSignature> signature) =>
                new() { Kind = 3, Value = (int)signature.Header.CallingConvention,
                    Children = new[] { signature.ReturnType }.Concat(signature.ParameterTypes).ToArray() };
            public ConstraintSignature GetModifiedType(ConstraintSignature modifier, ConstraintSignature type, bool required) => type;
            public ConstraintSignature GetPinnedType(ConstraintSignature element) => element;
            internal ConstraintSignature Decode(Module module, EntityHandle handle, ConstraintSignature[]? arguments = null) => handle.Kind switch
            {
                HandleKind.TypeDefinition => GetTypeFromDefinition(module.Reader, (TypeDefinitionHandle)handle, 0),
                HandleKind.TypeReference => GetTypeFromReference(module.Reader, (TypeReferenceHandle)handle, 0),
                HandleKind.TypeSpecification => GetTypeFromSpecification(module.Reader, arguments, (TypeSpecificationHandle)handle, 0),
                _ => throw new NotSupportedException("Unsupported generic constraint signature"),
            };
        }

        private sealed class ConstraintDefinition
        {
            internal string Name = "";
            internal Module Module = null!;
            internal TypeDefinitionHandle Handle;
            internal ConstraintSignature? Base;
            internal ConstraintSignature[] Interfaces = Array.Empty<ConstraintSignature>();
        }

        private readonly Dictionary<string, ConstraintDefinition> _constraintDefinitions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _genericDefinitionRoots = new(StringComparer.Ordinal);
        // Fixed once every definition with member rows is noted; one that joins later has none.
        private HashSet<string>? _memberDefinitions;
        private int _constraintSequence;

        private bool IsIdentityOnlyDefinition(string key) => _memberDefinitions is { } described && !described.Contains(key);

        private ConstraintSignature[] ConstraintTypes(Module module, GenericParameterHandle handle)
        {
            var provider = new ConstraintProvider(_c);
            return module.Reader.GetGenericParameter(handle).GetConstraints().Select(c =>
                provider.Decode(module, module.Reader.GetGenericParameterConstraint(c).Type)).ToArray();
        }

        private void NoteConstraintSignature(ConstraintSignature signature)
        {
            if (signature.Primitive is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference } typedReference)
                _e.NoteQueryIdentity(typedReference);
            if (signature.Name is { } name)
                NoteConstraintDefinition(name, signature.Primitive);
            foreach (var child in signature.Children)
                NoteConstraintSignature(child);
        }

        private void NoteConstraintDefinition(string name, TypeDesc? resolved = null)
        {
            var definitionOwner = resolved is { Kind: TypeKind.Template, TemplateModule: { } templateModule }
                ? (Module: templateModule, Handle: resolved.TemplateHandle)
                : resolved is { Kind: TypeKind.Class, Class: { } cls }
                    ? (Module: cls.Module, Handle: cls.Handle) : _c.OpenGenericDefHandleByName(resolved is null ? name : _c.OpenGenericDefinitionKey(resolved) ?? name);
            if (definitionOwner is not { } owner)
                return;
            var reader = owner.Module.Reader;
            var definition = reader.GetTypeDefinition(owner.Handle);
            bool generic = definition.GetGenericParameters().Count != 0;
            if (generic)
                name = _c.GenericDefinitionKey(owner.Module, owner.Handle);
            var type = generic ? null : _c.GetTypeDescForDefinition(owner.Module, owner.Handle);
            string key = generic ? "generic:" + name : "type:" + (type is { Kind: TypeKind.Class, Class: { } leafClass }
                ? CoreIntrinsics.RuntimeOwnsTypeInfo(leafClass) ? leafClass.CppTypeInfoName : leafClass.CppTypeInfoDefName
                : MethodCompiler.TypeInfoExprOf(type!)![1..]);
            if (_constraintDefinitions.ContainsKey(key))
                return;
            var descriptor = new ConstraintDefinition { Name = name, Module = owner.Module, Handle = owner.Handle };
            _constraintDefinitions.Add(key, descriptor);
            if (generic)
                _c.NoteTypeofOpenGenericDef(name, Compilation.ResolveOpenGenericDefKind(owner.Module, owner.Handle),
                    Compilation.GenericParamNames(owner.Module, owner.Handle));
            else
                _c.NoteTypeIdentityClosure(type!, keepSeed: false);
            var provider = new ConstraintProvider(_c);
            if (!definition.BaseType.IsNil)
                descriptor.Base = provider.Decode(owner.Module, definition.BaseType);
            descriptor.Interfaces = definition.GetInterfaceImplementations().Select(i =>
                provider.Decode(owner.Module, reader.GetInterfaceImplementation(i).Interface)).ToArray();
            if (descriptor.Base is { } baseType)
                NoteConstraintSignature(baseType);
            foreach (var itf in descriptor.Interfaces)
                NoteConstraintSignature(itf);
            foreach (var parameter in definition.GetGenericParameters())
                foreach (var constraint in ConstraintTypes(owner.Module, parameter))
                    NoteConstraintSignature(constraint);
        }

        private void NoteMemberMethodConstraints(MethodInfo method)
        {
            if (method.Handle.IsNil)
                return;
            var definition = method.Module.Reader.GetMethodDefinition(method.Handle);
            var parameters = definition.GetGenericParameters();
            if (parameters.Count == 0)
                return;
            var signature = definition.DecodeSignature(new ConstraintProvider(_c), null);
            NoteConstraintSignature(signature.ReturnType);
            foreach (var parameterType in signature.ParameterTypes)
                NoteConstraintSignature(parameterType);
            foreach (var parameter in parameters)
                NoteMethodParameterConstraints(method.Module, parameter);
        }

        private void NoteConstraintMetadata()
        {
            _genericDefinitionRoots.UnionWith(_c.TypeofOpenGenericDefs.Keys);
            foreach (var cls in _e.TopoOrder().ToList())
            {
                if (_e.IsCanonicalWorld(cls))
                    continue;
                if (_e.IsOpaque(cls) && !_c.RuntimeInterfaceMetadata.Contains(cls))
                {
                    // RenderMemberTables still emits selected intrinsic rows without
                    // an ordinary member table. Their formal constraints need handles too.
                    foreach (var method in OpaqueMemberRows(cls))
                        NoteMemberMethodConstraints(method);
                    continue;
                }
                var accessors = ReflectionAccessorHandles(cls);
                foreach (var method in _e.ReflectionMethods(cls).ToList())
                    if (_e.KeepsReflectionMethodRow(cls, method, accessors))
                        NoteMemberMethodConstraints(method);
                if (_c.KeepsReflectionMetadata(cls) && !cls.Handle.IsNil)
                {
                    var provider = new ConstraintProvider(_c);
                    foreach (var handle in cls.Module.Reader.GetTypeDefinition(cls.Handle).GetEvents())
                        NoteConstraintSignature(provider.Decode(cls.Module, cls.Module.Reader.GetEventDefinition(handle).Type));
                }
                if (_e.GenericDefInfo(cls) is { } generic)
                    NoteConstraintDefinition(generic.DefName, TypeDesc.MakeClass(cls));
            }
            foreach (var method in RuntimeOwnedRows().Concat(_e._referencedIntrinsicTis.SelectMany(ReferencedIntrinsicHelperRows)).ToList())
                NoteMemberMethodConstraints(method);
            // An enum of a referenced assembly has a handle without a layout.
            foreach (var cls in _c.ReferencedTypes.Where(c => c.IsEnum && !_e.IsCanonicalWorld(c))
                         .OrderBy(c => c.CppName, StringComparer.Ordinal).ToList())
                if (_e.GenericDefInfo(cls) is { } generic)
                    NoteConstraintDefinition(generic.DefName, TypeDesc.MakeClass(cls));
            foreach (string name in _c.TypeofOpenGenericDefs.Keys.ToList())
                NoteConstraintDefinition(name);
            NoteGenericDefinitionMemberTypes();
        }

        private enum ConstraintRecipeUse { TypeParameter, MethodParameter, Ancestry, MethodSignature, FieldType, EventHandler }
        private enum ConstraintRecipeForm { Node, Children, Vector, MethodDefinition }

        private string InternConstraintRecipe(ConstraintRecipeUse use, ConstraintRecipeForm form, string initializer)
        {
            var pool = _unit.ConstraintRecipes;
            var key = (use, form, initializer);
            if (pool.TryGetValue(key, out var reference))
                return reference;

            bool array = form is ConstraintRecipeForm.Children or ConstraintRecipeForm.Vector;
            bool method = form == ConstraintRecipeForm.MethodDefinition;
            string symbol = (method ? "method_signature_" : array ? "constraint_vec_" : "constraint_sig_") + _constraintSequence++;
            string type = method ? "Dn2CppMethodDefinitionSignature" : "Dn2CppBindingSignature";
            _sb.AppendLine($"static const {type} {symbol}{(array ? "[]" : "")} = {initializer};");
            reference = array ? symbol : "&" + symbol;
            pool.Add(key, reference);
            return reference;
        }

        private string ConstraintInitializer(ConstraintSignature signature, ConstraintRecipeUse use)
        {
            // The rendered type symbol retains defining-assembly identity. Formal
            // slots stay symbolic: the consumer, not this immutable recipe, supplies
            // the type and method arguments.
            string children = RenderConstraintVector(signature.Children, use, ConstraintRecipeForm.Children);
            string type = signature.Kind != 4 && signature.Primitive is { Kind: TypeKind.Primitive or TypeKind.Class } leaf
                ? leaf.IsVoid ? "&dn2cpp_void_type"
                    : MethodCompiler.TypeInfoExprOf(_e.ReflectionIdentityType(leaf)) ?? "nullptr" : "nullptr";
            if (signature.Primitive is { } definitionType && _c.OpenGenericDefinitionKey(definitionType) is { } key)
                type = "&gendef_" + CppNaming.GenericDefinitionStem(key);
            string name = signature.Name is { } n ? "\"" + CLiteral(n) + "\"" : "nullptr";
            return $"{{ {signature.Kind}, {type}, {signature.Value}, {children}, {signature.Children.Length}, {name} }}";
        }

        private string RenderConstraintSignature(ConstraintSignature signature, ConstraintRecipeUse use)
            => InternConstraintRecipe(use, ConstraintRecipeForm.Node, ConstraintInitializer(signature, use));

        private string RenderConstraintVector(ConstraintSignature[] signatures, ConstraintRecipeUse use,
            ConstraintRecipeForm form = ConstraintRecipeForm.Vector)
        {
            if (signatures.Length == 0)
                return "nullptr";
            var values = new string[signatures.Length];
            for (int i = 0; i < values.Length; i++)
                values[i] = ConstraintInitializer(signatures[i], use);
            return InternConstraintRecipe(use, form, "{ " + string.Join(", ", values) + " }");
        }

        private string RenderFormalParameters(Module module, GenericParameterHandleCollection handles, ConstraintRecipeUse use,
            Dictionary<string, string>? typeVectors = null)
        {
            if (handles.Count == 0)
                return "nullptr";
            var entries = new string[handles.Count];
            foreach (var handle in handles)
            {
                var parameter = module.Reader.GetGenericParameter(handle);
                var constraints = ConstraintTypes(module, handle);
                string vector = RenderConstraintVector(constraints, use);
                entries[parameter.Index] = "{ \"" + CLiteral(module.Reader.GetString(parameter.Name))
                    + "\", " + (int)parameter.Attributes + ", " + vector + ", " + constraints.Length + " }";
            }
            string symbol = "constraint_params_" + _constraintSequence++;
            string initializer = string.Join(", ", entries);
            if (typeVectors is not null && typeVectors.TryGetValue(initializer, out string? pooled))
                return pooled;
            _sb.AppendLine($"static const Dn2CppMethodGenericParameter {symbol}[] = {{ {initializer} }};");
            typeVectors?.Add(initializer, symbol);
            return symbol;
        }

        private string? RenderTypeParameterAttributes(Module module, GenericParameterHandleCollection handles, string symbol)
        {
            string[]? entries = null;
            foreach (var handle in handles)
            {
                var parameter = module.Reader.GetGenericParameter(handle);
                var attributes = _e.BuildAttrTable(_sb, symbol + "_" + parameter.Index, module,
                    parameter.GetCustomAttributes(), Compilation.AttributeRows.FieldNullability);
                if (attributes.Count == 0)
                    continue;
                entries ??= Enumerable.Repeat("{}", handles.Count).ToArray();
                entries[parameter.Index] = $"{{ {attributes.Expr}, {attributes.Count} }}";
            }
            if (entries is null)
                return null;
            _sb.AppendLine($"static const Dn2CppGenericParameterCustomAttributes {symbol}[] = {{ {string.Join(", ", entries)} }};");
            return symbol;
        }

        private string RenderMethodDefinitionSignature(MethodInfo method)
        {
            if (method.Handle.IsNil)
                return "nullptr";
            var definition = method.Module.Reader.GetMethodDefinition(method.Handle);
            if (definition.GetGenericParameters().Count == 0)
                return "nullptr";
            return RenderMethodDefinitionSignature(definition.DecodeSignature(new ConstraintProvider(_c), null));
        }

        private string RenderMethodDefinitionSignature(MethodSignature<ConstraintSignature> signature)
        {
            string returnType = RenderConstraintSignature(signature.ReturnType, ConstraintRecipeUse.MethodSignature);
            string parameters = RenderConstraintVector(signature.ParameterTypes.ToArray(), ConstraintRecipeUse.MethodSignature);
            return InternConstraintRecipe(ConstraintRecipeUse.MethodSignature, ConstraintRecipeForm.MethodDefinition,
                $"{{ {returnType}, {parameters}, {signature.ParameterTypes.Length} }}");
        }

        private void EmitConstraintMetadata()
        {
            // These vectors and their recipes are file-local; formal identity remains with the owning type.
            var typeVectors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in _constraintDefinitions.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var definition = pair.Value;
                var handles = definition.Module.Reader.GetTypeDefinition(definition.Handle).GetGenericParameters();
                string parameters = RenderFormalParameters(definition.Module, handles, ConstraintRecipeUse.TypeParameter, typeVectors);
                string baseType = definition.Base is { } b ? RenderConstraintSignature(b, ConstraintRecipeUse.Ancestry) : "nullptr";
                string interfaces = RenderConstraintVector(definition.Interfaces, ConstraintRecipeUse.Ancestry);
                string symbol = "constraint_type_" + _constraintSequence++;
                bool available = !IsIdentityOnlyDefinition(pair.Key)
                    && (!_c.TrimsReflection || definition.Module == _c.AppModule
                        || _genericDefinitionRoots.Contains(definition.Name) || _c.KeepsRequestedDefinitionMembers(definition.Name)
                        || _c.Classes.Any(c => c.Module == definition.Module && c.Handle == definition.Handle && _c.KeepsReflectionMetadata(c)));
                bool constraintsAvailable = available || _c.KeepsRequestedDefinitionConstraints(definition.Name);
                if (!available)
                    _e._strippedGenericMetadata.Add(definition.Name);
                bool defaultConstructor = _c.HasPublicBareDefaultCtor(definition.Module, definition.Handle);
                string? attributes = available && _c.HasFieldNullabilityDefinition(definition.Module, definition.Handle)
                    ? RenderTypeParameterAttributes(definition.Module, handles, symbol + "_attributes") : null;
                string metadataType = "Dn2CppGenericTypeMetadata";
                string members = $"{parameters}, {handles.Count}, {baseType}, {interfaces}, {definition.Interfaces.Length}, {(constraintsAvailable ? "true" : "false")}, {(defaultConstructor ? "true" : "false")}";
                string metadata = "&" + symbol;
                if (attributes is not null)
                {
                    metadataType = "Dn2CppAnnotatedGenericTypeMetadata";
                    members = "{ " + members + ", true }, " + attributes;
                    metadata = $"static_cast<const Dn2CppGenericTypeMetadata*>(&{symbol})";
                }
                _e._metadataHeader.AppendLine($"extern const {metadataType} {symbol};");
                _sb.AppendLine($"extern const {metadataType} {symbol} = {{ {members} }};");
                _e._genericMetadata[pair.Key] = metadata;
            }
            EmitMethodConstraintDeclarations();
        }
    }
}
