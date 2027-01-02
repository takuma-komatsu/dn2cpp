using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

internal sealed partial class CppEmitter
{
    private void EmitTypeInfos(CppOutput o) => new TypeMetadataEmitter(this, o).Emit();

    private readonly Dictionary<ClassInfo, List<MethodInfo>> _reflectionDefinitions = new();
    private readonly HashSet<MethodInfo> _metadataOnlyDefinitions = new();
    private readonly HashSet<MethodInfo> _unsupportedDefinitions = new();
    private readonly HashSet<MethodInfo> _describedDefinitions = new();
    private readonly HashSet<ClassInfo> _constructorRowOwners = new();
    private readonly HashSet<ClassInfo> _constructorSignatureDependencies = new();
    private readonly HashSet<MethodInfo> _activationConstructorRows = new();

    private void NoteConstructorSignatureDependency(TypeDesc type, HashSet<ClassInfo> roots)
    {
        if (type.Kind == TypeKind.Class)
        {
            if (!roots.Contains(type.Class!))
                _constructorSignatureDependencies.Add(type.Class!);
            foreach (var argument in type.Class!.Context.TypeArgs)
                NoteConstructorSignatureDependency(argument, roots);
        }
        if (type.Element is { } element)
            NoteConstructorSignatureDependency(element, roots);
    }

    private static bool IsRuntimeConstructor(MethodInfo m) =>
        !m.IsStatic && m.Name == ".ctor" && (m.Attributes & System.Reflection.MethodAttributes.RTSpecialName) != 0;

    private static bool IsRuntimeInitializer(MethodInfo m) =>
        m.IsStatic && m.Name == ".cctor" && (m.Attributes & System.Reflection.MethodAttributes.RTSpecialName) != 0;

    // Parameter types need identities before emission, but are not new constructor
    // scan roots. A later executable type note promotes an identity-only dependency.
    private void PrepareActivationConstructorRows(IEnumerable<ClassInfo> roots, Action<TypeDesc> addType)
    {
        if (!_c.ReflectionConstructorBindingUsed)
            return;
        var snapshot = roots.ToList();
        var rootSet = new HashSet<ClassInfo>(snapshot);
        foreach (var cls in snapshot)
        {
            if (cls.Module == _c.AppModule || cls.Handle.IsNil || cls.IsInterface || cls.IsEnum || IsIntrinsicShaped(cls)
                || IsCanonicalWorld(cls) || Compilation.ContainsGenericVar(cls)
                || !_constructorRowOwners.Add(cls))
                continue;
            _c.EnsureCompleted(cls);
            foreach (var method in cls.Methods.ToList())
            {
                if (!IsRuntimeConstructor(method))
                    continue;
                method.EnsureSignature();
                if (method.Signature.ParameterTypes.Length == 0
                    && method.Signature.Header.CallingConvention != SignatureCallingConvention.VarArgs)
                    continue;
                _activationConstructorRows.Add(method);
                void Note(TypeDesc type)
                {
                    _c.NoteTypeIdentityClosure(type, keepSeed: false);
                    void NoteIdentity(TypeDesc dependency)
                    {
                        if (dependency.Kind == TypeKind.Class)
                        {
                            _c.NoteTypeIdentityClosure(dependency, keepSeed: false);
                        }
                        if (dependency.Element is { } element)
                            NoteIdentity(element);
                    }
                    NoteIdentity(type);
                    NoteConstructorSignatureDependency(type, rootSet);
                    addType(type);
                }
                foreach (var parameter in method.Signature.ParameterTypes)
                    Note(parameter);
                if (method.Signature.ParameterTypes.Any(HasReflectionSignatureShape) && ReflectionSignature(method) is { } signature)
                    foreach (var parameter in signature.ParameterTypes)
                        NoteReflectionSignatureLeaves(parameter.Binding, Note);
            }
        }
    }

    // An added definition without a decodable signature contributes no row.
    private bool CanDescribeReflectionDefinition(MethodInfo method)
    {
        if (!_metadataOnlyDefinitions.Contains(method))
            return true;
        if (_unsupportedDefinitions.Contains(method))
            return false;
        if (_describedDefinitions.Contains(method))
            return true;
        try
        {
            // Reject missing layout dependencies before decoding can publish partial shapes.
            new ReflectionDefinitionLayout(this).Check(method);
            method.EnsureSignature();
            _describedDefinitions.Add(method);
            return true;
        }
        catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
        {
            _unsupportedDefinitions.Add(method);
            return false;
        }
    }

    private sealed class ReflectionLayoutType
    {
        internal Module? Module;
        internal TypeDefinitionHandle Handle;
        internal ReflectionLayoutType[] Arguments = Array.Empty<ReflectionLayoutType>();
        internal PrimitiveTypeCode? Primitive;
        internal ReflectionLayoutType? Element;
        internal TypeKind ElementKind;
        internal int Rank;
        internal bool Open;
        internal string? ExternalName;
        internal bool Intrinsic;
        internal Dictionary<int, int>? Origins;
    }

    private sealed class ReflectionLayoutFrame
    {
        internal readonly int[] Symbols;
        internal readonly bool[] Edges;
        internal readonly bool[] Positive;

        internal ReflectionLayoutFrame(int[] symbols)
        {
            Symbols = symbols;
            Edges = new bool[symbols.Length * symbols.Length];
            Positive = new bool[Edges.Length];
        }
    }

    // This dependency probe reads blobs without instantiating or completing model classes.
    private sealed class ReflectionDefinitionLayout : ISignatureTypeProvider<ReflectionLayoutType, ReflectionLayoutType[]>
    {
        private readonly CppEmitter _e;
        private readonly Compilation _c;
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<(Module, TypeDefinitionHandle), ReflectionLayoutFrame> _active = new();
        private readonly HashSet<string> _shapeSeen = new(StringComparer.Ordinal);
        private readonly HashSet<(Module, TypeDefinitionHandle)> _shapeActive = new();
        private readonly List<ReflectionLayoutType> _instances = new();
        private readonly List<ReflectionLayoutType> _layouts = new();
        private int _originSequence;
        private bool _checkingLayouts;
        private static readonly ReflectionLayoutType Open = new() { Open = true };
        private static readonly ReflectionLayoutType Leaf = new();

        internal ReflectionDefinitionLayout(CppEmitter emitter)
        {
            _e = emitter;
            _c = emitter._c;
        }

        internal void Check(MethodInfo method)
        {
            var arguments = method.Context.TypeArgs.Select(FromType).ToArray();
            var signature = method.Module.Reader.GetMethodDefinition(method.Handle)
                .DecodeSignature(this, arguments);
            int instanceCount = _instances.Count;
            _checkingLayouts = true;
            Check(signature.ReturnType);
            foreach (var parameter in signature.ParameterTypes)
                Check(parameter);
            // A closed app specialization also joins the next all-app layout seed.
            for (int i = 0; i < instanceCount; i++)
                CheckAppInstance(_instances[i]);
            // Completion decodes comparator and MethodImpl signatures before rendering.
            // Only the original layouts contribute these asks; newly named owners do not recurse.
            var completionLayouts = _layouts.ToList();
            foreach (var layout in completionLayouts)
            {
                CheckVirtualSignatures(layout, renderSlots: false);
                CheckMethodImplSignatures(layout);
            }
            // Newly emitted owners keep ordinary rows too; their signatures need
            // shape checks, never another signature-layout fixpoint.
            var layouts = _layouts.ToList();
            _checkingLayouts = false;
            foreach (var layout in layouts)
                CheckMemberSignatures(layout);
        }

        private void CheckMemberSignatures(ReflectionLayoutType type)
        {
            var module = type.Module!;
            var reader = module.Reader;
            var definition = reader.GetTypeDefinition(type.Handle);
            var existing = _c.Classes.FirstOrDefault(c => c.Module == module && c.Handle == type.Handle
                && c.Context.TypeArgs.Length == type.Arguments.Length
                && c.Context.TypeArgs.Select(FromType).Select(Key).SequenceEqual(type.Arguments.Select(Key)));
            if (existing is not null && (_e.IsOpaque(existing) || existing.IsEnum))
                return;
            CheckVirtualSignatures(type, RendersVirtualSlots(type, existing));
            CheckInterfaceSignatures(type, existing);
            var accessors = new HashSet<MethodDefinitionHandle>();
            foreach (var handle in definition.GetProperties())
            {
                var property = reader.GetPropertyDefinition(handle).GetAccessors();
                if (!property.Getter.IsNil) accessors.Add(property.Getter);
                if (!property.Setter.IsNil) accessors.Add(property.Setter);
            }
            foreach (var handle in definition.GetEvents())
            {
                var item = reader.GetEventDefinition(handle).GetAccessors();
                if (!item.Adder.IsNil) accessors.Add(item.Adder);
                if (!item.Remover.IsNil) accessors.Add(item.Remover);
                if (!item.Raiser.IsNil) accessors.Add(item.Raiser);
                foreach (var other in item.Others) accessors.Add(other);
            }
            foreach (var handle in definition.GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                // Added generic definitions have their own omission decision.
                if (method.GetGenericParameters().Count != 0)
                    continue;
                string name = reader.GetString(method.Name);
                bool ctor = name == ".ctor" && (method.Attributes & System.Reflection.MethodAttributes.Static) == 0;
                if (!ctor && (name is ".ctor" or ".cctor"
                    || !_c.KeepsReflectionMetadata(existing)))
                    continue;
                if (module != _c.AppModule && method.RelativeVirtualAddress != 0
                    && !accessors.Contains(handle))
                {
                    var model = existing is { MembersReady: true }
                        ? existing.Methods.FirstOrDefault(m => m.Handle == handle) : null;
                    if (model is null || !_c.Reachable.Contains(model) && !_c.KeepsUnreachedRow(model))
                        continue;
                }
                CheckSignature(module, handle, type.Arguments);
            }
        }

        private void CheckSignature(Module module, MethodDefinitionHandle handle, ReflectionLayoutType[] arguments)
        {
            var signature = module.Reader.GetMethodDefinition(handle).DecodeSignature(this, arguments);
            CheckShape(signature.ReturnType);
            foreach (var parameter in signature.ParameterTypes)
                CheckShape(parameter);
        }

        private void CheckMethodImplSignatures(ReflectionLayoutType type)
        {
            var module = type.Module!;
            var reader = module.Reader;
            foreach (var handle in reader.GetTypeDefinition(type.Handle).GetMethodImplementations())
            {
                var method = reader.GetMethodImplementation(handle);
                bool genericDeclaration = method.MethodDeclaration.Kind switch
                {
                    HandleKind.MemberReference => reader.GetBlobReader(reader.GetMemberReference(
                        (MemberReferenceHandle)method.MethodDeclaration).Signature).ReadSignatureHeader().IsGeneric,
                    HandleKind.MethodDefinition => reader.GetMethodDefinition(
                        (MethodDefinitionHandle)method.MethodDeclaration).GetGenericParameters().Count != 0,
                    _ => false,
                };
                if (genericDeclaration)
                    continue;
                if (method.MethodDeclaration.Kind == HandleKind.MemberReference)
                {
                    var declaration = reader.GetMemberReference((MemberReferenceHandle)method.MethodDeclaration);
                    var parent = TypeFromHandle(module, declaration.Parent, type.Arguments);
                    if (declaration.Parent.Kind == HandleKind.TypeReference && parent.Module is null)
                        continue;
                    string? parentName = parent.Module is { } owner && !parent.Handle.IsNil
                        ? RawSignatureProvider.TypeDefinitionName(owner.Reader, parent.Handle) : parent.ExternalName;
                    if (parentName == "System.Object" && reader.GetString(declaration.Name) == "Finalize")
                        continue;
                }
                CheckMethodImplReference(module, method.MethodBody, type.Arguments);
                CheckMethodImplReference(module, method.MethodDeclaration, type.Arguments);
            }
        }

        private void CheckMethodImplReference(Module module, EntityHandle handle, ReflectionLayoutType[] arguments)
        {
            // A MethodDef resolves by identity; only MemberRef resolution asks signatures.
            if (handle.Kind != HandleKind.MemberReference)
                return;
            var reader = module.Reader;
            var member = reader.GetMemberReference((MemberReferenceHandle)handle);
            var parent = TypeFromHandle(module, member.Parent, arguments);
            if (parent.Module is not { } owner || parent.Handle.IsNil)
                return;
            var signature = member.DecodeMethodSignature(this, parent.Arguments);
            CheckShape(signature.ReturnType);
            foreach (var parameter in signature.ParameterTypes)
                CheckShape(parameter);
            string name = reader.GetString(member.Name);
            foreach (var candidate in owner.Reader.GetTypeDefinition(parent.Handle).GetMethods())
            {
                var definition = owner.Reader.GetMethodDefinition(candidate);
                if (definition.GetGenericParameters().Count == 0 && owner.Reader.GetString(definition.Name) == name)
                    CheckSignature(owner, candidate, parent.Arguments);
            }
        }

        private void CheckInterfaceSignatures(ReflectionLayoutType type, ClassInfo? existing)
        {
            if (existing is not null)
            {
                if (existing.IsEnum || _e.SkipsCanonicalMetadata(existing) || _e.IsIntrinsicShaped(existing)
                    || existing.IsInterface || existing.IsAbstract || _e.IsOpaqueShell(existing)
                    || existing.IsValueType && !_c.IsAllocated(existing))
                    return;
            }
            else
            {
                var typeModule = type.Module!;
                var definition = typeModule.Reader.GetTypeDefinition(type.Handle);
                if ((definition.Attributes & (System.Reflection.TypeAttributes.Interface | System.Reflection.TypeAttributes.Abstract)) != 0)
                    return;
                if (!definition.BaseType.IsNil)
                {
                    var baseType = TypeFromHandle(typeModule, definition.BaseType, type.Arguments);
                    string? baseName = baseType.Module is { } module && !baseType.Handle.IsNil
                        ? RawSignatureProvider.TypeDefinitionName(module.Reader, baseType.Handle) : baseType.ExternalName;
                    // An unpublished value type cannot have joined the allocated set.
                    if (baseName is "System.ValueType" or "System.Enum")
                        return;
                }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var levels = new Queue<ReflectionLayoutType>();
            levels.Enqueue(type);
            while (levels.Count > 0)
            {
                var level = levels.Dequeue();
                if (level.Module is not { } module || level.Handle.IsNil || level.Intrinsic || !seen.Add(Key(level)))
                    continue;
                var reader = module.Reader;
                var definition = reader.GetTypeDefinition(level.Handle);
                string name = RawSignatureProvider.TypeDefinitionName(reader, level.Handle);
                int arity = name.IndexOf('`');
                if (CoreIntrinsics.IsIntrinsicType(arity < 0 ? name : name[..arity]))
                    continue;
                if ((definition.Attributes & System.Reflection.TypeAttributes.Interface) != 0)
                {
                    // Dispatch traps type every interface slot, including unreached default bodies.
                    foreach (var handle in definition.GetMethods())
                        if (reader.GetMethodDefinition(handle).GetGenericParameters().Count == 0)
                            CheckSignature(module, handle, level.Arguments);
                }
                else if (!definition.BaseType.IsNil)
                    levels.Enqueue(TypeFromHandle(module, definition.BaseType, level.Arguments));
                foreach (var handle in definition.GetInterfaceImplementations())
                    levels.Enqueue(TypeFromHandle(module, reader.GetInterfaceImplementation(handle).Interface, level.Arguments));
            }
        }

        private bool RendersVirtualSlots(ReflectionLayoutType type, ClassInfo? existing)
        {
            if (existing is not null)
                return !existing.IsValueType && !existing.IsEnum && !existing.IsInterface
                    && !existing.IsDelegate && !_e.IsOpaque(existing) && !_e.SkipsCanonicalMetadata(existing);
            var typeModule = type.Module!;
            var reader = typeModule.Reader;
            var definition = reader.GetTypeDefinition(type.Handle);
            if ((definition.Attributes & System.Reflection.TypeAttributes.Interface) != 0)
                return false;
            if (definition.BaseType.IsNil)
                return true;
            var baseType = TypeFromHandle(typeModule, definition.BaseType, type.Arguments);
            string? baseName = baseType.Module is { } module && !baseType.Handle.IsNil
                ? RawSignatureProvider.TypeDefinitionName(module.Reader, baseType.Handle) : baseType.ExternalName;
            return baseName is not ("System.ValueType" or "System.Enum" or "System.MulticastDelegate" or "System.Delegate");
        }

        private void CheckVirtualSignatures(ReflectionLayoutType type, bool renderSlots)
        {
            var module = type.Module!;
            var reader = module.Reader;
            var definition = reader.GetTypeDefinition(type.Handle);
            if ((definition.Attributes & System.Reflection.TypeAttributes.Interface) != 0 || definition.BaseType.IsNil)
                return;
            var methods = new Dictionary<MethodDefinitionHandle, string>();
            foreach (var handle in definition.GetMethods())
            {
                var method = reader.GetMethodDefinition(handle);
                if (method.GetGenericParameters().Count != 0
                    || (method.Attributes & System.Reflection.MethodAttributes.Virtual) == 0)
                    continue;
                // Unreached slots still need a typed trap, independently of reflection retention.
                if (renderSlots)
                    CheckSignature(module, handle, type.Arguments);
                if ((method.Attributes & System.Reflection.MethodAttributes.NewSlot) == 0)
                    methods.Add(handle, reader.GetString(method.Name));
            }
            if (methods.Count == 0)
                return;
            var names = methods.Values.ToHashSet(StringComparer.Ordinal);
            var matches = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<(Module, TypeDefinitionHandle)>();
            var level = TypeFromHandle(module, definition.BaseType, type.Arguments);
            while (level.Module is { } baseModule && !level.Handle.IsNil && seen.Add((baseModule, level.Handle)))
            {
                var baseReader = baseModule.Reader;
                var baseDefinition = baseReader.GetTypeDefinition(level.Handle);
                foreach (var handle in baseDefinition.GetMethods())
                {
                    var method = baseReader.GetMethodDefinition(handle);
                    string name = baseReader.GetString(method.Name);
                    if (method.GetGenericParameters().Count == 0
                        && (method.Attributes & System.Reflection.MethodAttributes.Virtual) != 0 && names.Contains(name))
                    {
                        // Vtable completion asks same-name SigKeys even when the
                        // corresponding reflection body row will be trimmed.
                        CheckSignature(baseModule, handle, level.Arguments);
                        matches.Add(name);
                    }
                }
                if (baseDefinition.BaseType.IsNil)
                    break;
                level = TypeFromHandle(baseModule, baseDefinition.BaseType, level.Arguments);
            }
            foreach (var method in methods)
                if (matches.Contains(method.Value))
                    CheckSignature(module, method.Key, type.Arguments);
        }

        private ReflectionLayoutType FromType(TypeDesc type) => type.Kind switch
        {
            TypeKind.Class => new()
            {
                Module = type.Class!.Module, Handle = type.Class.Handle,
                Arguments = type.Class.Context.TypeArgs.Select(FromType).ToArray(),
                Open = Compilation.ContainsGenericVar(type) || Compilation.ContainsCanonPlaceholder(type),
                Intrinsic = type.Class.IntrinsicCppName is not null,
            },
            TypeKind.Template => new() { Module = type.TemplateModule, Handle = type.TemplateHandle },
            TypeKind.Primitive => new() { Primitive = type.Primitive, Open = type.IsCanonPlaceholder },
            TypeKind.GenericVar => Open,
            TypeKind.SZArray or TypeKind.MDArray or TypeKind.ByRef or TypeKind.Pointer =>
                Wrap(FromType(type.Element!), type.Kind, type.Rank),
            _ => new() { ExternalName = type.ExternalName },
        };

        private static string Key(ReflectionLayoutType type)
        {
            if (type.Element is { } element)
                return type.ElementKind + ":" + type.Rank + "[" + Key(element) + "]";
            if (type.Module is not { } module)
                return type.Primitive is { } primitive ? (type.Open ? "!p" : "p") + (int)primitive
                    : type.Open ? "!" : "e" + type.ExternalName;
            return module.Index + ":" + System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(type.Handle)
                + "[" + string.Join(",", type.Arguments.Select(Key)) + "]";
        }

        private static string OriginKey(ReflectionLayoutType type)
        {
            string origins = type.Origins is null ? "" : string.Join(",", type.Origins.OrderBy(p => p.Key)
                .Select(p => p.Key + ":" + p.Value));
            return origins + "[" + (type.Element is { } element ? OriginKey(element)
                : string.Join(";", type.Arguments.Select(OriginKey))) + "]";
        }

        private void CheckShape(ReflectionLayoutType type)
        {
            if (type.Element is { } element)
            {
                CheckShape(element);
                return;
            }
            if (type.Module is not { } module || type.Handle.IsNil || type.Intrinsic)
                return;
            var identity = (module, type.Handle);
            if (_shapeActive.Contains(identity))
            {
                foreach (var argument in type.Arguments)
                    CheckShape(argument);
                return;
            }
            if (!_shapeSeen.Add(Key(type)))
                return;
            _shapeActive.Add(identity);
            try
            {
                var reader = module.Reader;
                var definition = reader.GetTypeDefinition(type.Handle);
                if (!definition.BaseType.IsNil)
                    CheckShape(TypeFromHandle(module, definition.BaseType, type.Arguments));
                foreach (var handle in definition.GetInterfaceImplementations())
                    CheckShape(TypeFromHandle(module, reader.GetInterfaceImplementation(handle).Interface, type.Arguments));
            }
            finally
            {
                _shapeActive.Remove(identity);
            }
        }

        private void CheckAppInstance(ReflectionLayoutType type)
        {
            if (type.Module == _c.AppModule && !type.Open)
                Check(type);
        }

        private void Check(ReflectionLayoutType type)
        {
            if (type.Element is { } element)
            {
                Check(element);
                return;
            }
            if (type.Module is not { } module || type.Handle.IsNil || type.Intrinsic)
                return;
            if (type.Open)
            {
                CheckShape(type);
                return;
            }
            var identity = (module, type.Handle);
            if (_active.TryGetValue(identity, out var origins))
            {
                if (ExpandsCycle(type.Arguments, origins))
                    throw new NotSupportedException("Self-expanding reflection definition layout");
                foreach (var argument in type.Arguments)
                    Check(argument);
                return;
            }
            // Equal actual arguments can still carry different formal dependencies.
            if (!_seen.Add(Key(type) + "|" + OriginKey(type)))
                return;
            var symbols = new int[type.Arguments.Length];
            var arguments = new ReflectionLayoutType[type.Arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
            {
                symbols[i] = _originSequence++;
                arguments[i] = WithOrigin(type.Arguments[i], symbols[i]);
            }
            _active.Add(identity, new ReflectionLayoutFrame(symbols));
            try
            {
                var reader = module.Reader;
                var definition = reader.GetTypeDefinition(type.Handle);
                if (!definition.BaseType.IsNil)
                    Check(TypeFromHandle(module, definition.BaseType, arguments));
                foreach (var handle in definition.GetInterfaceImplementations())
                    Check(TypeFromHandle(module, reader.GetInterfaceImplementation(handle).Interface, arguments));
                string fullName = RawSignatureProvider.TypeDefinitionName(reader, type.Handle);
                int arity = fullName.IndexOf('`');
                if (CoreIntrinsics.IsIntrinsicType(arity < 0 ? fullName : fullName[..arity]))
                    return;
                _layouts.Add(type);
                foreach (var handle in definition.GetFields())
                    Check(reader.GetFieldDefinition(handle).DecodeSignature(this, arguments));
            }
            finally
            {
                _active.Remove(identity);
            }
        }

        private static ReflectionLayoutType WithOrigin(ReflectionLayoutType type, int symbol)
        {
            var origins = type.Origins is null ? new Dictionary<int, int>() : new Dictionary<int, int>(type.Origins);
            origins[symbol] = 0;
            return new ReflectionLayoutType
            {
                Module = type.Module, Handle = type.Handle, Arguments = type.Arguments,
                Primitive = type.Primitive, Element = type.Element, ElementKind = type.ElementKind,
                Rank = type.Rank, Open = type.Open, ExternalName = type.ExternalName,
                Intrinsic = type.Intrinsic, Origins = origins,
            };
        }

        private static Dictionary<int, int>? NestedOrigins(IEnumerable<ReflectionLayoutType> arguments)
        {
            Dictionary<int, int>? result = null;
            foreach (var argument in arguments)
                if (argument.Origins is { } origins)
                    foreach (var pair in origins)
                    {
                        result ??= new Dictionary<int, int>();
                        int depth = pair.Value + 1;
                        if (!result.TryGetValue(pair.Key, out int previous) || depth > previous)
                            result[pair.Key] = depth;
                    }
            return result;
        }

        // Paths through different fields compose. Positive nesting grows only
        // on a cycle; constants, permutations and converging resets do not.
        private static bool ExpandsCycle(ReflectionLayoutType[] arguments, ReflectionLayoutFrame frame)
        {
            var symbols = frame.Symbols;
            int count = symbols.Length;
            var edges = frame.Edges;
            var positive = frame.Positive;
            for (int i = 0; i < Math.Min(count, arguments.Length); i++)
                if (arguments[i].Origins is { } origins)
                    for (int j = 0; j < count; j++)
                        if (origins.TryGetValue(symbols[j], out int depth))
                        {
                            edges[i * count + j] = true;
                            positive[i * count + j] |= depth > 0;
                        }
            for (int k = 0; k < count; k++)
                for (int i = 0; i < count; i++)
                    for (int j = 0; j < count; j++)
                        edges[i * count + j] |= edges[i * count + k] && edges[k * count + j];
            for (int i = 0; i < count; i++)
                for (int j = 0; j < count; j++)
                    if (positive[i * count + j] && edges[j * count + i])
                        return true;
            return false;
        }

        private ReflectionLayoutType TypeFromHandle(Module module, EntityHandle handle, ReflectionLayoutType[] arguments) => handle.Kind switch
        {
            HandleKind.TypeDefinition => GetTypeFromDefinition(module.Reader, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(module.Reader, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(module.Reader, arguments, (TypeSpecificationHandle)handle, 0),
            _ => throw new NotSupportedException("Unsupported reflection definition layout dependency"),
        };

        public ReflectionLayoutType GetGenericInstantiation(ReflectionLayoutType genericType, ImmutableArray<ReflectionLayoutType> typeArguments)
        {
            if (genericType.Module is not { } module || genericType.Handle.IsNil)
                throw new NotSupportedException($"Generic instantiation of {genericType.ExternalName} is not supported yet (external generic types)");
            var reader = module.Reader;
            var definition = reader.GetTypeDefinition(genericType.Handle);
            string name = reader.GetString(definition.Name);
            int arity = name.IndexOf('`');
            string ns = reader.GetString(definition.Namespace);
            string fullName = (ns.Length == 0 ? "" : ns + ".") + (arity < 0 ? name : name[..arity]);
            var arguments = typeArguments.ToArray();
            var instance = new ReflectionLayoutType
            {
                Module = module, Handle = genericType.Handle, Arguments = arguments,
                Open = arguments.Any(a => a.Open),
                Origins = NestedOrigins(arguments),
                Intrinsic = (CoreIntrinsics.IntrinsicGenericCppType(fullName, arguments.Select(a =>
                    a.Primitive is { } primitive ? TypeDesc.MakePrimitive(primitive)
                        : TypeDesc.MakeGenericVar(0, isMethod: false)).ToArray())
                    ?? _c.AdoptedAsyncCpp(module, genericType.Handle)) is not null,
            };
            _instances.Add(instance);
            // Canonical signature decoding drains every specialization's shape,
            // including arguments hidden by an intrinsic or function-pointer result.
            CheckShape(instance);
            if (_checkingLayouts)
                CheckAppInstance(instance);
            return instance;
        }

        public ReflectionLayoutType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            FromType(_c.GetTypeDescForDefinition(_c.ModuleOf(reader), handle));

        public ReflectionLayoutType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            _c.ResolveTypeRef(_c.ModuleOf(reader), handle) is { } resolved ? FromType(resolved)
                : new() { ExternalName = RawSignatureProvider.TypeReferenceName(reader, handle) };

        public ReflectionLayoutType GetTypeFromSpecification(MetadataReader reader, ReflectionLayoutType[] genericContext,
            TypeSpecificationHandle handle, byte rawTypeKind) => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public ReflectionLayoutType GetGenericTypeParameter(ReflectionLayoutType[] genericContext, int index) =>
            index < genericContext.Length ? genericContext[index] : Open;
        public ReflectionLayoutType GetGenericMethodParameter(ReflectionLayoutType[] genericContext, int index) => Open;
        public ReflectionLayoutType GetPrimitiveType(PrimitiveTypeCode typeCode) => new() { Primitive = typeCode };
        private static ReflectionLayoutType Wrap(ReflectionLayoutType element, TypeKind kind, int rank = 0) =>
            new() { Element = element, ElementKind = kind, Rank = rank, Open = element.Open,
                Origins = NestedOrigins(new[] { element }) };
        public ReflectionLayoutType GetArrayType(ReflectionLayoutType elementType, ArrayShape shape) => Wrap(elementType, TypeKind.MDArray, shape.Rank);
        public ReflectionLayoutType GetSZArrayType(ReflectionLayoutType elementType) => Wrap(elementType, TypeKind.SZArray);
        public ReflectionLayoutType GetByReferenceType(ReflectionLayoutType elementType) => Wrap(elementType, TypeKind.ByRef);
        public ReflectionLayoutType GetPointerType(ReflectionLayoutType elementType) => Wrap(elementType, TypeKind.Pointer);
        public ReflectionLayoutType GetFunctionPointerType(MethodSignature<ReflectionLayoutType> signature) => Leaf;
        public ReflectionLayoutType GetModifiedType(ReflectionLayoutType modifier, ReflectionLayoutType unmodifiedType, bool isRequired) => unmodifiedType;
        public ReflectionLayoutType GetPinnedType(ReflectionLayoutType elementType) => elementType;
    }

    // A shared body's method arguments have no runtime identity. Its concrete
    // instantiations supply the method rows, including for Delegate.Method.
    private bool HasReflectableMethodArguments(MethodInfo method) =>
        !_c.SharedGenericsEnabled || !method.Context.MethodArgs.Any(Compilation.ContainsCanonPlaceholder);

    // Cache only raw definitions: planning may still add closed rows to cls.Methods.
    private List<MethodInfo> ReflectionDefinitions(ClassInfo cls)
    {
        if (!_reflectionDefinitions.TryGetValue(cls, out var definitions))
        {
            definitions = new List<MethodInfo>();
            if (!cls.Handle.IsNil)
            {
                var reader = cls.Module.Reader;
                foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetMethods())
                {
                    var definition = reader.GetMethodDefinition(handle);
                    if (definition.GetGenericParameters().Count == 0)
                        continue;
                    var method = new MethodInfo
                    {
                        DeclaringClass = cls, Name = reader.GetString(definition.Name),
                        Module = cls.Module, Handle = handle, Context = cls.Context,
                        Attributes = definition.Attributes, ImplAttributes = definition.ImplAttributes,
                        Rva = definition.RelativeVirtualAddress,
                    };
                    _metadataOnlyDefinitions.Add(method);
                    definitions.Add(method);
                }
            }
            _reflectionDefinitions[cls] = definitions;
        }
        return definitions;
    }

    private List<MethodInfo> ReflectionMethods(ClassInfo cls)
    {
        var definitions = ReflectionDefinitions(cls);
        var methods = cls.Methods.Where(HasReflectableMethodArguments).ToList();
        if (definitions.Count == 0)
            return methods;
        // A kept closed row stands for its definition; one the trim drops stands for none.
        var definitionHandles = definitions.Select(d => d.Handle).ToHashSet();
        var accessors = ReflectionAccessorHandles(cls);
        var seen = methods.Where(m => definitionHandles.Contains(m.Handle) && KeepsReflectionMethodRow(cls, m, accessors))
            .Select(m => m.Handle).ToHashSet();
        foreach (var definition in definitions)
            if (seen.Add(definition.Handle))
                methods.Add(definition);
        return methods;
    }

    private bool KeepsReflectionMethodRow(ClassInfo cls, MethodInfo method,
        HashSet<MethodDefinitionHandle> propertyAccessors)
    {
        bool ctor = IsRuntimeConstructor(method) || IsRuntimeInitializer(method);
        if (ctor ? !_c.KeepsConstructorRows(cls)
            : !_c.KeepsReflectionMetadata(cls) || !HasReflectableMethodArguments(method))
            return false;
        // Only final emission applies reference-row trimming to opaque application owners.
        if (cls.Module != _c.AppModule && CanTrimMethodRow(method, propertyAccessors))
            return false;
        return CanDescribeReflectionDefinition(method);
    }

    // Bodyless declarations (including abstract slots) have no reachable body to prove demand.
    private bool CanTrimMethodRow(MethodInfo method, HashSet<MethodDefinitionHandle> accessors) =>
        method.Rva != 0 && !IsRuntimeInitializer(method)
        && !_c.Reachable.Contains(method) && !_c.KeepsUnreachedRow(method)
        && !accessors.Contains(method.Handle) && !_activationConstructorRows.Contains(method);

    private static HashSet<MethodDefinitionHandle> ReflectionAccessorHandles(ClassInfo cls)
    {
        // Accessor descriptions survive trimming so visible properties retain their accessors.
        var result = new HashSet<MethodDefinitionHandle>();
        if (cls.Handle.IsNil)
            return result;
        var reader = cls.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetProperties())
        {
            var accessors = reader.GetPropertyDefinition(handle).GetAccessors();
            if (!accessors.Getter.IsNil) result.Add(accessors.Getter);
            if (!accessors.Setter.IsNil) result.Add(accessors.Setter);
        }
        foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetEvents())
        {
            var accessors = reader.GetEventDefinition(handle).GetAccessors();
            if (!accessors.Adder.IsNil) result.Add(accessors.Adder);
            if (!accessors.Remover.IsNil) result.Add(accessors.Remover);
            if (!accessors.Raiser.IsNil) result.Add(accessors.Raiser);
            foreach (var other in accessors.Others) result.Add(other);
        }
        return result;
    }

    /// <summary>Renders the type-metadata section of the emission: the enum and
    /// generic-open-definition type-infos, the shared-generics rgctx tables, and
    /// every class's metadata block (vtable, interface dispatch tables, reflection
    /// field/method/ctor/property tables, attribute factories, invoker thunks,
    /// ti_/ty_ definitions). One instance serves one emission: pool sequence
    /// numbers land in output bytes, so the class-major rendering order and the
    /// monotonic per-kind counters are part of the output contract (see the
    /// class-major loop in <see cref="Emit"/>).</summary>
    private sealed partial class TypeMetadataEmitter
    {
        private static string EnumStorageTypeInfo(PrimitiveTypeCode underlying) =>
            MethodCompiler.TypeInfoExprOf(TypeDesc.MakePrimitive(underlying))
                ?? throw new InvalidOperationException($"Enum storage {underlying} has no runtime identity.");

        // Enum runtime metadata: the underlying primitive's handle + the
        // (name, value) member table pre-sorted by unsigned underlying magnitude
        // (matching .NET's Enum.GetNames/GetValues order). Backs the non-generic
        // Enum.GetNames/GetName/IsDefined/Parse(Type, …) + GetEnumUnderlyingType.
        private (string Underlying, string Members, int Count) RenderEnumMembers(
            Module module, TypeDefinitionHandle handle, PrimitiveTypeCode underlying, string stem)
        {
            var ordered = MethodCompiler.SortedEnumMembers(module, handle, underlying);
            if (ordered.Count == 0)
                return (EnumStorageTypeInfo(underlying), "nullptr", 0);
            string tab = $"enummembers_{stem}";
            // Member names are C# identifiers (ASCII letters/digits/underscore), so
            // they inline safely as C string literals — no escaping/literal pool.
            // Values render in hex, as the field-row site below does: a decimal
            // long.MinValue has no C++ literal form (`-9223372036854775808LL` is a
            // negation of an unsigned literal, which C++11-narrows and fails to compile).
            var rows = ordered.Select(m => new MetadataRow(new[] { MetadataValue.Text(m.name), MetadataValue.Signed(m.value) })).ToList();
            _e.EmitMetadataTable(_sb, "Dn2CppEnumMember", tab, rows);
            return (EnumStorageTypeInfo(underlying), tab, ordered.Count);
        }

        private readonly CppEmitter _e;
        private readonly Compilation _c;
        private readonly CppOutput _o;
        // The active metadata sink: _o.Data for the shared sections; the
        // class-major loop in Emit points it at a per-class scratch block while
        // the renderers run, then back (see the loop comment there).
        private StringBuilder _sb;

        // Only file-local definitions belong here. Extern pools and symbol
        // sequences span the whole emission, including the return to Data.
        private sealed class MetadataUnit
        {
            internal readonly int Number;
            internal readonly HashSet<string> InvokerThunks = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> SlotStubs = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> InvokerMissStubs = new(StringComparer.Ordinal);
            internal readonly Dictionary<string, string> Vtables = new(StringComparer.Ordinal);
            internal readonly Dictionary<(ConstraintRecipeUse, ConstraintRecipeForm, string), string> ConstraintRecipes = new();
            internal readonly Dictionary<string, string> NestedTypeTables = new(StringComparer.Ordinal);

            internal MetadataUnit(int number) => Number = number;
        }

        private MetadataUnit _unit = new(0);

        // The grouped instantiations whose rgctx_ table was emitted (shared
        // generics), read by RenderTypeInfo to wire the type-info's trailing
        // rgctx member.
        private readonly HashSet<ClassInfo> _rgctxTableSyms = new();
        // ---- per-class metadata state, shared by the renderers below ----
        // Interface dispatch tables emitted for the current class, consumed by its
        // type-info initializer within the same block.
        private readonly Dictionary<ClassInfo, List<ClassInfo>> _itfTables = new();
        // Emitted row count per class — the real rows plus any canonical alias
        // rows (shared generics), which the type-info's interfaceCount covers.
        private readonly Dictionary<ClassInfo, int> _itfRowCounts = new();
        // The class's interface-entry table symbol — a pooled itfspool_ array
        // (see RenderItfTables), consumed by the same class's type-info
        // initializer within the same rendered block (or, when the table
        // deduplicated globally, resolved through its generated.h extern).
        private readonly Dictionary<ClassInfo, string> _itfTabSyms = new();
        private readonly Dictionary<ClassInfo, (string Expr, int Count)> _fieldTabs = new();
        private readonly Dictionary<ClassInfo, (string Expr, int Count)> _methodTabs = new();
        private readonly Dictionary<ClassInfo, (string Expr, int Count)> _ctorTabs = new();
        // The constructor rows each class's table lists, until its type-info states the rest.
        private readonly Dictionary<ClassInfo, HashSet<MethodDefinitionHandle>> _listedCtors = new();
        private readonly Dictionary<ClassInfo, (int BarePublic, int BareNonPublic, int ModifiedPublic, int ModifiedNonPublic)> _listedDefaultCtorCounts = new();
        private readonly Dictionary<ClassInfo, string> _initializerRows = new();
        private readonly Dictionary<ClassInfo, (string Expr, int Count)> _propTabs = new();
        private readonly Dictionary<ClassInfo, (string Expr, int Count)> _eventTabs = new();
        // The methods under an Object member name that got a method row, per class, for
        // the class's DN2CPP_TF_OBJECT_MEMBER_ROWS decision (CarriesObjectMemberRows).
        private readonly Dictionary<ClassInfo, HashSet<MethodDefinitionHandle>> _objectMemberRows = new();
        private readonly HashSet<ClassInfo> _objectMemberRowCarriers = new();
        // A method's address within its emitted table ("&methtab_X[k]"), so a property's
        // accessor can reference its method-table entry.
        private readonly Dictionary<MethodInfo, string> _memberAddr = new();

        private readonly HashSet<(ClassInfo Owner, EntityHandle Property)> _propertyRows = new();
        // The CppNames of the delegate classes given a multicast invoker (dginvoke_*).
        // Membership only: a hash set's order must not reach the output.
        private HashSet<string>? _delegateInvokerNames;
        // Content-deduplicated parameter tables, keyed by initializer text. Unlike
        // the invoker thunks these pools are GLOBAL (whole-emission, surviving chunk
        // rolls): the first chunk to mint an initializer defines the array with
        // external linkage and declares it in _o.Header, every later chunk references
        // it by name. Sound because pool naming is deterministic (one monotonic
        // counter per kind, claimed in TopoOrder first-encounter order, so definition
        // sites reproduce byte-identically — the self-host fixpoint relies on it) and
        // every symbol a shareable initializer names resolves globally; an initializer
        // naming a file-local symbol (ubthunk_, attribute factories) embeds its
        // uniquely named owner, so it is unique by construction.
        private readonly Dictionary<string, string> _parmPools = new(System.StringComparer.Ordinal);
        private int _parmPoolSeq;
        // Same pattern for interface slot tables (itfpool_) and generic-argument
        // vectors (genargpool_). Both are address-agnostic: interface dispatch
        // compares Dn2CppInterfaceEntry.itf and only indexes .slots, and every
        // genericArgs consumer (MakeGenericType candidate matching,
        // GetGenericArguments, array-element variance) reads the elements — no
        // runtime path keys on either array's address, so byte-identical
        // initializers can share one external-linkage array across the emission.
        private readonly Dictionary<string, string> _itfPools = new(System.StringComparer.Ordinal);
        private int _itfPoolSeq;
        private readonly Dictionary<string, string> _genargPools = new(System.StringComparer.Ordinal);
        private int _genargPoolSeq;
        // Interface-entry tables (itfspool_) intern the same way. Sharing identical
        // rows is sound only when their companion method identities agree as well.
        // The global itfpool_ names let us compare rows across chunks.
        private readonly Dictionary<string, string> _itfsPools = new(System.StringComparer.Ordinal);
        private int _itfsPoolSeq;
        // slotmiss_ and slotambig_ share a sequence across all units.
        private int _slotStubSeq;
        private int _invokerMissSeq;
        private readonly List<string> _ambiguousBindings = new();
        private readonly List<string> _virtualMethodTargets = new();
        // The C++ struct names the layout emission declares (every emitted class's
        // CppStructName — the set EmitStructs defines), computed once on first use:
        // this emitter runs strictly after the emit set is final (see the class doc),
        // so the snapshot cannot go stale. Consumed by the InvokerThunkBlocker test
        // at the two invoker-thunk call sites in BuildMemberTable.
        private HashSet<string>? _declaredStructs;
        private IReadOnlySet<string> DeclaredStructs =>
            _declaredStructs ??= _e.EmittedClasses.Select(c => c.CppStructName)
                .ToHashSet(System.StringComparer.Ordinal);
        // The enums whose ti_ is actually emitted — snapshotted by Emit once the
        // enum section has run (see the assignment there).
        private HashSet<ClassInfo> _emittedEnums = new();
        private readonly Dictionary<MethodInfo, ModifierSignature?> _modifierSignatures = new();

        private sealed class ModifiedType
        {
            internal TypeDesc Type { get; }
            internal TypeDesc[] Required { get; }
            internal TypeDesc[] Optional { get; }

            internal ModifiedType(TypeDesc type, TypeDesc[]? required = null, TypeDesc[]? optional = null)
            {
                Type = type;
                Required = required ?? Array.Empty<TypeDesc>();
                Optional = optional ?? Array.Empty<TypeDesc>();
            }
        }

        private sealed class ModifierSignature
        {
            internal ModifiedType ReturnType { get; }
            internal System.Collections.Immutable.ImmutableArray<ModifiedType> ParameterTypes { get; }

            internal ModifierSignature(MethodSignature<ModifiedType> signature)
            {
                ReturnType = signature.ReturnType;
                ParameterTypes = signature.ParameterTypes;
            }
        }

        /// <summary>Signature decoder that keeps the custom modifiers which the main
        /// TypeDesc decoder deliberately erases. A modifier belongs to the signature
        /// layer it wraps; composing an array/pointer/generic type therefore does not
        /// promote a nested element modifier to the parameter itself.</summary>
        private sealed class ModifierSignatureProvider : ISignatureTypeProvider<ModifiedType, object?>
        {
            private readonly SignatureProvider _types;

            internal ModifierSignatureProvider(SignatureProvider types) => _types = types;

            private static ModifiedType Plain(TypeDesc type) => new(type);

            public ModifiedType GetPrimitiveType(PrimitiveTypeCode typeCode) => Plain(_types.GetPrimitiveType(typeCode));
            public ModifiedType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
                Plain(_types.GetTypeFromDefinition(reader, handle, rawTypeKind));
            public ModifiedType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
                Plain(_types.GetTypeFromReference(reader, handle, rawTypeKind));
            public ModifiedType GetSZArrayType(ModifiedType elementType) => Plain(_types.GetSZArrayType(elementType.Type));
            public ModifiedType GetArrayType(ModifiedType elementType, ArrayShape shape) => Plain(_types.GetArrayType(elementType.Type, shape));
            public ModifiedType GetByReferenceType(ModifiedType elementType) => Plain(_types.GetByReferenceType(elementType.Type));
            public ModifiedType GetPointerType(ModifiedType elementType) => Plain(_types.GetPointerType(elementType.Type));
            public ModifiedType GetFunctionPointerType(MethodSignature<ModifiedType> signature)
            {
                var parameters = new TypeDesc[signature.ParameterTypes.Length];
                for (int i = 0; i < parameters.Length; i++)
                    parameters[i] = signature.ParameterTypes[i].Type;
                return Plain(_types.GetFunctionPointerType(new MethodSignature<TypeDesc>(signature.Header,
                    signature.ReturnType.Type, signature.RequiredParameterCount, signature.GenericParameterCount,
                    System.Collections.Immutable.ImmutableArray.Create(parameters))));
            }
            public ModifiedType GetGenericInstantiation(ModifiedType genericType,
                System.Collections.Immutable.ImmutableArray<ModifiedType> typeArguments)
            {
                var args = new TypeDesc[typeArguments.Length];
                for (int i = 0; i < args.Length; i++) args[i] = typeArguments[i].Type;
                return Plain(_types.GetGenericInstantiation(genericType.Type,
                    System.Collections.Immutable.ImmutableArray.Create(args)));
            }
            public ModifiedType GetGenericMethodParameter(object? genericContext, int index) =>
                Plain(_types.GetGenericMethodParameter(genericContext, index));
            public ModifiedType GetGenericTypeParameter(object? genericContext, int index) =>
                Plain(_types.GetGenericTypeParameter(genericContext, index));
            public ModifiedType GetModifiedType(ModifiedType modifier, ModifiedType unmodifiedType, bool isRequired)
            {
                var prior = isRequired ? unmodifiedType.Required : unmodifiedType.Optional;
                var next = new TypeDesc[prior.Length + 1];
                next[0] = modifier.Type;
                Array.Copy(prior, 0, next, 1, prior.Length);
                return isRequired
                    ? new ModifiedType(unmodifiedType.Type, next, unmodifiedType.Optional)
                    : new ModifiedType(unmodifiedType.Type, unmodifiedType.Required, next);
            }
            public ModifiedType GetPinnedType(ModifiedType elementType) => Plain(_types.GetPinnedType(elementType.Type));
            public ModifiedType GetTypeFromSpecification(MetadataReader reader, object? genericContext,
                TypeSpecificationHandle handle, byte rawTypeKind) =>
                reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        }

        /// <summary>The function pointer type that <paramref name="type"/>, parameter
        /// <paramref name="parameter"/> of <paramref name="method"/> (-1 for its return),
        /// is or ends at through pointer and by-ref levels, spelled from the metadata
        /// signature; null for any other type or an undecodable signature. Open
        /// spelling remains Invoke's descriptor, but cannot identify a binding.</summary>
        private (string Key, string Name, bool Known, BindingSignature Binding)? FunctionPointerSpelling(MethodInfo method, int parameter, TypeDesc type)
        {
            var t = type;
            while (t is { Kind: TypeKind.ByRef or TypeKind.Pointer, IsFunctionPointer: false, Element: { } element })
                t = element;
            if (!t.IsFunctionPointer)
                return null;
            var signature = _e.ReflectionSignature(method);
            if (signature is not { } decoded)
                return null;
            var spelled = parameter < 0 ? decoded.ReturnType
                : parameter < decoded.ParameterTypes.Length ? decoded.ParameterTypes[parameter] : null;
            if (spelled?.FunctionPointer is not { } f)
                return null;
            if (f.Open)
                _e.NoteBindingFunctionPointer(method, parameter, type, f.Binding);
            return (f.Key, f.Name, !f.Open, f.Binding);
        }

        private (string Key, string Name, bool Known, BindingSignature Binding)? FunctionPointerSpelling(ClassInfo cls,
            FieldDefinitionHandle handle, TypeDesc type)
        {
            while (type is { Kind: TypeKind.Pointer, IsFunctionPointer: false, Element: { } element })
                type = element;
            if (!type.IsFunctionPointer || handle.IsNil)
                return null;
            try
            {
                var field = cls.Module.Reader.GetFieldDefinition(handle);
                var spelled = field.DecodeSignature(new FunctionPointerSpellingProvider(_e, _c.SigProvider), cls.Context);
                return spelled.FunctionPointer is { } f ? (f.Key, f.Name, !f.Open, f.Binding) : null;
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                return null;
            }
        }

        private ModifierSignature? CustomModifiers(MethodInfo method)
        {
            if (_modifierSignatures.TryGetValue(method, out var cached))
                return cached;
            try
            {
                var md = method.Module.Reader.GetMethodDefinition(method.Handle);
                cached = new ModifierSignature(md.DecodeSignature(
                    new ModifierSignatureProvider(_c.SigProvider), method.Context));
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                cached = null;
            }
            _modifierSignatures[method] = cached;
            return cached;
        }

        private void NoteModifierTypes(ModifiedType type)
        {
            foreach (var modifier in type.Required)
                if (modifier.Class is { } cls) _c.NoteReferencedType(cls);
            foreach (var modifier in type.Optional)
                if (modifier.Class is { } cls) _c.NoteReferencedType(cls);
        }

        private (string Expr, int Count) RenderCustomModifiers(TypeDesc[] modifiers)
        {
            if (modifiers.Length == 0)
                return ("nullptr", 0);
            var rows = new string[modifiers.Length];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = _e.MemberTypeInfoExpr(modifiers[i], _emittedEnums);
            return (TypeArgumentVector(string.Join(", ", rows)), rows.Length);
        }

        internal TypeMetadataEmitter(CppEmitter e, CppOutput o)
        {
            _e = e;
            _c = e._c;
            _o = o;
            _sb = o.Data;
        }

        // Whether a row can be entered late-bound, as no compiled call site names it:
        // reflection invokes or binds rows, and a hot-update patch imports them.
        private bool RowsEnteredLateBound
            => _c.ReflectionInvokeUsed || _c.NeedsReflectionDelegateBind || _e._hotUpdateBase;

        /// <summary>Append an open generic DEFINITION's kind flags — the bits behind
        /// <c>Type.IsValueType</c>/<c>IsInterface</c>/<c>IsAbstract</c>/<c>IsClass</c>/
        /// <c>IsSealed</c> — to <paramref name="flagBits"/>. A <c>gendef_</c> handle is what
        /// a bare <c>typeof(Def&lt;&gt;)</c> reflects over, so both emit routes (natural off
        /// a closed instantiation, synthetic for a def with no close) must carry them or the
        /// definition reads as a non-sealed reference class. Interface ⟹ abstract, mirroring
        /// the closed-type flag rule.</summary>
        private static void AddGenericDefKindFlags(List<string> flagBits, bool isValueType, bool isInterface, bool isAbstract, bool isSealed, bool isDelegate)
        {
            if (isValueType)
                flagBits.Add("DN2CPP_TF_VALUETYPE");
            if (isInterface)
            {
                flagBits.Add("DN2CPP_TF_INTERFACE");
                flagBits.Add("DN2CPP_TF_ABSTRACT");
            }
            else if (isAbstract)
                flagBits.Add("DN2CPP_TF_ABSTRACT");
            if (isSealed)
                flagBits.Add("DN2CPP_TF_SEALED");
            if (isDelegate)
                flagBits.Add("DN2CPP_TF_DELEGATE");
        }

        /// <summary>Whether <paramref name="defName"/> is one of the five generic collection
        /// interfaces an SZArray implements over its element. The bit rides the DEFINITION
        /// handle (one stamp covers every close), and <c>dn2cpp_isinst</c> reads it off a
        /// closed target's genericDef to answer <c>(array) is IList&lt;T&gt;</c> — with
        /// array-element covariance on the type argument — independent of the lazy dispatch
        /// map. Asked at BOTH gendef mint sites, because a definition first named by a
        /// relation-only array row mints its handle through the minimal-type-info route,
        /// where a missing bit is a type test that silently answers false.</summary>
        private static bool IsArrayGenericItfDef(string defName) =>
            defName is "System.Collections.Generic.IEnumerable`1"
                or "System.Collections.Generic.ICollection`1"
                or "System.Collections.Generic.IList`1"
                or "System.Collections.Generic.IReadOnlyList`1"
                or "System.Collections.Generic.IReadOnlyCollection`1";

        /// <summary>The SUBSTITUTION-INVARIANT relations a <c>gendef_</c> shell carries: its
        /// nearest ancestor naming no type parameter as the base pointer, and one
        /// nullptr-slot row per such interface in the definition's transitive closure — the
        /// same relation-only shape <see cref="RenderItfTables"/> gives an interface or an
        /// abstract class.
        ///
        /// <para>Substitution cannot touch a type that names no type parameter, so this set —
        /// non-generic ancestry plus closed fixed-argument entries like <c>B&lt;int&gt;</c> —
        /// is the same for the definition and for every close of it. That identity is the
        /// whole invariant: it makes <c>typeof(IMarker).IsAssignableFrom(typeof(Box&lt;&gt;))</c>
        /// answer True with nothing minted HERE — the reads this side makes are lookup-only,
        /// and a closed entry a typeof-only program never instantiates was minted upstream by
        /// the wiring pass. Relations spelled in the definition's parameters are absent from
        /// these hot rows; cold reflection resolves its symbolic base separately.</para>
        ///
        /// <para>Rows are filtered by the definedness test rather than force-emitted, exactly
        /// as RenderItfTables filters its own, so the answer degrades to a SUBSET of .NET's
        /// the same monotone way. A definition no close exists of has its ancestry minted and
        /// forced into the emit set upstream (Compilation.WireTypeofOpenGenericDefAncestry).
        /// The base of a value type or interface stays null, matching the closed-type
        /// rule.</para>
        /// </summary>
        private (string Base, string Itfs, int ItfCount) GenericDefRelations(
            string defSym, ClassInfo? nonGenericBase, List<ClassInfo> itfs, bool isValueType, bool isInterface)
        {
            string baseExpr =
                isValueType || isInterface ? "nullptr"
                : nonGenericBase is { } b && _e.TypeInfoSymbolDefined(b.CppTypeInfoName)
                    ? _e.TypeInfoRef(b, "generic-definition nearest invariant base")
                    : "&dn2cpp_object_type";
            var rows = itfs
                .Where(i => _e.RelationRowDefined(i))
                .Select(i => $"{{ {_e.TypeInfoRef(i, "generic-definition relation row")}, nullptr }}")
                .ToList();
            if (rows.Count == 0)
                return (baseExpr, "nullptr", 0);
            // File-local, defined immediately before the handle whose initializer is its
            // only reader; the gendef sections all render into the primary metadata TU.
            string tab = "gendefitfs_" + defSym;
            _sb.AppendLine($"static const Dn2CppInterfaceEntry {tab}[] = {{ {string.Join(", ", rows)} }};");
            return (baseExpr, tab, rows.Count);
        }

        /// <summary>Record that this emission defines the type-info symbol
        /// <paramref name="sym"/> — the defined half of
        /// <see cref="CppEmitter.AssertNamedTypeInfosDefined"/>. Filtered to <c>ti_</c>
        /// symbols (a runtime-raised exception's <c>tibind_</c> or a shared handle is not a
        /// per-type <c>ti_</c> a body ever names), so the set holds exactly what the named
        /// half can hold.</summary>
        private void NoteDefinedTypeInfo(string sym)
        {
            if (sym.StartsWith("ti_", System.StringComparison.Ordinal))
                _e._definedTypeInfoSyms.Add(sym);
        }

        /// <summary>The intrinsic-modeled classes / interfaces a lowering named by their own
        /// <c>&amp;ti_&lt;T&gt;</c> handle — the generic Class arm of
        /// <see cref="MethodCompiler.TypeInfoExprOf"/>, reached by a
        /// <c>typeof</c>/<c>isinst</c>/<c>castclass</c>/<c>box</c>/array-covariance site — that
        /// no other pass emits. A non-intrinsic referenced reference type is pulled into the
        /// emit set opaquely by <see cref="CppEmitter.Emit"/>; an intrinsic one is skipped
        /// there, so its <c>ti_</c> would be undeclared at link time. The predicate is
        /// decode-free (names, flags and <see cref="ClassInfo.CppTypeInfoName"/> only) and
        /// selects exactly: a type whose body-path type-info expression IS its own <c>ti_</c>
        /// (not a shared runtime handle like Decimal/Task/an exception) yet which nothing
        /// emits. Enums are excluded (emitted by their own loop).
        ///
        /// <para>An ordinary type first named by a reflection row joins with its base and
        /// interfaces, but not a managed layout or callable members. If the emit closure
        /// deferred implementers' interface instantiations, bring those in as well so
        /// variance tests through their handles see the same relations.</para></summary>
        private List<ClassInfo> ReferencedIntrinsicTypeInfos(bool includeSignatureRelations = false)
        {
            var topo = _e.TopoOrder().ToHashSet();
            bool Eligible(ClassInfo c) => !c.IsEnum
                && !_e._emit.Contains(c)
                && !topo.Contains(c)
                // Runtime handles already supply identity. Bound handles receive
                // full metadata through the class-major pass, never a minimal const TI.
                && CoreIntrinsics.RuntimeTypeInfoSymbol(c) is null
                && MethodCompiler.TypeInfoExprOf(TypeDesc.MakeClass(c)) == "&" + c.CppTypeInfoName;
            var result = _c.ReferencedTypes.Where(Eligible).ToHashSet();
            var pending = result.ToList();
            void Join(ClassInfo c)
            {
                if (Eligible(c) && result.Add(c))
                    pending.Add(c);
            }
            for (int i = 0; i < pending.Count; i++)
            {
                var cls = pending[i];
                // A late ordinary handle has no layout, but its ancestry is observable.
                // Only the shape is needed; collecting members here would expand retention.
                if (includeSignatureRelations && cls.IntrinsicCppName is null)
                {
                    _c.EnsureShape(cls);
                    if (!cls.IsValueType && cls.BaseClass is { } parent)
                        Join(parent);
                    foreach (var inherited in cls.Interfaces)
                        Join(inherited);
                }
                foreach (var arg in cls.Context.TypeArgs)
                {
                    if (arg is { Kind: TypeKind.Class, Class: { } nested })
                        Join(nested);
                }
                var deferred = _e.DeferredInstantiations(cls);
                if (deferred.Count != 0)
                    foreach (var inherited in cls.Interfaces)
                        Join(inherited);
                foreach (var instantiation in deferred)
                    if (!Compilation.ContainsCanonPlaceholder(instantiation))
                        Join(instantiation);
            }
            return result.OrderBy(c => c.CppName, System.StringComparer.Ordinal).ToList();
        }

        // A constructed identity is valid only if every argument or element can
        // name its own handle. Never intern a missing leaf under System.Object.
        private bool TryNoteSignatureIdentity(TypeDesc type)
        {
            if (type.Kind is TypeKind.SZArray or TypeKind.MDArray)
                return TryNoteSignatureIdentity(type.Element!);
            if (type.Kind == TypeKind.External && _c.ResolveExternalClass(type) is { } resolved)
                type = TypeDesc.MakeClass(resolved);
            type = _e.ReflectionIdentityType(type);
            if (type.Class is not { } cls)
                return MethodCompiler.TypeInfoExprOf(type) is not null;
            if (CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is null
                && MethodCompiler.TypeInfoExprOf(type) != "&" + cls.CppTypeInfoName)
                return false;
            if (!cls.Context.TypeArgs.All(TryNoteSignatureIdentity))
                return false;
            _e.NoteQueryIdentity(type);
            return true;
        }

        /// <summary>One type the reflection tables will name by its type-info: a member's
        /// type, a closed generic argument, or an array member's element. An enum is noted
        /// referenced so its own <c>ti_</c> is emitted by the referenced-enum loops below:
        /// <see cref="CppEmitter.FieldTypeInfoExpr"/> degrades an enum without one to
        /// System.Object, and an enum only a reflected row names has no token site to have
        /// noted it. An SZArray records its element (<see cref="Compilation.NoteArrayElementType"/>
        /// — the same route every <c>newarr</c>/<c>typeof(T[])</c> site takes) so the precise
        /// <c>ti_arr_&lt;elem&gt;</c> handle the SZArray arm names is forward-declared and
        /// emitted. Concrete MDArray types register their element and rank together so
        /// member rows can name the same static handle as the runtime array interner.
        /// A cross-assembly name is promoted as FieldTypeInfoExpr promotes it. Additional definitions
        /// record concrete intrinsic signature identities for the minimal type-info pass.</summary>
        private void NoteReflectedType(TypeDesc t, bool definitionSignature = false)
        {
            if (t is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.TypedReference })
            {
                _e.NoteQueryIdentity(t);
                return;
            }
            // Template array signatures substitute their elements from recipes, never
            // from a static handle containing canonical placeholders.
            if (t.Kind is TypeKind.SZArray or TypeKind.MDArray && Compilation.ContainsCanonPlaceholder(t))
            {
                _c.NoteMdArrayUse();
                return;
            }
            if (HasReflectionSignatureShape(t) && !Compilation.ContainsGenericVar(t)
                && !Compilation.ContainsCanonPlaceholder(t))
            {
                _e.NoteReflectionSignatureLeaves(CppEmitter.ArraySignatureFromType(t), _ => { });
                if (t.Kind is TypeKind.SZArray or TypeKind.MDArray)
                    _c.NoteMdArrayUse();
            }
            // A by-ref or pointer member names its element (CppEmitter.ReflectionPass).
            if (t is { Kind: TypeKind.ByRef or TypeKind.Pointer, Element: { } element })
            {
                NoteReflectedType(element, definitionSignature);
                return;
            }
            if (t.Kind == TypeKind.External && _c.ResolveExternalClass(t) is { } xc)
                t = TypeDesc.MakeClass(xc);
            if (t is { Kind: TypeKind.Class, Class: { } signatureClass }
                && (signatureClass.IntrinsicCppName is not null || signatureClass.IsByRefLike)
                && !Compilation.ContainsGenericVar(t) && !Compilation.ContainsCanonPlaceholder(t))
            {
                // A reflected signature can report the real identity without
                // acquiring a managed layout or making the member invokable.
                _e.NoteQueryIdentity(t);
                return;
            }
            if (t is { Kind: TypeKind.Class, Class: { Context.TypeArgs.Length: > 0 } closed }
                && !_e._emit.Contains(closed) && !Compilation.ContainsGenericVar(closed)
                && !Compilation.ContainsCanonPlaceholder(closed))
            {
                if (_pendingClosedSignatureIdentities is { } pending)
                    pending.Add(t);
                else
                    TryNoteSignatureIdentity(t);
            }
            if (t is { Kind: TypeKind.Class, Class: { IsEnum: true } en })
            {
                if (!Compilation.ContainsCanonPlaceholder(t))
                    _c.NoteReferencedType(en);
                return;
            }
            if (t is { Kind: TypeKind.MDArray, Element: { } mdElement }
                && !HasSignatureShape(t) && !Compilation.ContainsGenericVar(t))
            {
                if (TryNoteSignatureIdentity(mdElement))
                    _c.NoteMdArrayType(t);
                return;
            }
            // A member row names a canonical interface only on a runtime-template
            // level, whose clones copy the row.
            if (t is { Kind: TypeKind.Class, Class: { IsInterface: true } itf })
                _e.NoteTemplateCanonicalInterface(itf);
            if (t is not { Kind: TypeKind.SZArray, Element: { Kind: TypeKind.Primitive or TypeKind.Class or TypeKind.External or TypeKind.SZArray or TypeKind.MDArray } el })
                return;
            if (TryNoteSignatureIdentity(el))
                _c.NoteArrayElementType(el);
            NoteReflectedType(el, definitionSignature);
        }

        // The row a lookup selects on an owner that lists no others names its whole signature,
        // even where nothing else brings a type of it into the image.
        private void NoteSelectedRow(MethodInfo method)
        {
            foreach (var type in method.Signature.ParameterTypes.Append(method.Signature.ReturnType).Concat(method.Context.MethodArgs))
                if (!Compilation.ContainsGenericVar(type))
                {
                    NoteReflectedType(type);
                    var identity = type.Kind is TypeKind.ByRef or TypeKind.Pointer && type.Element is { } element ? element : type;
                    if (_pendingClosedSignatureIdentities is { } pending)
                        pending.Add(identity);
                    else
                        TryNoteSignatureIdentity(identity);
                }
        }

        /// <summary>Pre-notes every type the reflection tables name by its type-info
        /// (<see cref="NoteReflectedType"/>) — field types (<see cref="RenderFieldTable"/>),
        /// method/ctor return, parameter and generic-argument types
        /// (<see cref="BuildMemberTable"/> via <see cref="RenderMemberTables"/>), property
        /// types (<see cref="BuildPropTable"/>) and the closed generic-argument vectors
        /// (<see cref="RenderTypeInfo"/>) — by mirroring those emitters' class/member
        /// filters, so it reads exactly the member types they read (the trim rule is applied
        /// before any signature is touched, like BuildMemberTable's row loop). MUST run
        /// before the forward-declaration loops in <see cref="Emit"/>: the ti_arr_/ti_md_/enum-ti_
        /// externs — and with them the declared-handle record
        /// <see cref="CppEmitter.ArrayTypeInfoDeclared"/> answers from — are taken there, and
        /// a type noted later can no longer be named by a member row. Each mirrored emitter
        /// names this method at its guard.</summary>
        private void NoteReflectedMemberTypes()
        {
            foreach (var cls in _e.TopoOrder())
            {
                if (cls.IsEnum)
                    continue;
                // RenderItfTables' rows of a runtime-template level, which its clones copy.
                if (_e.IsRuntimeTemplateLevel(cls))
                    for (var c = cls; c is not null; c = c.BaseClass)
                        foreach (var itf in c.Interfaces)
                            _e.NoteTemplateCanonicalInterface(itf);
                // RenderFieldTable's rows.
                if (ReflectedFieldRows(cls) is { } fieldRows)
                    foreach (var f in fieldRows)
                    {
                        NoteReflectedType(f.Type);
                        if (HasReflectionSignatureShape(f.Type))
                            _e.NoteReflectionSignatureLeaves(_e.ReflectionFieldSignature(f).Binding, leaf => NoteReflectedType(leaf));
                    }
                // RenderTypeInfo's generic-argument vector gate (its _genericDefSyms
                // lookup succeeds exactly when GenericDefInfo is non-null).
                if (!_e.IsCanonicalWorld(cls) && !_e.SkipsCanonicalMetadata(cls)
                    && _e.GenericDefInfo(cls) is not null)
                    foreach (var a in cls.Context.TypeArgs)
                        NoteReflectedType(a);
                // RenderMemberTables' guard + BuildMemberTable's row trim.
                if (_e.IsCanonicalWorld(cls))
                    continue;
                var opaqueRows = _e.IsOpaque(cls) && !_c.RuntimeInterfaceMetadata.Contains(cls) ? OpaqueMemberRows(cls) : null;
                if (opaqueRows is { Count: 0 } && !_e._constructorRowOwners.Contains(cls))
                    continue;
                bool keepRefl = _c.KeepsReflectionMetadata(cls);
                var propertyAccessors = ReflectionAccessorHandles(cls);
                var accessorRows = new HashSet<MethodDefinitionHandle>();
                foreach (var m in opaqueRows is null ? _e.ReflectionMethods(cls)
                             : cls.Methods.Where(_e._activationConstructorRows.Contains).Union(opaqueRows))
                {
                    bool methodRow = !IsRuntimeConstructor(m) && !IsRuntimeInitializer(m)
                        && !(_c.SharedGenericsEnabled
                            && m.Context.MethodArgs.Any(Compilation.ContainsCanonPlaceholder));
                    if (methodRow)
                        accessorRows.Add(m.Handle);
                    if (!_e.KeepsReflectionMethodRow(cls, m, propertyAccessors))
                        continue;
                    bool definitionOnly = m.Signature.GenericParameterCount > 0 && m.Context.MethodArgs.Length == 0;
                    var decodedSignature = HasReflectionSignatureShape(m.Signature.ReturnType) || m.Signature.ParameterTypes.Any(HasReflectionSignatureShape)
                        ? _e.ReflectionSignature(m) : null;
                    void NoteSignatureType(TypeDesc type, BindingSignature? binding)
                    {
                        if (definitionOnly && (Compilation.ContainsGenericVar(type) || Compilation.ContainsCanonPlaceholder(type)))
                            return;
                        bool addedDefinition = definitionOnly && _e._metadataOnlyDefinitions.Contains(m);
                        NoteReflectedType(type, addedDefinition);
                        if (HasReflectionSignatureShape(type) && binding is not null)
                            _e.NoteReflectionSignatureLeaves(binding, leaf => NoteReflectedType(leaf, addedDefinition));
                    }
                    NoteSignatureType(m.Signature.ReturnType, decodedSignature?.ReturnType.Binding);
                    for (int i = 0; i < m.Signature.ParameterTypes.Length; i++)
                        NoteSignatureType(m.Signature.ParameterTypes[i], decodedSignature?.ParameterTypes[i].Binding);
                    foreach (var ga in m.Context.MethodArgs)
                        NoteReflectedType(ga);
                    if (_c.ListsIntrinsicCallableRow(m) || definitionOnly && opaqueRows is not null)
                        NoteSelectedRow(m);
                    if (CustomModifiers(m) is { } modifiers)
                    {
                        NoteModifierTypes(modifiers.ReturnType);
                        foreach (var p in modifiers.ParameterTypes)
                            NoteModifierTypes(p);
                    }
                }
                // BuildPropTable's rows: a property renders (with its decoded type) when
                // either accessor is in the type's method list; accessor descriptions
                // survive trimming, and the property type is noted by the same condition.
                if (!keepRefl)
                    continue;
                try
                {
                    var reader = cls.Module.Reader;
                    var td = reader.GetTypeDefinition(cls.Handle);

                    foreach (var ph in td.GetProperties())
                    {
                        var acc = reader.GetPropertyDefinition(ph).GetAccessors();
                        if ((acc.Getter.IsNil || !accessorRows.Contains(acc.Getter))
                            && (acc.Setter.IsNil || !accessorRows.Contains(acc.Setter)))
                            continue;
                        NoteReflectedType(
                            reader.GetPropertyDefinition(ph).DecodeSignature(_c.SigProvider, cls.Context).ReturnType);
                    }
                }
                catch (Exception e) when (!Compilation.IsMustEscape(e))
                { /* no decodable property metadata — BuildPropTable yields no rows either */ }
            }
            foreach (var method in RuntimeOwnedRows())
                NoteSelectedRow(method);
            foreach (var field in _c.NamedTypeFields)
                NoteReflectedType(field.Type);
            foreach (var (owner, properties) in _c.NamedIntrinsicProperties)
                if (_c.KeepsReflectionMetadata(owner))
                    foreach (var method in properties.Values.SelectMany(methods => methods).Distinct())
                        NoteSelectedRow(method);
            // EmitDelegateMethodCatalog's rows of runtime-owned classes: a member that compiles
            // its own IL can be the only one to name an array type.
            if (_c.ReadsDelegateMethod)
                foreach (var cls in _c.Classes.ToList())
                    if (CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is not null && !_e.SkipsCanonicalMetadata(cls)
                        && _c.KeepsReflectionMetadata(cls))
                        foreach (var method in cls.EnsureMembers().Methods.Where(IsDelegateCatalogRow).ToList())
                            foreach (var type in method.EnsureSignature().Signature.ParameterTypes.Append(method.Signature.ReturnType))
                                if (type.Kind == TypeKind.SZArray)
                                    NoteReflectedType(type);
            // EmitReferencedIntrinsicTypeInfos' generic-argument vectors: those rows are
            // outside the emit set, so the walk above never reaches them.
            foreach (var cls in _e._referencedIntrinsicTis)
                if (_e.GenericDefInfo(cls) is not null)
                    foreach (var a in cls.Context.TypeArgs)
                        NoteReflectedType(a);
            // The enums' argument vectors, whose arguments can bring further enums.
            var enums = new HashSet<ClassInfo>();
            while (_c.ReferencedTypes.Where(c => c.IsEnum && c.Context.TypeArgs.Length != 0
                       && !_e.IsCanonicalWorld(c) && enums.Add(c)).ToList() is { Count: not 0 } added)
                foreach (var en in added)
                    foreach (var a in en.Context.TypeArgs)
                        NoteReflectedType(a);
        }

        /// <summary>Notes the generic arguments of the type-infos
        /// <see cref="EmitReferencedIntrinsicTypeInfos"/> defines, and the types and generic
        /// definitions their selected rows name, until the set stops growing: an interface
        /// that joins there late brings instantiations nothing else names, so their argument
        /// vectors are the first to name those arguments.</summary>
        private void NoteReferencedIntrinsicArguments(bool includeSignatureRelations = false)
        {
            while (true)
            {
                foreach (var cls in _e._referencedIntrinsicTis)
                {
                    if (_e.GenericDefInfo(cls) is not null)
                        foreach (var a in cls.Context.TypeArgs)
                            NoteReflectedType(a);
                    foreach (var method in ReferencedIntrinsicHelperRows(cls))
                    {
                        NoteSelectedRow(method);
                        NoteMemberMethodConstraints(method);
                    }
                }
                if (_memberDefinitions is null)
                    NoteGenericDefinitionMemberTypes();
                var joined = ReferencedIntrinsicTypeInfos(includeSignatureRelations);
                if (joined.SequenceEqual(_e._referencedIntrinsicTis))
                    return;
                _e._referencedIntrinsicTis = joined;
            }
        }

        private HashSet<TypeDesc>? _pendingClosedSignatureIdentities = new();
        private readonly HashSet<ClassInfo> _signatureOnlyTypeInfos = new();

        private void CompleteSignatureTypeInfos()
        {
            var pending = _pendingClosedSignatureIdentities!;
            _pendingClosedSignatureIdentities = null;
            foreach (var signature in pending)
                TryNoteSignatureIdentity(signature);
            AdmitIdentityTypeInfos();
        }

        private void AdmitIdentityTypeInfos()
        {
            // Classify newly admitted handles by how they entered the emit set, not by
            // the absence of helper rows. Existing handles can be bases of runtime-owned
            // types that continue an ordinary GetFields/GetMethods walk through them.
            var existing = _e._referencedIntrinsicTis.ToHashSet();
            _e._referencedIntrinsicTis = ReferencedIntrinsicTypeInfos(includeSignatureRelations: true);
            NoteReferencedIntrinsicArguments(includeSignatureRelations: true);
            if (_c.PlantUnmappedArrayGenericItfRows().Count > 0)
                _e._referencedIntrinsicTis = ReferencedIntrinsicTypeInfos(includeSignatureRelations: true);
            foreach (var type in _e._referencedIntrinsicTis)
                if (!existing.Contains(type))
                    _signatureOnlyTypeInfos.Add(type);
        }

        /// <summary>Gives the type around each nested one a handle for <c>Type.DeclaringType</c>
        /// to return. One that nothing else brought into the image joins with its identity,
        /// formal parameters and ancestry, and refuses a query for its members.</summary>
        private void CompleteEnclosingTypeInfos()
        {
            _memberDefinitions = _constraintDefinitions.Keys.ToHashSet(StringComparer.Ordinal);
            var known = new HashSet<(Module, TypeDefinitionHandle)>();
            bool added;
            do
            {
                added = false;
                foreach (var (module, handle) in IdentityDefinitions())
                {
                    var reader = module.Reader;
                    for (var owner = reader.GetTypeDefinition(handle).GetDeclaringType(); !owner.IsNil && known.Add((module, owner));
                         owner = reader.GetTypeDefinition(owner).GetDeclaringType())
                    {
                        added = true;
                        if (module.ClassMap.TryGetValue(owner, out var enclosing))
                            _c.NoteTypeIdentityClosure(TypeDesc.MakeClass(enclosing), keepSeed: false);
                        else
                            NoteConstraintDefinition(_c.GenericDefinitionKey(module, owner));
                    }
                }
                AdmitIdentityTypeInfos();
                // Their attribute rows can name further nested types.
                if (added && _c.ReadsAttributes)
                    NoteIdentityAttributeRows();
            } while (added);
        }

        // The definitions of the types that have an identity so far.
        private List<(Module, TypeDefinitionHandle)> IdentityDefinitions()
            => _e.TopoOrder().Concat(_c.ReferencedTypes).Concat(_e._referencedIntrinsicTis)
                .Where(c => !c.Handle.IsNil && !_e.IsCanonicalWorld(c)).Select(c => (c.Module, c.Handle))
                .Concat(_c.TypeofOpenGenericDefs.Keys.Select(_c.OpenGenericDefHandleByName).OfType<(Module, TypeDefinitionHandle)>())
                .ToList();

        private readonly HashSet<(Module, TypeDefinitionHandle)> _notedAttributeRows = new();

        /// <summary>Declares what the attribute rows of every user type with an identity name.
        /// Discovery noted only the classes it had seen, and bodies and the passes above name
        /// more types; an attribute type named here brings rows of its own.</summary>
        private void NoteIdentityAttributeRows()
        {
            bool added;
            do
            {
                added = false;
                foreach (var (module, handle) in IdentityDefinitions())
                    if (_c.IsUserModule(module) && _notedAttributeRows.Add((module, handle)))
                    {
                        _c.NoteIdentityAttributeRows(module, handle);
                        added = true;
                    }
                AdmitIdentityTypeInfos();
            } while (added);
        }

        /// <summary>The pooled <c>genargpool_</c> symbol for <paramref name="cls"/>'s closed
        /// type arguments. Byte-identical vectors are interned across the whole emission
        /// (first definition wins; explicit <c>extern</c> because a namespace-scope const
        /// array defaults to internal linkage) — every runtime consumer reads the elements,
        /// never the array's address.</summary>
        private string GenericArgVector(ClassInfo cls)
        {
            return TypeArgumentVector(cls.Context.TypeArgs);
        }

        private string TypeArgumentVector(TypeDesc[] arguments)
        {
            if (!arguments.Any(HasReflectionSignatureShape))
                return TypeArgumentVector(string.Join(", ", arguments.Select(a => _e.MemberTypeInfoExpr(a, _emittedEnums))));
            string key = "signature:" + string.Join("|", arguments.Select(Compilation.IdentityMangle));
            if (_genargPools.TryGetValue(key, out var pooled))
                return pooled;
            string arr = $"genargpool_{_genargPoolSeq++}";
            var initializers = new string[arguments.Length];
            var assignments = new List<string>();
            for (int i = 0; i < arguments.Length; i++)
            {
                var argument = arguments[i];
                if (HasReflectionSignatureShape(argument))
                {
                    initializers[i] = "nullptr";
                    string signature = _e.EmitBindingSignature(_sb,
                        _e.QuerySignature(CppEmitter.ArraySignatureFromType(argument)), query: true);
                    assignments.Add($"    {arr}[{i}] = dn2cpp_signature_type({signature});");
                }
                else
                    initializers[i] = _e.MemberTypeInfoExpr(argument, _emittedEnums);
            }
            // Interned signature handles exist only after runtime initialization.
            // Publish the complete vector before any managed body or cctor can run.
            _sb.AppendLine($"const Dn2CppTypeInfo* {arr}[] = {{ {string.Join(", ", initializers)} }};");
            _o.Header.AppendLine($"extern const Dn2CppTypeInfo* {arr}[];");
            string init = "init_" + arr;
            _sb.AppendLine($"void {init}() {{");
            foreach (string assignment in assignments)
                _sb.AppendLine(assignment);
            _sb.AppendLine("}");
            _o.Header.AppendLine($"void {init}();");
            _e._signatureTypeArgumentInitializers.Add(init);
            _genargPools[key] = arr;
            return arr;
        }

        private string TypeArgumentVector(string gaInit)
        {
            if (_genargPools.TryGetValue(gaInit, out var pooled))
                return pooled;
            string arr = $"genargpool_{_genargPoolSeq++}";
            _sb.AppendLine($"extern const Dn2CppTypeInfo* const {arr}[] = {{ {gaInit} }};");
            _o.Header.AppendLine($"extern const Dn2CppTypeInfo* const {arr}[];");
            _genargPools[gaInit] = arr;
            return arr;
        }

        /// <summary>The minimal type-infos of the classes <see cref="ReferencedIntrinsicTypeInfos"/>
        /// forward-declared: name, base chain (null for a value type or interface),
        /// runtime-struct size where one exists, and
        /// the flag bits <c>dn2cpp_isinst</c>/
        /// <c>dn2cpp_type_is_*</c> read. Relation-only interface rows may be present; calls
        /// are intrinsic-dispatched without vtables or member/interface dispatch tables.
        /// No baked Type companion, so typeof interns lazily. An
        /// intrinsic value that can be boxed wires the object virtuals its runtime payload
        /// can answer without a managed body.
        ///
        /// A CLOSED intrinsic generic also carries genericDef + genericArgs, minting the
        /// family's open-definition handle when no emitted instantiation did: without them
        /// Type.Name/ToString/FullName have nothing to normalize or compose from. Hence the
        /// position — after the gendef loops and after <c>_emittedEnums</c>.</summary>
        private void EmitReferencedIntrinsicTypeInfos()
        {
            foreach (var c in _e._referencedIntrinsicTis)
            {
                if (_e.GenericDefInfo(c) is not { } gi || _e._genericDefSyms.ContainsKey(gi.DefName))
                    continue;
                string defBase = CppNaming.GenericDefinitionStem(gi.DefName);
                string defSym = "gendef_" + defBase;
                _e._genericDefSyms[gi.DefName] = defSym;
                // Variance rides the definition handle, whichever route mints it.
                int varMask = _c.GenericVarianceMask(c);
                var defFlagBits = new List<string> { "DN2CPP_TF_GENERICDEF" };
                AddGenericDefKindFlags(defFlagBits, c.IsValueType, c.IsInterface, c.IsAbstract, c.IsSealed, c.IsDelegate);
                if (IsNestedType(c))
                    defFlagBits.Add("DN2CPP_TF_NESTED");
                if (varMask != 0)
                    defFlagBits.Add("DN2CPP_TF_VARIANT");
                if (_e.IsCovariantGenericDef(c))
                    defFlagBits.Add("DN2CPP_TF_COVARIANT");
                if (IsArrayGenericItfDef(gi.DefName))
                    defFlagBits.Add("DN2CPP_TF_ARRAY_GEN_ITF");
                string defFlags = "(" + string.Join(" | ", defFlagBits) + ")";
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo {defSym};");
                bool invalidDefCctor = _c.HasInvalidStaticCctor(c.Module, c.Handle);
                var defAnc = _c.OpenGenericDefAncestry(c.Module, c.Handle);
                var (dfBase, dfItfs, dfItfCount) =
                    GenericDefRelations(defBase, defAnc.Base, defAnc.Interfaces, c.IsValueType, c.IsInterface);
                var (defIlAttrs, defToken) = TypeIlMeta(c);
                _e.EmitTypeInfo(_sb, defSym, GenericDefinitionMembers(new TypeMetadata {
                    Native = _c.UsesNativeReflectionMetadata(gi.DefName),
                    Name = Compilation.GenericDefinitionName(gi.DefName), DefinitionKey = gi.DefName, Base = dfBase, Interfaces = dfItfs, InterfaceCount = dfItfCount,
                    Flags = defFlags, GenericDef = "&" + defSym, TypeObjectOwner = "&" + defSym, VarianceMask = varMask,
                    GenericParamNames = Compilation.GenericParamNames(c.Module, c.Handle),
                    IlAttrs = unchecked((uint)defIlAttrs), MetadataToken = defToken,
                    AssemblyName = string.IsNullOrEmpty(c.Module.AssemblyName) ? null : c.Module.AssemblyName,
                    Activation = invalidDefCctor ? InvalidCctor : 0,
                }));
            }
            foreach (var c in _e._referencedIntrinsicTis)
            {
                var properties = _c.NamedIntrinsicProperties.GetValueOrDefault(c);
                var rows = ReferencedIntrinsicHelperRows(c).Union(SelectedPropertyAccessors(properties))
                    .Where(RendersSelectedRow).ToList();
                // Keep each closed owner's ordinary method and constructor extents in its own block.
                if (rows.Count != 0)
                    _e.BeginMetadataBlock(_c.UsesNativeReflectionMetadata(c));
                var helperMethods = rows.Where(m => !IsRuntimeConstructor(m) && !IsRuntimeInitializer(m)).ToList();
                var helperCtors = rows.Where(m => IsRuntimeConstructor(m) || IsRuntimeInitializer(m)).ToList();
                var methodTable = c.FullName == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
                    ? MemberTable.Auxiliary("interpolationhelpertab")
                    : CoreIntrinsics.IsTaskCompletionSourceOwner(c) ? MemberTable.Auxiliary("tcstransfertab") : MemberTable.Methods;
                var helperTable = BuildMemberTable(c, helperMethods, methodTable);
                var helperConstructors = BuildMemberTable(c, helperCtors, MemberTable.Constructors);
                var helperProperties = properties is null ? null : BuildPropTable(c, helperMethods, selected: properties);
                bool hasListedPublicDefault = false;
                bool hasListedNonPublicDefault = false;
                foreach (var m in helperCtors)
                {
                    if (!IsRuntimeConstructor(m) || !_memberAddr.ContainsKey(m) || m.Signature.ParameterTypes.Length != 0)
                        continue;
                    if ((m.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
                        == System.Reflection.MethodAttributes.Public)
                        hasListedPublicDefault = true;
                    else
                        hasListedNonPublicDefault = true;
                }
                if (rows.Count != 0)
                    _e.EndMetadataBlock(_sb);
                bool isTask = _c.GenericDefFullName(c) == "System.Threading.Tasks.Task";
                string interfaces = "nullptr";
                int interfaceCount = 0;
                if (isTask)
                {
                    // Intrinsic shapes omit managed ancestry; the definition's invariant
                    // metadata supplies Task's inherited relation rows without decoding its fields.
                    var ancestry = _c.OpenGenericDefAncestry(c.Module, c.Handle);
                    (_, interfaces, interfaceCount) = GenericDefRelations(c.CppName,
                        ancestry.Base, ancestry.Interfaces, c.IsValueType, c.IsInterface);
                }
                bool managedShape = c.IntrinsicCppName is null;
                if (managedShape)
                {
                    var relations = ClrInterfaceClosure(c).Where(_e.RelationRowDefined)
                        .Select(i => $"{{ {_e.TypeInfoRef(i, "interface relation-only table row")}, nullptr }}")
                        .ToList();
                    if (relations.Count > 0)
                    {
                        interfaceCount = _itfRowCounts[c] = relations.Count;
                        InternItfEntryTable(c, string.Join(", ", relations));
                        interfaces = _itfTabSyms[c];
                    }
                }
                string baseExpr = c.IsValueType || c.IsInterface ? "nullptr"
                    : isTask ? "&dn2cpp_task_type"
                    : !managedShape || Compilation.HasRuntimeObjectBase(c) ? "&dn2cpp_object_type"
                    : c.BaseClass is { } parent ? _e.TypeInfoRef(parent, "reflection-only base")
                    : ExternalBaseIdentity(c) ?? "nullptr";
                string size = c.IntrinsicCppName is "Dn2CppThreadLocal*" or "Dn2CppBlockingCollection*" or "Dn2CppTaskFactory*" or "Dn2CppSearchValues*"
                    ? $"(int32_t)sizeof({c.IntrinsicCppName.Substring(0, c.IntrinsicCppName.Length - 1)})"
                    : c.IntrinsicCppName == "Dn2CppTask*"
                    ? "(int32_t)sizeof(Dn2CppTask)"
                    : c.IntrinsicCppName == "Dn2CppTaskCompletionSource*"
                        ? "(int32_t)sizeof(Dn2CppTaskCompletionSource)"
                        : c.IsValueType && c.IntrinsicCppName is not null
                            ? $"(int32_t)sizeof({CppTypes.Of(TypeDesc.MakeClass(c))})"
                            : "0";
                var flagBits = new List<string>();
                if (c.IsValueType)
                    flagBits.Add("DN2CPP_TF_VALUETYPE");
                if (c.IsInterface)
                {
                    flagBits.Add("DN2CPP_TF_INTERFACE");
                    flagBits.Add("DN2CPP_TF_ABSTRACT");
                }
                else if (c.IsAbstract)
                    flagBits.Add("DN2CPP_TF_ABSTRACT");
                if (c.IsSealed)
                    flagBits.Add("DN2CPP_TF_SEALED");
                if (c.IsByRefLike)
                    flagBits.Add("DN2CPP_TF_BYREFLIKE");
                bool permanentAllocationRefusal = CoreIntrinsics.IsGen2GcCallbackType(c);
                bool identityOnly = managedShape && rows.Count == 0 && !permanentAllocationRefusal
                    && _signatureOnlyTypeInfos.Contains(c);
                if (identityOnly || c.FullName == "System.TypedReference" && !_c.KeepsReflectionMetadata(c))
                    flagBits.Add("DN2CPP_TF_METADATA_STRIPPED");
                if (identityOnly && c.IsDelegate)
                    flagBits.Add("DN2CPP_TF_DELEGATE");
                if (IsNestedType(c))
                    flagBits.Add("DN2CPP_TF_NESTED");
                string flags = flagBits.Count == 0 ? "0" : string.Join(" | ", flagBits);
                string toString = _c.GenericDefFullName(c) == "System.Threading.Tasks.ValueTask"
                    && c.Context.TypeArgs.Length == 1
                        ? "&dn2cpp_valuetask_box_tostring"
                    : c.IntrinsicCppName is "Dn2CppVector64" or "Dn2CppVector128"
                        or "Dn2CppVector256" or "Dn2CppVector512" or "Dn2CppVectorT"
                        && c.Context.TypeArgs.Length == 1
                        ? MethodCompiler.VecBoxToStringFn(c.IntrinsicCppName, c.Context.TypeArgs[0])
                        : "nullptr";
                string getHash = "nullptr";
                string equals = "nullptr";
                if (CoreIntrinsics.IsVectorValueType(TypeDesc.MakeClass(c)))
                {
                    int width = CoreIntrinsics.VectorValueWidth(c);
                    string cpp = c.IntrinsicCppName!;
                    string element = CppTypes.StorageOf(c.Context.TypeArgs[0]);
                    getHash = $"&dn2cpp_vec_value_box_hash<{element}, {width}>";
                    equals = $"&dn2cpp_vec_value_box_equals<{element}, {width}>";
                    var entries = new List<string>();
                    var aliases = new HashSet<ClassInfo>();
                    void AddVectorSlot(MethodInfo declaration, string stem, string target)
                    {
                        if (declaration.VtableSlot < 0)
                            throw new InvalidOperationException($"Vector<T> {declaration.DeclaringClass.FullName} slot is unassigned");
                        var slots = Enumerable.Repeat("nullptr", declaration.VtableSlot + 1).ToArray();
                        slots[declaration.VtableSlot] = $"(const void*)&{target}";
                        _sb.AppendLine($"static const void* {stem}_slots[] = {{ {string.Join(", ", slots)} }};");
                        entries.Add($"{{ {_e.TypeInfoRef(declaration.DeclaringClass, "vector value interface")}, {stem}_slots }}");
                    }
                    foreach (var itf in _e._emit.OrderBy(t => t.CppName, StringComparer.Ordinal))
                    {
                        if (!CoreIntrinsics.IsVectorValueEquatable(itf, c))
                            continue;
                        var declaration = itf.Methods.SingleOrDefault(CoreIntrinsics.IsVectorValueEquatableMethod)
                            ?? throw new NotSupportedException("Vector<T> IEquatable slot requires its exact declaration");
                        string stem = $"vector_value_itf_{c.CppName}_{itf.CppName}";
                        _sb.AppendLine($"static int32_t {stem}_equals({itf.CppStructName}* self, {cpp} other) {{ {cpp} value; std::memcpy(&value, (Dn2CppObject*)self + 1, sizeof(value)); return dn2cpp_vec_value_equals<{element}, {width}>(value, other); }}");
                        AddVectorSlot(declaration, stem, $"{stem}_equals");
                        aliases.Add(itf);
                        if (_c.SharedGenericsEnabled && _c.CanonicalInterfaceOf(itf) is { } canonical
                            && _e.HasCanonicalAliasRows(canonical) && aliases.Add(canonical))
                            entries.Add($"{{ {_e.TypeInfoRef(canonical, "vector value canonical interface")}, {stem}_slots }}");
                    }
                    if (cpp == "Dn2CppVectorT" && _c.FormattableDispatch is { } formattable)
                    {
                        string lane = MethodCompiler.VecLaneCpp(c.Context.TypeArgs[0]);
                        AddVectorSlot(formattable, $"vector_format_{c.CppName}", $"dn2cpp_vec_box_format<{lane}, {width}>");
                    }
                    if (entries.Count > 0)
                    {
                        interfaces = $"vector_value_itfs_{c.CppName}";
                        interfaceCount = entries.Count;
                        _sb.AppendLine($"static const Dn2CppInterfaceEntry {interfaces}[] = {{ {string.Join(", ", entries)} }};");
                    }
                }
                if (MethodCompiler.IsCancellationTokenValue(TypeDesc.MakeClass(c)))
                {
                    string ghThunk = $"ghthunk_{c.CppName}";
                    _sb.AppendLine($"static int32_t {ghThunk}(Dn2CppObject* o) {{ return (int32_t)(uintptr_t)(((Dn2CppCancelToken*)(o + 1))->source); }}");
                    getHash = $"&{ghThunk}";
                    string eqThunk = $"eqthunk_{c.CppName}";
                    _sb.AppendLine($"static int32_t {eqThunk}(Dn2CppObject* a, Dn2CppObject* b) {{ return (b && b->type == a->type && ((Dn2CppCancelToken*)(a + 1))->source == ((Dn2CppCancelToken*)(b + 1))->source) ? 1 : 0; }}");
                    equals = $"&{eqThunk}";
                }
                if (MethodCompiler.IntrinsicPointerValueType(TypeDesc.MakeClass(c)) is { } pointer)
                    (getHash, equals) = PointerValueThunks(c, pointer);
                if (_c.IsTypedGCHandle(c))
                {
                    string ghThunk = $"ghthunk_{c.CppName}";
                    _sb.AppendLine($"static int32_t {ghThunk}(Dn2CppObject* o) {{ uint64_t h = (uint64_t)dn2cpp_gchandle_to_intptr(*(Dn2CppGCHandle*)(o + 1)); return (int32_t)(h ^ (h >> 32)); }}");
                    getHash = $"&{ghThunk}";
                    string eqThunk = $"eqthunk_{c.CppName}";
                    _sb.AppendLine($"static int32_t {eqThunk}(Dn2CppObject* a, Dn2CppObject* b) {{ return (b && b->type == a->type && ((Dn2CppGCHandle*)(a + 1))->cell == ((Dn2CppGCHandle*)(b + 1))->cell) ? 1 : 0; }}");
                    equals = $"&{eqThunk}";
                    (interfaces, interfaceCount) = TypedGCHandleInterfaces(c);
                }
                string genericDef = "nullptr", genericArgs = "nullptr";
                int genericCount = 0;
                if (_e.GenericDefInfo(c) is { } gi && _e._genericDefSyms.TryGetValue(gi.DefName, out var defSym))
                {
                    genericDef = "&" + defSym;
                    genericArgs = GenericArgVector(c);
                    genericCount = c.Context.TypeArgs.Length;
                }
                string displayName = c.IntrinsicCppName is ("Dn2CppTaskAwaiter" or "Dn2CppConfiguredTaskAwaiter")
                    && c.Context.TypeArgs.Length > 0 && IsNestedType(c)
                        ? _e.ClosedNestedTypeDisplay(c)
                        : Compilation.ReflectionTypeName(c);
                var (attrs, token) = TypeIlMeta(c);
                var typeAttrs = (Expr: "nullptr", Count: 0);
                if (_c.ReadsAttributes && _c.IsUserModule(c.Module))
                {
                    _e._metadataNativeRows = _c.UsesNativeReflectionMetadata(c);
                    typeAttrs = BuildTypeAttributeTable(c, attrs);
                    _e._metadataNativeRows = false;
                }
                int activation = DeclaredCctorBits(c);
                if (identityOnly)
                {
                    activation |= Unallocated | OmittedCtorBits(c) | DefinitionUnretainedCctor(c.Module, c.Handle);
                    if (DeclaresConstructor(c, DeclarationBits(c.Module, c.Handle)))
                        activation |= CtorRowsTrimmed;
                    if (HasUnresolvedBaseOnChain(c))
                        activation |= UnresolvedBase;
                }
                var metadata = new TypeMetadata {
                    Native = _c.UsesNativeReflectionMetadata(c),
                    Name = _e.UseStructuralTypeNames && genericCount > 0 ? null : displayName,
                    Base = baseExpr, InstanceSize = size,
                    Interfaces = interfaces, InterfaceCount = interfaceCount,
                    ToStringFn = toString, HashFn = getHash, EqualsFn = equals, Flags = flags,
                    GenericDef = genericDef, GenericArgs = genericArgs, GenericArgCount = genericCount,
                    Methods = helperTable?.Expr ?? "nullptr", MethodCount = helperTable?.Count ?? 0,
                    Ctors = helperConstructors?.Expr ?? "nullptr", CtorCount = helperConstructors?.Count ?? 0,
                    Props = helperProperties?.Expr ?? "nullptr", PropCount = helperProperties?.Count ?? 0,
                    CustomAttrs = typeAttrs.Expr, CustomAttrCount = typeAttrs.Count,
                    IlAttrs = unchecked((uint)attrs), MetadataToken = token,
                    AssemblyName = string.IsNullOrEmpty(c.Module.AssemblyName) ? null : c.Module.AssemblyName,
                    Activation = activation | (permanentAllocationRefusal ? AllocationUnsupported
                        : c.IntrinsicCppName is "Dn2CppThreadLocal*" or "Dn2CppBlockingCollection*"
                            ? (hasListedPublicDefault ? 0 : OmittedPublicDefaultCtor)
                        : isTask ? (hasListedNonPublicDefault ? 0 : OmittedNonPublicDefaultCtor) : 0),
                };
                if (c.IntrinsicCppName == "Dn2CppYieldAwaiter")
                {
                    // YieldAwaitable and its nested awaiter share storage but declare different initializers.
                    metadata.HashFn = "&dn2cpp_empty_valuetype_hash";
                    metadata.EqualsFn = "&dn2cpp_empty_valuetype_equals";
                }
                _e.EmitTypeInfo(_sb, c.CppTypeInfoName, metadata, writable: _e._signatureTemplateTargets.Contains(c));
            }
        }

        // Two boxes of a struct modeled as a pointer are equal when the pointers are.
        private (string Hash, string Equal) PointerValueThunks(ClassInfo cls, string pointer)
        {
            string hash = $"ghthunk_{cls.CppName}", equals = $"eqthunk_{cls.CppName}";
            _sb.AppendLine($"static int32_t {hash}(Dn2CppObject* o) {{ {pointer} v = *({pointer}*)(o + 1); return (int32_t)((uint64_t)v ^ ((uint64_t)v >> 32)); }}");
            _sb.AppendLine($"static int32_t {equals}(Dn2CppObject* a, Dn2CppObject* b) {{ return (b && b->type == a->type && *({pointer}*)(a + 1) == *({pointer}*)(b + 1)) ? 1 : 0; }}");
            return ("&" + hash, "&" + equals);
        }

        internal void Emit()
        {
            _c.FreezeReflectionMetadataSelection();
            // Seed the note pass with identities already named by bodies; reflected
            // intrinsic types and modifiers can add identities before final declarations.
            _e._referencedIntrinsicTis = ReferencedIntrinsicTypeInfos();

            // Before anything is forward-declared: note every array and enum the
            // reflection tables below will type a member or a generic argument with, so its
            // precise ti_arr_ or enum ti_ is declared and emitted like a body-noted one.
            NoteConstraintMetadata();
            NoteRuntimeObjectDefinitions();
            NoteReflectedMemberTypes();
            _c.NoteNullableContextEnclosureHandles();
            NoteMethodConstraintDeclarations();

            // The note pass also discovers custom-modifier types. Unlike member
            // parameter types, those are erased by the main TypeDesc signature and
            // can first become referenced here; refresh the minimal type-info set
            // before its forward declarations are emitted.
            _e._referencedIntrinsicTis = ReferencedIntrinsicTypeInfos();
            NoteReferencedIntrinsicArguments();

            // The noted-array set is final HERE, so this is where the relation-only generic
            // interface rows are planted: an element the pass above just discovered is
            // invisible to every fixpoint round, and its array would report a short
            // interface list. The minted interfaces are named by nothing else, so they join
            // the minimal-type-info set — re-deriving keeps that list's CppName order
            // rather than appending to it.
            if (_c.PlantUnmappedArrayGenericItfRows().Count > 0)
                _e._referencedIntrinsicTis = ReferencedIntrinsicTypeInfos();
            CompleteSignatureTypeInfos();
            if (_c.ReadsAttributes)
                NoteIdentityAttributeRows();
            if (_c.ReadsDeclaringType)
                CompleteEnclosingTypeInfos();

            // A signature-only handle may be pointed to by other static handles (array
            // elements, generic arguments and base classes). When runtime synthesis already
            // supports its family, initialize the template clone at that same address.
            if (_c.EligibleRuntimeTemplateLevels.Count != 0)
                foreach (var c in _e._referencedIntrinsicTis)
                    if (c.IntrinsicCppName is null && c.Context.TypeArgs.Length > 0
                        && !Compilation.ContainsCanonPlaceholder(c) && !Compilation.ContainsGenericVar(c))
                        foreach (var level in _c.EligibleRuntimeTemplateLevels)
                            if (level.Module == c.Module && level.Handle == c.Handle)
                            {
                                _e._signatureTemplateTargets.Add(c);
                                break;
                            }

            // The enums whose ti_ is emitted — a field of any other enum type must not name a
            // dangling ti_. They carry no layout, so the emit set does not hold them all.
            var enums = _c.ReferencedTypes.Where(c => c.IsEnum).OrderBy(c => c.CppName, System.StringComparer.Ordinal).ToList();
            _emittedEnums = enums.ToHashSet();
            // The closed types whose generic definitions get a handle here.
            var instantiations = _e.TopoOrder().Where(c => !c.IsEnum).Concat(enums).Where(c => !_e.IsCanonicalWorld(c)).ToList();

            // Open definitions share one emitted handle per CLR name. Collect all
            // physical owners before selecting its format, including later chunks.
            foreach (var cls in instantiations.Concat(_e._referencedIntrinsicTis))
                if (_e.GenericDefInfo(cls) is { } definition)
                    _c.NoteEmittedReflectionDefinition(definition.DefName, cls.Module);
            _c.PrepareReflectionDefinitionFormats();

            // Type-info handles for classes, referenced enums, and per-element arrays are named
            // by method bodies in any TU (typeof / isinst / cast / typed array creation), so
            // each is forward-declared with external linkage in the header. The definitions
            // land in per-class metadata blocks that overflow into metadata-only chunk TUs
            // (see the class-major loop below); all the file-local tables/thunks a class's
            // type-info references are co-located inside its block.
            _o.Header.AppendLine("// ---- type metadata forward declarations ----");
            // Iterate TopoOrder(), not EmittedClasses: a tree-shaken abstract base (no
            // reachable body, so absent from the emit set) is still pulled into the
            // topo order as an emitted subclass's base, and its type-info definition is
            // emitted by the definition loop below — so it needs a matching forward
            // declaration here, or a field table naming &ti_base fails to compile.
            foreach (var cls in _e.TopoOrder().Where(c => !c.IsEnum && !_e.SkipsCanonicalMetadata(c)
                                                          && !_e.SkipsCanonicalInterfaceTypeInfo(c)
                                                          && !CoreIntrinsics.RuntimeOwnsTypeInfo(c)))
            {
                // CppTypeInfoDefName, not CppTypeInfoName: a runtime-raised exception type's
                // handle is declared by dn2cpp.h (and is mutable — the startup bind writes it),
                // so re-declaring it here as `extern const` would conflict. Its emitted
                // metadata carries the tibind_ name instead. A runtime-OWNED type is skipped
                // outright: the runtime defines both its handle and its Type object, and a
                // second definition here would be a second identity for one CLR type.
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo {cls.CppTypeInfoDefName};");
                NoteDefinedTypeInfo(cls.CppTypeInfoDefName);
            }
            foreach (var en in enums)
            {
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo {en.CppTypeInfoName};");
                NoteDefinedTypeInfo(en.CppTypeInfoName);
            }
            foreach (var kv in _c.ArrayElementTypes.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
            {
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo ti_arr_{kv.Key};");
                NoteDefinedTypeInfo("ti_arr_" + kv.Key);
            }
            // Static MD-array handles: named by constructed type identities, nested array
            // elementType rows and the registry; defined by EmitArrayTypeInfos.
            foreach (var kv in _c.MdArrayTypes.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
            {
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo ti_md_{kv.Key};");
                NoteDefinedTypeInfo("ti_md_" + kv.Key);
            }
            // ArrayTypeInfoDeclared uses this snapshot for reflected members.
            // EmitArrayTypeInfos may later declare more handles for the type-name registry.
            // Referenced intrinsic type-infos: a `typeof`/`isinst`/`castclass`/`box`/array-
            // covariance lowering names an intrinsic-modeled type's own `&ti_<T>` (StringBuilder,
            // CultureInfo, the SIMD vectors, IFormatProvider, …), but the opaque referenced-type
            // pass in CppEmitter.Emit skips intrinsic classes — so nothing else would emit that
            // symbol and the C++ link would fail on an undeclared identifier. (Forward-declared
            // here; defined by EmitReferencedIntrinsicTypeInfos, once the gendef handles exist.)
            foreach (var c in _e._referencedIntrinsicTis)
            {
                string qualifier = _e._signatureTemplateTargets.Contains(c) ? "" : "const ";
                _o.Header.AppendLine($"extern {qualifier}Dn2CppTypeInfo {c.CppTypeInfoName};");
                NoteDefinedTypeInfo(c.CppTypeInfoName);
            }
            _o.Header.AppendLine();
            // The declaration block is complete: nothing below adds a ti_ definition that a
            // reference could be checked against, so from here on CppEmitter.TypeInfoRef can
            // answer definedness — and every emitter-side &ti_ mouth from here to the end of
            // emission goes through it.
            _e._typeInfoSymsFinal = true;

            _sb.AppendLine("// ---- type metadata ----");

            // Per-enum type-info: an enum referenced as a type token (isinst / box / cast)
            // gets a distinct identity so `o is SomeEnum` discriminates one enum from
            // another and from int. Modeled as int32 with the shared System.Enum base,
            // which the runtime keys on to format/hash the payload as its underlying value.
            // The `tostring` slot is wired to
            // a per-enum name-formatting function so a boxed enum's Object.ToString yields
            // the member name, not the number — its body references string literals and so
            // is emitted after the literal table; only the declaration goes here.
            foreach (var en in enums)
            {
                string toStr = "nullptr";
                _e._metadataNativeRows = _c.UsesNativeReflectionMetadata(en);
                if (MethodCompiler.EnumToStringFn(en, $"enumtostr_{en.CppName}", _e._literals) is { } body)
                {
                    _sb.AppendLine($"static Dn2CppString* enumtostr_{en.CppName}(Dn2CppObject*);");
                    _e._enumToStringFns.Append(body);
                    toStr = $"&enumtostr_{en.CppName}";
                }
                var members = RenderEnumMembers(en.Module, en.Handle, en.EnumUnderlying, en.CppName);
                // The reflection field surface (value__ + one literal row per
                // member), backing Type.GetField(s) like any class's fldtab_.
                var (fldExpr, fldCount) = RenderEnumFieldTable(en);
                string? definition = _e.IsCanonicalWorld(en) ? null : _e.GenericDefInfo(en)?.DefName;
                string enFlags = "(DN2CPP_TF_ENUM | DN2CPP_TF_VALUETYPE | DN2CPP_TF_SEALED"
                    + (IsNestedType(en) ? " | DN2CPP_TF_NESTED" : "")
                    + (EnumHasFlagsAttribute(en.Module, en.Handle) ? " | DN2CPP_TF_FLAGS" : "")
                    + (CarriesObjectMemberRows(en) ? " | DN2CPP_TF_OBJECT_MEMBER_ROWS" : "") + ")";
                var (enIlAttrs, enToken) = TypeIlMeta(en);
                var typeAttrs = BuildTypeAttributeTable(en, enIlAttrs);
                // instanceSize is the enum's MODEL width — int32, or int64 for a long/ulong
                // underlying — not its CLR underlying width: every reader of this field
                // sizes a BOX from it, and a box carries the model payload. The underlying
                // width is enumUnderlying's answer (dn2cpp_layout_size backs
                // Unsafe.SizeOf<E> from there).
                string enSize = MethodCompiler.IsWideEnum(en) ? "(int32_t)sizeof(int64_t)" : "(int32_t)sizeof(int32_t)";
                _e.EmitTypeInfo(_sb, en.CppTypeInfoName, new TypeMetadata {
                    Native = _e._metadataNativeRows,
                    Name = definition is not null && _e.UseStructuralTypeNames ? null : Compilation.ReflectionTypeName(en), Base = "&dn2cpp_enum_type",
                    GenericDef = definition is null ? "nullptr" : "&gendef_" + CppNaming.GenericDefinitionStem(definition),
                    GenericArgs = definition is null ? "nullptr" : GenericArgVector(en), GenericArgCount = definition is null ? 0 : en.Context.TypeArgs.Length,
                    InstanceSize = enSize, ToStringFn = toStr, Flags = enFlags, Fields = fldExpr, FieldCount = fldCount,
                    CustomAttrs = typeAttrs.Expr, CustomAttrCount = typeAttrs.Count,
                    EnumUnderlying = members.Underlying, EnumMembers = members.Members, EnumMemberCount = members.Count,
                    AssemblyName = string.IsNullOrEmpty(en.Module.AssemblyName) ? null : en.Module.AssemblyName, TypeObjectOwner = _e.TypeInfoRef(en, "enum Type companion"), IlAttrs = unchecked((uint)enIlAttrs), MetadataToken = enToken,
                    Activation = (DeclaredCctorBits(en) & (DeclaredPublicCctor | DeclaredNonPublicCctor | InvalidCctor)) != 0
                        ? InvalidCctor : 0,
                });
            }
            _e._metadataNativeRows = false;

            EmitConstraintMetadata();

            // Generic open-definition type-infos: one synthetic Dn2CppTypeInfo per
            // distinct closed-generic definition, so GetGenericTypeDefinition() returns a
            // stable shared handle (two List<T> closes' definitions compare equal) and
            // MakeGenericType has something to key the closed instantiations on. Self-
            // referencing genericDef (a const's own address is known in its initializer);
            // carries DN2CPP_TF_GENERICDEF. Emitted before the closed type-infos that name it.
            foreach (var cls in instantiations)
            {
                if (_e.GenericDefInfo(cls) is not { } gi || _e._genericDefSyms.ContainsKey(gi.DefName))
                    continue;
                string symBase = CppNaming.GenericDefinitionStem(gi.DefName);
                string sym = "gendef_" + symBase;
                _e._genericDefSyms[gi.DefName] = sym;
                // Generic variance rides the definition handle, which is the only place it can:
                // it is a property of the type PARAMETERS, so every closed instantiation reads
                // it from here. `varianceMask` carries the general answer (per parameter, either
                // direction, any arity — IComparer<in T>, IGrouping<out K, out E>); the older
                // DN2CPP_TF_COVARIANT bit still marks the single-parameter covariant defs it
                // always marked, because a base image emitted before the mask existed keeps
                // matching through it.
                int varMask = _c.GenericVarianceMask(cls);
                var flagBits = new List<string> { "DN2CPP_TF_GENERICDEF" };
                // The definition's KIND bits — invariant across every close, so read off
                // this closed instantiation. A bare typeof(Def<>) reflects over the gendef
                // handle, so IsInterface/IsAbstract/IsClass/IsSealed/IsValueType must answer
                // as real .NET does. An interface is also abstract, mirroring the
                // closed-type flag rule above.
                AddGenericDefKindFlags(flagBits, cls.IsValueType, cls.IsInterface, cls.IsAbstract, cls.IsSealed, cls.IsDelegate);
                if (IsNestedType(cls))
                    flagBits.Add("DN2CPP_TF_NESTED");
                if ((Compilation.ResolveOpenGenericDefKind(cls.Module, cls.Handle) & GenericDefKind.HiddenEnclosing) != 0)
                    flagBits.Add("DN2CPP_TF_HIDDEN_ENCLOSING");
                if (cls.IsByRefLike)
                    flagBits.Add("DN2CPP_TF_BYREFLIKE");
                if (varMask != 0)
                    flagBits.Add("DN2CPP_TF_VARIANT");
                if (_e.IsCovariantGenericDef(cls))
                    flagBits.Add("DN2CPP_TF_COVARIANT");
                if (IsArrayGenericItfDef(gi.DefName))
                    flagBits.Add("DN2CPP_TF_ARRAY_GEN_ITF");
                string defFlags = flagBits.Count == 1 ? flagBits[0] : "(" + string.Join(" | ", flagBits) + ")";
                // name, base, instanceSize, vtable, interfaces, interfaceCount, tostring,
                // gethashcode, equals, flags, fields, fieldCount, methods, methodCount,
                // ctors, ctorCount, props, propCount, customAttrs, customAttrCount,
                // genericDef(self), genericArgs, genericArgCount.
                // External linkage always: a closed instantiation's type-info names the
                // definition handle from its metadata chunk TU (and with shared generics
                // on, a shared body's rgctx walk anchors on it from any body TU).
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo {sym};");
                bool invalidDefCctor = _c.HasInvalidStaticCctor(cls.Module, cls.Handle);
                // The definition's TypeDef is this closed instantiation's own handle, so the
                // argument-free ancestry reads off the same metadata a synthetic def's does.
                var anc = _c.OpenGenericDefAncestry(cls.Module, cls.Handle);
                var (relBase, relItfs, relItfCount) =
                    GenericDefRelations(symBase, anc.Base, anc.Interfaces, cls.IsValueType, cls.IsInterface);
                var (defIlAttrs, defToken) = TypeIlMeta(cls);
                _e.EmitTypeInfo(_sb, sym, GenericDefinitionMembers(new TypeMetadata {
                    Native = _c.UsesNativeReflectionMetadata(gi.DefName),
                    Name = Compilation.GenericDefinitionName(gi.DefName), DefinitionKey = gi.DefName, Base = relBase, Interfaces = relItfs, InterfaceCount = relItfCount,
                    Flags = defFlags, GenericDef = "&" + sym, TypeObjectOwner = "&" + sym, VarianceMask = varMask,
                    GenericParamNames = Compilation.GenericParamNames(cls.Module, cls.Handle),
                    IlAttrs = unchecked((uint)defIlAttrs), MetadataToken = defToken,
                    AssemblyName = string.IsNullOrEmpty(cls.Module.AssemblyName) ? null : cls.Module.AssemblyName,
                    Activation = (invalidDefCctor ? InvalidCctor : 0) | DefinitionUnretainedCctor(cls.Module, cls.Handle),
                }));
            }

            // Synthetic open-definition handles for a bare typeof(Def<>) no emitted closed
            // instantiation minted a gendef for above (that loop keys on TopoOrder's emitted
            // classes; an open definition names no ClassInfo). A body that lowered such a
            // typeof named &gendef_<sym> (recorded in TypeofOpenGenericDefs), so the symbol
            // MUST be defined or the C++ link fails on it (cut ⟹ route). Name +
            // self-referencing genericDef + the KIND bits resolved at the token site + the
            // argument-free relations (GenericDefRelations, whose ancestry this lane forced
            // into the emit set): with no closed instantiation there is nothing to
            // covariance-match or array-interface-test against (both bits are only ever read
            // off a CLOSED target's genericDef), and MakeGenericType finding no registry
            // candidate throws, matching IL2CPP. GenericDefKind.Unknown — a definition no
            // loaded module declares — keeps the minimal flags, a best-effort degrade.
            foreach (var (defName, def) in _c.TypeofOpenGenericDefs.OrderBy(kv => kv.Key, System.StringComparer.Ordinal))
            {
                if (_e._genericDefSyms.ContainsKey(defName))
                    continue;
                string symBase = CppNaming.GenericDefinitionStem(defName);
                string sym = "gendef_" + symBase;
                _e._genericDefSyms[defName] = sym;
                var flagBits = new List<string> { "DN2CPP_TF_GENERICDEF" };
                bool synthValueType = (def.Kind & GenericDefKind.ValueType) != 0;
                bool synthInterface = (def.Kind & GenericDefKind.Interface) != 0;
                AddGenericDefKindFlags(flagBits,
                    synthValueType,
                    synthInterface,
                    (def.Kind & GenericDefKind.Abstract) != 0,
                    (def.Kind & GenericDefKind.Sealed) != 0,
                    (def.Kind & GenericDefKind.Delegate) != 0);
                uint synthAttrs = 0;
                int synthToken = 0;
                string? synthAssembly = null;
                bool invalidDefCctor = false;
                int unretainedDefCctor = 0;
                if ((def.Kind & GenericDefKind.Nested) != 0)
                    flagBits.Add("DN2CPP_TF_NESTED");
                if (_c.OpenGenericDefHandleByName(defName) is { } definition)
                {
                    synthAttrs = (uint)definition.Module.Reader.GetTypeDefinition(definition.Handle).Attributes;
                    synthToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(definition.Handle);
                    synthAssembly = definition.Module.AssemblyName;
                    invalidDefCctor = _c.HasInvalidStaticCctor(definition.Module, definition.Handle);
                    unretainedDefCctor = DefinitionUnretainedCctor(definition.Module, definition.Handle);
                }
                if ((def.Kind & GenericDefKind.ByRefLike) != 0)
                    flagBits.Add("DN2CPP_TF_BYREFLIKE");
                if ((def.Kind & GenericDefKind.HiddenEnclosing) != 0)
                    flagBits.Add("DN2CPP_TF_HIDDEN_ENCLOSING");
                string defFlags = flagBits.Count == 1 ? flagBits[0] : "(" + string.Join(" | ", flagBits) + ")";
                _o.Header.AppendLine($"extern const Dn2CppTypeInfo {sym};");
                var synthAnc = _c.OpenGenericDefAncestryByName(defName);
                var (synthBase, synthItfs, synthItfCount) = GenericDefRelations(
                    symBase, synthAnc.Base, synthAnc.Interfaces, synthValueType, synthInterface);
                _e.EmitTypeInfo(_sb, sym, GenericDefinitionMembers(new TypeMetadata {
                    Native = _c.UsesNativeReflectionMetadata(defName),
                    Name = Compilation.GenericDefinitionName(defName), DefinitionKey = defName, Base = synthBase, Interfaces = synthItfs, InterfaceCount = synthItfCount,
                    Flags = defFlags, GenericDef = "&" + sym, TypeObjectOwner = "&" + sym, GenericParamNames = def.ParamNames,
                    IlAttrs = synthAttrs, MetadataToken = synthToken, AssemblyName = synthAssembly,
                    Activation = (invalidDefCctor ? InvalidCctor : 0) | unretainedDefCctor,
                }));
            }

            // Rgctx tables (shared generics): one per grouped real instantiation
            // whose canonical owner registered slots — the per-instantiation values
            // the shared bodies read (wired into the type-info's trailing rgctx
            // member below, and passed directly by the hidden-parameter forwarders).
            if (_c.SharedGenericsEnabled)
            {
                foreach (var (user, entries) in _c.RgctxTables())
                {
                    foreach (var e in entries)
                        _e.RequireRenderedTypeInfoDefined(e, "rgctx type slot", user);
                    _o.Header.AppendLine($"extern const void* const rgctx_{user.CppName}[];");
                    _o.BeginDataBlock().AppendLine($"const void* const rgctx_{user.CppName}[] = {{ "
                        + string.Join(", ", entries.Select(e => $"(const void*)({e})")) + " };");
                    _rgctxTableSyms.Add(user);
                }
                // Method-dimension tables: one per real generic-method
                // instantiation bound to a context-using shared body. Never wired
                // into a type-info (method context is not receiver-derivable) —
                // only the instantiation's forwarder and forwarding slot entries
                // name them.
                int methodTables = 0;
                foreach (var (user, entries) in _c.RgctxMethodTables())
                {
                    foreach (var e in entries)
                        _e.RequireRenderedTypeInfoDefined(e, "rgctx method-dimension type slot",
                            user.DeclaringClass);
                    _o.Header.AppendLine($"extern const void* const rgctx_{user.CppName}[];");
                    _o.BeginDataBlock().AppendLine($"const void* const rgctx_{user.CppName}[] = {{ "
                        + string.Join(", ", entries.Select(e => $"(const void*)({e})")) + " };");
                    methodTables++;
                }
                _c.RgctxTableCount = _rgctxTableSyms.Count + methodTables;
                _c.RgctxSlotCount = _c.RgctxSlotTotal();
            }

            // After the bodies and the tables above, which name them.
            foreach (var comparer in _c.DefaultComparerObjects.OrderBy(c => c.CppName, System.StringComparer.Ordinal))
            {
                _o.Header.AppendLine($"extern const Dn2CppObject {comparer.CppDefaultComparerName};");
                _o.BeginDataBlock().AppendLine($"const Dn2CppObject {comparer.CppDefaultComparerName} = {{ "
                    + _e.TypeInfoRef(comparer, "Comparer<T>.Default object") + " };");
            }

            EmitReferencedIntrinsicTypeInfos();
            FreezeClassVtableLayout();

            // A class and its static helpers travel as one block. Select its TU
            // before rendering, so unsplit scratch blocks share Data's helpers.
            // Only the primary TU is revisited, by the catalogs after the loop.
            var primary = _unit;
            var block = new StringBuilder();
            foreach (var cls in _e.TopoOrder())
            {
                if (cls.IsEnum)
                    continue;
                // A runtime-OWNED type contributes no metadata block at all: the runtime
                // defines its type-info, its Type object and its tables, and every reference
                // goes there. Skipping the WHOLE block rather than just the type-info is
                // what keeps the vtable/field/member tables from being emitted as statics
                // nothing names — for the primitives, which are not opaque, those are real
                // tables.
                if (CoreIntrinsics.RuntimeOwnsTypeInfo(cls))
                    continue;
                block.Clear();
                int destination = _o.NextMetadataUnit;
                if (_unit.Number != destination)
                    _unit = new MetadataUnit(destination);
                _sb = block;
                _e.BeginMetadataBlock(_c.UsesNativeReflectionMetadata(cls));
                string vtable = RenderVtable(cls);
                RenderItfTables(cls);
                RenderFieldTable(cls);
                RenderMemberTables(cls);
                RenderTypeInfo(cls, vtable);
                _e.EndMetadataBlock(block);
                if (block.Length > 0)
                    _o.AppendMetadata(block.ToString());
            }

            _sb = _o.Data;
            _unit = primary;
            if (_e.HotUpdateBase)
                EmitHotUpdateDelegateBindings();
            EmitDelegateMethodCatalog();
            EmitNamedRuntimeMethodRows();
            EmitDateOnlyDeconstructRow();
            EmitResourceManagerDefaultTypeRow();
            EmitCultureCompareInfoRow();
            EmitCultureNameValidatorRow();
            EmitStringPrivateEntryPointRows();
            EmitDateTimeParserRows();
            EmitThreadingPrivateRows();
            EmitTaskMarkStartedRow();
            EmitAdditionalTaskPrivateRows();
            EmitTaskSchedulerRows();
            EmitRuntimeObjectDefinitions();
            EmitNamedRuntimePropertyRows();
            EmitNamedTypeFieldRows();
            EmitUnlistedMembers();
            EmitInheritedObjectMembers();
            _e.EmitArrayTypeInfos(_o, _emittedEnums);
            _e.EmitMdArrayItfMap(_sb);
            _e.EmitArrayNongenericItfRows(_sb);
            _e.EmitStringInterfaceMap(_sb);
            _e.EmitEnumInterfaceMap(_sb);
            _e.EmitIntrinsicInterfaceMaps(_sb);
            _e.EmitRuntimeInterfaceMaps(_sb);
            _e.EmitRelationRows(_sb);
            _e.NoteRuntimeHandleBases();
            _sb.AppendLine();
            EmitOpaqueObjectVirtualInheritance();
            EmitDelegateIdentities();
            EmitDelegateCloneBinding();
            EmitGvmRowDispatch();
            EmitVirtualMethodTargets();
            _e.EmitInterfaceMethodTables(_o);
            EmitAmbiguousBindings();

            // Last statement of the emission, and it has to be: this object is unreferenced
            // the moment it returns (EmitTypeInfos keeps no field), so a census anywhere
            // later would report the pools as free rather than as big.
            Census();
        }

        // Delegate.Method and named lookup must return the same physical row.
        // Only a missing row needs an auxiliary symbol or an overload scan.
        private string RetainedRuntimeRow(ClassInfo cls, MethodInfo method, string prefix, string? member = null,
            Func<ClassInfo, MethodInfo, string>? suffix = null)
        {
            if (_memberAddr.TryGetValue(method, out var address))
                return address;
            if (suffix is not null)
                prefix += suffix(cls, method);
            BuildMemberTable(cls, new List<MethodInfo> { method }, MemberTable.Auxiliary(prefix));
            if (!_memberAddr.TryGetValue(method, out address))
            {
                member ??= $"{cls.FullName}.{method.Name}";
                throw new InvalidOperationException($"Retained {member} has no metadata row.");
            }
            return address;
        }

        // Each lookup takes its own snapshot. Decoding an earlier owner's members
        // can add classes that a later lookup must see.
        private string? FirstRetainedRuntimeRow(string owner, Func<MethodInfo, bool> matches,
            string prefix, string member)
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName != owner) continue;
                foreach (var method in cls.Methods)
                    if (matches(method) && IsRetainedOpaqueMemberRow(method))
                        return RetainedRuntimeRow(cls, method, prefix, member);
            }
            return null;
        }

        private void EmitCultureCompareInfoRow() =>
            _e._cultureCompareInfoRow = FirstRetainedRuntimeRow("System.Globalization.CultureInfo",
                CoreIntrinsics.IsInvariantCompareInfoGetter, "culturecompareinfotab", "CultureInfo.CompareInfo");

        private void EmitCultureNameValidatorRow() =>
            _e._cultureNameValidatorRow = FirstRetainedRuntimeRow("System.Globalization.CultureInfo",
                CoreIntrinsics.IsCultureInfoNameValidator, "culturenamevalidatortab", "CultureInfo.VerifyCultureName");

        private void EmitDateOnlyDeconstructRow() =>
            _e._dateOnlyDeconstructRow = FirstRetainedRuntimeRow("System.DateOnly",
                CoreIntrinsics.IsDateOnlyDeconstruct, "dateonlydeconstructtab", "DateOnly.Deconstruct");

        private void EmitResourceManagerDefaultTypeRow() =>
            _e._resourceManagerDefaultTypeRow = FirstRetainedRuntimeRow("System.Resources.ResourceManager",
                CoreIntrinsics.IsResourceManagerDefaultType, "resourcemanagerdefaulttypetab", "ResourceManager.IsDefaultType");

        private void EmitTaskMarkStartedRow() =>
            _e._taskMarkStartedRow = FirstRetainedRuntimeRow("System.Threading.Tasks.Task",
                m => m.Name == "MarkStarted" && CoreIntrinsics.ClassifyTaskLifecycle(m).Kind == TaskLifecycleKind.MarkStarted,
                "taskmarkstartedtab", "Task.MarkStarted");

        // String keeps its canonical runtime identity; these rows are named-only attachments.
        private void EmitStringPrivateEntryPointRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName != "System.String") continue;
                foreach (var method in cls.Methods)
                {
                    if (!CoreIntrinsics.IsStringPrivateEntryPoint(method) || !IsRetainedOpaqueMemberRow(method)) continue;
                    bool rawByte = CoreIntrinsics.IsStringRawByteReference(method);
                    string address = RetainedRuntimeRow(cls, method,
                        rawByte ? "stringrawbytetab" : "stringlengthtab", "String private entry");
                    if (rawByte) _e._stringRawByteReferenceRow = address;
                    else _e._stringNullTerminatedLengthRow = address;
                }
            }
        }

        // The runtime owns DateTime's type-info; attach only exact retained rows.
        private void EmitDateTimeParserRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName != "System.DateTime") continue;
                foreach (var method in cls.Methods)
                {
                    if (!CoreIntrinsics.IsDateTimeParserBoundary(method) || !IsRetainedOpaqueMemberRow(method)) continue;
                    const string member = "DateTime parser member";
                    if (CoreIntrinsics.IsDateTimeTryAddTicks(method))
                        _e._dateTimeTryAddTicksRow = RetainedRuntimeRow(cls, method, "datetimeparseraddtab", member);
                    else if (CoreIntrinsics.IsDateTimeTryCreate(method))
                        _e._dateTimeTryCreateRow = RetainedRuntimeRow(cls, method, "datetimeparsercreatetab", member);
                    else
                        _e._dateTimeLocalConstructorRow = RetainedRuntimeRow(cls, method, "datetimeparserctortab", member);
                }
            }
        }

        // Threading primitives keep runtime-owned identities; these retained rows are named-only.
        private void EmitThreadingPrivateRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName is not ("System.Threading.Thread" or "System.Threading.Lock" or "System.Threading.SemaphoreSlim")) continue;
                foreach (var method in cls.Methods)
                {
                    if (!CoreIntrinsics.IsThreadingPrivate(method) || !IsRetainedOpaqueMemberRow(method)) continue;
                    string address = RetainedRuntimeRow(cls, method,
                        "threadingprivatetab_" + method.Name, "threading private member");
                    switch (method.Name)
                    {
                        case "CreateAndAddAsyncWaiter": _e._semaphoreCreateAsyncWaiterRow = address; break;
                        case "RemoveAsyncWaiter": _e._semaphoreRemoveAsyncWaiterRow = address; break;
                        case "ThreadNameChanged": _e._threadNameChangedRow = address; break;
                        case "get_ShouldStopPreemptingWaiters": _e._lockShouldStopPreemptingWaitersRow = address; break;
                        case "ResetWaiterStartTime": _e._lockResetWaiterStartTimeRow = address; break;
                        case "RecordWaiterStartTime": _e._lockRecordWaiterStartTimeRow = address; break;
                    }
                }
            }
        }

        private void EmitAdditionalTaskPrivateRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName != "System.Threading.Tasks.Task") continue;
                foreach (var method in cls.Methods)
                {
                    if (method.Name is not ("AddException" or "Finish")) continue;
                    int slot = CoreIntrinsics.ClassifyTaskLifecycle(method).Kind switch
                    {
                        TaskLifecycleKind.AddException => 1,
                        TaskLifecycleKind.AddExceptionWithCancellation => 2,
                        TaskLifecycleKind.Finish => 3,
                        _ => -1,
                    };
                    if (slot < 0 || !IsRetainedOpaqueMemberRow(method)) continue;
                    _e._taskPrivateRows[slot] = RetainedRuntimeRow(cls, method,
                        "taskprivatetab_" + slot, "Task private member");
                }
            }
        }

        // Native object headers own the layout. CoreLib owns the TypeDef and
        // MethodDef identities, including the constructor used by Activator.
        private readonly List<(ClassInfo Type, string Reflection, List<MethodInfo> Methods, List<MethodInfo> Ctors)> _runtimeObjectDefinitions = new();

        private void NoteRuntimeObjectDefinitions()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.Module.AssemblyName is not ("System.Private.CoreLib" or "mscorlib")) continue;
                string? reflection = cls.FullName switch
                {
                    "System.Threading.Tasks.TaskScheduler" => "dn2cpp_taskscheduler_reflection",
                    "System.Threading.Tasks.ThreadPoolTaskScheduler" => "dn2cpp_threadpooltaskscheduler_reflection",
                    "System.Reflection.ConstructorInfo" => "dn2cpp_constructorinfo_reflection",
                    "System.Reflection.RuntimeConstructorInfo" => "dn2cpp_runtimeconstructorinfo_reflection",
                    _ => null,
                };
                if (reflection is null) continue;
                var methods = new List<MethodInfo>();
                var ctors = new List<MethodInfo>();
                _runtimeObjectDefinitions.Add((cls, reflection, methods, ctors));
                if (cls.IntrinsicCppName is null || CoreIntrinsicTypeMaps.RuntimeImplementationCppType(cls.FullName) is null)
                    continue;
                _c.EnsureCompleted(cls);
                foreach (var m in cls.Methods)
                {
                    // Construction through the native pool type works even when
                    // the caller receives its Type dynamically.
                    bool poolCtor = cls.FullName == "System.Threading.Tasks.ThreadPoolTaskScheduler"
                        && IsRuntimeConstructor(m) && m.Handle == LoaderSelectedBareDefaultCtor(cls);
                    if (!poolCtor && (!_c.KeepsReflectionMetadata(cls) || !_c.KeepsUnreachedRow(m))) continue;
                    if (m.Signature.GenericParameterCount != 0) continue;
                    (IsRuntimeConstructor(m) || IsRuntimeInitializer(m) ? ctors : methods).Add(m);
                    NoteReflectedType(m.Signature.ReturnType);
                    foreach (var parameter in m.Signature.ParameterTypes)
                        NoteReflectedType(parameter);
                }
            }
        }

        private void EmitRuntimeObjectDefinitions()
        {
            foreach (var (type, reflection, methods, ctors) in _runtimeObjectDefinitions)
            {
                var (attrs, token) = TypeIlMeta(type);
                _e._runtimeObjectMetadata.Add($"{reflection}.ilAttrs = {attrs};");
                _e._runtimeObjectMetadata.Add($"{reflection}.metadataToken = {token};");
                if (CoreIntrinsicTypeMaps.RuntimeImplementationCppType(type.FullName) is not null && !_c.KeepsReflectionMetadata(type))
                    _e._runtimeObjectMetadata.Add($"{type.CppTypeInfoName}.flags |= DN2CPP_TF_METADATA_STRIPPED;");
                if (methods.Count == 0 && ctors.Count == 0) continue;
                _e.BeginMetadataBlock(_c.UsesNativeReflectionMetadata(type));
                if (BuildMemberTable(type, methods, MemberTable.Methods, nativeImplementation: true) is { } mt)
                {
                    _e._runtimeObjectMetadata.Add($"{reflection}.methods = {mt.Expr};");
                    _e._runtimeObjectMetadata.Add($"{reflection}.methodCount = {mt.Count};");
                    if (BuildPropTable(type, methods) is { } pt)
                    {
                        _e._runtimeObjectMetadata.Add($"{reflection}.props = {pt.Expr};");
                        _e._runtimeObjectMetadata.Add($"{reflection}.propCount = {pt.Count};");
                    }
                }
                if (BuildMemberTable(type, ctors, MemberTable.Constructors, nativeImplementation: true) is { } ct)
                {
                    _e._runtimeObjectMetadata.Add($"{reflection}.ctors = {ct.Expr};");
                    _e._runtimeObjectMetadata.Add($"{reflection}.ctorCount = {ct.Count};");
                }
                _e.EndMetadataBlock(_sb);
            }
        }

        // Attach retained member rows without replacing the native scheduler type.
        private void EmitTaskSchedulerRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (cls.FullName != "System.Threading.Tasks.TaskScheduler") continue;
                foreach (var method in cls.Methods)
                {
                    if (!CoreIntrinsics.IsTaskSchedulerOperation(method) || !IsRetainedOpaqueMemberRow(method)) continue;
                    if (CoreIntrinsics.IsTaskSchedulerId(method))
                    {
                        // Use the normal public member tables: property lookup, method
                        // enumeration and Delegate.Method must share the getter's row.
                        var getter = new List<MethodInfo> { method };
                        var methods = BuildMemberTable(cls, getter, MemberTable.Auxiliary("scheduleridtab"))
                            ?? throw new InvalidOperationException("Retained TaskScheduler.Id has no getter row.");
                        var props = BuildPropTable(cls, getter);
                        _e._schedulerIdentityMetadata = (methods.Expr, props?.Expr ?? "nullptr", props?.Count ?? 0);
                        continue;
                    }
                    _e._taskSchedulerRows[method.Name == "TryRunInline" ? 0 : 1] = RetainedRuntimeRow(cls, method,
                        "taskschedulertab_" + method.Name, "TaskScheduler operation");
                }
            }
        }

        private static string NamedRuntimeSuffix(ClassInfo cls, MethodInfo method)
        {
            foreach (var other in cls.Methods)
                if (other != method && other.Name == method.Name)
                    return method.CppName;
            return method.Name;
        }

        private void EmitNamedRuntimeMethodRows()
        {
            foreach (var cls in _c.Classes.ToList())
            {
                if (!CoreIntrinsics.OwnsNamedRuntimeRows(cls))
                    continue;
                foreach (var method in cls.Methods)
                {
                    var named = CoreIntrinsics.NamedRuntimeRowOf(method);
                    if (named == NamedRuntimeRow.None || named == NamedRuntimeRow.Kept && !_c.KeepsUnreachedRow(method)
                        || !IsRetainedOpaqueMemberRow(method))
                        continue;
                    string address = RetainedRuntimeRow(cls, method, "namedruntimetab_", suffix: NamedRuntimeSuffix);
                    if (named == NamedRuntimeRow.Property)
                    {
                        var property = BuildPropTable(cls, new List<MethodInfo> { method }, "collectibilityprop")
                            ?? throw new InvalidOperationException($"Retained {cls.FullName}.{method.Name} has no property row.");
                        _e._assemblyCollectibilityMetadata.Add((cls.Name == "Assembly" ? "dn2cpp_assembly_type" : "dn2cpp_runtime_assembly_type",
                            address, property.Expr));
                    }
                    else
                        _e._namedRuntimeMethodRows.TryAdd(address, method);
                }
            }
            // No emitted table reaches these owners' type-infos, so a member a lookup
            // selects is listed through the named-lookup hook.
            foreach (var method in RuntimeOwnedRows())
            {
                if (!RendersSelectedRow(method))
                    continue;
                string address = RetainedRuntimeRow(method.DeclaringClass, method, "namedruntimetab_",
                    suffix: static (_, m) => m.Context.MethodArgs.Length == 0 && m.Signature.GenericParameterCount != 0
                        ? m.CppName + "_definition" : m.CppName);
                _e._namedRuntimeMethodRows.TryAdd(address, method);
            }
        }

        private IEnumerable<MethodInfo> SelectedPropertyAccessors(
            Dictionary<PropertyDefinitionHandle, List<MethodInfo>>? properties) =>
            properties is null ? Enumerable.Empty<MethodInfo>() : properties.Values.SelectMany(methods => methods)
                .Where(IsRetainedMember).OrderBy(m => System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber(m.Handle));

        private void EmitNamedRuntimePropertyRows()
        {
            var tables = new List<string>();
            foreach (var (owner, properties) in _c.NamedIntrinsicProperties.OrderBy(p => p.Key.CppName, StringComparer.Ordinal))
            {
                // A generated closed intrinsic handle already has its own tables.
                if (!CoreIntrinsics.ListsMembersByName(owner))
                    continue;
                var accessors = SelectedPropertyAccessors(properties).Where(RendersSelectedRow).Distinct().ToList();
                if (accessors.Count == 0)
                    continue;
                _e.BeginMetadataBlock(_c.UsesNativeReflectionMetadata(owner));
                BuildMemberTable(owner, accessors.Where(m => !_memberAddr.ContainsKey(m)).ToList(),
                    MemberTable.Auxiliary("runtimepropaccessors"));
                var table = BuildPropTable(owner, accessors, "runtimeprops", properties);
                _e.EndMetadataBlock(_sb);
                if (table is not { } props)
                    continue;
                tables.Add($"{{ {_e.TypeInfoRef(owner, "runtime property table owner")}, {props.Expr}, {props.Count} }}");
                foreach (var accessor in accessors)
                    if (_memberAddr.TryGetValue(accessor, out var row))
                        _e._namedRuntimeMethodRows.TryAdd(row, accessor);
            }
            if (tables.Count == 0)
                return;
            const string symbol = "named_runtime_properties";
            _sb.AppendLine($"static const Dn2CppRuntimePropertyTable {symbol}[] = {{ {string.Join(", ", tables)} }};");
            _e._namedRuntimePropertyTables = (symbol, tables.Count);
        }

        // The read is the value a direct ldsfld of the field lowers to.
        private void EmitNamedTypeFieldRows()
        {
            if (_c.NamedTypeFields.Count == 0)
                return;
            var rows = new List<string>();
            foreach (var field in _c.NamedTypeFields.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                string type = _e.FieldTypeInfoExpr(field.Type, _emittedEnums);
                string value = field.Name switch
                {
                    "EmptyTypes" => $"(Dn2CppObject*)dn2cpp_array_empty_ref({type})",
                    "Missing" => "dn2cpp_missing_value()",
                    _ => $"dn2cpp_box_fixed<sizeof(int32_t)>({type}, int32_t{{{(int)Type.Delimiter}}})",
                };
                rows.Add($"{{ {CppStringLiteral(field.Name)}, {_e.TypeInfoRef(field.DeclaringClass, "field row's declaring type")}, {type}, "
                    + $"{MetadataFieldAttrs((int)field.Attributes)}, [](Dn2CppObject*) -> Dn2CppObject* {{ return {value}; }}, "
                    + $"nullptr, nullptr, 0, {(int)field.Attributes}, "
                    + $"{System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(field.Handle)} }}");
            }
            _sb.AppendLine($"static const Dn2CppFieldInfo named_type_fields[] = {{ {string.Join(", ", rows)} }};");
        }

        // Asked once every row is rendered: the members a lookup by name selects on an owner
        // that lists only selected rows, and that got none.
        private void EmitUnlistedMembers()
        {
            if (_c.NamedIntrinsicMembers.Count == 0)
                return;
            var listed = new HashSet<(ClassInfo, EntityHandle)>(_propertyRows);
            foreach (var method in _memberAddr.Keys)
                listed.Add((method.DeclaringClass, method.Handle));
            foreach (var field in _c.NamedTypeFields)
                listed.Add((field.DeclaringClass, field.Handle));
            var rows = new List<string>();
            foreach (var (owner, member) in _c.NamedIntrinsicMembers
                         .OrderBy(m => m.Owner.CppName, StringComparer.Ordinal)
                         .ThenBy(m => System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(m.Member)))
            {
                if (listed.Contains((owner, member)) || !_e.TypeInfoSymbolDefined(owner.CppTypeInfoName))
                    continue;
                var reader = owner.Module.Reader;
                StringHandle name;
                int attrs;
                System.Reflection.MemberTypes kind;
                switch (member.Kind)
                {
                    case HandleKind.MethodDefinition:
                        var method = reader.GetMethodDefinition((MethodDefinitionHandle)member);
                        (name, attrs, kind) = (method.Name, MetadataMemberAttrs((int)method.Attributes), System.Reflection.MemberTypes.Method);
                        break;
                    case HandleKind.FieldDefinition:
                        var field = reader.GetFieldDefinition((FieldDefinitionHandle)member);
                        (name, attrs, kind) = (field.Name, MetadataFieldAttrs((int)field.Attributes), System.Reflection.MemberTypes.Field);
                        break;
                    case HandleKind.PropertyDefinition:
                        var property = reader.GetPropertyDefinition((PropertyDefinitionHandle)member);
                        var accessors = property.GetAccessors();
                        (name, attrs, kind) = (property.Name, PropertyAccessorAttrs(reader, accessors.Getter, accessors.Setter),
                            System.Reflection.MemberTypes.Property);
                        break;
                    default:
                        var ev = reader.GetEventDefinition((EventDefinitionHandle)member);
                        (name, attrs, kind) = (ev.Name, PropertyAccessorAttrs(reader, ev.GetAccessors().Adder, ev.GetAccessors().Remover),
                            System.Reflection.MemberTypes.Event);
                        break;
                }
                rows.Add($"{{ {_e.TypeInfoRef(owner, "unlisted member's declaring type")}, "
                    + $"{CppStringLiteral(reader.GetString(name))}, {attrs}, {(int)kind} }}");
            }
            if (rows.Count == 0)
                return;
            const string symbol = "unlisted_members";
            _sb.AppendLine($"static const Dn2CppUnlistedMember {symbol}[] = {{ {string.Join(", ", rows)} }};");
            _e._unlistedMembers = (symbol, rows.Count);
        }

        private void EmitInheritedObjectMembers()
        {
            var rows = _c.InheritedObjectMembers
                .Where(m => !_objectMemberRowCarriers.Contains(m.Heir) && _e.TypeInfoSymbolDefined(m.Heir.CppTypeInfoName))
                .OrderBy(m => m.Heir.CppName, StringComparer.Ordinal).ThenBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.Parameters)
                .Select(m => $"{{ {_e.TypeInfoRef(m.Heir, "inherited member's heir")}, {CppStringLiteral(m.Name)}, {m.Parameters} }}").ToList();
            if (rows.Count == 0)
                return;
            const string symbol = "inherited_object_members";
            _sb.AppendLine($"static const Dn2CppInheritedObjectMember {symbol}[] = {{ {string.Join(", ", rows)} }};");
            _e._inheritedObjectMembers = (symbol, rows.Count);
        }

        private bool IsRuntimeOwnedSelectedRow(MethodInfo method) =>
            CoreIntrinsics.ListsMembersByName(method.DeclaringClass)
            && !_e._referencedIntrinsicTis.Contains(method.DeclaringClass) && IsRetainedMember(method);

        // The rows the runtime's named-lookup hook lists, before RendersSelectedRow drops some.
        private List<MethodInfo> RuntimeOwnedRows()
        {
            var rows = _c.RuntimeOwnedSelectedMethodRows().ToList();
            foreach (var owner in _c.ListedDefinitionOwners.Where(CoreIntrinsics.ListsMembersByName)
                         .OrderBy(c => c.CppName, StringComparer.Ordinal).ToList())
                rows.AddRange(SelectedDefinitions(owner, rows));
            return rows.Where(IsRuntimeOwnedSelectedRow).ToList();
        }

        // The rows an opaque owner's own tables list.
        private List<MethodInfo> OpaqueMemberRows(ClassInfo cls)
        {
            var rows = cls.Methods.Where(IsRetainedOpaqueMemberRow).ToList();
            rows.AddRange(SelectedDefinitions(cls, rows));
            return rows;
        }

        // A listed closed row stands for its definition.
        private List<MethodInfo> SelectedDefinitions(ClassInfo cls, List<MethodInfo> closed) =>
            !_c.ListedDefinitionOwners.Contains(cls) ? new List<MethodInfo>()
                : _e.ReflectionDefinitions(cls).Where(d => _c.IsReflectionListedRow(d) && IsRetainedMember(d)
                    && !CoreIntrinsics.RuntimeCatalogAnswers(d) && _e.CanDescribeReflectionDefinition(d)
                    && !closed.Any(m => m.DeclaringClass == cls && m.Handle == d.Handle)).ToList();

        // A row only a lookup's selection lists renders where each parameter names its own
        // type-info: one degraded to System.Object would answer an exact lookup for the
        // overload that takes Object. Asked once type-info declarations are final; the
        // type-note pass notes the superset.
        private bool RendersSelectedRow(MethodInfo method)
        {
            if (IsRegistryOpaqueRow(method))
                return true;
            foreach (var p in method.Signature.ParameterTypes)
                if (p.Kind is TypeKind.Class or TypeKind.External && !p.IsObject
                    && p.Class?.FullName != "System.Object" && !Compilation.ContainsGenericVar(p)
                    && IsErasedReflectionIdentity(_e.ReflectionAbiTypeInfoExpr(p, _emittedEnums)))
                    return false;
            return true;
        }

        // Physical row addresses distinguish same-name overloads, generic
        // instantiations and bodies folded by the linker, in either metadata format.
        private readonly List<string> _hotUpdateDelegateAdapters = new();

        private void EmitHotUpdateDelegateBindings()
        {
            string ObjectEntry(MethodInfo? method, string entry)
                => method is null ? "{ nullptr, nullptr }"
                    : $"{{ (void*)&{entry}, &{_c.NoteDelegateIdentity(method, false)} }}";
            var getter = _c.HotUpdateGetType;
            string getType = ObjectEntry(getter, getter?.Emittable.CppName ?? "");
            string toString = ObjectEntry(_c.HotUpdateToString, MethodCompiler.ObjectToStringBody);
            _sb.AppendLine($"extern \"C\" const Dn2CppInterpDelegateEntry dn2cpp_interp_object_gettype_delegate = {getType};");
            _sb.AppendLine($"extern \"C\" const Dn2CppInterpDelegateEntry dn2cpp_interp_object_tostring_delegate = {toString};");
            int count = _hotUpdateDelegateAdapters.Count;
            string rows = count == 0 ? "{ nullptr, nullptr }" : string.Join(", ", _hotUpdateDelegateAdapters);
            _sb.AppendLine($"extern \"C\" const Dn2CppInterpDelegateAdapter dn2cpp_interp_delegate_adapters[] = {{ {rows} }};");
            _sb.AppendLine($"extern \"C\" const int32_t dn2cpp_interp_delegate_adapter_count = {count};");
            foreach (var (suffix, parameters) in Compilation.InterpretedConsoleRows)
            {
                string body = _c.InterpretedConsoleWrite(parameters)?.Emittable.CppName ?? "dn2cpp_console_writeline_" + suffix;
                string parameter = parameters.Length == 0 ? "" : CppTypes.Of(parameters[0]) + " value";
                _sb.AppendLine($"void dn2cpp_interp_console_writeline_{suffix}({parameter}) {{ {body}({(parameters.Length == 0 ? "" : "value")}); }}");
            }
        }

        private bool IsDelegateCatalogRow(MethodInfo method) => !method.Handle.IsNil
            && (_c.Reachable.Contains(method) || _c.KeepsUnreachedRow(method)
                || method.DeclaringClass.FullName == "System.SZArrayHelper" && method.Context.MethodArgs.Length != 0);

        private void EmitDelegateMethodCatalog()
        {
            if (!_c.ReadsDelegateMethod && !_c.NeedsReflectionDelegateBind && _c.HotUpdateGetType is null)
                return;
            var entries = new List<string>();
            if (_c.ReadsDelegateMethod)
                foreach (var (method, address) in _memberAddr)
                    _e._delegateMetadataMethods[method] = address;
            foreach (var cls in _c.Classes.ToList().OrderBy(c => c.CppName, System.StringComparer.Ordinal))
            {
                // Object descriptors need their declaration tokens for delegate
                // equality even when the program never reads Delegate.Method.
                if (!_c.ReadsDelegateMethod && cls.FullName != "System.Object")
                    continue;
                if (_e.SkipsCanonicalMetadata(cls) || !_c.KeepsReflectionMetadata(cls)
                    || !_e.TypeInfoSymbolDefined(cls.CppTypeInfoName)
                    || (CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is null && !_e.IsOpaque(cls)))
                    continue;
                cls.EnsureMembers();
                var methods = cls.Methods.Where(IsDelegateCatalogRow).ToList();
                if (!_c.ReadsDelegateMethod)
                    methods = _c.GetDelegateIdentityDeclarations().Where(m => m.DeclaringClass == cls
                        && !m.Handle.IsNil && !m.IsStatic
                        && (m == _c.HotUpdateGetType || m.IsVirtual && m.Name is "ToString" or "Equals" or "GetHashCode")).Distinct().ToList();
                else
                {
                    foreach (string name in new[] { "ToString", "Equals", "GetHashCode" })
                        if (_c.ObjectVirtualMetadataTarget(cls, name) is { } target
                            && target.DeclaringClass == cls && !target.Handle.IsNil && !methods.Contains(target))
                            methods.Add(target);
                    foreach (var (_, _, target) in _c.RuntimeDelegateInterfaceTargets)
                        if (target.DeclaringClass == cls && !methods.Contains(target))
                            methods.Add(target);
                }
                if (_c.NamedIntrinsicProperties.TryGetValue(cls, out var properties))
                    // A closed intrinsic handle's ordinary table already owns these
                    // accessors; Delegate.Method can read the same handles there.
                    methods.RemoveAll(m => _memberAddr.ContainsKey(m) && properties.Values.Any(p => p.Contains(m)));
                methods = methods.Where(_e.HasReflectableMethodArguments)
                    .OrderBy(m => m.CppName, System.StringComparer.Ordinal).ToList();
                if (BuildMemberTable(cls, methods, MemberTable.Delegate) is { } table)
                {
                    entries.Add($"{{ {_e.TypeInfoRef(cls, "delegate-only method owner")}, {table.Expr}, {table.Count} }}");
                    foreach (var method in methods)
                        if (_memberAddr.TryGetValue(method, out var address))
                            _e._delegateMetadataMethods[method] = address;
                }
            }
            var interfaceTargets = new List<string>();
            foreach (var pair in _c.ArrayDelegateMetadataTargets.OrderBy(p => p.Key.CppName, System.StringComparer.Ordinal))
                if (_e._emit.Contains(pair.Key.DeclaringClass)
                    && _e._delegateMetadataMethods.TryGetValue(pair.Value, out var address))
                    interfaceTargets.Add($"{{ nullptr, {_e.TypeInfoRef(pair.Key.DeclaringClass, "array delegate interface declaration")}, "
                        + $"{pair.Key.VtableSlot}, {{ {_e.TypeInfoRef(pair.Value.DeclaringClass, "array delegate selected method")}, "
                        + $"{DelegateIdentityToken(pair.Value)}, Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({address}) }} }}");
            foreach (var (receiver, declaration, target) in _c.RuntimeDelegateInterfaceTargets
                .OrderBy(t => t.Receiver.CppName, System.StringComparer.Ordinal)
                .ThenBy(t => t.Declaration.CppName, System.StringComparer.Ordinal))
                if (_e._emit.Contains(declaration.DeclaringClass)
                    && _e._delegateMetadataMethods.TryGetValue(target, out var address))
                    interfaceTargets.Add($"{{ {_e.TypeInfoRef(receiver, "runtime delegate interface receiver")}, "
                        + $"{_e.TypeInfoRef(declaration.DeclaringClass, "runtime delegate interface declaration")}, {declaration.VtableSlot}, "
                        + $"{{ {_e.TypeInfoRef(target.DeclaringClass, "runtime delegate selected method")}, {DelegateIdentityToken(target)}, "
                        + $"Dn2CppMetadataHandle<Dn2CppMethodInfo>::from_raw({address}) }} }}");
            if (interfaceTargets.Count > 0)
            {
                const string targetSymbol = "delegate_interface_targets";
                _sb.AppendLine($"static const Dn2CppDelegateInterfaceTarget {targetSymbol}[] = {{ {string.Join(", ", interfaceTargets)} }};");
                _e._delegateInterfaceTargets = (targetSymbol, interfaceTargets.Count);
            }
            if (entries.Count == 0)
                return;
            const string symbol = "delegate_method_catalog";
            _sb.AppendLine($"static const Dn2CppDelegateMethodCatalog {symbol}[] = {{ {string.Join(", ", entries)} }};");
            _e._delegateMethodCatalog = (symbol, entries.Count);
        }

        private void EmitDelegateCloneBinding()
        {
            if (_c.DelegateCloneBinding is not { } declaration)
                return;
            _o.Header.AppendLine("void* dn2cpp_bind_delegate_clone(Dn2CppObject* receiver);");
            _sb.AppendLine("void* dn2cpp_bind_delegate_clone(Dn2CppObject* receiver) {");
            foreach (var receiver in _c.DelegateCloneReceiverTypes.ToList().OrderBy(c => c.CppName, System.StringComparer.Ordinal))
            {
                if (!receiver.IsDelegate || !_c.IsDelegateCloneBindingReceiver(receiver)
                    || _e.SkipsCanonicalMetadata(receiver)
                    || !_e.TypeInfoSymbolDefined(receiver.CppTypeInfoName))
                    continue;
                int slot = declaration.VtableSlot;
                if (slot < 0 || slot >= receiver.Vtable.Count || receiver.Vtable[slot] is not { } target
                    || !_c.Reachable.Contains(target))
                    throw new InvalidOperationException($"Delegate.Clone binding has no reached class slot on {receiver.FullName}");
                string typeInfo = _e.TypeInfoRef(receiver, "Delegate.Clone binding receiver");
                _sb.AppendLine($"    if (receiver->type == {typeInfo}) return (void*)&{target.Emittable.CppName};");
            }
            _sb.AppendLine("    dn2cpp_throw_platform_not_supported(\"Delegate.Clone binding needs an emitted receiver selection\");");
            _sb.AppendLine("}");
            _sb.AppendLine();
        }

        /// <summary>The delegate method identities the shipped bodies named, spelled as the
        /// method rows spell their declaring type and generic arguments so the runtime can
        /// match a row by pointer identity. An owner with no defined type-info has no rows
        /// either, and answers through a null declaring type.</summary>
        private void EmitDelegateIdentities()
        {
            var identities = _c.FreezeDelegateIdentities();
            if (identities.Count == 0)
                return;
            var gvms = _c.UsedGvms.ToDictionary(g => g.Gvm.CppName, System.StringComparer.Ordinal);
            var enumClass = _c.EnumInterfaces?.EnumClass;
            if (enumClass is null)
                foreach (var (_, method, _) in identities)
                    if (method.DeclaringClass.FullName == "System.Enum")
                    {
                        enumClass = method.DeclaringClass;
                        break;
                    }
            _sb.AppendLine("// ---- delegate method identities ----");
            foreach (var (sym, m, isVirtual) in identities)
            {
                var owner = m.DeclaringClass;
                string ownerExpr = _e.TypeInfoSymbolDefined(owner.CppTypeInfoName)
                    ? _e.TypeInfoRef(owner, "delegate method identity's declaring type")
                    : "nullptr";
                var margs = m.Context.MethodArgs;
                string argsExpr = "nullptr";
                if (margs.Length > 0)
                    argsExpr = TypeArgumentVector(margs);
                int token = DelegateIdentityToken(m);
                string targetsExpr = "nullptr";
                int targetCount = 0;
                if (isVirtual && gvms.TryGetValue(m.CppName, out var disp))
                {
                    targetCount = EmitGvmTargets(disp, sym + "_gvm_targets");
                    if (targetCount > 0)
                        targetsExpr = sym + "_gvm_targets";
                }
                else if (isVirtual && owner.IsInterface)
                {
                    // A declaration's own default body is recorded too, so the
                    // runtime can tell an emitted receiver from one it must
                    // resolve without this table. A clone resolves without it:
                    // its interface slots hold the bodies its own rows name.
                    var targets = new List<(ClassInfo Receiver, MethodInfo Target)>();
                    foreach (var receiver in _c.DelegateCloneReceiverTypes.ToList())
                    {
                        if (receiver.IsInterface || !_c.ImplementsInterface(receiver, owner)
                            || _e.SkipsCanonicalMetadata(receiver)
                            || _e.IsRuntimeTemplateLevel(receiver)
                            || !_e.TypeInfoSymbolDefined(receiver.CppTypeInfoName))
                            continue;
                        var target = _c.ResolveItfImplOrNull(receiver, m);
                        if (target is not null
                            && _c.Reachable.Contains(target)
                            && _e.TypeInfoSymbolDefined(target.DeclaringClass.CppTypeInfoName))
                            targets.Add((receiver, target));
                    }
                    if (targets.Count > 0)
                    {
                        targetsExpr = sym + "_interface_targets";
                        targetCount = targets.Count;
                        _sb.AppendLine($"static const Dn2CppDelegateMethodTarget {targetsExpr}[] = {{");
                        foreach (var (receiver, target) in targets.OrderBy(t => t.Receiver.CppName,
                            System.StringComparer.Ordinal))
                        {
                            string receiverExpr = _e.TypeInfoRef(receiver, "delegate interface receiver");
                            string targetExpr = _e.TypeInfoRef(target.DeclaringClass, "delegate interface target");
                            int targetToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(target.Handle);
                            _sb.AppendLine($"    {{ {receiverExpr}, {targetExpr}, {targetToken} }},");
                        }
                        _sb.AppendLine("};");
                    }
                }
                string selectedTargetsExpr = "nullptr";
                int selectedTargetCount = 0;
                if (isVirtual)
                {
                    // Dispatch identity survives reflection trimming and code folding.
                    // Record the selected declaration, including a default body and a
                    // runtime template receiver, independently of its member rows.
                    var targets = new List<(ClassInfo? Receiver, MethodInfo Target, bool Family)>();
                    var receivers = _c.DelegateCloneReceiverTypes.ToList();
                    var runtimeOverride = _c.ReflectionManagedVirtualFallback(m);
                    if (runtimeOverride != m && !receivers.Contains(runtimeOverride.DeclaringClass))
                        receivers.Add(runtimeOverride.DeclaringClass);
                    if (_c.StringInterfaces is { } stringInterfaces)
                        receivers.Add(stringInterfaces.StringClass);
                    foreach (var receiver in receivers)
                    {
                        if (receiver.IsInterface || _e.SkipsCanonicalMetadata(receiver)
                            || !_e.TypeInfoSymbolDefined(receiver.CppTypeInfoName))
                            continue;
                        MethodInfo? target = null;
                        if (gvms.TryGetValue(m.CppName, out var selectedDisp)
                            && selectedDisp.Cases.TryGetValue(receiver, out var selectedGvm))
                            target = selectedGvm;
                        else if (Compilation.IsGvmCall(m)
                            && (owner.IsInterface ? _c.ImplementsInterface(receiver, owner)
                                : Compilation.DerivesFromOrIs(receiver, owner)))
                            target = m;
                        else if (owner.IsInterface && _itfTables.TryGetValue(receiver, out var interfaces))
                            target = _c.DelegateInterfaceTarget(receiver, m, interfaces);
                        else if (owner.IsInterface && _c.StringInterfaces is { } si
                            && receiver == si.StringClass)
                            target = _c.DelegateInterfaceTarget(receiver, m,
                                si.Dispatches.Where(d => _e._emit.Contains(d.Itf)).Select(d => d.Itf).ToList());
                        else if (owner.FullName == "System.Object")
                            target = m.Name switch
                            {
                                "ToString" => _c.ObjectVirtualMetadataTarget(receiver, "ToString") ?? m,
                                "Equals" => _c.ObjectVirtualMetadataTarget(receiver, "Equals") ?? m,
                                "GetHashCode" => _c.ObjectVirtualMetadataTarget(receiver, "GetHashCode") ?? m,
                                _ => null,
                            };
                        else if (Compilation.DerivesFromOrIs(receiver, owner)
                            && m.VtableSlot >= 0 && m.VtableSlot < receiver.Vtable.Count)
                            target = receiver.Vtable[m.VtableSlot];
                        if (target is not null
                            && _e.TypeInfoSymbolDefined(target.DeclaringClass.CppTypeInfoName))
                            targets.Add((receiver, target, false));
                    }
                    if (enumClass is not null)
                    {
                        MethodInfo? enumTarget = owner.IsInterface && _c.EnumInterfaces is { } ei
                            ? _c.DelegateInterfaceTarget(enumClass, m,
                                ei.Dispatches.Where(d => _e._emit.Contains(d.Itf)).Select(d => d.Itf).ToList())
                            : owner.FullName == "System.Object" ? m.Name switch
                            {
                                "ToString" => _c.ObjectVirtualMetadataTarget(enumClass, "ToString"),
                                "Equals" => _c.ObjectVirtualMetadataTarget(enumClass, "Equals"),
                                "GetHashCode" => _c.ObjectVirtualMetadataTarget(enumClass, "GetHashCode"),
                                _ => null,
                            } : null;
                        if (enumTarget is not null
                            && _e.TypeInfoSymbolDefined(enumTarget.DeclaringClass.CppTypeInfoName))
                            targets.Add((enumClass, enumTarget, true));
                    }
                    if (CoreIntrinsics.BrLifetimeDispose.Matches(owner.FullName, m.Name)
                        && CoreIntrinsics.RuntimeOwnsTypeInfo(owner)
                        && _e.TypeInfoSymbolDefined(owner.CppTypeInfoName))
                        targets.Add((owner, m, true));
                    foreach (var info in _c.IntrinsicInterfaces)
                    {
                        if (info.Itf == owner && info.SlotDecl == m
                            && info.Receiver is { } intrinsicReceiver && info.Target is { } intrinsicTarget
                            && _e.TypeInfoSymbolDefined(intrinsicTarget.DeclaringClass.CppTypeInfoName))
                            targets.Add((intrinsicReceiver, intrinsicTarget, true));
                        if (CoreIntrinsics.MdSafeHandleLifetime.Matches(m)
                            && info.Row.ThunkKind == Compilation.IntrinsicInterfaceThunkKind.SafeWaitHandleDispose
                            && info.Receiver is { } safeReceiver
                            && _e.TypeInfoSymbolDefined(owner.CppTypeInfoName))
                            targets.Add((safeReceiver, m, true));
                    }
                    if (owner.IsInterface && _c.ArrayDispatchClass is { } arrayClass)
                    {
                        MethodInfo? arrayTarget = null;
                        if (owner.Context.TypeArgs.Length == 0)
                            arrayTarget = _c.ResolveItfImplOrNull(arrayClass, m);
                        else if (owner.Context.TypeArgs is [{ } element]
                            && _c.ArrayEnumerableElementTypes.TryGetValue(Compilation.ArrayElemMangle(element), out var arrayMap)
                            && arrayMap.Dispatches.Any(d => d.Itf == owner))
                        {
                            arrayTarget = _c.ArrayInterfaceMetadataTarget(m);
                        }
                        if (arrayTarget is not null
                            && _e.TypeInfoSymbolDefined(arrayTarget.DeclaringClass.CppTypeInfoName))
                            targets.Add((null, arrayTarget, true));
                    }
                    selectedTargetCount = EmitDelegateTargets(targets, sym + "_selected_targets");
                    if (selectedTargetCount > 0)
                        selectedTargetsExpr = sym + "_selected_targets";
                }
                _o.Header.AppendLine($"extern const Dn2CppDelegateMethodIdentity {sym};");
                _sb.AppendLine($"extern const Dn2CppDelegateMethodIdentity {sym} = "
                    + $"{{ {ownerExpr}, {token}, {margs.Length}, {argsExpr}, {(isVirtual ? "true" : "false")}, "
                    + $"{targetCount}, {targetsExpr}, {selectedTargetCount}, {selectedTargetsExpr}, {_c.EmittedClassSlot(m)} }};");
            }
            _sb.AppendLine();
        }

        /// <summary>Emits a dispatcher's branches as the delegate method targets
        /// <paramref name="symbol"/> names, template levels included: the runtime looks a
        /// clone up by its template level. Returns how many; none emits no array.</summary>
        private int EmitGvmTargets(Compilation.GvmDispatch disp, string symbol)
        {
            var targets = new Dictionary<ClassInfo, MethodInfo>(disp.Cases);
            foreach (var receiver in _c.DelegateCloneReceiverTypes.ToList())
                if (!receiver.IsInterface && !targets.ContainsKey(receiver)
                    && (disp.Gvm.DeclaringClass.IsInterface
                        ? _c.ImplementsInterface(receiver, disp.Gvm.DeclaringClass)
                        : Compilation.DerivesFromOrIs(receiver, disp.Gvm.DeclaringClass)))
                    targets[receiver] = disp.Gvm;
            var emitted = targets
                .Where(kv => _c.Reachable.Contains(kv.Value)
                    && !_e.SkipsCanonicalMetadata(kv.Key)
                    && _e.TypeInfoSymbolDefined(kv.Key.CppTypeInfoName)
                    && _e.TypeInfoSymbolDefined(kv.Value.DeclaringClass.CppTypeInfoName))
                .OrderBy(kv => kv.Key.CppName, System.StringComparer.Ordinal)
                .ToList();
            if (emitted.Count == 0)
                return 0;
            _sb.AppendLine($"static const Dn2CppDelegateMethodTarget {symbol}[] = {{");
            foreach (var (receiver, target) in emitted)
            {
                string receiverExpr = _e.TypeInfoRef(receiver, "delegate GVM receiver");
                string targetExpr = _e.TypeInfoRef(target.DeclaringClass, "delegate GVM target");
                int targetToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(target.Handle);
                _sb.AppendLine($"    {{ {receiverExpr}, {targetExpr}, {targetToken} }},");
            }
            _sb.AppendLine("};");
            return emitted.Count;
        }

        private int EmitDelegateTargets(List<(ClassInfo? Receiver, MethodInfo Target, bool Family)> targets, string symbol)
        {
            if (targets.Count == 0)
                return 0;
            _sb.AppendLine($"static const Dn2CppDelegateMethodTarget {symbol}[] = {{");
            foreach (var (receiver, target, family) in targets.OrderBy(t => t.Receiver?.CppName ?? "",
                System.StringComparer.Ordinal))
            {
                string receiverExpr = receiver is not null
                    ? _e.TypeInfoRef(receiver, "delegate dispatch receiver") : "nullptr";
                string targetExpr = _e.TypeInfoRef(target.DeclaringClass, "delegate dispatch target");
                int targetToken = DelegateIdentityToken(target);
                _sb.AppendLine($"    {{ {receiverExpr}, {targetExpr}, {targetToken}, {(family ? "true" : "false")} }},");
            }
            _sb.AppendLine("};");
            return targets.Count;
        }

        private static int RuntimeObjectToken(string name) =>
            name switch { "ToString" => -1, "Equals" => -2, "GetHashCode" => -3, _ => 0 };

        private static int DelegateIdentityToken(MethodInfo method) => method.Handle.IsNil
            ? RuntimeObjectToken(method.Name)
            : System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(method.Handle);

        /// <summary>The dispatcher a generic virtual method row runs through when
        /// reflection or a hot-update import enters it (<c>dn2cpp_gvm_row_dispatch</c>),
        /// keyed by the row's declaring type, token and generic arguments, spelled as the
        /// row spells them, with the targets <c>Delegate.Method</c> reports and whether it
        /// strips. Sorted by token, then owner and method, so the runtime bisects on the
        /// token. A final row or a sealed class's row runs its own body. The symbols always
        /// link; entries emit only when reflection can enter a row or the image is a
        /// <c>--hotupdate-base</c> one.</summary>
        private void EmitGvmRowDispatch()
        {
            var rows = new List<Compilation.GvmDispatch>();
            if (RowsEnteredLateBound)
                foreach (var disp in _c.UsedGvms)
                {
                    var gvm = disp.Gvm;
                    if (_memberAddr.ContainsKey(gvm) && (gvm.Attributes & System.Reflection.MethodAttributes.Final) == 0
                        && !gvm.DeclaringClass.IsSealed && _e.EmitsGvmDispatcher(disp))
                        rows.Add(disp);
                }
            var entries = new List<string>(rows.Count);
            foreach (var disp in rows
                         .OrderBy(d => System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(d.Gvm.Handle))
                         .ThenBy(d => d.Gvm.DeclaringClass.CppName, System.StringComparer.Ordinal)
                         .ThenBy(d => d.Gvm.CppName, System.StringComparer.Ordinal))
            {
                var gvm = disp.Gvm;
                string name = Compilation.GvmDispatchName(gvm);
                string targetsExpr = "gvmrow_targets_" + entries.Count;
                int targetCount = EmitGvmTargets(disp, targetsExpr);
                string strippedExpr = "gvmrow_stripped_" + entries.Count;
                var stripped = disp.StrippedTargets
                    .Where(kv => disp.Stripped.Contains(kv.Key)
                        && !_e.SkipsCanonicalMetadata(kv.Key)
                        && !_e.SkipsCanonicalMetadata(kv.Value.Owner)
                        && _e.TypeInfoSymbolDefined(kv.Key.CppTypeInfoName)
                        && _e.TypeInfoSymbolDefined(kv.Value.Owner.CppTypeInfoName))
                    .OrderBy(kv => kv.Key.CppName, System.StringComparer.Ordinal).ToList();
                if (stripped.Count > 0)
                {
                    _sb.AppendLine($"static const Dn2CppGvmMethodTarget {strippedExpr}[] = {{");
                    foreach (var (receiver, target) in stripped)
                    {
                        string rawName = target.Owner.Module.Reader.GetString(
                            target.Owner.Module.Reader.GetMethodDefinition(target.Method).Name);
                        _sb.AppendLine($"    {{ {_e.TypeInfoRef(receiver, "stripped GVM receiver")}, {{ "
                            + $"{_e.TypeInfoRef(target.Owner, "stripped GVM method owner")}, "
                            + $"{System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(target.Method)}, {{ }}, "
                            + $"{CppStringLiteral(rawName)}, {_c.GvmTargetPreservability(disp, target.Owner, target.Method)} }} }},");
                    }
                    _sb.AppendLine("};");
                }
                var gargs = gvm.Context.MethodArgs;
                int token = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(gvm.Handle);
                entries.Add($"    {{ {{ {_e.TypeInfoRef(gvm.DeclaringClass, "generic virtual row dispatch owner")}, "
                    + $"{token}, {gargs.Length}, {TypeArgumentVector(gargs)}, true, "
                    + $"{targetCount}, {(targetCount > 0 ? targetsExpr : "nullptr")} }}, (void*)&{name}, "
                    + $"{(disp.Strips ? "true" : "false")}, {stripped.Count}, "
                    + $"{(stripped.Count > 0 ? strippedExpr : "nullptr")} }},");
                _e._reflectedGvmDispatchers.Add(name);
            }
            if (entries.Count == 0)
                entries.Add("    { { nullptr, 0, 0, nullptr, false, 0, nullptr }, nullptr, false },");
            _sb.AppendLine("// ---- generic virtual row dispatch ----");
            _sb.AppendLine("extern const Dn2CppGvmRowDispatch dn2cpp_gvm_row_dispatch[] = {");
            foreach (var entry in entries)
                _sb.AppendLine(entry);
            _sb.AppendLine("};");
            _sb.AppendLine($"extern const int32_t dn2cpp_gvm_row_dispatch_count = {rows.Count};");
            _sb.AppendLine();
        }

        /// <summary>Hands the emitter's own tables to <see cref="EmitCensus"/>. Gated at
        /// the call site rather than inside it: summing the lengths of ~40,000 pooled
        /// initializer strings is real work, and a diagnostic that costs what it measures
        /// on every transpile is worse than no diagnostic.</summary>
        private void Census()
        {
            if (!EmitCensus.Enabled)
                return;
            long parmChars = 0;
            foreach (var kv in _parmPools)
                parmChars += kv.Key.Length + kv.Value.Length;
            long itfChars = 0;
            foreach (var kv in _itfPools)
                itfChars += kv.Key.Length + kv.Value.Length;
            long genargChars = 0;
            foreach (var kv in _genargPools)
                genargChars += kv.Key.Length + kv.Value.Length;
            long itfsChars = 0;
            foreach (var kv in _itfsPools)
                itfsChars += kv.Key.Length + kv.Value.Length;
            long memberAddrChars = 0;
            foreach (var kv in _memberAddr)
                memberAddrChars += kv.Value.Length;
            long tabChars = 0;
            foreach (var kv in _fieldTabs)
                tabChars += kv.Value.Expr.Length;
            foreach (var kv in _methodTabs)
                tabChars += kv.Value.Expr.Length;
            foreach (var kv in _ctorTabs)
                tabChars += kv.Value.Expr.Length;
            foreach (var kv in _propTabs)
                tabChars += kv.Value.Expr.Length;
            long itfSymChars = 0;
            foreach (var kv in _itfTabSyms)
                itfSymChars += kv.Value.Length;
            long stubChars = 0;
            foreach (var kv in _unit.SlotStubs)
                stubChars += kv.Key.Length + kv.Value.Length;
            foreach (var kv in _unit.InvokerMissStubs)
                stubChars += kv.Key.Length + kv.Value.Length;
            long thunkChars = 0;
            foreach (var k in _unit.InvokerThunks)
                thunkChars += k.Length;
            EmitCensus.ReportMetadata(
                _parmPools.Count, parmChars, _itfPools.Count, itfChars,
                _genargPools.Count, genargChars, _itfsPools.Count, itfsChars,
                _memberAddr.Count, memberAddrChars,
                _fieldTabs.Count + _methodTabs.Count + _ctorTabs.Count + _propTabs.Count, tabChars,
                _itfTabSyms.Count, itfSymChars,
                _unit.SlotStubs.Count + _unit.InvokerMissStubs.Count, stubChars,
                _unit.InvokerThunks.Count, thunkChars);
        }

        // Keep the slot's exact C++ signature so a wasm call_indirect reaches
        // the diagnostic even when the receiver cannot be read.
        private string SlotMissStub(ClassInfo owner, ClassInfo? itf, MethodInfo decl)
        {
            var args = _e.NamedSlotMissArgs(_e.SlotDiagnosticOwner(owner), itf, decl);
            return PooledSlotStub("slotmiss_", args.Text + "," + args.TypeMask, decl,
                name => _e.NamedSlotMissStubDef(name, args, decl, _unit.Number));
        }

        // A boxed value type's override is entered through a type-info slot, where no
        // compiled call site runs the initializer its instance method triggers.
        private string BoxedEntryGuard(MethodInfo target) =>
            _e.InitializerGuard(target) is { } ensure ? $"{ensure}(); " : "";

        // A slot whose sibling interface overrides leave no most specific body:
        // the stub throws .NET's AmbiguousImplementationException with its message.
        // A MakeGenericType instantiation copies its runtime template's table, so
        // a template's stub reads the receiver's type name where it has a receiver.
        private string AmbiguousSlotStub(ClassInfo cls, ClassInfo itf, MethodInfo decl)
        {
            string? self = _e.IsRuntimeTemplateLevel(cls) && _e.SlotTrapShape(decl) is not null ? "self" : null;
            string body = AmbiguousImplementationThrow(cls, itf, decl, self);
            return PooledSlotStub("slotambig_", body, decl,
                name =>
                {
                    // The checker lives beside its chunk-local stub. Binding compares
                    // addresses without calling a target with the slot's arbitrary ABI.
                    string check = "bind_" + name;
                    _ambiguousBindings.Add(check);
                    _o.Header.AppendLine($"void {check}(const void* target, void* self);");
                    return _e.SlotStubDef(name, body, decl, self) + "\n"
                        + $"void {check}(const void* target, [[maybe_unused]] void* self) "
                        + $"{{ if (target == (const void*)&{name}) {body} }}";
                });
        }

        private void EmitAmbiguousBindings()
        {
            _o.Header.AppendLine("void* dn2cpp_bind_interface_slot(const void* target, void* self);");
            _sb.AppendLine("void* dn2cpp_bind_interface_slot(const void* target, [[maybe_unused]] void* self)");
            _sb.AppendLine("{");
            foreach (string check in _ambiguousBindings)
                _sb.AppendLine($"    {check}(target, self);");
            _sb.AppendLine("    return const_cast<void*>(target);");
            _sb.AppendLine("}");
        }

        private string PooledSlotStub(string prefix, string text, MethodInfo decl, Func<string, string> define)
        {
            string key = _e.SlotStubKey(text, decl);
            if (!_unit.SlotStubs.TryGetValue(key, out var name))
            {
                name = prefix + _slotStubSeq++;
                _sb.AppendLine(define(name));
                _unit.SlotStubs[key] = name;
            }
            return name;
        }

        // The hot-update loader needs a non-null invoker even for an unavailable
        // layout. Keep the invoker ABI so Invoke can throw a catchable exception.
        private string InvokerMissStub(string desc)
        {
            if (!_unit.InvokerMissStubs.TryGetValue(desc, out var name))
            {
                name = $"invmiss_{_invokerMissSeq++}";
                string lit = desc.Replace("\\", "\\\\").Replace("\"", "\\\"");
                _sb.AppendLine($"static Dn2CppObject* {name}([[maybe_unused]] void* fn, "
                    + "[[maybe_unused]] Dn2CppObject* self, [[maybe_unused]] Dn2CppObject** args, "
                    + $"[[maybe_unused]] const Dn2CppTypeInfo* retType) {{ dn2cpp_throw_invoker_missing(\"{lit}\", (const void*)&{name}); }}");
                _unit.InvokerMissStubs[desc] = name;
            }
            return name;
        }

        // A row's invoker: its thunk, or the trapping stub when the thunk would not compile
        // (a by-value struct the image never laid out). A thunk that boxes a struct the
        // image never allocates stays: a delegate binding's call unboxes its result and
        // written-back by-refs itself, and Invoke refuses before the target runs
        // (DN2CPP_TA_UNALLOCATED).
        private string RowInvoker(ClassInfo cls, MethodInfo m, Func<string> thunk)
        {
            if (InvokerThunkBlocker(m, DeclaredStructs) is { } blocked)
                return InvokerMissStub($"{cls.FullName}.{m.Name}: no reflection invoker in this image "
                    + $"(the signature names {blocked}, whose layout was never emitted)");
            return thunk();
        }

        // The refusal of a reflective read that would box a struct no box of which is
        // allocated. Preserving the struct allocates it, so the remedy is the transpiler's
        // reflection-warning descriptor for the struct. ASCII only: the text is a runtime
        // exception message (terminals, logs, frozen gate transcripts).
        private string UnallocatedBoxRefusal(ClassInfo owner, string member, string verb, ClassInfo boxed)
        {
            return $"{RefusalTypeName(owner)}::{member} in {owner.Module.AssemblyName}: "
                + $"{verb} it boxes {RefusalTypeName(boxed)}, which this image never allocates; fix: "
                + Compilation.ReflectionFixText(Compilation.ReflectionDiagnosticKind.Execution,
                    boxed.Module.AssemblyName, Compilation.PreservationTypeName(boxed), null, null);
        }

        // CoreCLR's loader selects the last bare void () .ctor in MethodDef order.
        // When ILDiet stripped the original last bare constructor and left an earlier
        // shadowed one of the opposite visibility, pre-strip preservation metadata
        // distinguishes it so the surviving row stays marked non-bare.
        private MethodDefinitionHandle LoaderSelectedBareDefaultCtor(ClassInfo cls)
        {
            if (cls.Handle.IsNil)
                return default;
            bool hasSnapshot = TryPreservationActivationBits(cls, out int snapshot);
            if ((snapshot & TypeNameSnapshot.StrippedSelectedDefaultCtor) != 0)
                return default;
            var last = RawConstructor.LastBareDefault(cls.Module.Reader, cls.Handle);
            if (!last.Handle.IsNil && hasSnapshot)
            {
                int expected = last.IsPublic
                    ? (OmittedPublicDefaultCtor | BodilessPublicDefaultCtor)
                    : (OmittedNonPublicDefaultCtor | BodilessNonPublicDefaultCtor);
                if ((snapshot & expected) == 0)
                    return default;
            }
            return last.Handle;
        }

        // The constructor rows RenderMemberTables listed for a class.
        private void NoteListedCtors(ClassInfo cls, List<MethodInfo> ctors)
        {
            HashSet<MethodDefinitionHandle>? listed = null;
            var lastBare = LoaderSelectedBareDefaultCtor(cls);
            int barePublic = 0;
            int bareNonPublic = 0;
            int modifiedPublic = 0;
            int modifiedNonPublic = 0;
            foreach (var m in ctors)
            {
                if (!_memberAddr.ContainsKey(m))
                    continue;
                (listed ??= new HashSet<MethodDefinitionHandle>()).Add(m.Handle);
                if (m.Handle.IsNil || cls.Handle.IsNil)
                    continue;
                var ctor = new RawConstructor(cls.Module.Reader, m.Handle);
                if (!ctor.IsZeroArgInstance(out _))
                    continue;
                if (m.Handle == lastBare)
                {
                    if (ctor.IsPublic) barePublic++;
                    else bareNonPublic++;
                }
                else
                {
                    if (ctor.IsPublic) modifiedPublic++;
                    else modifiedNonPublic++;
                }
            }
            if (listed is not null)
                _listedCtors[cls] = listed;
            if (barePublic != 0 || bareNonPublic != 0 || modifiedPublic != 0 || modifiedNonPublic != 0)
                _listedDefaultCtorCounts[cls] = (barePublic, bareNonPublic, modifiedPublic, modifiedNonPublic);
        }

        private bool TryPreservationActivationBits(ClassInfo cls, out int bits) =>
            _c.TryPreservationActivationBits(cls.Module, cls.Handle, out bits);

        private int PreservationActivationBits(ClassInfo cls) =>
            TryPreservationActivationBits(cls, out int bits) ? bits : 0;

        // Parameterless constructors need only visibility, RVA state and multiplicity to bind.
        // Raw metadata plus pre-strip snapshots keep exact markers without decoding signatures.
        private int OmittedCtorBits(ClassInfo cls)
        {
            _listedCtors.Remove(cls, out var listed);
            _listedDefaultCtorCounts.Remove(cls, out var listedCounts);
            // An intrinsic-shaped type's rows describe its constructors; once its table is
            // trimmed, these bits must, as for any other type.
            if (cls.Handle.IsNil || cls.IsInterface || cls.IsEnum
                || _e.IsIntrinsicShaped(cls) && _c.KeepsConstructorRows(cls))
                return 0;
            var reader = cls.Module.Reader;
            var lastBare = LoaderSelectedBareDefaultCtor(cls);
            int bits = 0;
            int publicTotal = 0;
            int nonPublicTotal = 0;
            foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetMethods())
            {
                var ctor = new RawConstructor(reader, handle);
                if (!ctor.IsZeroArgInstance(out _))
                    continue;
                if (ctor.IsPublic)
                    publicTotal++;
                else
                    nonPublicTotal++;
                if (listed?.Contains(handle) == true)
                    continue;
                bits |= TypeNameSnapshot.ZeroArgCtorBit(ctor, handle == lastBare);
            }
            if (publicTotal >= 2)
                bits |= MultiplePublicDefaultCtor;
            if (nonPublicTotal >= 2)
                bits |= MultipleNonPublicDefaultCtor;
            int snapshot = PreservationActivationBits(cls);
            bits |= snapshot & (MultiplePublicDefaultCtor | MultipleNonPublicDefaultCtor);
            if (listedCounts.BarePublic == 0)
                bits |= snapshot & (OmittedPublicDefaultCtor | BodilessPublicDefaultCtor);
            if (listedCounts.BareNonPublic == 0)
                bits |= snapshot & (OmittedNonPublicDefaultCtor | BodilessNonPublicDefaultCtor);
            if (listedCounts.ModifiedPublic == 0)
                bits |= snapshot & ModifiedPublicZeroArgCtor;
            if (listedCounts.ModifiedNonPublic == 0)
                bits |= snapshot & ModifiedNonPublicZeroArgCtor;
            return bits;
        }

        // Declared .cctor visibility, multiplicity and declaration order come from raw metadata
        // plus pre-strip preservation metadata so ILDiet removal never hides a candidate.
        private int DeclaredCctorBits(ClassInfo cls)
        {
            if (cls.Handle.IsNil)
                return 0;
            const int mask = DeclaredPublicCctor | DeclaredNonPublicCctor
                | PubCctorBeforePubCtor | PubCctorBeforeNonPubCtor
                | NonPubCctorBeforePubCtor | NonPubCctorBeforeNonPubCtor
                | MultiplePublicCctor | MultipleNonPublicCctor
                | FirstPubCtorVarArg | FirstNonPubCtorVarArg
                | NonPubCtorBeforePubCtor | InvalidCctor;
            return DeclarationBits(cls.Module, cls.Handle) & mask;
        }

        private int DeclarationBits(Module module, TypeDefinitionHandle handle) =>
            _c.TryPreservationActivationBits(module, handle, out int snapshot)
                ? snapshot
                : TypeNameSnapshot.ReadActivationDeclarations(module.Reader, handle);

        // A metadata-only instantiation copies its definition's row, and no compiled
        // initializer runs for it; an intrinsic definition's statics are the runtime's.
        private int DefinitionUnretainedCctor(Module module, TypeDefinitionHandle handle) =>
            _c.NeedsRuntimeClassConstructor && !handle.IsNil
                && (DeclarationBits(module, handle) & (DeclaredPublicCctor | DeclaredNonPublicCctor)) != 0
                && !IntrinsicDefinition(module, handle)
                ? UnretainedCctor : 0;

        private bool IntrinsicDefinition(Module module, TypeDefinitionHandle handle)
        {
            var reader = module.Reader;
            var type = reader.GetTypeDefinition(handle);
            string name = reader.GetString(type.Name), ns = reader.GetString(type.Namespace);
            int arity = name.IndexOf('`');
            string full = (ns.Length == 0 ? "" : ns + ".") + (arity < 0 ? name : name[..arity]);
            return CoreIntrinsics.IntrinsicGenericCppType(full) is not null || _c.AdoptedAsyncCpp(module, handle) is not null;
        }

        private int ConstructorBindingFlags(string name, SignatureHeader header,
            bool lastIsVector, MetadataReader reader, ParameterHandle last)
        {
            if (name != ".ctor")
                return 0;
            int flags = header.CallingConvention == SignatureCallingConvention.VarArgs ? 2 : 0;
            if (lastIsVector && !last.IsNil && _c.ReflectionContracts.IsParamArrayParameter(reader, last))
                flags |= 1;
            return flags;
        }

        private const int OmittedPublicDefaultCtor = TypeNameSnapshot.DefaultPublicCtor,
            OmittedNonPublicDefaultCtor = TypeNameSnapshot.DefaultNonPublicCtor,
            Unallocated = 0x4, AllocationUnsupported = 0x8,
            DeclaredPublicCctor = TypeNameSnapshot.DeclaredPublicCctor,
            DeclaredNonPublicCctor = TypeNameSnapshot.DeclaredNonPublicCctor,
            PubCctorBeforePubCtor = TypeNameSnapshot.PubCctorBeforePubCtor,
            BodilessPublicDefaultCtor = TypeNameSnapshot.BodilessPublicCtor,
            BodilessNonPublicDefaultCtor = TypeNameSnapshot.BodilessNonPublicCtor,
            MultiplePublicDefaultCtor = TypeNameSnapshot.MultiplePublicDefaultCtor,
            MultipleNonPublicDefaultCtor = TypeNameSnapshot.MultipleNonPublicDefaultCtor,
            MultiplePublicCctor = TypeNameSnapshot.MultiplePublicCctor,
            MultipleNonPublicCctor = TypeNameSnapshot.MultipleNonPublicCctor,
            PubCctorBeforeNonPubCtor = TypeNameSnapshot.PubCctorBeforeNonPubCtor,
            NonPubCctorBeforePubCtor = TypeNameSnapshot.NonPubCctorBeforePubCtor,
            NonPubCctorBeforeNonPubCtor = TypeNameSnapshot.NonPubCctorBeforeNonPubCtor,
            ModifiedPublicZeroArgCtor = TypeNameSnapshot.ModifiedPublicZeroArgCtor,
            ModifiedNonPublicZeroArgCtor = TypeNameSnapshot.ModifiedNonPublicZeroArgCtor,
            FirstPubCtorVarArg = TypeNameSnapshot.FirstPubCtorVarArg,
            FirstNonPubCtorVarArg = TypeNameSnapshot.FirstNonPubCtorVarArg,
            NonPubCtorBeforePubCtor = TypeNameSnapshot.NonPubCtorBeforePubCtor,
            InvalidCctor = TypeNameSnapshot.InvalidCctor,
            CtorRowsTrimmed = 0x400000, // DN2CPP_TA_CTOR_ROWS_TRIMMED
            UnretainedCctor = 0x800000, // DN2CPP_TA_UNRETAINED_CCTOR
            UnresolvedBase = 0x1000000; // DN2CPP_TA_UNRESOLVED_BASE

        // Dn2CppTypeReflection::activation: the constructors without a row, declared
        // initializer visibility, and whether reflection may make an instance of the
        // type (for a struct, a box of it; for a class, whether the image allocates it).
        private string? ExternalBaseIdentity(ClassInfo cls)
        {
            if (cls.ExternalBaseName is null || cls.BaseClass is not null)
                return null;
            var handle = cls.Module.Reader.GetTypeDefinition(cls.Handle).BaseType;
            return handle.Kind == HandleKind.TypeReference
                ? CoreIntrinsics.ExternalRuntimeBaseTypeInfoSymbol(_c.ExternalTypeRef(cls.Module, (TypeReferenceHandle)handle))
                : null;
        }

        private bool HasUnresolvedBaseOnChain(ClassInfo cls)
        {
            if (cls.IsValueType || cls.IsInterface)
                return false;
            for (ClassInfo? current = cls; current is not null; current = current.BaseClass)
                if (current.ExternalBaseName is not null && !Compilation.HasRuntimeObjectBase(current)
                    && ExternalBaseIdentity(current) is null)
                    return true;
            return false;
        }

        private int ActivationBits(ClassInfo cls)
        {
            int bits = OmittedCtorBits(cls) | DeclaredCctorBits(cls);
            if (!_c.KeepsConstructorRows(cls) && DeclaresConstructor(cls, bits))
                bits |= CtorRowsTrimmed;
            if (HasUnresolvedBaseOnChain(cls))
                bits |= AllocationUnsupported | UnresolvedBase;
            // A permanent runtime capability refusal, independent of retention/hot-update.
            if (CoreIntrinsics.IsGen2GcCallbackType(cls))
                bits |= AllocationUnsupported; // DN2CPP_TA_ALLOCATION_UNSUPPORTED

            if (!_e._hotUpdateBase
                && (cls.IsValueType ? _e.UnallocatedUserStruct(cls) : _e.UnallocatedUserClass(cls)) is not null)
                bits |= Unallocated;
            return bits;
        }

        // Without a table, only a type that declares no constructor or initializer has an
        // exact empty answer. `bits` carries the pre-strip declarations ILDiet removed.
        private static bool DeclaresConstructor(ClassInfo cls, int bits)
        {
            const int declared = OmittedPublicDefaultCtor | OmittedNonPublicDefaultCtor
                | BodilessPublicDefaultCtor | BodilessNonPublicDefaultCtor
                | ModifiedPublicZeroArgCtor | ModifiedNonPublicZeroArgCtor
                | DeclaredPublicCctor | DeclaredNonPublicCctor;
            if ((bits & declared) != 0)
                return true;
            if (cls.Handle.IsNil)
                return cls.Methods.Any(m => IsRuntimeConstructor(m) || IsRuntimeInitializer(m));
            var reader = cls.Module.Reader;
            foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetMethods())
            {
                var md = reader.GetMethodDefinition(handle);
                if ((md.Attributes & System.Reflection.MethodAttributes.RTSpecialName) != 0
                    && (reader.StringComparer.Equals(md.Name, ".ctor") || reader.StringComparer.Equals(md.Name, ".cctor")))
                    return true;
            }
            return false;
        }

        // Type.ToString's spelling.
        private string RefusalTypeName(ClassInfo cls)
        {
            if (cls.Context.TypeArgs.Length == 0)
                return Compilation.ReflectionTypeName(cls);
            return Compilation.PreservationTypeName(cls)
                + "[" + string.Join(",", cls.Context.TypeArgs.Select(a => _e.ReflectionSignatureType(a, true))) + "]";
        }

        private static string CppStringLiteral(string text)
            => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        private void FreezeClassVtableLayout()
        {
            if (_c.EmittedClassVtableLayout is not { } layout)
                return;
            var classes = _e.TopoOrder().Concat(_e._referencedIntrinsicTis).Distinct().ToList();
            foreach (var cls in classes)
            {
                if (cls.IsInterface || cls.IsValueType || cls.IsDelegate || !cls.MembersReady)
                    continue;
                // These native entry points retain the original ABI, even for their
                // generated subclasses. Their runtime bodies index with the old number.
                if (cls.FullName is "System.Object" or "System.Exception"
                    or "System.Reflection.MemberInfo" or "System.Reflection.CustomAttributeData")
                    layout.KeepLayout(cls);
                if (_c.KeepsReflectionMetadata(cls))
                {
                    if (_e.IsOpaque(cls) || CoreIntrinsics.RuntimeOwnsTypeInfo(cls))
                    {
                        foreach (var method in cls.Methods)
                            layout.Keep(method);
                    }
                    else
                    {
                        var accessors = ReflectionAccessorHandles(cls);
                        foreach (var method in cls.Methods)
                            if (method.VtableSlot >= 0 && _e.KeepsReflectionMethodRow(cls, method, accessors))
                                layout.Keep(method);
                    }
                }
                else if (_c.NeedsReflectionDelegateBind && !cls.IsAbstract && !_e.IsOpaque(cls))
                {
                    // The class-slot values in delegate/interface bridge rows are
                    // observable even when their class's ordinary member table is not.
                    for (var b = cls; b is not null; b = b.BaseClass)
                        if (b.Interfaces.Any(_c.KeepsReflectionMetadata))
                        {
                            layout.KeepLayout(cls);
                            break;
                        }
                }
            }
            foreach (var method in _c.UsedVirtualDeclarations)
                layout.Keep(method);
            foreach (var method in _c.Reachable)
                layout.Keep(method);
            foreach (var method in _c.GetDelegateIdentityDeclarations())
                layout.Keep(method);
            if (_c.TaskSchedulerQueue is { } queue)
            {
                layout.Keep(queue.Queue);
                layout.Keep(queue.Dequeue);
                layout.Keep(queue.Inline);
            }
            layout.Freeze(_c, classes);
        }

        // The virtual dispatch table and its diagnostic identities share a block;
        // other translation units refer only to the exported diagnostic rows.
        private string RenderVtable(ClassInfo cls)
        {
            if (cls.IsValueType || cls.IsEnum || cls.IsInterface || cls.IsDelegate || _e.IsOpaque(cls)
                || _e.SkipsCanonicalMetadata(cls))
                return "nullptr";
            // A slot with no reached body is a slot nothing dispatches, but it holds a TRAP
            // rather than a null pointer: reaching one means the reachability model was
            // wrong about the slot and has to say which type and method it was wrong about,
            // where a null slot is a call through address 0 naming nothing. A trap must
            // also carry the slot's exact C++ signature or wasm's call_indirect type check
            // kills it anonymously before it can report (SlotTrapThunk). The thunk recovers
            // the name at run time from the receiver's method table, and one inline thunk
            // per ABI shape keeps vtable initializers internable. A struct-returning
            // virtual instead bakes its descriptor into a per-slot stub — exact even on a
            // metadata-stripped image, where the thunk's scan finds no method rows.
            var owners = cls.SlotOwners;
            var targets = new List<(int Slot, MethodInfo Method)>();
            var vtable = cls.Vtable;
            var indices = vtable.Count == 0 ? null : _c.EmittedClassVtableLayout?.TableSlots(cls);
            var entries = new List<string>();
            for (int i = 0; i < vtable.Count; i++)
            {
                int physical = indices is null ? i : indices[i];
                if (physical < 0)
                    continue;
                var m = vtable[i];
                if (m is not null && _c.Reachable.Contains(m) && !_c.ReplaysCallvirt(m))
                {
                    entries.Add($"(const void*)&{SlotEntry(m, m)}");
                    continue;
                }
                if (_c.ReflectionInvokeUsed && m is not null
                    && !_e.SkipsCanonicalMetadata(m.DeclaringClass)
                    && _e.TypeInfoSymbolDefined(m.DeclaringClass.CppTypeInfoName))
                    targets.Add((physical, m));
                // An abstract slot has a null impl but its OWNER still declares the
                // signature — the trap must carry it either way.
                var decl = m ?? (i < owners.Count ? owners[i] : null);
                if (decl is not null && !ReceiverIsFirstArg(decl.Signature.ReturnType))
                    entries.Add($"(const void*)&{SlotMissStub(cls, null, decl)}");
                else if (decl is not null && _e.SlotTrapThunk(decl, vcall: true) is { } trap)
                    entries.Add($"(const void*)&{trap}");
                else
                    entries.Add("(const void*)&dn2cpp_vcall_unimplemented");
            }
            if (entries.Count == 0)
                entries.Add("(const void*)&dn2cpp_vcall_unimplemented");
            string initializer = string.Join(", ", entries);
            // A stripped-target diagnostic keys on the table address; never pool its table.
            // HotUpdate also retains the original table per type. Other readers index slots.
            if (!_e.HotUpdateBase && targets.Count == 0)
            {
                if (_unit.Vtables.TryGetValue(initializer, out string? shared))
                    return shared;
                _unit.Vtables.Add(initializer, cls.CppVtableName);
            }
            _sb.AppendLine($"[[maybe_unused]] static const void* {cls.CppVtableName}[] = {{ {initializer} }};");
            if (targets.Count > 0)
            {
                string symbol = $"virtualmethods_{cls.CppName}";
                _o.Header.AppendLine($"extern const Dn2CppVirtualMethodTarget {symbol}[];");
                _sb.AppendLine($"extern const Dn2CppVirtualMethodTarget {symbol}[] = {{");
                for (int i = 0; i < targets.Count; i++)
                {
                    var (slot, method) = targets[i];
                    _sb.AppendLine($"    {{ {cls.CppVtableName}, {slot}, {{ "
                        + $"{_e.TypeInfoRef(method.DeclaringClass, "virtual selected method owner")}, "
                        + $"{DelegateIdentityToken(method)}, {{ }}, {CppStringLiteral(method.Name)}, "
                        + $"{(_c.IsPreservableTemplateRow(method) ? 1 : 0)} }} }},");
                    _virtualMethodTargets.Add($"&{symbol}[{i}]");
                }
                _sb.AppendLine("};");
            }
            return cls.CppVtableName;
        }

        private readonly HashSet<string> _slotEntries = new(StringComparer.Ordinal);

        // What `slot` holds for the reference-type method `impl`: its body, or an entry that
        // converts a CultureInfo or NumberFormatInfo the two pass in different forms
        // (Compilation.SlotIsRaw). A body that returns the wrapper needs none, since every
        // caller of a raw slot accepts it. One entry per method serves every slot it fills and
        // keeps an inherited class slot equal to its base's.
        private string SlotEntry(MethodInfo slot, MethodInfo impl)
        {
            var body = impl.Emittable;
            static bool Headerless(TypeDesc type) => !type.IsVoid && MethodCompiler.IsNfiCppType(CppTypes.Of(type));
            var ps = impl.Signature.ParameterTypes;
            var bodyPs = body.Signature.ParameterTypes;
            bool Converts(int i) => Headerless(ps[i]) && Compilation.SlotIsRaw(slot, i) != Headerless(bodyPs[i]);
            if (impl.IsStatic || !Enumerable.Range(0, ps.Length).Any(Converts)
                && !(Headerless(body.Signature.ReturnType) && !Compilation.SlotIsRaw(slot, -1)))
                return body.CppName;
            string name = "slotentry_" + impl.CppName;
            if (!_slotEntries.Add(name))
                return name;
            var parameters = new List<string> { MethodCompiler.ReceiverCppType(body.DeclaringClass) + " o" };
            var args = new List<string> { "o" };
            for (int i = 0; i < ps.Length; i++)
            {
                parameters.Add($"{CppTypes.Of(ps[i])} a{i}");
                args.Add(SlotArg(ps[i], bodyPs[i], $"a{i}"));
            }
            var returned = body.Signature.ReturnType;
            string ret = returned.IsVoid ? "void" : Headerless(returned) ? "Dn2CppObject*" : CppTypes.Of(returned);
            string head = $"{ret} {name}({string.Join(", ", parameters)})";
            _o.Header.AppendLine($"{head};");
            // Out of line, so a stack trace names the body.
            _sb.AppendLine($"{head} {{ DN2CPP_NOINLINE_CALL return {SlotResult(returned, $"{body.CppName}({string.Join(", ", args)})")}; }}");
            return name;
        }

        // The invoker of a method's row. It passes what the receiver's slot takes, so a row run
        // on its own body, as an interpreted base call does, enters that slot's entry instead.
        private string RowThunk(MethodInfo m, bool contextArg)
        {
            string thunk = _e.EmitInvokerThunk(_sb, m, _unit.InvokerThunks, contextArg);
            var ps = m.Emittable.Signature.ParameterTypes;
            if (!Enumerable.Range(0, ps.Length).Any(i => MethodCompiler.IsNfiCppType(CppTypes.Of(ps[i])) && RowTakesWrapper(m, i)))
                return thunk;
            string name = "slotinv_" + m.CppName;
            if (_unit.InvokerThunks.Add(name))
                _sb.AppendLine($"static Dn2CppObject* {name}(void* fn, Dn2CppObject* self, Dn2CppObject** args, const Dn2CppTypeInfo* retType) "
                    + $"{{ return {thunk}(fn == (void*)&{m.Emittable.CppName} ? (void*)&{SlotEntry(m, m)} : fn, self, args, retType); }}");
            return name;
        }

        // The selected filler remains identifiable without its body or reflection rows.
        // Key by the actual table: a runtime type may share it, while a changed table
        // must not borrow a base table's implementation identity.
        private void EmitVirtualMethodTargets()
        {
            var sb = _o.BeginDataBlock();
            sb.AppendLine("extern const Dn2CppVirtualMethodTarget* const dn2cpp_virtual_method_targets[] = {");
            foreach (var target in _virtualMethodTargets)
                sb.AppendLine($"    {target},");
            if (_virtualMethodTargets.Count == 0)
                sb.AppendLine("    nullptr,");
            sb.AppendLine("};");
            sb.AppendLine($"extern const int32_t dn2cpp_virtual_method_target_count = {_virtualMethodTargets.Count};");
        }

        // Interface dispatch tables: one per (concrete class, interface),
        // resolved against the class itself so overrides bind correctly.
        private void RenderItfTables(ClassInfo cls)
        {
            // Reference types always get dispatch tables; a value type only when it is
            // boxed (a never-boxed one is dispatched solely via direct constrained calls).
            // An interface or abstract class gets a RELATION-ONLY table (nullptr slots; see
            // the relationOnly branch below): the `.itf`-only readers
            // (dn2cpp_type_is_assignable_from, dn2cpp_type_get_interfaces, dn2cpp_isinst,
            // dn2cpp_array_elem_assignable) need the rows, or IsAssignableFrom over two
            // interfaces silently answers False. The slot-resolving walkers skip
            // nullptr-slot rows, so a relation row on an abstract base can never shadow a
            // concrete ancestor's real slot table.
            if (cls.IsEnum || _e.SkipsCanonicalMetadata(cls) || _e.SkipsCanonicalInterfaceTypeInfo(cls))
                return;
            // An intrinsic-shaped class's members are intrinsic-dispatched, so its own table
            // could carry no slot. One whose emitted ti_ is its only type-info states its CLR
            // relations through the side table instead, where a dispatch they admit but no
            // map serves is catchable (CppEmitter.EmitRelationRows).
            if (_e.IsIntrinsicShaped(cls))
            {
                if (CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is null)
                    _e._intrinsicShellRelations.Add(cls);
                return;
            }
            // Three kinds get a relation-only table rather than none, each otherwise a
            // silent False out of IsAssignableFrom / an empty GetInterfaces():
            //
            // - a NEVER-BOXED value type: no instance to dispatch on, so the slots would
            //   resolve nothing — and the slot half is where the cost lives, since a value
            //   type's rows need one unboxing THUNK per interface method (code, not data).
            // - an OPAQUE shell, reached by a type token alone: nothing allocates it, so
            //   nothing dispatches through it, and its rows stay filtered by the emit set
            //   below so the table drags in nothing. That filter is why the answer can be a
            //   SUBSET of .NET's — an interface no other reachable type mentions has no
            //   type-info to point at — monotone in the right direction (every row present
            //   is a true relation), the same unsoundness the AOT reflection model carries.
            // - an ABSTRACT class or an INTERFACE. The patch loader builds the map of a type
            //   it derives from the map of the base, so an abstract class keeps its slots
            //   where a patch can derive from it.
            bool patchBase = _e.IsPatchBase(cls);
            bool relationOnly = cls.IsInterface || cls.IsAbstract && !patchBase || _e.IsOpaqueShell(cls)
                || (cls.IsValueType && !_c.IsAllocated(cls));
            var transitive = new List<ClassInfo>();
            for (var c = cls; c is not null; c = c.BaseClass)
                foreach (var itf in c.Interfaces)
                    // Intrinsic interface handles can be declared outside the layout
                    // set. Their relations survive even when no slot body is reached.
                    // A canonical interface without a type-info has no row to state.
                    if (((_e._emit.Contains(itf) && !_e.SkipsCanonicalInterfaceTypeInfo(itf))
                            || _e._referencedIntrinsicTis.Contains(itf))
                        && !transitive.Contains(itf))
                        transitive.Add(itf);
            if (transitive.Count == 0)
                return;
            _itfTables[cls] = transitive;

            // Relation-only table: rows carry the interface type-infos, slots stay nullptr —
            // implementation resolution against a type that can have no instance is
            // meaningless (an interface) or moot (an abstract class, whose every dispatch
            // resolves against the concrete receiver's own table, a superset of this one).
            // Canonical alias rows are deliberately NOT appended: they serve a shared body's
            // dispatch against a canonical handle, and a relation table serves no dispatch —
            // adding them would leak alias type-infos into the reflection-visible interface
            // list of a type nothing instantiates.
            if (relationOnly)
            {
                var relEntries = transitive.Select(itf => InterfaceRow(_e.TypeInfoRef(itf, "interface relation-only table row"),
                    "nullptr", InterfaceOverrides(cls, itf))).ToList();
                _itfRowCounts[cls] = relEntries.Count;
                InternItfEntryTable(cls, string.Join(", ", relEntries.Select(e => e.Row)), InterfaceTargetsInitializer(relEntries));
                return;
            }

            // The class's slot-table symbol per interface — a pooled itfpool_
            // array (see the intern below), shared with any earlier table in
            // the emission whose initializer is byte-identical.
            var slotSyms = new Dictionary<ClassInfo, string>();
            var targetSyms = new Dictionary<ClassInfo, string>();
            // A receiver whose member rows reflection trimming strips states which class slot
            // implements each slot of a kept interface, which is what reflection-bound
            // delegates over it compare (Dn2CppItfImplSlots); a stripped interface has no
            // rows to bind.
            bool recordImplSlots = _c.NeedsReflectionDelegateBind && !_c.KeepsReflectionMetadata(cls);
            bool recordRenamed = RecordsRenamedSlotBodies;
            foreach (var itf in transitive)
            {
                // A non-intrinsic interface outside the layout set has a type-info only
                // because it joined after the emit closure (ReferencedIntrinsicTypeInfos).
                // No compiled dispatch probes it and no struct exists for a slot thunk to
                // name, so its row states the relation alone.
                if (!_e._emit.Contains(itf) && itf.IntrinsicCppName is null)
                {
                    slotSyms[itf] = "nullptr";
                    continue;
                }
                var slots = new List<string>();
                var targets = new List<string>();
                var ims = itf.Methods.ToList();
                int[]? implSlots = recordImplSlots && _c.KeepsReflectionMetadata(itf)
                    ? Enumerable.Repeat(-1, ims.Count).ToArray()
                    : null;
                for (int i = 0; i < ims.Count; i++)
                {
                    var im = ims[i];
                    // Null when the class has no implementation for the interface method —
                    // e.g. a boxed primitive's corlib ClassInfo gets a full interface table
                    // but IntPtr has no concrete IBinaryInteger.DivRem.
                    var impl = _c.ResolveItfImplOrNull(cls, im, out bool ambiguous);
                    var selected = ambiguous ? null : impl;
                    string classSlot = "";
                    if (patchBase)
                    {
                        // What a patch overrides the implementation through.
                        var mapped = im.IsVirtual ? _c.ItfClassMethodOrNull(cls, im) : null;
                        selected ??= mapped;
                        classSlot = $", {(mapped is null ? -1 : Compilation.ClassSlotOf(mapped))}";
                    }
                    targets.Add(InterfaceTarget(selected, classSlot));
                    if (recordRenamed && !ambiguous && impl is { IsStatic: false } && !impl.DeclaringClass.IsInterface
                        && im.IsVirtual && im.Signature.GenericParameterCount == 0
                        && RenamesSlot(impl.Name, im.Name) && _c.Reachable.Contains(impl))
                        _e._renamedSlotRows.Add((cls, itf, System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(im.Handle), impl));
                    if (implSlots is not null && !ambiguous && impl is { VtableSlot: >= 0 }
                        && impl.VtableSlot < cls.Vtable.Count && cls.Vtable[impl.VtableSlot] == impl)
                        implSlots[i] = _c.EmittedClassSlot(cls, impl.VtableSlot);
                    if (ambiguous)
                    {
                        slots.Add($"(const void*)&{AmbiguousSlotStub(cls, itf, im)}");
                        continue;
                    }
                    // A slot with no resolvable impl, or whose impl is unreachable, is never
                    // dispatched through — degrade it to a TRAP, not a null pointer.
                    // "Never dispatched" is a claim about the reachability closure, and when
                    // that claim is wrong (the runtime resolves a variance-satisfied row the
                    // closure never filled) a null slot is a call through 0x0: a SIGSEGV
                    // naming nothing.
                    //
                    // Which trap depends on the slot's RETURN SHAPE. A slot is entered
                    // through a pointer cast to the dispatch site's signature, whose first
                    // parameter is the receiver, so the shared trap can read the receiver's
                    // type name out of argument 0 — unless the return type is a struct
                    // returned INDIRECTLY, where the ABI spends that register on the hidden
                    // result pointer and argument 0 is a raw buffer. Real slots return such
                    // structs (IEnumerator<KeyValuePair<K,V>>.Current, ValueTuple, Decimal,
                    // Nullable<T>), so anything not void, scalar or pointer takes the
                    // anonymous trap: it loses the name, never the abort. Both traps are ONE
                    // shared symbol, so nothing is emitted per class and the pooled slot
                    // tables intern unchanged.
                    if (impl is null || !_c.Reachable.Contains(impl))
                    {
                        // Receiver-readable slot: a per-signature thunk (SlotTrapThunk)
                        // enters the shared receiver-reading trap through the slot's own
                        // C++ signature — wasm's call_indirect rejects a mismatched one
                        // before it can report. Struct-returning slot: bake the (class,
                        // interface, method) descriptor into a per-slot stub instead —
                        // exact even where the receiver's metadata is stripped.
                        slots.Add("(const void*)&" + MissingInterfaceSlot(cls, itf, im));
                        continue;
                    }
                    // A reference-type impl receives the object pointer directly.
                    // A value-type body needs the unboxed payload; an interface
                    // default body still receives the box. The slot thunk chooses
                    // the receiver representation for the selected body.
                    if (!cls.IsValueType)
                    {
                        slots.Add("(const void*)&" + SlotEntry(im, impl));
                        continue;
                    }
                    string thunk = $"ubthunk_{cls.CppName}_{itf.CppName}_{i}";
                    EmitUnboxingThunk(_sb, thunk, cls, im, impl, BoxedEntryGuard(impl));
                    slots.Add($"(const void*)&{thunk}");
                }
                // A zero-length array is a GNU/clang extension MSVC rejects (C2466);
                // this happens for a marker interface with no methods of its own
                // (e.g. IUnsignedNumber<T>, or a user interface like IAnimal). The
                // table is never indexed in that case (there is no method to dispatch
                // through it), so a single dummy nullptr element is a behavior-neutral
                // portable stand-in.
                string slotsInit = slots.Count > 0
                    ? string.Join(", ", slots)
                    : "nullptr /* unused: 0-method interface */";
                // Intern byte-identical slot tables across the whole emission
                // (first definition wins; see the pool-map declarations above).
                // The array's element type is const but the array itself is not,
                // so the plain namespace-scope definition already has external
                // linkage — no `extern` keyword (clang's -Wextern-initializer
                // fires on an extern non-const definition). A value-type table
                // embeds this class's unboxing-thunk symbols, so it is unique by
                // construction and simply claims a pool entry of its own.
                if (_itfPools.TryGetValue(slotsInit, out var pooled))
                {
                    slotSyms[itf] = pooled;
                }
                else
                {
                    string tn = $"itfpool_{_itfPoolSeq++}";
                    _sb.AppendLine($"const void* {tn}[] = {{ {slotsInit} }};");
                    _o.Header.AppendLine($"extern const void* {tn}[];");
                    _itfPools[slotsInit] = tn;
                    slotSyms[itf] = tn;
                }
                if ((patchBase || _c.ReflectionInvokeUsed || _c.ReadsDelegateMethod || _c.NeedsReflectionDelegateBind)
                    && targets.Count > 0)
                {
                    string targetSymbol = $"itfmethods_{cls.CppName}_{itf.CppName}";
                    _sb.AppendLine($"static const Dn2CppInterfaceMethodTarget {targetSymbol}[] = {{ {string.Join(", ", targets)} }};");
                    targetSyms[itf] = targetSymbol;
                }
                // A missing row already reads as no class slot.
                if (implSlots is not null && implSlots.Any(slot => slot >= 0))
                    _e._itfImplSlotRows.Add((cls, itf, implSlots));
            }
            var entries = transitive.Select(itf => InterfaceRow(_e.TypeInfoRef(itf, "interface-dispatch table row"),
                slotSyms[itf], targetSyms.GetValueOrDefault(itf, "nullptr"))).ToList();
            // Canonical alias rows: for each implemented closed generic
            // interface whose canonical form differs, add a row carrying the
            // canonical interface's type-info over the SAME slot table, so a
            // shared body's dn2cpp_resolve_interface against the canonical
            // handle (e.g. ti_IEqualityComparer_$CnInt32) dispatches on this
            // receiver — including a user comparer implementing
            // IEqualityComparer<SomeEnum>. Only a canonical form with a type-info
            // gets a row: no other handle exists for a probe to carry. First row wins
            // when two real interfaces collapse onto one canonical form
            // (deterministic; such a dispatch is inherently ambiguous and the
            // colliding class is vtable-shape-dropped from sharing anyway).
            if (_c.SharedGenericsEnabled)
            {
                var aliased = new HashSet<ClassInfo>(transitive);
                foreach (var itf in transitive)
                    if (_c.CanonicalInterfaceOf(itf) is { } citf && _e.HasCanonicalAliasRows(citf) && aliased.Add(citf))
                        entries.Add(InterfaceRow(_e.TypeInfoRef(citf, "interface-dispatch table (canonical alias row)"),
                            slotSyms[itf], targetSyms.GetValueOrDefault(itf, "nullptr")));
            }
            _itfRowCounts[cls] = entries.Count;
            InternItfEntryTable(cls, string.Join(", ", entries.Select(e => e.Row)), InterfaceTargetsInitializer(entries));
        }

        private string MissingInterfaceSlot(ClassInfo cls, ClassInfo itf, MethodInfo im)
        {
            try
            {
                return ReceiverIsFirstArg(im.Signature.ReturnType)
                    ? _e.SlotTrapThunk(im, vcall: false) ?? "dn2cpp_itf_slot_missing" : SlotMissStub(cls, itf, im);
            }
            // No call site can name a type outside the load set.
            catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
            {
                return "dn2cpp_itf_slot_missing";
            }
        }

        private string InterfaceTarget(MethodInfo? selected, string classSlot = "") =>
            selected is not null
                && !_e.SkipsCanonicalMetadata(selected.DeclaringClass)
                && _e.TypeInfoSymbolDefined(selected.DeclaringClass.CppTypeInfoName)
                ? $"{{ {_e.TypeInfoRef(selected.DeclaringClass, "interface selected method owner")}, {DelegateIdentityToken(selected)}, {{ }}, "
                    + $"{CppStringLiteral(selected.Name)}, {(_c.IsPreservableTemplateRow(selected) ? 1 : 0)}{classSlot} }}"
                : classSlot.Length > 0 ? $"{{ nullptr, 0, {{ }}, nullptr, 0{classSlot} }}" : "{ nullptr, 0 }";

        // The members of an interface that another one overrides, for a type created at run
        // time to choose from.
        private string InterfaceOverrides(ClassInfo cls, ClassInfo itf)
        {
            if (!cls.IsInterface || !_e.IsPatchAncestor(cls) || cls.ExplicitInterfaceImpls.Count == 0)
                return "nullptr";
            var bodies = itf.Methods.ToList().ConvertAll(im =>
                im.IsStatic ? null : Compilation.ExplicitInterfaceImplOrNull(cls, im));
            if (bodies.All(body => body is null))
                return "nullptr";
            string symbol = $"itfmethods_{cls.CppName}_{itf.CppName}";
            _sb.AppendLine($"static const Dn2CppInterfaceMethodTarget {symbol}[] = {{ "
                + string.Join(", ", bodies.Select(body => InterfaceTarget(body))) + " };");
            return symbol;
        }

        // Intern byte-identical interface-entry tables across the whole
        // emission, same first-definition-wins rule as the slot-table pool above.
        private void InternItfEntryTable(ClassInfo cls, string itfsInit, string? targets = null)
        {
            string key = targets is null ? itfsInit : itfsInit + "\n" + targets;
            if (!_itfsPools.TryGetValue(key, out var pooledTab))
            {
                pooledTab = _e.EmitInterfaceTable(_sb, $"itfspool_{_itfsPoolSeq++}", itfsInit,
                    _itfRowCounts[cls], targets, external: true);
                _itfsPools[key] = pooledTab;
            }
            _itfTabSyms[cls] = pooledTab;
        }

        // Enum reflection field table, matching real .NET: one public instance `value__`
        // row (typed at the underlying primitive) plus one public static literal row per
        // member (typed at the enum itself), in metadata declaration order. Reuses the
        // fldtab_ machinery — a literal row has no storage to thunk-read, so it carries its
        // constant in the trailing literalValue member and the runtime getter boxes it;
        // value__ gets a real getter thunk boxing the receiver's payload at the underlying
        // type. Rows are read straight off the metadata (no ClassInfo.Fields/FieldInfo.Type
        // decode), so aliases keep their own field rows.
        //
        // reflection trimming keeps these rows for every enum emitted: they are an enum's
        // whole member surface, and an enum first noted by a reflected member row is noted
        // after the keep set is final, where stripping would answer an empty GetFields.
        private (string Expr, int Count) RenderEnumFieldTable(ClassInfo en)
        {
            if (en.Handle.IsNil)
                return ("nullptr", 0);
            var rows = new List<MetadataRow>();
            try
            {
                var reader = en.Module.Reader;
                var td = reader.GetTypeDefinition(en.Handle);
                string underlyingTi = EnumStorageTypeInfo(en.EnumUnderlying);
                bool userFldCls = _c.KeepsTypeAttributeMetadata(en);
                foreach (var fdh in td.GetFields())
                {
                    var fd = reader.GetFieldDefinition(fdh);
                    string fname = reader.GetString(fd.Name);
                    bool literal = (fd.Attributes & System.Reflection.FieldAttributes.Literal) != 0;
                    bool isStatic = (fd.Attributes & System.Reflection.FieldAttributes.Static) != 0;
                    var access = fd.Attributes & System.Reflection.FieldAttributes.FieldAccessMask;
                    int attrs = MetadataFieldAttrs((int)fd.Attributes);
                    // Field rows retain the full constant bits. The runtime
                    // applies the enum's model width when boxing.
                    long lv = 0;
                    string get = "nullptr";
                    string set = "nullptr";
                    string ftInfo;
                    if (literal)
                    {
                        ftInfo = _e.TypeInfoRef(en, "enum literal field row's field type");
                        var ch = fd.GetDefaultValue();
                        if (!ch.IsNil)
                        {
                            var constant = reader.GetConstant(ch);
                            lv = ReadConstantBits(constant.TypeCode, reader.GetBlobReader(constant.Value));
                        }
                    }
                    else if (!isStatic)
                    {
                        // value__: box the receiver's payload as the underlying
                        // primitive (a boxed Tier answers a boxed Byte, like .NET).
                        // The payload is stored at the enum's MODEL width (int32,
                        // int64 for 64-bit underlyings — CppTypes.Of), read at that
                        // width and narrowed to the underlying type for the box.
                        ftInfo = underlyingTi;
                        string readT = en.EnumUnderlying is PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
                            ? "int64_t" : "int32_t";
                        string underT = CppTypes.Of(TypeDesc.MakePrimitive(en.EnumUnderlying));
                        string gname = $"fldget_{en.CppName}_{fname}";
                        _sb.AppendLine($"static Dn2CppObject* {gname}(Dn2CppObject* o) {{ "
                            + $"{underT} v = ({underT})*({readT}*)((Dn2CppObject*)o + 1); "
                            + $"return dn2cpp_box({ftInfo}, &v, sizeof({underT})); }}");
                        get = $"&{gname}";
                        // SetValue stores into the boxed receiver; the dispatcher has
                        // already converted the value to a box of the underlying type.
                        string sname = $"fldset_{en.CppName}_{fname}";
                        _sb.AppendLine($"static void {sname}(Dn2CppObject* o, Dn2CppObject* val) {{ "
                            + $"*({readT}*)((Dn2CppObject*)o + 1) = ({readT})*({underT}*)((char*)val + sizeof(Dn2CppObject)); }}");
                        set = $"&{sname}";
                    }
                    else
                    {
                        // A non-literal static field on an enum type does not occur
                        // in C#; report the row (typed at the underlying) with null
                        // thunks rather than invent storage for it.
                        ftInfo = underlyingTi;
                    }
                    (string Expr, int Count) ca = ("nullptr", 0);
                    if (userFldCls)
                        ca = _e.BuildAttrTable(_sb, $"{en.CppName}_fld{rows.Count}", en.Module,
                            fd.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(fd.Attributes));
                    int fldToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(fdh);
                    rows.Add(new MetadataRow(new[] {
                        MetadataValue.Text(fname), MetadataValue.Ref(_e.TypeInfoRef(en, "enum field row's declaring type")), MetadataValue.Ref(ftInfo),
                        MetadataValue.ExplicitSigned(attrs), MetadataValue.Ref(get), MetadataValue.Ref(set),
                        MetadataValue.Ref(ca.Expr), MetadataValue.Signed(ca.Count), MetadataValue.Signed((int)fd.Attributes), MetadataValue.Signed(fldToken),
                        MetadataValue.Signed(lv),
                    }));
                }
            }
            catch (System.Exception e) when (!Compilation.IsMustEscape(e))
            {
                // An enum without decodable field metadata reports no fields.
                return ("nullptr", 0);
            }
            if (rows.Count == 0)
                return ("nullptr", 0);
            _e.EmitMetadataTable(_sb, "Dn2CppFieldInfo", $"fldtab_{en.CppName}", rows);
            return ($"fldtab_{en.CppName}", rows.Count);
        }

        // A constant's bits: integers sign- or zero-extended, a float's or double's IEEE
        // bits, so NaN payloads and -0 survive.
        private static long ReadConstantBits(ConstantTypeCode code, BlobReader blob) => code switch
        {
            ConstantTypeCode.Boolean => blob.ReadBoolean() ? 1 : 0,
            ConstantTypeCode.Char => blob.ReadChar(),
            ConstantTypeCode.Single => blob.ReadInt32(),
            ConstantTypeCode.Double => blob.ReadInt64(),
            _ => MethodCompiler.ReadIntegerConstant(code, blob),
        };

        private static PrimitiveTypeCode? ConstantPrimitive(ConstantTypeCode code) => code switch
        {
            ConstantTypeCode.Boolean => PrimitiveTypeCode.Boolean,
            ConstantTypeCode.Char => PrimitiveTypeCode.Char,
            ConstantTypeCode.SByte => PrimitiveTypeCode.SByte,
            ConstantTypeCode.Byte => PrimitiveTypeCode.Byte,
            ConstantTypeCode.Int16 => PrimitiveTypeCode.Int16,
            ConstantTypeCode.UInt16 => PrimitiveTypeCode.UInt16,
            ConstantTypeCode.Int32 => PrimitiveTypeCode.Int32,
            ConstantTypeCode.UInt32 => PrimitiveTypeCode.UInt32,
            ConstantTypeCode.Int64 => PrimitiveTypeCode.Int64,
            ConstantTypeCode.UInt64 => PrimitiveTypeCode.UInt64,
            ConstantTypeCode.Single => PrimitiveTypeCode.Single,
            ConstantTypeCode.Double => PrimitiveTypeCode.Double,
            _ => null,
        };

        // A literal row answers GetValue from its constant. A constant encoded at the
        // field's own primitive or enum type rides in literalValue as bits the runtime
        // boxes at the field type, and a null constant leaves the row empty. A string,
        // or a constant encoded at another type (C# stores an nint constant as an int),
        // boxes in a getter thunk instead.
        private (string Get, long Bits) RenderLiteral(ClassInfo cls, FieldInfo f,
            FieldDefinitionHandle handle, string fieldTypeInfo)
            => RenderLiteral(cls.Module, f.Type, $"fldget_{cls.CppName}_{f.CppName}", handle, fieldTypeInfo);

        private (string Get, long Bits) RenderLiteral(Module module, TypeDesc type, string name,
            FieldDefinitionHandle handle, string fieldTypeInfo)
        {
            var reader = module.Reader;
            var constantHandle = reader.GetFieldDefinition(handle).GetDefaultValue();
            if (constantHandle.IsNil)
                return ("nullptr", 0);
            var constant = reader.GetConstant(constantHandle);
            var blob = reader.GetBlobReader(constant.Value);
            string body;
            if (constant.TypeCode == ConstantTypeCode.String)
            {
                body = $"return (Dn2CppObject*){_e._literals.GetOrAdd(blob.ReadUTF16(blob.Length))};";
            }
            else if (ConstantPrimitive(constant.TypeCode) is { } primitive)
            {
                long bits = ReadConstantBits(constant.TypeCode, blob);
                bool enumField = type is { Kind: TypeKind.Class, Class.IsEnum: true }
                    && fieldTypeInfo != "&dn2cpp_object_type"
                    && primitive is not (PrimitiveTypeCode.Single or PrimitiveTypeCode.Double);
                if (enumField || (type.Kind == TypeKind.Primitive && type.Primitive == primitive))
                    return ("nullptr", bits);
                bool wide = primitive is PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
                    or PrimitiveTypeCode.Double;
                string value = wide
                    ? $"int64_t v = (int64_t)0x{unchecked((ulong)bits):x}ULL;"
                    : $"int32_t v = (int32_t)0x{unchecked((uint)bits):x}u;";
                string boxType = MethodCompiler.TypeInfoExprOf(TypeDesc.MakePrimitive(primitive))!;
                body = $"{value} return dn2cpp_box({boxType}, &v, sizeof(v));";
            }
            else
            {
                return ("nullptr", 0);
            }
            _sb.AppendLine($"static Dn2CppObject* {name}(Dn2CppObject*) {{ {body} }}");
            return ($"&{name}", 0);
        }

        private string RenderParameterDefault(MethodInfo method, ParameterHandle handle,
            TypeDesc type, string name)
            => RenderParameterDefault(method.Module, handle, type, name);

        private string RenderParameterDefault(Module module, ParameterHandle handle,
            TypeDesc type, string name)
        {
            var reader = module.Reader;
            var parameter = reader.GetParameter(handle);
            string? body = null;
            var constantHandle = parameter.GetDefaultValue();
            if (!constantHandle.IsNil)
            {
                var constant = reader.GetConstant(constantHandle);
                var blob = reader.GetBlobReader(constant.Value);
                if (constant.TypeCode == ConstantTypeCode.String)
                    body = $"return (Dn2CppObject*){_e._literals.GetOrAdd(blob.ReadUTF16(blob.Length))};";
                else if (constant.TypeCode == ConstantTypeCode.NullReference)
                    body = "return nullptr;";
                else if (ConstantPrimitive(constant.TypeCode) is { } primitive)
                {
                    long bits = ReadConstantBits(constant.TypeCode, blob);
                    if (type.Kind == TypeKind.ByRef)
                        type = type.Element!;
                    type = _c.NullableUnderlying(type) ?? type;
                    bool isEnum = type is { Kind: TypeKind.Class, Class.IsEnum: true };
                    string boxType = isEnum ? _e.MemberTypeInfoExpr(type, _emittedEnums)
                        : MethodCompiler.TypeInfoExprOf(TypeDesc.MakePrimitive(primitive))!;
                    bool wide = primitive is PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64 or PrimitiveTypeCode.Double;
                    string value = wide ? $"int64_t v = (int64_t)0x{unchecked((ulong)bits):x}ULL;"
                        : $"int32_t v = (int32_t)0x{unchecked((uint)bits):x}u;";
                    body = $"{value} return dn2cpp_box({boxType}, &v, sizeof(v));";
                }
            }
            else
            {
                foreach (var cah in parameter.GetCustomAttributes())
                {
                    var attribute = reader.GetCustomAttribute(cah);
                    string? attributeName = Compilation.AttributeTypeName(reader, attribute);
                    if (attributeName is not ("System.Runtime.CompilerServices.DecimalConstantAttribute"
                        or "System.Runtime.CompilerServices.DateTimeConstantAttribute"))
                        continue;
                    var blob = reader.GetBlobReader(attribute.Value);
                    if (blob.ReadUInt16() != 1)
                        throw new NotSupportedException("An optional parameter constant has an invalid attribute prolog.");
                    if (attributeName == "System.Runtime.CompilerServices.DateTimeConstantAttribute")
                    {
                        long ticks = blob.ReadInt64();
                        body = $"Dn2CppDateTime v = dn2cpp_datetime_from_ticks((int64_t)0x{unchecked((ulong)ticks):x}ULL, 0); "
                            + "return dn2cpp_box(&dn2cpp_datetime_type, &v, sizeof(v));";
                    }
                    else
                    {
                        int scale = blob.ReadByte(), sign = blob.ReadByte();
                        uint hi = blob.ReadUInt32(), mid = blob.ReadUInt32(), lo = blob.ReadUInt32();
                        body = $"Dn2CppDecimal v = dn2cpp_decimal_from_parts((int32_t)0x{lo:x}u, (int32_t)0x{mid:x}u, "
                            + $"(int32_t)0x{hi:x}u, {(sign != 0 ? 1 : 0)}, {scale}); return dn2cpp_box(&dn2cpp_decimal_type, &v, sizeof(v));";
                    }
                    break;
                }
            }
            if (body is null)
                return "nullptr";
            _sb.AppendLine($"static Dn2CppObject* {name}() {{ {body} }}");
            return "&" + name;
        }

        /// <summary>The rows <paramref name="cls"/>'s field table carries, or null for no
        /// table: every field while its member tables are kept, otherwise every field
        /// declared under a name a backend named
        /// (<see cref="Compilation.KeepsNamedStaticFieldRow"/>).</summary>
        private IReadOnlyList<FieldInfo>? ReflectedFieldRows(ClassInfo cls)
        {
            if (cls.IsEnum || cls.Fields.Count == 0 || _e.IsCanonicalWorld(cls))
                return null;
            if (_c.KeepsReflectionMetadata(cls))
                return cls.Fields;
            HashSet<string>? names = null;
            foreach (var f in cls.Fields)
                if (_c.KeepsNamedStaticFieldRow(f))
                    (names ??= new HashSet<string>(StringComparer.Ordinal)).Add(f.Name);
            if (names is null)
                return null;
            var rows = new List<FieldInfo>();
            foreach (var f in cls.Fields)
                if (names.Contains(f.Name))
                    rows.Add(f);
            return rows;
        }

        private const int FieldAddressAttribute = 0x40; // DN2CPP_FLDA_ADDRESS

        // Per-type reflection field tables: one Dn2CppFieldInfo[] per type that
        // declares fields, referenced by the type-info's fields/fieldCount below. Emitted
        // before the type-info definition so the initializer can name it. Each entry
        // carries the field's name, declaring/field type-info, and accessibility bits.
        private void RenderFieldTable(ClassInfo cls)
        {
            // Rows mirrored by NoteReflectedMemberTypes (which pre-notes the
            // array and enum field types this table names) — keep the two in step.
            if (ReflectedFieldRows(cls) is not { } fields)
                return;
            // A stripped owner's rows answer an exact-name lookup whose caller reads the
            // value, so each must read it rather than refuse.
            bool namedOnly = !_c.KeepsReflectionMetadata(cls);
            // Tokens cover every module; attribute factories also cover framework
            // types whose complete surface Low retains.
            bool opaque = !CarriesOrdinaryAttributes(cls);
            bool fieldAttributes = _c.KeepsTypeAttributeMetadata(cls);
            bool decodeAttributes = !opaque || _c.FieldNullabilityDataUsed;
            var fieldHandles = new Dictionary<string, FieldDefinitionHandle>();
            try
            {
                var reader = cls.Module.Reader;
                var td = reader.GetTypeDefinition(cls.Handle);
                foreach (var fh in td.GetFields())
                    fieldHandles[reader.GetString(reader.GetFieldDefinition(fh).Name)] = fh;
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            { /* no decodable field metadata */ }
            var rows = new List<MetadataRow>();
            foreach (var f in fields)
            {
                int attrs = MetadataFieldAttrs((int)f.Attributes);
                var fieldSignature = HasReflectionSignatureShape(f.Type) ? _e.ReflectionFieldSignature(f) : null;
                string querySignature = fieldSignature is not null
                    ? _e.EmitBindingSignature(_sb, _e.QuerySignature(fieldSignature.Binding), query: true) : "nullptr";
                string ftInfo = _e.FieldTypeInfoExpr(f.Type, _emittedEnums);
                // GetValue/SetValue accessor thunks, emitted only when the
                // field is a real member of the emitted layout: a non-literal field of
                // a normally-emitted struct. Delegates (synthetic f_target/f_method
                // layout) and intrinsic-/opaque-layout types don't carry their metadata
                // fields, so their thunks would not compile — leave those null (reflected
                // GetValue/SetValue then throws). A value-type field is boxed/unboxed via
                // its field type-info; a reference field passes the object pointer
                // through. Direct access also accepts an unboxed struct location.
                // An [InlineArray] struct lays its single field out as a C array
                // (f_name[N]), which is neither copyable nor assignable — skip its thunks.
                (string get, string set) = ("nullptr", "nullptr");
                string valueCheck = "nullptr";
                long literalBits = 0;
                bool readable = false;
                if (f.IsLiteral)
                {
                    if (fieldHandles.TryGetValue(f.Name, out var literalHandle))
                        (get, literalBits) = RenderLiteral(cls, f, literalHandle, ftInfo);
                }
                else if (!_e.IsOpaque(cls) && !cls.IsDelegate
                    && cls.IntrinsicCppName is null && cls.InlineArrayLength <= 0)
                {
                    string cppT = CppTypes.Of(f.Type);
                    bool isPointerValue = IsPointerSpelledValue(f.Type);
                    bool isRef = cppT.EndsWith("*") && !isPointerValue;
                    // The spelling the member is actually declared with: a
                    // shared struct layout carries the canonical owner's erased
                    // field types, so both accessors use that storage spelling
                    // (statics stay per-real and keep the real spelling).
                    string memberT = isRef ? CppTypes.FieldOf(f) : cppT;
                    if (!f.IsStatic && _c.SharedGenericsEnabled
                        && cls.SharedOwner is { } layoutOwner
                        && layoutOwner.Fields.FirstOrDefault(x => x.Name == f.Name) is { } ownerFld)
                        memberT = isRef ? CppTypes.FieldOf(ownerFld) : CppTypes.Of(ownerFld.Type);
                    string access = f.IsStatic
                        ? f.CppStaticAccess
                        : (cls.IsValueType
                            ? $"(({cls.CppStructName}*)((Dn2CppObject*)o + 1))->{f.CppName}"
                            : $"(({cls.CppStructName}*)o)->{f.CppName}");
                    string? directSlot = null;
                    if (_c.NeedsDirectFieldAccess && cls.IsValueType && !cls.IsByRefLike && !f.IsStatic
                        && f.Type.Kind is not (TypeKind.Pointer or TypeKind.ByRef))
                    {
                        attrs |= 0x20; // DN2CPP_FLDA_DIRECT
                        directSlot = $"dn2cpp_field_payload(o) + offsetof({cls.CppStructName}, {f.CppName})";
                        access = $"dn2cpp_field_load<decltype({cls.CppStructName}::{f.CppName})>({directSlot})";
                    }
                    string getName = $"fldget_{cls.CppName}_{f.CppName}";
                    string setName = $"fldset_{cls.CppName}_{f.CppName}";
                    var pointerSpelling = f.Type.Kind == TypeKind.Pointer
                        ? FunctionPointerSpelling(cls, fieldHandles.GetValueOrDefault(f.Name), f.Type) : null;
                    var pointerPass = f.Type.Kind == TypeKind.Pointer
                        ? _e.ReflectionPass(f.Type, _emittedEnums, pointerSpelling)
                        : (Kind: 0, Type: "nullptr");
                    bool isPointer = (pointerPass.Kind & PassPointer) != 0;
                    int pointerDepth = ((pointerPass.Kind >> PassPointerDepthShift) & 0xFF) + 1;
                    string pointee = (pointerPass.Kind & PassFunctionPointer) != 0 ? "nullptr" : pointerPass.Type;
                    // A reflected static-field access must run the declaring type's
                    // .cctor first (.NET's lazy-initialization guarantee): unlike a
                    // compiled use site, this thunk has no emitted first-use guard.
                    // An initializer whose body was not retained refuses the access
                    // instead of exposing default storage as initialized.
                    string ensure = "";
                    string? uninitialized = null;
                    if (f.IsStatic && cls.DeclaredStaticCctor is { } fldCc)
                    {
                        if (fldCc == cls.InvalidStaticCctor)
                        {
                            _c.NoteCctorEnsure(fldCc);
                            ensure = $"{fldCc.CppName}__ensure(); ";
                        }
                        else if (fldCc.Rva == 0)
                        {
                            if (!Compilation.IsFrameworkEventSourceProvider(cls))
                            {
                                _c.NoteCctorEnsure(fldCc);
                                ensure = $"{fldCc.CppName}__ensure(); ";
                            }
                        }
                        else if (_c.Reachable.Contains(fldCc) || Compilation.IsFrameworkEventSourceProvider(cls))
                        {
                            _c.NoteCctorEnsure(fldCc);
                            ensure = $"{fldCc.CppName}__ensure(); ";
                        }
                        else
                            uninitialized = CppStringLiteral($"{RefusalTypeName(cls)}::.cctor in {cls.Module.AssemblyName}: "
                                + "a static field access runs this type initializer, whose body was not retained; fix: "
                                + Compilation.ReflectionFixText(Compilation.ReflectionDiagnosticKind.Execution,
                                    cls.Module.AssemblyName, Compilation.PreservationTypeName(cls),
                                    new List<string> { ".cctor" }, "method"));
                    }
                    // A struct no box allocated would dispatch into traps once boxed.
                    var unboxed = !isRef && !isPointer ? _e.FieldBoxBlocker(cls, f) : null;
                    // The refusal names the getter so a SetValue that runs the getter only
                    // to initialize the type can tell it from any other fault.
                    string getBody = unboxed is not null
                        ? ensure + "dn2cpp_throw_invoker_missing("
                            + CppStringLiteral(UnallocatedBoxRefusal(cls, f.Name, "reading", unboxed))
                            + $", (const void*)&{getName});"
                        : ensure + (isPointer
                        ? $"return dn2cpp_invoke_box_pointer((void*)({access}), {pointee}, {pointerDepth});"
                        : isRef
                        ? $"return (Dn2CppObject*)({access});"
                        : $"{memberT} v = {access}; return dn2cpp_box({ftInfo}, &v, sizeof({memberT}));");
                    // A null value stores the default. The dispatcher converts null
                    // through the row's field type, which reads Object for a value type
                    // the image emits no type-info for.
                    string value;
                    if (isRef)
                        value = $"({memberT})val";
                    else
                    {
                        string empty = isPointerValue ? "nullptr" : $"{memberT}{{}}";
                        string payload = directSlot is not null || isPointerValue
                            ? $"dn2cpp_field_load<{memberT}>(val + 1)"
                            : $"*({memberT}*)((char*)val + sizeof(Dn2CppObject))";
                        value = $"val == nullptr ? {empty} : {payload}";
                    }
                    bool refs = f.Type.ContainsGcReferences();
                    string setBody;
                    if (directSlot is not null)
                    {
                        // The field can be narrower than its box. Convert through the
                        // actual storage type and dirty only the destination location.
                        string copy = refs ? "dn2cpp_gc_memmove_refs" : "std::memcpy";
                        setBody = $"decltype({cls.CppStructName}::{f.CppName}) v = {value}; {copy}({directSlot}, &v, sizeof(v));";
                    }
                    else
                        setBody = ensure + MethodCompiler.StoreValue(access, value, refs);
                    if (refs && directSlot is null)
                    {
                        if (f.IsStatic)
                        {
                            if (f.IsGcRootedThreadStatic)
                                setBody += $" dn2cpp_gc_write_barrier((void*)&({access}));";
                        }
                        else
                        {
                            setBody += " dn2cpp_gc_write_barrier((void*)o);";
                        }
                    }
                    // The type stays uninitialized, so this refusal names no call: a
                    // SetValue that runs the getter to initialize the type reports it.
                    if (uninitialized is not null)
                    {
                        getBody = $"dn2cpp_throw_invoker_missing({uninitialized}, nullptr);";
                        setBody = $"dn2cpp_throw_invoker_missing({uninitialized}, (const void*)&{setName});";
                    }
                    _sb.AppendLine($"static Dn2CppObject* {getName}([[maybe_unused]] Dn2CppObject* o) {{ {getBody} }}");
                    _sb.AppendLine($"static void {setName}([[maybe_unused]] Dn2CppObject* o, [[maybe_unused]] Dn2CppObject* val) {{ {setBody} }}");
                    if (isPointer)
                    {
                        string checkName = $"fldcheck_{cls.CppName}_{f.CppName}";
                        // A static initonly function pointer accepts null during value
                        // validation; the dispatcher then refuses its store.
                        string nullCheck = f.IsStatic && (f.Attributes & System.Reflection.FieldAttributes.InitOnly) != 0
                            && (pointerPass.Kind & PassFunctionPointer) != 0 ? "if (val == nullptr) return nullptr; " : "";
                        string signature = _e.EmitBindingSignature(_sb,
                            _e.QuerySignature(PointerQuerySignature(f.Type, pointerSpelling?.Binding)), query: true);
                        _sb.AppendLine($"static Dn2CppObject* {checkName}(Dn2CppObject* val) {{ {nullCheck}return dn2cpp_field_pointer_value(val, {pointerPass.Kind}, {pointerPass.Type}, {signature}); }}");
                        valueCheck = $"&{checkName}";
                    }
                    // The interpreter reaches a field through its address, a pointer field
                    // excepted, whose valueCheck member the row already uses.
                    if (_c.RuntimeIL && !isPointer && f.Type.Kind != TypeKind.Pointer)
                    {
                        // The receiver of a value type's field is the address of the value.
                        string place = f.IsStatic ? f.CppStaticAccess : $"(({cls.CppStructName}*)o)->{f.CppName}";
                        string addressName = $"fldaddr_{cls.CppName}_{f.CppName}";
                        string addressBody = uninitialized is not null
                            ? $"dn2cpp_throw_invoker_missing({uninitialized}, nullptr);"
                            : $"{ensure}return (Dn2CppObject*)(void*)&({place});";
                        _sb.AppendLine($"static Dn2CppObject* {addressName}([[maybe_unused]] Dn2CppObject* o) {{ {addressBody} }}");
                        valueCheck = $"&{addressName}";
                        attrs |= FieldAddressAttribute;
                    }
                    (get, set) = ($"&{getName}", $"&{setName}");
                    readable = unboxed is null && uninitialized is null;
                }
                if (namedOnly && !f.IsLiteral && !readable)
                    throw new InvalidOperationException(
                        $"{cls.FullName}.{f.Name}: a backend named this field for an exact-name lookup, but the image cannot read its value");
                (string Expr, int Count) ca = ("nullptr", 0);
                int fldToken = 0;
                if (fieldHandles.TryGetValue(f.Name, out var fdh))
                {
                    var pseudo = Compilation.PseudoAttributesOf(f.Attributes) & _c.DemandedPseudoAttributes;
                    if (fieldAttributes && (decodeAttributes || pseudo != Compilation.PseudoAttributes.None))
                        ca = _e.BuildAttrTable(_sb, $"{cls.CppName}_fld{rows.Count}", cls.Module,
                            decodeAttributes ? cls.Module.Reader.GetFieldDefinition(fdh).GetCustomAttributes() : null,
                            opaque ? Compilation.AttributeRows.FieldNullability : Compilation.AttributeRows.All, pseudo);
                    fldToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(fdh);
                }
                rows.Add(new MetadataRow(new[] {
                    MetadataValue.Text(f.Name), MetadataValue.Ref(_e.TypeInfoRef(cls, "field row's declaring type")), MetadataValue.Ref(ftInfo),
                    MetadataValue.ExplicitSigned(attrs), MetadataValue.Ref(get), MetadataValue.Ref(set), MetadataValue.Ref(ca.Expr), MetadataValue.Signed(ca.Count),
                    MetadataValue.Signed((int)f.Attributes), MetadataValue.Signed(fldToken), MetadataValue.Signed(literalBits),
                    MetadataValue.Ref(valueCheck), MetadataValue.Ref(querySignature),
                }));
            }
            _e.EmitMetadataTable(_sb, "Dn2CppFieldInfo", $"fldtab_{cls.CppName}", rows);
            _fieldTabs[cls] = ($"fldtab_{cls.CppName}", rows.Count);
        }

        private enum MemberTableRole { Methods, Constructors, Delegate, Auxiliary }

        private readonly struct MemberTable
        {
            internal readonly MemberTableRole Role;
            internal readonly string Prefix;

            private MemberTable(MemberTableRole role, string prefix)
            {
                Role = role;
                Prefix = prefix;
            }

            internal static MemberTable Methods => new(MemberTableRole.Methods, "methtab");
            internal static MemberTable Constructors => new(MemberTableRole.Constructors, "ctortab");
            internal static MemberTable Delegate => new(MemberTableRole.Delegate, "delegatetab");
            internal static MemberTable Auxiliary(string prefix) => new(MemberTableRole.Auxiliary, prefix);
        }

        // nativeImplementation selects callable targets. The owner's metadata block
        // independently selects packed or native row storage.
        private (string Expr, int Count)? BuildMemberTable(ClassInfo cls, List<MethodInfo> members,
            MemberTable table, bool nativeImplementation = false)
        {
            if (members.Count == 0)
                return null;
            string tab = $"{table.Prefix}_{cls.CppName}";
            var rows = new List<MetadataRow>();
            bool appCls = cls.Module == _c.AppModule && !_e.IsOpaque(cls);
            // Attribute retention is independent of whether a member has an invoker.
            bool attrCls = _c.KeepsTypeAttributeMetadata(cls) && CarriesOrdinaryAttributes(cls);
            // Delegate identities survive ordinary row trimming.
            bool trim = !nativeImplementation && table.Role != MemberTableRole.Delegate && !appCls;
            List<(int Index, string Entry)>? adapters = null;
            var propertyAccessors = ReflectionAccessorHandles(cls);
            var lastBareCtor = table.Role == MemberTableRole.Constructors ? LoaderSelectedBareDefaultCtor(cls) : default;
            foreach (var m in members)
            {
                int genericCount = m.Handle.IsNil ? 0
                    : m.Module.Reader.GetMethodDefinition(m.Handle).GetGenericParameters().Count;
                bool definitionOnly = genericCount > 0 && m.Context.MethodArgs.Length == 0;
                bool symbolic = definitionOnly || _e.NamesUnrepresentableTemplateType(cls, m);
                if (trim && _e.CanTrimMethodRow(m, propertyAccessors))
                    continue;
                _memberAddr[m] = rows.Count.ToString();
                if (table.Role == MemberTableRole.Methods && !m.Handle.IsNil && CoreIntrinsics.IsObjectMemberRowName(m.Name))
                {
                    if (!_objectMemberRows.TryGetValue(cls, out var named))
                        _objectMemberRows[cls] = named = new HashSet<MethodDefinitionHandle>();
                    named.Add(m.Handle);
                }
                int attrs = MetadataMemberAttrs((int)m.Attributes)
                    | (((int)m.Attributes & 0x800) != 0 ? 0x20 : 0)
                    | (genericCount > 0 ? 0x40 : 0);
                // Method + parameter custom attributes: the MethodDefinition's own
                // attributes, and each Parameter's, for an app-module non-opaque class.
                // Parameter handles are collected for every module: the raw
                // ParameterAttributes word (IsOptional/HasDefault) is emitted on BCL
                // rows too, unlike the attribute factories.
                (string Expr, int Count) mca = ("nullptr", 0);
                (string Expr, int Count) rca = ("nullptr", 0);
                var paramHandles = new Dictionary<int, ParameterHandle>();
                try
                {
                    var rdr = m.Module.Reader;
                    var md = rdr.GetMethodDefinition(m.Handle);
                    if (attrCls)
                        mca = _e.BuildAttrTable(_sb, $"{tab}_{rows.Count}", m.Module, md.GetCustomAttributes());
                    foreach (var pph in md.GetParameters())
                    {
                        var par = rdr.GetParameter(pph);
                        if (par.SequenceNumber >= 1)
                            paramHandles[par.SequenceNumber - 1] = pph;
                        else if (attrCls)
                            rca = _e.BuildAttrTable(_sb, $"{tab}_{rows.Count}_return", m.Module,
                                par.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(par.Attributes));
                    }
                }
                catch (Exception e) when (!Compilation.IsMustEscape(e))
                { /* no decodable method metadata */ }
                var ps = m.Signature.ParameterTypes;
                if (!m.Handle.IsNil && IsRuntimeConstructor(m) && ps.Length == 0 && m.Handle != lastBareCtor)
                    attrs |= 0x8;
                if (!symbolic)
                    _e.NoteBindingTypeArguments(cls, m, m.Signature.ReturnType, ps);
                var names = ParamNames(m, ps.Length);
                var genericDefinition = _e.ReflectionGenericMethodDefinitionKeys(m);
                var modifierSig = CustomModifiers(m);
                bool modifiersKnown = modifierSig is not null
                    && modifierSig.ParameterTypes.Length == ps.Length;
                string paramsExpr = "nullptr";
                if (ps.Length > 0)
                {
                    var prows = new List<MetadataRow>();
                    for (int i = 0; i < ps.Length; i++)
                    {
                        string ptInfo = symbolic && (Compilation.ContainsGenericVar(ps[i]) || Compilation.ContainsCanonPlaceholder(ps[i]))
                            ? "&dn2cpp_object_type" : _e.ReflectionAbiTypeInfoExpr(ps[i], _emittedEnums);

                        (string Expr, int Count) pca = ("nullptr", 0);
                        int pAttrs = 0;
                        string defaultValue = "nullptr";
                        if (paramHandles.TryGetValue(i, out var pph))
                        {
                            var parameter = m.Module.Reader.GetParameter(pph);
                            if (attrCls)
                                pca = _e.BuildAttrTable(_sb, $"{tab}_{rows.Count}_p{i}", m.Module,
                                    parameter.GetCustomAttributes(), pseudo: Compilation.PseudoAttributesOf(parameter.Attributes));
                            pAttrs = (int)parameter.Attributes;
                            defaultValue = RenderParameterDefault(m, pph, ps[i],
                                $"{tab}_{rows.Count}_p{i}_default");
                        }
                        (string Expr, int Count) req = ("nullptr", 0);
                        (string Expr, int Count) opt = ("nullptr", 0);
                        if (modifiersKnown)
                        {
                            req = RenderCustomModifiers(modifierSig!.ParameterTypes[i].Required);
                            opt = RenderCustomModifiers(modifierSig.ParameterTypes[i].Optional);
                        }
                        var pass = symbolic ? (Kind: 0, Type: "nullptr")
                            : _e.ReflectionPass(ps[i], _emittedEnums, FunctionPointerSpelling(m, i, ps[i]));

                        prows.Add(ParameterRow(
                            paramType: ptInfo, name: names[i] is { Length: > 0 } parameterName ? parameterName : null,
                            customAttrs: pca, ilAttrs: pAttrs,
                            requiredModifiers: req, optionalModifiers: opt, modifiersKnown: modifiersKnown,
                            genericDefinitionKey: genericDefinition is { } pk ? pk.ParameterKeys[i] : null,
                            pass: pass, defaultValue: defaultValue,
                            bindingPointeeType: symbolic ? null : _e.ReflectionBindingPointee(ps[i], _emittedEnums),
                            reflectionSignature: _e.EmitReflectionSignature(_sb, m, i,
                                keepUnavailableName: !symbolic && ptInfo == UnresolvedReflectionType)));
                    }
                    // Intern byte-identical parameter tables across the whole
                    // emission (first definition wins; explicit `extern` because
                    // a namespace-scope const array defaults to internal
                    // linkage). Rows that reference a per-member attr table
                    // embed that unique symbol in the initializer text, so they
                    // never collide and simply get a pool entry of their own.
                    string init = _e.MetadataTableKey(prows);
                    if (_parmPools.TryGetValue(init, out var pooled))
                    {
                        paramsExpr = pooled;
                    }
                    else
                    {
                        string ptName = $"parmpool_{_parmPoolSeq++}";
                        _e.EmitMetadataTable(_sb, "Dn2CppParamInfo", ptName, prows, true);
                        _parmPools[init] = ptName;
                        paramsExpr = ptName;
                    }
                }
                // fnPtr + invoker: the emitted member's function pointer for Invoke
                // and its signature-deduplicated invoker thunk; both null when
                // the body was not reached/emitted (same guard as the ToString slot).
                // A skipped method with a synthesized engine-call body (hot-update
                // base) counts as emitted: the wrapper carries the method's normal
                // name and signature, so the standard wiring applies.
                string fnPtr = "nullptr";
                string invoker = "nullptr";
                bool bodyRow = false;
                // A delegate's Invoke is supplied by the runtime: once MethodInfo.Invoke or
                // Delegate.DynamicInvoke is in use, its row runs the type's multicast
                // invoker (dginvoke_*), which takes the delegate as an instance body takes
                // its receiver.
                bool delegateInvoke = !symbolic && cls.IsDelegate && m.Name == "Invoke" && !m.IsStatic
                    && (_c.NeedsDelegateInvokeRows || _c.ReflectionInvokeUsed)
                    && (_delegateInvokerNames ??= _e._delegateInvokerClasses
                        .Select(d => d.CppName).ToHashSet(System.StringComparer.Ordinal)).Contains(cls.CppName);
                if (nativeImplementation)
                {
                    string? target = (cls.FullName, m.Name) switch
                    {
                        ("System.Threading.Tasks.ThreadPoolTaskScheduler", ".ctor") when m.Handle == lastBareCtor => "dn2cpp_threadpooltaskscheduler_ctor",
                        ("System.Threading.Tasks.ThreadPoolTaskScheduler", "TryDequeue") when !m.IsStatic && ps.Length == 1
                            && ps[0].Class?.FullName == "System.Threading.Tasks.Task" => "dn2cpp_taskscheduler_default_try_dequeue",
                        ("System.Reflection.RuntimeConstructorInfo", "GetParameters") when !m.IsStatic && ps.Length == 0
                            && m.Signature.ReturnType is { Kind: TypeKind.SZArray, Element.Class.FullName: "System.Reflection.ParameterInfo" } =>
                            $"dn2cpp_methodref_get_typed_parameters<{_e.ReflectionAbiTypeInfoExpr(m.Signature.ReturnType, _emittedEnums)}>",
                        _ when _c.RuntimeInterfaceLowerings.ContainsKey(m) => m.Emittable.CppName,
                        _ => null,
                    };
                    if (target is not null)
                    {
                        fnPtr = "(void*)&" + target;
                        invoker = "(void*)&" + _e.EmitInvokerThunk(_sb, m, _unit.InvokerThunks);
                    }
                }
                else if (delegateInvoke)
                {
                    fnPtr = $"(void*)&dginvoke_{cls.CppName}";
                    invoker = "(void*)&" + RowInvoker(cls, m, () => _e.EmitInvokerThunk(_sb, m, _unit.InvokerThunks));
                }
                // Hot-update base build: a placeholder-bodied intrinsic surface
                // (the backend's call intrinsics own every call site; the emitted
                // body is dead `return default` code) is excluded from the wiring,
                // so a patch import fails at load as a standard unresolved import
                // instead of silently binding the placeholder. Gated on
                // --hotupdate-base so normal builds stay byte-identical. A member whose
                // calls the backend refuses binds no body, whichever root reached its IL.
                else if (!symbolic && _c.Reachable.Contains(m)
                    && (!_e._backend.ShouldSkipMethodBody(m.DeclaringClass, m) || _e._syntheticBodies.Contains(m))
                    && !(_e._hotUpdateBase && !_e._syntheticBodies.Contains(m) && _e._backend.HasPlaceholderBody(m.DeclaringClass, m))
                    && !_c.RefusesBackendCall(m))
                {
                    fnPtr = $"(void*)&{m.Emittable.CppName}";
                    bodyRow = true;
                    if (_e.HotUpdateBase && table.Role == MemberTableRole.Methods && !cls.IsValueType
                        && !m.IsStatic && MethodCompiler.NeedsNfiErasedAdapter(m.Emittable))
                    {
                        var adapter = new DelegateAdapter(m.Emittable, false, NfiErased: true);
                        if (!_c.DelegateAdapters.Contains(adapter))
                            _c.DelegateAdapters.Add(adapter);
                        (adapters ??= new()).Add((rows.Count, adapter.CppName));
                    }
                    // A template level's static body is the canonical one, which takes
                    // the generic context no forwarder of a clone could append.
                    bool contextArg = m.IsStatic && m.Emittable.RgctxParam && _e.IsRuntimeTemplateLevel(cls);
                    if (contextArg)
                        attrs |= ContextArgRow;
                    // The layout blocker can never fire here — a reached method's emitted
                    // body names the same CppTypes renderings in its own prototype, so they
                    // are declared (see InvokerThunkBlocker) — but the invariant "an
                    // invoker thunk is emitted only when its C++ compiles; otherwise
                    // the row's invoker traps" is asked at every mouth, not assumed.
                    invoker = "(void*)&" + RowInvoker(cls, m, () => RowThunk(m, contextArg));
                }
                // A bodyless interface or abstract class row needs a signature-only
                // invoker only when a late-bound consumer resolves the receiver's slot
                // and calls its concrete body through that ABI. Hot-update base requests
                // an invoker for every callable interface row because its interpreter walks these tables.
                else if (!symbolic && (cls.IsInterface
                    ? _e._hotUpdateBase || (RowsEnteredLateBound && !m.IsStatic && m.IsVirtual)
                    : m.IsAbstract && RowsEnteredLateBound))
                {
                    try
                    {
                        // A signature-only row is kept whatever reachability says, so —
                        // unlike the reached arm above — its signature can name a by-value
                        // struct NOTHING in the image ever laid out (an uninstantiated
                        // specialization, an intrinsic-represented value type such as
                        // Span<char>), and a thunk over it is C++ that does not compile.
                        // Such a row gets the trapping stub instead: it stays bindable by
                        // name, and the actual invoke raises the catchable diagnosis.
                        invoker = "(void*)&" + RowInvoker(cls, m, () => _e.EmitInvokerThunk(_sb, m, _unit.InvokerThunks));
                    }
                    // InstantiationBoundException IS a NotSupportedException, so the type
                    // alone does not filter out the must-escape set (Compilation.IsMustEscape).
                    catch (NotSupportedException e) when (!Compilation.IsMustEscape(e))
                    {
                        // A signature CppTypes cannot render stays un-invokable.
                    }
                }
                if (!_c.Reachable.Contains(m))
                    foreach (var (_, declaration, target) in _c.RuntimeDelegateInterfaceTargets)
                        if (target == m && _e._emit.Contains(declaration.DeclaringClass))
                        {
                            string context = $"delegate_itf_invoke_{m.CppName}";
                            string thunk = _e.EmitInvokerThunk(_sb, declaration, _unit.InvokerThunks);
                            _sb.AppendLine($"static const Dn2CppDelegateInterfaceInvocation {context} = "
                                + $"{{ {_e.TypeInfoRef(declaration.DeclaringClass, "delegate method invocation interface")}, {declaration.VtableSlot}, (void*)&{thunk} }};");
                            fnPtr = $"(void*)&{context}";
                            invoker = "(void*)&dn2cpp_delegate_interface_invoker";
                            break;
                        }
                if (table.Role == MemberTableRole.Delegate && !m.IsStatic && m.IsVirtual
                    && _c.ObjectVirtualMetadataTarget(cls, m.Name) == m)
                {
                    fnPtr = "(void*)&" + (m.Name == "ToString" ? "dn2cpp_object_tostring_virtual"
                        : m.Name == "Equals" ? "dn2cpp_object_equals_virtual" : "dn2cpp_object_gethashcode");
                    invoker = "(void*)&dn2cpp_delegate_object_virtual_invoker";
                }
                // An address-taken base body is nonvirtual. Reflection invokes the
                // runtime override, whose native handle has no generated vtable.
                if (fnPtr != "nullptr" && invoker != "nullptr" && CoreIntrinsics.ReflectedSlotOf(m) is { } slot)
                {
                    var target = _c.ReflectionManagedVirtualFallback(m);
                    string? runtimeTarget = slot.Helper is { } helper ? helper(m)
                        : target != m ? target.Emittable.CppName : null;
                    if (runtimeTarget is not null)
                    {
                        string thunk = invoker.Substring("(void*)&".Length);
                        invoker = $"(void*)&dn2cpp_runtime_virtual_invoker<{_c.EmittedClassSlot(m)}, {slot.RuntimeType}, {runtimeTarget}, {thunk}>";
                    }
                }
                if (CoreIntrinsics.IsMemberMetadataDefinitionBase(m))
                    invoker = "nullptr";
                if (CoreIntrinsics.IsCustomAttributeDataConstructorBase(m) && fnPtr != "nullptr")
                    invoker = "(void*)&dn2cpp_attrdata_constructor_invoker";
                if (fnPtr != "nullptr") _c.NoteInvariantCompareInfoReflectionRow(m);
                int preservable = fnPtr == "nullptr" && invoker == "nullptr" && !symbolic
                    && m.Rva == 0 && IsRuntimeConstructor(m)
                    ? 3
                    : fnPtr == "nullptr" && !symbolic && _c.IsPreservableTemplateRow(m) ? 1 : 0;
                // Reflection, a bound delegate and the interpreter enter the row with no
                // compiled call site to run the initializer the entry triggers.
                string initializer = !symbolic && invoker != "nullptr" && _e.InitializerGuard(m, bodyRow) is { } ensure
                    ? "&" + ensure : "nullptr";
                // The null-receiver run modes and a template level's
                // DN2CPP_MTHA_NULLLOOKUP_* masks: only a CreateDelegate binding called
                // with a null receiver (closed over null, or open over a non-virtual row)
                // enters an instance body without one. A multicast invoker reads its
                // receiver's chain, so such a binding of a delegate's Invoke faults.
                if (fnPtr != "nullptr" && !m.IsStatic && !delegateInvoke && _c.NeedsReflectionDelegateBind
                    && invoker != "(void*)&dn2cpp_delegate_object_virtual_invoker"
                    && invoker != "(void*)&dn2cpp_delegate_interface_invoker")
                    attrs |= _e.NullReceiverAttrs(cls, m);
                string retInfo = symbolic && (Compilation.ContainsGenericVar(m.Signature.ReturnType)
                    || Compilation.ContainsCanonPlaceholder(m.Signature.ReturnType))
                    ? "&dn2cpp_object_type" : _e.ReflectionAbiTypeInfoExpr(m.Signature.ReturnType, _emittedEnums);
                var retPass = symbolic ? (Attrs: 0, Referent: "nullptr", Signature: "nullptr")
                    : _e.ReflectionReturnPass(m.Signature.ReturnType, _emittedEnums,
                        FunctionPointerSpelling(m, -1, m.Signature.ReturnType));
                attrs |= retPass.Attrs;
                // sigShape: the method-import overload discriminator, baked only in
                // a --hotupdate-base build (the hot-update loader is the sole reader;
                // normal builds keep it null). It lets the loader tell same-(name,
                // arity, static) methods apart — chiefly a generic method's several
                // instantiations, all emitted under one name, which it tells apart
                // by type arguments (AbiContract.ImportShape).

                // Trailing raw ECMA words + token: MethodAttributes, MethodImplAttributes,
                // and the method's metadata token (MemberInfo.MetadataToken).
                int mdToken = m.Handle.IsNil ? 0 : System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(m.Handle);
                // Closed generic-method instantiation: bake the row's type arguments
                // so MakeGenericMethod resolves in-image (rows sharing the definition
                // token match argument-wise) and GetGenericArguments answers exactly.
                string genArgsExpr = "nullptr";
                if (m.Context.MethodArgs.Length > 0)
                    genArgsExpr = TypeArgumentVector(m.Context.MethodArgs);
                (string Expr, int Count) retReq = ("nullptr", 0);
                (string Expr, int Count) retOpt = ("nullptr", 0);
                if (modifiersKnown)
                {
                    retReq = RenderCustomModifiers(modifierSig!.ReturnType.Required);
                    retOpt = RenderCustomModifiers(modifierSig.ReturnType.Optional);
                }
                // A class generic virtual override names the new slot its chain starts at,
                // which closed signatures cannot tell from a sibling slot: the base steps
                // to the declaring type and the definition's token.
                int gvmRootDepth = 0;
                int gvmRootToken = 0;
                if (_c.GvmChainRootOf(m) is { } gvmRoot)
                {
                    int depth = 0;
                    for (var b = cls; b is not null; b = b.BaseClass, depth++)
                        if (b == gvmRoot.DeclaringClass)
                        {
                            gvmRootDepth = depth;
                            gvmRootToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(gvmRoot.Handle);
                            break;
                        }
                }

                rows.Add(MethodRow(
                    name: m.Name, declaringType: _e.TypeInfoRef(cls, "method/ctor row's declaring type"),
                    returnType: retInfo, parameters: (paramsExpr, ps.Length), attrs: attrs,
                    vtableSlot: _c.EmittedClassSlot(cls, m.VtableSlot), fnPtr: fnPtr, invoker: invoker,
                    customAttrs: mca, sigShape: _e._hotUpdateBase && !definitionOnly
                        ? AbiContract.ImportShape(m.Signature, m.Context.MethodArgs) : null,
                    ilAttrs: (int)m.Attributes, ilImplAttrs: (int)m.ImplAttributes, metadataToken: mdToken,
                    genericParamCount: genericCount, genericArgs: genArgsExpr,
                    returnRequiredModifiers: retReq, preservable: preservable,
                    returnOptionalModifiers: retOpt, returnModifiersKnown: modifiersKnown,
                    genericDefinitionReturnKey: genericDefinition is { } rk ? rk.ReturnKey : null,
                    gvmRootDepth: gvmRootDepth, gvmRootToken: gvmRootToken,
                    returnPassType: retPass.Referent, genericParameters: RenderGenericParameters(m),
                    returnSignatureType: retPass.Signature,
                    returnBindingPointeeType: symbolic ? null : _e.ReflectionBindingPointee(m.Signature.ReturnType, _emittedEnums),
                    returnReflectionSignature: _e.EmitReflectionSignature(_sb, m, -1),
                    definitionSignature: RenderMethodDefinitionSignature(m),
                    initializer: initializer, returnCustomAttrs: rca,
                    constructorBinding: (_c.IsFactoryConstructor(m) || _c.ReplaysCallvirt(m) ? 8 : 0)
                            | ConstructorBindingFlags(m.Name, m.Signature.Header,
                                ps.Length != 0 && ps[ps.Length - 1].Kind == TypeKind.SZArray,
                                m.Module.Reader, paramHandles.GetValueOrDefault(ps.Length - 1))));
            }
            // The trim can empty a table the member list did not. A zero-length array is
            // ill-formed, and no _memberAddr entry survives to point into it, so report
            // "no table" — the ti_ then carries nullptr/0, as for a type with no members.
            if (rows.Count == 0)
                return null;
            var extent = table.Role switch
            {
                MemberTableRole.Methods => MetadataExtent.Methods,
                MemberTableRole.Constructors => MetadataExtent.Constructors,
                _ => MetadataExtent.None,
            };
            bool shareMethodShape = table.Role is MemberTableRole.Methods or MemberTableRole.Constructors
                && !_e._hotUpdateBase && cls.Context.TypeArgs.Length != 0
                && !Compilation.ContainsGenericVar(cls) && !Compilation.ContainsCanonPlaceholder(cls);
            // Selected-method catalogs can name ordinary method rows from another unit.
            _e.EmitMetadataTable(_sb, "Dn2CppMethodInfo", tab, rows, external: table.Role == MemberTableRole.Methods,
                shareMethodShape: shareMethodShape, extent: extent);
            if (adapters is not null)
                foreach (var (index, entry) in adapters)
                    _hotUpdateDelegateAdapters.Add($"{{ {_e.MetadataRowAddress(tab, index)}, (void*)&{entry} }}");
            foreach (var m in members)
                if (_memberAddr.TryGetValue(m, out var index) && int.TryParse(index, out int rowIndex))
                    _memberAddr[m] = _e.MetadataRowAddress(tab, rowIndex);
            return (tab, rows.Count);
        }

        private readonly HashSet<string> _genericParameterTables = new(System.StringComparer.Ordinal);

        private string RenderGenericParameters(MethodInfo m)
        {
            if (m.Handle.IsNil)
                return "nullptr";
            var reader = m.Module.Reader;
            var handles = reader.GetMethodDefinition(m.Handle).GetGenericParameters();
            if (handles.Count == 0)
                return "nullptr";
            string symbol = "methodparams_" + m.Module.Index + "_"
                + System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(m.Handle);
            if (_genericParameterTables.Add(symbol))
            {
                var entries = new string[handles.Count];
                foreach (var handle in handles)
                {
                    var parameter = reader.GetGenericParameter(handle);
                    var constraints = ConstraintTypes(m.Module, handle);
                    string vector = RenderConstraintVector(constraints, ConstraintRecipeUse.MethodParameter);
                    entries[parameter.Index] = "{ \"" + CLiteral(reader.GetString(parameter.Name))
                        + "\", " + (int)parameter.Attributes + ", " + vector + ", " + constraints.Length + " }";
                }
                _e._metadataHeader.AppendLine($"extern const Dn2CppMethodGenericParameter {symbol}[{handles.Count}];");
                _sb.AppendLine($"extern const Dn2CppMethodGenericParameter {symbol}[] = {{ {string.Join(", ", entries)} }};");
            }
            return symbol;
        }

        // Public if either accessor is public; private only if every accessor is private.
        private static int PropertyAccessorAttrs(MetadataReader reader, MethodDefinitionHandle getter,
            MethodDefinitionHandle setter)
        {
            int get = getter.IsNil ? 4 : MetadataMemberAttrs((int)reader.GetMethodDefinition(getter).Attributes);
            int set = setter.IsNil ? 4 : MetadataMemberAttrs((int)reader.GetMethodDefinition(setter).Attributes);
            return ((get | set) & 3) | (get & set & 4);
        }

        // Accessors refer to retained method-table descriptions; unreachable
        // bodies remain uncallable. Row conditions mirror NoteReflectedMemberTypes.
        private (string Expr, int Count)? BuildPropTable(ClassInfo cls, List<MethodInfo> methods, string prefix = "proptab",
            Dictionary<PropertyDefinitionHandle, List<MethodInfo>>? selected = null)
        {
            var byHandle = new Dictionary<MethodDefinitionHandle, MethodInfo>();
            foreach (var m in methods)
                byHandle.TryAdd(m.Handle, m);
            var rows = new List<MetadataRow>();
            try
            {
                var reader = cls.Module.Reader;
                var td = reader.GetTypeDefinition(cls.Handle);
                foreach (var ph in td.GetProperties())
                {
                    if (selected is not null && !selected.ContainsKey(ph))
                        continue;
                    var pd = reader.GetPropertyDefinition(ph);
                    var acc = pd.GetAccessors();
                    MethodInfo? getter = null, setter = null;
                    if (!acc.Getter.IsNil)
                        byHandle.TryGetValue(acc.Getter, out getter);
                    if (!acc.Setter.IsNil)
                        byHandle.TryGetValue(acc.Setter, out setter);
                    if (getter is null && setter is null)
                        continue;
                    string name = reader.GetString(pd.Name);
                    var psig = pd.DecodeSignature(_c.SigProvider, cls.Context);
                    string propType = _e.MemberTypeInfoExpr(psig.ReturnType, _emittedEnums);
                    string getterExpr = getter is not null && _memberAddr.TryGetValue(getter, out var ga) ? ga : "nullptr";
                    string setterExpr = setter is not null && _memberAddr.TryGetValue(setter, out var sa) ? sa : "nullptr";
                    if (selected is not null && (!acc.Getter.IsNil && getterExpr == "nullptr"
                        || !acc.Setter.IsNil && setterExpr == "nullptr"))
                        continue;
                    int attrs = PropertyAccessorAttrs(reader, acc.Getter, acc.Setter) | (int)pd.Attributes << 16;
                    (string Expr, int Count) pca = ("nullptr", 0);
                    if (_c.KeepsTypeAttributeMetadata(cls) && CarriesOrdinaryAttributes(cls))
                        pca = _e.BuildAttrTable(_sb, $"{cls.CppName}_prp{rows.Count}", cls.Module, pd.GetCustomAttributes());
                    int prpToken = System.Reflection.Metadata.Ecma335.MetadataTokens.GetToken(ph);
                    _propertyRows.Add((cls, ph));
                    rows.Add(new MetadataRow(new[] {
                        MetadataValue.Text(name), MetadataValue.Ref(_e.TypeInfoRef(cls, "property row's declaring type")), MetadataValue.Ref(propType),
                        MetadataValue.Ref(getterExpr), MetadataValue.Ref(setterExpr), MetadataValue.ExplicitSigned(attrs),
                        MetadataValue.Ref(pca.Expr), MetadataValue.Signed(pca.Count), MetadataValue.Signed(prpToken),
                    }));
                }
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                // A metadata shape we can't decode just yields no properties.
            }
            if (rows.Count == 0)
                return null;
            string tab = $"{prefix}_{cls.CppName}";
            _e.EmitMetadataTable(_sb, "Dn2CppPropInfo", tab, rows);
            return (tab, rows.Count);
        }

        // Per-type reflection member tables: one Dn2CppMethodInfo[] of
        // non-ctor methods (methtab_) and one of declared constructors (ctortab_) per
        // type, plus a Dn2CppParamInfo[] per member that has parameters, and one invoker
        // thunk per distinct C++ ABI shape. Emitted before the type-info
        // definition so the initializer can name them. GetMethods excludes ctors and
        // GetConstructors excludes methods, matching .NET's split.
        private static bool IsReferencedIntrinsicHelperOwner(ClassInfo owner)
        {
            if (owner.FullName == "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler"
                || CoreIntrinsics.IsTaskLifecycleOwner(owner) || CoreIntrinsics.IsTaskCompletionSourceOwner(owner)
                || CoreIntrinsics.IsTaskFactoryOwner(owner))
                return true;
            if (owner.FullName != "System.Runtime.InteropServices.GCHandle"
                || owner.Module.AssemblyName != "System.Private.CoreLib" || owner.Handle.IsNil
                || owner.GenericArity != 0 || owner.Context.TypeArgs.Length != 0 || owner.Context.MethodArgs.Length != 0
                || !owner.IsValueType || owner.IsEnum || owner.IsInterface || owner.IsByRefLike)
                return false;
            var reader = owner.Module.Reader;
            if (!reader.IsAssembly || !reader.StringComparer.Equals(reader.GetAssemblyDefinition().Name, "System.Private.CoreLib")
                || System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber(owner.Handle) > reader.TypeDefinitions.Count)
                return false;
            var type = reader.GetTypeDefinition(owner.Handle);
            if (!type.GetDeclaringType().IsNil || type.GetGenericParameters().Count != 0
                || (type.Attributes & System.Reflection.TypeAttributes.Interface) != 0
                || !reader.StringComparer.Equals(type.Namespace, "System.Runtime.InteropServices")
                || !reader.StringComparer.Equals(type.Name, "GCHandle")
                || type.BaseType.Kind != HandleKind.TypeDefinition || type.BaseType.IsNil
                || System.Reflection.Metadata.Ecma335.MetadataTokens.GetRowNumber(type.BaseType) > reader.TypeDefinitions.Count)
                return false;
            var parent = reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType);
            return parent.GetDeclaringType().IsNil && parent.GetGenericParameters().Count == 0
                && reader.StringComparer.Equals(parent.Namespace, "System")
                && reader.StringComparer.Equals(parent.Name, "ValueType");
        }

        private List<MethodInfo> ReferencedIntrinsicHelperRows(ClassInfo owner)
        {
            // The loader finds the members an emitted type implements by their rows.
            if (_c.RuntimeEmitUsed && owner is { IsInterface: true, IntrinsicCppName: not null } && _c.KeepsReflectionMetadata(owner))
                return owner.Methods.ToList();
            // Methods can complete a cold specialization; exclude unrelated owners first.
            var rows = (IsReferencedIntrinsicHelperOwner(owner) ? owner.Methods.Where(IsReferencedIntrinsicHelperRow)
                : _c.IntrinsicCallableRows().Where(m => m.DeclaringClass == owner && IsRetainedMember(m))).ToList();
            rows.AddRange(SelectedDefinitions(owner, rows));
            return rows;
        }

        // Opaque owners and referenced intrinsic type-infos list only the retained members
        // whose rows name their table, and the members a lookup selects among those whose
        // calls lower through the owner's dispatch. Signature discovery and table rendering
        // ask the same rows.
        private bool IsReferencedIntrinsicHelperRow(MethodInfo method) =>
            IsRetainedMember(method) && (CoreIntrinsics.OpaqueRowOf(method) == OpaqueRow.IntrinsicHelper
                || CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(method)
                || _c.ListsIntrinsicCallableRow(method));

        private bool IsRetainedOpaqueMemberRow(MethodInfo method) =>
            IsRetainedMember(method) && (IsRegistryOpaqueRow(method) || _c.ListsIntrinsicCallableRow(method));

        // The rows the intercept registry places in opaque tables: callable rows naming
        // one, and the replaced bodies listed beside them.
        private static bool IsRegistryOpaqueRow(MethodInfo method) =>
            CoreIntrinsics.OpaqueRowOf(method) != OpaqueRow.None
            || CoreIntrinsics.BrDelegateCallable.Matches(method)
            || CoreIntrinsics.BrNullableReboxing.Matches(method)
            || CoreIntrinsics.BrCustomAttributeDataMember.Matches(method)
            || CoreIntrinsics.IsRuntimeTypeBodyReplacement(method)
            || CoreIntrinsics.BrStringRawByteReference.Matches(method)
            || CoreIntrinsics.BrArrayNativeLength.Matches(method)
            || CoreIntrinsics.BrGCHandleCheckUninitialized.Matches(method)
            || CoreIntrinsics.BrActivatorNamed.Matches(method)
            || CoreIntrinsics.BrActivatorDefault.Matches(method);

        private bool IsRetainedMember(MethodInfo method) =>
            _c.NamedIntrinsicMembers.Contains((method.DeclaringClass, method.Handle))
            || _c.KeepsReflectionMetadata(method.DeclaringClass)
            && (_c.Reachable.Contains(method) || _c.KeepsUnreachedRow(method));

        private void RenderMemberTables(ClassInfo cls)
        {
            // Skip opaque/intrinsic types (System.Object/ValueType/Exception/…): their
            // members are intrinsic-dispatched and their ti_ sits in user types' base
            // chains, so emitting a table here would leak Object.ToString/Equals/etc.
            // into GetMethods, which unlike real .NET lists no Object member; a named
            // lookup answers those from the runtime's rows (dn2cpp_meta_lookup).
            if (cls.IsEnum || _e.IsCanonicalWorld(cls))
                return;
            // A class without a constructor table refuses constructor queries
            // (DN2CPP_TA_CTOR_ROWS_TRIMMED); its frames keep their names.
            bool keepCtors = _c.KeepsConstructorRows(cls);
            if (_e.IsOpaque(cls) && !_c.RuntimeInterfaceMetadata.Contains(cls))
            {
                // Nothing copies these tables into the runtime's handle.
                if (CoreIntrinsics.ListsMembersByName(cls))
                    return;
                var activationCtors = cls.Methods.Where(m => IsRuntimeInitializer(m)
                    || _e._activationConstructorRows.Contains(m)
                    || IsRuntimeConstructor(m) && IsRetainedOpaqueMemberRow(m) && RendersSelectedRow(m)).ToList();
                if (!keepCtors)
                    _e.NoteStrippedStackNames(cls, activationCtors);
                else
                {
                    if (BuildMemberTable(cls, activationCtors, MemberTable.Constructors) is { } table)
                        _ctorTabs[cls] = table;
                    NoteListedCtors(cls, activationCtors);
                }
                var properties = _c.NamedIntrinsicProperties.GetValueOrDefault(cls);
                var methodsWithRows = OpaqueMemberRows(cls).Where(m => !IsRuntimeConstructor(m) && !IsRuntimeInitializer(m));
                if (properties is not null)
                    methodsWithRows = methodsWithRows.Concat(SelectedPropertyAccessors(properties)).Distinct();
                var valueMethods = methodsWithRows.Where(RendersSelectedRow).ToList();
                if (BuildMemberTable(cls, valueMethods, MemberTable.Methods) is { } values)
                    _methodTabs[cls] = values;
                if (properties is not null && BuildPropTable(cls, valueMethods, selected: properties) is { } opaqueProps)
                    _propTabs[cls] = opaqueProps;
                return;
            }
            // Dedupe by CppName: a class can list the same method twice (e.g. an
            // interface-impl entry shares the method's handle), which would both emit a
            // duplicate GetMethods row and collide the per-method parmtab_ array name.
            // A generic-method instantiation over canonical placeholders is not a
            // real member (no runtime Type exposes it, and its parameter table
            // would name never-emitted canonical-world type-infos) — skip it.
            var seenMethod = new HashSet<string>(System.StringComparer.Ordinal);
            bool keepRefl = _c.KeepsReflectionMetadata(cls);
            if (!keepRefl)
                _e.NoteStrippedStackNames(cls, cls.Methods.Where(m => !IsRuntimeConstructor(m) && !IsRuntimeInitializer(m)));
            var propertyAccessors = ReflectionAccessorHandles(cls);
            var methods = !keepRefl ? new List<MethodInfo>() : _e.ReflectionMethods(cls)
                .Where(m => !IsRuntimeConstructor(m) && !IsRuntimeInitializer(m)
                    && _e.KeepsReflectionMethodRow(cls, m, propertyAccessors)
                    && seenMethod.Add(m.CppName))
                .ToList();
            var seenCtor = new HashSet<string>(System.StringComparer.Ordinal);
            var ctors = cls.Methods
                .Where(m => (IsRuntimeConstructor(m) || IsRuntimeInitializer(m)) && seenCtor.Add(m.CppName))
                .ToList();
            // The constructor table follows its own keep-set (Compilation.KeepsConstructorRows):
            // a type chosen at run time can be constructed without any member table, as the
            // .NET-module glue does with script types and typed collections. Constructors are
            // never inherited, so nothing base-walks them and a kept table is self-contained.
            if (keepRefl && BuildMemberTable(cls, methods, MemberTable.Methods) is { } mt)
                _methodTabs[cls] = mt;
            if (!keepCtors)
                _e.NoteStrippedStackNames(cls, ctors);
            else
            {
                if (BuildMemberTable(cls, ctors, MemberTable.Constructors) is { } ct)
                    _ctorTabs[cls] = ct;
                NoteListedCtors(cls, ctors);
            }
            if (keepRefl && _c.NamedDelegateBindingUsed && cls.StaticCctor is { } initializer
                && _memberAddr.TryGetValue(initializer, out var initializerRow))
                _initializerRows[cls] = initializerRow;
            // Property table: read the type's PropertyDefs from metadata, map each
            // accessor to its method-table entry (so PropertyInfo.GetValue/SetValue and
            // CanRead/CanWrite work), and emit a Dn2CppPropInfo[]. An accessor the
            // method table trimmed away has no _memberAddr entry and lands on the same
            // null-accessor path as a property that never had one. A stripped class emits no
            // property table either — and could not: Dn2CppPropInfo::getter/setter are
            // literally `&methtab_X[k]`, so the property table cannot outlive the method
            // table it points into.
            if (keepRefl && BuildPropTable(cls, methods) is { } pt)
                _propTabs[cls] = pt;
            if (keepRefl && BuildEventTable(cls, methods) is { } events)
                _eventTabs[cls] = events;
        }

        /// <summary>Whether every method <paramref name="cls"/> declares under a name
        /// <see cref="CoreIntrinsics.IsObjectMemberRowName"/> accepts got a method row, so
        /// the runtime may answer an Object or ValueType row through this level without
        /// passing over an override it has no row for. Reads only the raw TypeDef, so it
        /// decodes nothing; a class whose tables are stripped never qualifies.</summary>
        private bool CarriesObjectMemberRows(ClassInfo cls)
        {
            _objectMemberRows.Remove(cls, out var rows);
            if (cls.Handle.IsNil || !_c.KeepsReflectionMetadata(cls))
                return false;
            try
            {
                var reader = cls.Module.Reader;
                foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetMethods())
                {
                    if (CoreIntrinsics.IsObjectMemberRowName(reader.GetString(reader.GetMethodDefinition(handle).Name))
                        && rows?.Contains(handle) != true)
                        return false;
                }
                _objectMemberRowCarriers.Add(cls);
                return true;
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                return false;
            }
        }

        // The class's type-info + interned Type object: the externally-visible
        // ti_/ty_ definitions closing its metadata block, referencing the
        // block's own file-local vtable/tables/thunks and (across TUs) only
        // header-declared symbols.
        /// <summary>Whether reflection-bound delegates or <c>Delegate.Method</c> can ask which
        /// method fills a slot, so <c>dn2cpp_renamed_slot_bodies</c> lists the fillers a name
        /// match cannot find.</summary>
        private bool RecordsRenamedSlotBodies => _c.NeedsReflectionDelegateBind || _c.ReadsDelegateMethod;

        /// <summary>Whether a filler named <paramref name="filler"/> is one the runtime's name
        /// match misses for member <paramref name="member"/>: neither the member's name nor
        /// an explicit implementation's qualified one.</summary>
        private static bool RenamesSlot(string filler, string member) =>
            filler != member && !filler.EndsWith("." + member, System.StringComparison.Ordinal);

        private static readonly string[] ObjectVirtualNames = { "ToString", "Equals", "GetHashCode", "Finalize" };

        // One missing override row must not hide another virtual this level inherits.
        // MethodImpl can rename a body, so only name-complete raw declarations qualify.
        private void EmitOpaqueObjectVirtualInheritance()
        {
            var rows = new List<string>();
            if (RecordsRenamedSlotBodies)
                foreach (var cls in _e.TopoOrder().OrderBy(c => c.CppName, System.StringComparer.Ordinal))
                {
                    if (!_e.IsOpaque(cls) || _e.SkipsCanonicalMetadata(cls) || !Compilation.InheritsFromException(cls)
                        || cls.FullName == "System.Exception" || cls.Handle.IsNil
                        || !_c.KeepsReflectionMetadata(cls))
                        continue;
                    var reader = cls.Module.Reader;
                    var definition = reader.GetTypeDefinition(cls.Handle);
                    if (definition.GetMethodImplementations().Count != 0)
                        continue;
                    int inherited = (1 << ObjectVirtualNames.Length) - 1;
                    foreach (var method in definition.GetMethods())
                    {
                        string name = reader.GetString(reader.GetMethodDefinition(method).Name);
                        for (int i = 0; i < ObjectVirtualNames.Length; i++)
                            if (name == ObjectVirtualNames[i])
                                inherited &= ~(1 << i);
                    }
                    if (inherited != 0 && inherited != (1 << ObjectVirtualNames.Length) - 1)
                        rows.Add($"{{ {_e.TypeInfoRef(cls, "opaque Object virtual inheritance")}, {inherited} }}");
                }
            if (rows.Count == 0)
                return;
            const string symbol = "object_virtual_inheritance";
            _sb.AppendLine($"static const Dn2CppObjectVirtualInheritance {symbol}[] = {{ {string.Join(", ", rows)} }};");
            _e._objectVirtualInheritance = (symbol, rows.Count);
        }

        /// <summary>Records the bodies <paramref name="cls"/>'s vtable runs for Object's virtual
        /// ToString, Equals, GetHashCode and Finalize, in the order
        /// <c>dn2cpp_renamed_slot_bodies</c> indexes them, where the name differs.</summary>
        private void NoteRenamedObjectFillers(ClassInfo cls)
        {
            MethodInfo?[] fillers =
            {
                Compilation.EffectiveToString(cls), Compilation.EffectiveEquals(cls),
                Compilation.EffectiveGetHashCode(cls), Compilation.EffectiveFinalize(cls),
            };
            for (int i = 0; i < fillers.Length; i++)
                if (fillers[i] is { } filler && RenamesSlot(filler.Name, ObjectVirtualNames[i])
                    && _c.Reachable.Contains(filler))
                    _e._renamedSlotRows.Add((cls, null, i, filler));
        }

        // Whether a type's rows carry its ordinary attributes. A full class's always do. An
        // identity-only shell's must too when the program reads attributes: the program can
        // name a user type without using anything else of it.
        private bool CarriesOrdinaryAttributes(ClassInfo cls)
            => !_e.IsOpaque(cls) || _c.ReadsAttributes && _c.IsUserModule(cls.Module);

        private (string Expr, int Count) BuildTypeAttributeTable(ClassInfo cls, int ilAttrs)
        {
            // A framework enum keeps its rows too: a serializer asks any enum for [Flags].
            bool readEnum = cls.IsEnum && _c.ReadsAttributes;
            if (!readEnum && !_c.KeepsTypeAttributeMetadata(cls))
                return ("nullptr", 0);
            var pseudo = Compilation.PseudoAttributesOf((System.Reflection.TypeAttributes)ilAttrs)
                & _c.DemandedPseudoAttributes;
            bool opaque = !cls.IsEnum && !CarriesOrdinaryAttributes(cls);
            bool bound = opaque && _c.ReadsBoundAttributesOn(cls);
            // Flags belong to the type identity. Reading them needs neither a
            // layout nor admission of the type's ordinary attribute blobs.
            if (cls.IsEnum ? !readEnum : opaque && !_c.FieldNullabilityDataUsed && !bound)
                return pseudo == Compilation.PseudoAttributes.None ? ("nullptr", 0)
                    : _e.BuildAttrTable(_sb, cls.CppName, cls.Module, null, pseudo: pseudo);
            try
            {
                var td = cls.Module.Reader.GetTypeDefinition(cls.Handle);
                return _e.BuildAttrTable(_sb, cls.CppName, cls.Module, td.GetCustomAttributes(),
                    !opaque ? Compilation.AttributeRows.All : bound
                        ? Compilation.AttributeRows.FieldNullabilityOrBound : Compilation.AttributeRows.FieldNullability,
                    pseudo);
            }
            catch (Exception e) when (!Compilation.IsMustEscape(e))
            {
                return ("nullptr", 0);
            }
        }

        private void RenderTypeInfo(ClassInfo cls, string vt)
        {
            if (cls.IsEnum || _e.SkipsCanonicalMetadata(cls) || _e.SkipsCanonicalInterfaceTypeInfo(cls))
                return;
            // A base whose type-info the C++ runtime defines — System.Object, the exception
            // set the traps raise, System.Enum — chains to THAT handle: otherwise an object
            // the runtime allocated and one the generated code allocated are different types
            // to `is`/catch/typeof, and `typeof(MyClass).BaseType == typeof(object)` is
            // false. Such a base always chains, even from an OPAQUE class — the runtime's
            // handle is defined unconditionally, so there is nothing to be missing. An
            // opaque (referenced-only) class keeps a plain emitted base too when that base's
            // type-info is itself emitted (the opaque pass pulls base chains in), so isinst
            // / IsAssignableFrom over a typeof-only type still walks the real hierarchy.
            string baseExpr = !cls.IsValueType && cls.BaseClass is { } bc
                    && (CoreIntrinsics.RuntimeTypeInfoSymbol(bc) is not null
                        || !_e.IsOpaque(cls)
                        || (_e._emit.Contains(bc) && !bc.IsEnum && !_e.SkipsCanonicalMetadata(bc)))
                ? _e.TypeInfoRef(bc, "base type-info of an emitted class")
                : !cls.IsValueType && cls.BaseClass is null && Compilation.HasRuntimeObjectBase(cls)
                    ? "&dn2cpp_object_type"
                : !cls.IsValueType && cls.BaseClass is null ? ExternalBaseIdentity(cls) ?? "nullptr" : "nullptr";
            if (!cls.IsValueType && cls.BaseClass is null && cls.ExternalBaseName is { } missingBase
                && baseExpr == "nullptr" && _c.AllocatedLayoutDependsOn(cls))
                throw new NotSupportedException($"{cls.FullName}: cannot resolve base type '{missingBase}'; load its assembly with -r");
            bool hasInterfaces = _itfTables.ContainsKey(cls);
            string itfs = hasInterfaces ? _itfTabSyms[cls] : "nullptr";
            int interfaceCount = hasInterfaces ? _itfRowCounts[cls] : 0;
            if (RecordsRenamedSlotBodies && !cls.IsInterface)
                NoteRenamedObjectFillers(cls);
            // The overridden ToString dispatched for an instance of this type, cast
            // to the Object-receiver signature (the override accesses fields via the
            // concrete layout). Null when the type does not override ToString.
            // Only wire the override when its body is actually emitted — same
            // predicate as the method-body loop, so a reachable-but-skipped shim
            // method (e.g. a Godot engine ToString whose body is bridged) is not
            // referenced. A boxed value type's override expects the unboxed
            // payload (box + 1), so it is reached through an adjusting thunk that
            // offsets past the box header — this is what lets dn2cpp_object_tostring
            // format a boxed struct (Console.WriteLine(tuple) / string.Format / a
            // concat hole) via its own ToString rather than the type name.
            string toStr = "nullptr";
            if (Compilation.EffectiveToString(cls) is { } ts
                && _c.Reachable.Contains(ts)
                && !_e._backend.ShouldSkipMethodBody(ts.DeclaringClass, ts))
            {
                if (!cls.IsValueType)
                    toStr = $"(Dn2CppString*(*)(Dn2CppObject*))&{ts.Emittable.CppName}";
                else
                {
                    string thunk = $"tsthunk_{cls.CppName}";
                    _sb.AppendLine($"static Dn2CppString* {thunk}(Dn2CppObject* o) {{ {BoxedEntryGuard(ts)}return {ts.Emittable.CppName}(({cls.CppStructName}*)(o + 1)); }}");
                    toStr = $"&{thunk}";
                }
            }
            else if (EventSourceIdentity(cls) is not null)
            {
                // EventSource itself is opaque/intrinsic, so its override has no emitted
                // method body to wire. Every provider still carries modeled Name/Guid;
                // give its dynamic type the standard EventSource display thunk.
                toStr = "&dn2cpp_eventsource_tostring";
            }
            // GetHashCode / Equals(object) overrides wired into the type-info slots
            // so dn2cpp_object_gethashcode / _equals dispatch them. Same shape
            // as the ToString slot: a reference type's impl receives the object
            // pointer directly; a boxed value type's impl expects the unboxed payload
            // (box + 1), so it is reached through an adjusting thunk. The override's
            // Equals(object) takes the boxed `other` as-is (it isinst-checks/unboxes
            // internally), so only the receiver needs adjusting.
            //
            // A value type that overrides NEITHER must still not leave the slots null: null
            // means "reference equality / identity hash", which for two boxes of the same
            // value is false and two different numbers — silently. The minted field walk
            // (Compilation.SynthesizedValueEquals) fills the slot when reachability wired
            // one, which it does for a struct boxed in a program that compares objects at
            // all, so nothing else pays.
            string getHash = "nullptr";
            string equals = "nullptr";
            if (MethodCompiler.IntrinsicPointerValueType(TypeDesc.MakeClass(cls)) is { } ip)
                (getHash, equals) = PointerValueThunks(cls, ip);
            else if ((Compilation.EffectiveGetHashCode(cls) ?? _c.ReachedSynthesizedValueHash(cls)) is { } gh
                && _c.Reachable.Contains(gh)
                && !_e._backend.ShouldSkipMethodBody(gh.DeclaringClass, gh))
            {
                if (!cls.IsValueType)
                    getHash = $"(int32_t(*)(Dn2CppObject*))&{gh.Emittable.CppName}";
                else
                {
                    // Both shapes take the unboxed payload, so one thunk serves the real
                    // override and the minted walk alike.
                    string thunk = $"ghthunk_{cls.CppName}";
                    _sb.AppendLine($"static int32_t {thunk}(Dn2CppObject* o) {{ {BoxedEntryGuard(gh)}return {gh.Emittable.CppName}(({cls.CppStructName}*)(o + 1)); }}");
                    getHash = $"&{thunk}";
                }
            }
            var synEq = _c.ReachedSynthesizedValueEquals(cls);
            if (equals == "nullptr" && (Compilation.EffectiveEquals(cls) ?? synEq) is { } eq
                && _c.Reachable.Contains(eq)
                && !_e._backend.ShouldSkipMethodBody(eq.DeclaringClass, eq))
            {
                if (!cls.IsValueType)
                    equals = $"(int32_t(*)(Dn2CppObject*,Dn2CppObject*))&{eq.Emittable.CppName}";
                else
                {
                    string thunk = $"eqthunk_{cls.CppName}";
                    // Keep both boxes alive while the typed walk reads live
                    // fields across user callbacks. The Object entry checks identity.
                    _sb.AppendLine(ReferenceEquals(eq, synEq)
                        ? $"static int32_t {thunk}(Dn2CppObject* a, Dn2CppObject* b) {{ if (!b || b->type != a->type) return 0; int32_t equal = {eq.Emittable.CppName}(({cls.CppStructName}*)(a + 1), ({cls.CppStructName}*)(b + 1)); DN2CPP_WEB_GC_LIVENESS(a); DN2CPP_WEB_GC_LIVENESS(b); return equal; }}"
                        : $"static int32_t {thunk}(Dn2CppObject* a, Dn2CppObject* b) {{ {BoxedEntryGuard(eq)}return {eq.Emittable.CppName}(({cls.CppStructName}*)(a + 1), b); }}");
                    equals = $"&{thunk}";
                }
            }
            // The overridden Finalize() dispatched for an instance of this type
            // (what a C# ~T() destructor compiles down to), or null when the type
            // does not override Object.Finalize. Read by MethodCompiler.Newobj.cs
            // to decide whether allocating this type must call
            // dn2cpp_register_finalizer.
            // Finalizers are class-only in C# (no ~T() on a struct), so unlike
            // ToString/GetHashCode/Equals there is no boxed-value-type thunk case.
            string finalize = "nullptr";
            if (Compilation.EffectiveFinalize(cls) is { } fin
                && _c.Reachable.Contains(fin)
                && !_e._backend.ShouldSkipMethodBody(fin.DeclaringClass, fin))
            {
                finalize = $"(void(*)(Dn2CppObject*))&{fin.Emittable.CppName}";
            }
            // Boolean Type properties packed into flags so the dn2cpp_type_is_*
            // helpers answer for any instance (typeof or GetType()), not just static
            // folds. Enums are handled in their own loop above; here a class
            // marks ValueType/Interface/Abstract. In .NET an interface is also
            // abstract (typeof(IFoo).IsAbstract == true), so set both bits for one.
            var flagBits = new List<string>();
            if (cls.IsValueType)
                flagBits.Add("DN2CPP_TF_VALUETYPE");
            if (cls.IsInterface)
            {
                flagBits.Add("DN2CPP_TF_INTERFACE");
                flagBits.Add("DN2CPP_TF_ABSTRACT");
            }
            else if (cls.IsAbstract)
                flagBits.Add("DN2CPP_TF_ABSTRACT");
            // IsSealed = the metadata Sealed bit: value types, enums, delegates, sealed
            // classes and static (abstract+sealed) classes carry it; interfaces and
            // open/abstract classes do not. (Enums are emitted in their own loop above.)
            if (cls.IsSealed)
                flagBits.Add("DN2CPP_TF_SEALED");
            // IsByRefLike = ref struct (Span<T> and user ref structs).
            if (cls.IsByRefLike)
                flagBits.Add("DN2CPP_TF_BYREFLIKE");
            // IsNested = declared inside another type (metadata DeclaringType).
            if (IsNestedType(cls))
                flagBits.Add("DN2CPP_TF_NESTED");
            // Delegates: lets dn2cpp_object_gethashcode/_equals recognize a
            // delegate instance and dispatch the chain-aware delegate hash/
            // equality (delegates never wire the gethashcode/equals slots — see
            // the delegate carve-out in Compilation's override reach).
            if (cls.IsDelegate)
                flagBits.Add("DN2CPP_TF_DELEGATE");
            // reflection trimming removed this type's field/method/property tables. The bit is
            // what keeps the strip HONEST: a stripped type and a genuinely member-less one
            // are indistinguishable from the tables alone (nullptr, 0), so without it
            // GetMethods() would answer an empty array instead of throwing. The constructor
            // table has its own keep-set and marker (DN2CPP_TA_CTOR_ROWS_TRIMMED), so the bit
            // does not speak for GetConstructor/Activator. Field rows a backend named remain
            // and answer only an exact-name GetField.
            if (!_c.KeepsReflectionMetadata(cls))
                flagBits.Add("DN2CPP_TF_METADATA_STRIPPED");
            if (CarriesObjectMemberRows(cls))
                flagBits.Add("DN2CPP_TF_OBJECT_MEMBER_ROWS");
            // Abstract System.Array base. Array type-infos (ti_arr_<T> and the runtime's
            // built-in / dynamically-built handles) carry base=nullptr, so `(array) is
            // Array` / castclass reaches nothing on the base chain; this bit lets
            // dn2cpp_isinst recognize an abstract-Array target the way it recognizes
            // System.Object through the shared runtime handle.
            if (cls.FullName == "System.Array")
                flagBits.Add("DN2CPP_TF_SYSTEM_ARRAY");
            // The six NON-generic interfaces every array implements. Stamping the bit lets
            // dn2cpp_isinst answer `(array) is IList` / `is ICloneable` from the array source
            // + this target alone, independent of whether the lazy SZArray dispatch map was
            // wired — an un-enumerated array's interface table is empty, so the test would
            // silently answer False. The map still drives the actual dispatch when a visible
            // call site wires it.
            if (cls.FullName is "System.Collections.IEnumerable"
                or "System.Collections.ICollection"
                or "System.Collections.IList"
                or "System.ICloneable"
                or "System.Collections.IStructuralComparable"
                or "System.Collections.IStructuralEquatable")
                flagBits.Add("DN2CPP_TF_ARRAY_ITF");
            // The SZArrayEnumerable<object> wrapper the shared reference-element array
            // fallback table forwards into: its closed-generic interface rows
            // are element-erased (reference elements share one C++ layout), so the
            // runtime's dispatch walk may serve any all-reference-argument
            // instantiation of the same definition from them — the enumerator a
            // fallback GetEnumerator hands back is dispatched at the caller's element
            // typing (IEnumerator<Attribute>). Dispatch only; type tests never read it.
            if (_c.IsRefErasedItfWrapper(cls))
                flagBits.Add("DN2CPP_TF_REF_ERASED_ITF");
            // An opaque value-type shell whose CLR layout extent the model could not
            // compute: the shell stayed empty, so the instanceSize about to be stamped
            // from sizeof() reads 1 — the same number a genuinely field-less struct
            // stamps. The bit is what separates the two, so the size readers can throw
            // naming the type instead of handing managed code a 1 (see
            // CppEmitter._layoutUnknown, which the shell-pad site populates).
            if (_e.HasUnknownLayoutExtent(cls))
                flagBits.Add("DN2CPP_TF_LAYOUT_UNKNOWN");
            // The marshalling verdict, asked of EVERY emitted class, reference types
            // included: the runtime's "not a value type" arm refuses them, and for a class
            // carrying an explicit [StructLayout(Sequential)] that refusal would be a false
            // claim about .NET, which measures one. The classifier answers INEXACT for
            // exactly those, so the runtime raises the declared PlatformNotSupportedException
            // instead — hence the INEXACT test sits AHEAD of the value-type test in
            // dn2cpp_marshal_require_size. A closed generic and a primitive are answered
            // before any of these bits, so their stamps are inert.
            //
            // NOT_MARSHALABLE is the marshalled-layout model's verdict, because that model
            // walks the same rules .NET does and so can tell "auto-layout / a field with no
            // unmanaged form" from "a shape dn2cpp declines to place". MARSHAL_INEXACT has
            // its own source and a different meaning — "instanceSize is not the marshalled
            // size", what the COPY paths need — so a struct with a bool field is both: it
            // carries a marshalled size AND is inexact, i.e. Marshal.SizeOf answers 4 while
            // PtrToStructure still refuses.
            switch (_c.TopLevelMarshalExtent(cls).Verdict)
            {
                case MarshalSizeVerdict.Refused:
                    flagBits.Add("DN2CPP_TF_NOT_MARSHALABLE");
                    break;
            }
            if (_c.MarshalVerdictOf(cls) != MarshalVerdict.Exact)
                flagBits.Add("DN2CPP_TF_MARSHAL_INEXACT");
            // A canonical-world type-info (shared generics): not a CLR type, and in practice
            // always a canonical INTERFACE, since SkipsCanonicalMetadata keeps every other
            // canonical class's type-info from emitting at all. It is reachable from managed
            // code through exactly one door — the canonical ALIAS rows the interface tables
            // carry over the real rows' slots — and the bit is what lets the readers that
            // hand a row OUTWARD as a managed Type (Type.GetInterfaces / FindInterfaces)
            // drop it while the dispatch and type-test walks keep it.
            if (_e.IsCanonicalWorld(cls))
                flagBits.Add("DN2CPP_TF_SHARED_CANON");
            // A runtime-instantiation template level: canonical (not a CLR type,
            // never handed outward) yet fully rendered, plus the bit the runtime
            // MakeGenericType fallback keys its clone sources on. The clone strips
            // both bits.
            else if (_e.IsRuntimeTemplateLevel(cls))
            {
                flagBits.Add("DN2CPP_TF_SHARED_CANON");
                flagBits.Add("DN2CPP_TF_RUNTIME_TEMPLATE");
            }
            string flags = flagBits.Count == 0 ? "0" : string.Join(" | ", flagBits);
            var (fieldsExpr, fieldCount) = _fieldTabs.TryGetValue(cls, out var ftv) ? (ftv.Expr, ftv.Count) : ("nullptr", 0);
            var (methodsExpr, methodCount) = _methodTabs.TryGetValue(cls, out var mtv) ? (mtv.Expr, mtv.Count) : ("nullptr", 0);
            var (ctorsExpr, ctorCount) = _ctorTabs.TryGetValue(cls, out var ctv) ? (ctv.Expr, ctv.Count) : ("nullptr", 0);
            var (propsExpr, propCount) = _propTabs.TryGetValue(cls, out var ptv) ? (ptv.Expr, ptv.Count) : ("nullptr", 0);
            var (eventsExpr, eventCount) = _eventTabs.TryGetValue(cls, out var etv) ? (etv.Expr, etv.Count) : ("nullptr", 0);
            var (tIlAttrs, tToken) = TypeIlMeta(cls);
            var typeAttrs = BuildTypeAttributeTable(cls, tIlAttrs);
            // Generic reflection: a closed instantiation points at its shared
            // open-definition handle and lists its closed type arguments. Non-generic
            // types leave these 0 (trailing-member convention). (Gate mirrored by
            // NoteReflectedMemberTypes for array and enum type arguments.)
            string genDefExpr = "nullptr", genArgsExpr = "nullptr";
            string? typeName = (_e.IsCanonicalWorld(cls) || _e.IsRuntimeTemplateLevel(cls)) && cls.Context.TypeArgs.Length != 0
                ? TypeDefinitionDiagnosticName(cls)
                : Compilation.ReflectionTypeName(cls);
            int genArgCount = 0;
            if (!_e.IsCanonicalWorld(cls)
                && _e.GenericDefInfo(cls) is { } gdi && _e._genericDefSyms.TryGetValue(gdi.DefName, out var defSym))
            {
                genDefExpr = "&" + defSym;
                // A template's placeholder arguments have no handles to list; the
                // runtime clone stamps the real argument vector (the genericDef is
                // still wired — the receiver-derived rgctx walk anchors on it).
                if (!_e.IsRuntimeTemplateLevel(cls))
                {
                    genArgsExpr = GenericArgVector(cls);
                    genArgCount = cls.Context.TypeArgs.Length;
                    if (_e.UseStructuralTypeNames && genArgCount > 0 && CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is null)
                        typeName = null;
                }
            }
            var (nestedExpr, nestedCount) = NestedTypeTable(cls.Module, cls.Handle, cls.CppName);
            // Trailing rgctx member: the grouped instantiation's slot table
            // (see the rgctx tables above); every other type leaves it null.
            string rgctxExpr = _rgctxTableSyms.Contains(cls) ? $"rgctx_{cls.CppName}" : "nullptr";
            int activation = ActivationBits(cls);
            string? ensure = !cls.IsBeforeFieldInit || _c.ReflectionInvokeUsed || _c.NeedsRuntimeClassConstructor
                    || (cls.MembersReady && cls.InvalidStaticCctor is not null)
                ? _e.InitializerEnsure(cls) : null;
            // A runtime handle refuses only a declared initializer this image needed but
            // did not retain; an elided one counts as run.
            if (ensure is null && _c.NeedsRuntimeClassConstructor && !_c.ElidesInitializer(cls)
                && (activation & (DeclaredPublicCctor | DeclaredNonPublicCctor)) != 0)
                activation |= UnretainedCctor;
            _e.EmitTypeInfo(_sb, cls.CppTypeInfoDefName, new TypeMetadata {
                Native = _e._metadataNativeRows,
                Name = typeName, Base = baseExpr,
                InstanceSize = $"(int32_t)sizeof({cls.CppStructName})", Vtable = vt, Interfaces = itfs, InterfaceCount = interfaceCount,
                ToStringFn = toStr, HashFn = getHash, EqualsFn = equals, Flags = flags,
                Fields = fieldsExpr, FieldCount = fieldCount, Methods = methodsExpr, MethodCount = methodCount,
                Ctors = ctorsExpr, CtorCount = ctorCount, Props = propsExpr, PropCount = propCount,
                Events = eventsExpr, EventCount = eventCount,
                Initializer = _initializerRows.GetValueOrDefault(cls, "nullptr"),
                CustomAttrs = typeAttrs.Expr, CustomAttrCount = typeAttrs.Count, GenericDef = genDefExpr,
                GenericArgs = genArgsExpr, GenericArgCount = genArgCount, NestedTypes = nestedExpr, NestedCount = nestedCount,
                AssemblyName = string.IsNullOrEmpty(cls.Module.AssemblyName) ? null : cls.Module.AssemblyName, FinalizeFn = finalize, Rgctx = rgctxExpr, TypeObjectOwner = _e.TypeInfoRef(cls, "class Type companion"),
                IlAttrs = unchecked((uint)tIlAttrs), MetadataToken = tToken, DefaultMemberName = DefaultMemberName(cls), MarshalSize = _c.MarshalStampSize(cls),
                EventSourceName = EventSourceIdentity(cls)?.Name, EventSourceGuid = EventSourceIdentity(cls)?.Guid,
                Activation = activation,
                EnsureInitializer = ensure is null ? "nullptr" : "&" + ensure,
            });
            // A bind-kind type whose layout/vtable/metadata this emission knows: its handle
            // is the runtime's, so the metadata just rendered has to be copied INTO that
            // handle at startup. An OPAQUE one (System.Exception, System.AggregateException
            // — intrinsic, no fields, no vtable, and a runtime object layout the emitted
            // struct does not describe) is left alone: the runtime's own stub IS its truth.
            if (CoreIntrinsics.RuntimeTypeInfoSymbol(cls) is not null && !_e.IsOpaque(cls))
                _e._typeBinds.Add(cls);
        }
    }
}
