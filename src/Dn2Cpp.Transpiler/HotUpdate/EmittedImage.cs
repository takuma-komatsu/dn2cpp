using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

/// <summary>A converted image and what its loader reads beside the blob. <c>Bindings</c> runs
/// parallel to the import table: a live Type or member, a builder still without one, or null
/// for an array type. <c>Fields</c> holds a metadata row and attributes per field record.
/// <c>Types</c> holds per type record: token, attributes, vtable length of the base-image
/// ancestor (-1 when unknown) and the counts of what follows; then the interfaces the type
/// lists; per method implementation: declaration, body; per abstract slot of that ancestor:
/// slot, name; per property: name, attributes, token, type, getter, setter; per event: name,
/// attributes, token, type, adder, remover, raiser. An accessor or a body is a method record or
/// -1, a type or a declaration an EntityRef, a name an index into <c>Names</c>, which leads with
/// the assembly name and one reflection name per type. <c>Types</c> ends with the token of every
/// type and member that declares custom attributes, which the image does not carry; a method's
/// token with the sign bit stands for its parameters. <c>Tokens</c> and <c>Ancestors</c> hold per
/// type record its token and the manifest name of that ancestor.</summary>
internal sealed record EmittedImage(byte[] Blob, object?[] Bindings, int[] Fields, int[] Types, string[] Names,
    int[] Tokens, string?[] Ancestors);

internal static partial class PatchConverter
{
    /// <summary>Bakes every type and member of an image built in this process. Its reference
    /// tokens stand for the reflection objects <paramref name="resolve"/> answers.</summary>
    internal static EmittedImage ConvertEmitted(byte[] image, Func<int, object?> resolve)
    {
        // The runtime's own conversions enter s_conversion from inside its loader lock, so
        // nothing under it may call back into the loader.
        string manifest = EmitRuntime.Manifest();
        ulong hash = EmitRuntime.AbiHash();
        var imports = new RuntimeImports();
        var live = new EmittedReferences(imports, resolve);
        imports.Live = live;
        byte[] blob;
        lock (s_conversion)
        {
            var contract = ContractOf(manifest, hash);
            live.Vtables = contract.Vtables;
            live.AbstractSlots = contract.AbstractSlots;
            using var input = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
            var compilation = Compilation.ReadPatch(input, new TranspileOptions
            {
                ExternalGenericResolver = (definition, args) => imports.GenericType(definition, args,
                    ResolveExternalGeneric(contract.Instantiations, definition.ExternalName!, args, EmittedSuffix)),
                ConvertingPatch = true,
                SharedGenerics = false,
            }, null, GenericContext.Empty, imports);
            blob = Bake(compilation, new BpiWriter { Runtime = imports }, contract.Vtables, contract.Interfaces,
                contract.Hash, 0, true, retained: true);
        }
        return new EmittedImage(blob, live.Operands(), imports.Fields.ToArray(),
            live.Types.ToArray(), live.Names.ToArray(), live.Tokens.ToArray(), live.Ancestors.ToArray());
    }

    /// <summary>Ends the import key of a type of the image being converted. No other type has it, not
    /// even one of the same name in the base image (<see cref="LiveReferences.KeyOf"/>).</summary>
    internal const string EmittedSuffix = "#0";

    private static string EmittedName(ClassInfo type) => Compilation.ReflectionTypeName(type) + EmittedSuffix;

    internal static uint MethodRefOf(Compilation compilation, BpiWriter w, Dictionary<string, uint> typeImports,
        Dictionary<string, uint> methodImports, Dictionary<MethodInfo, uint> methodIndex, MethodInfo site, EntityHandle method) =>
        method.Kind == HandleKind.MethodDefinition ? methodIndex[site.Module.MethodMap[(MethodDefinitionHandle)method]]
            : ImportRef(ResolveCallImport(compilation, w, typeImports, methodImports, site, SRME.GetToken(method), false).ImportIdx);

    internal static uint TypeRefOf(Compilation compilation, BpiWriter w, Dictionary<string, uint> typeImports,
        Dictionary<ClassInfo, uint> typeIndex, TypeDesc type, string site, string what) =>
        EncodePosition(compilation, w, typeImports, typeIndex, type, site, what).EntityRef;
}

/// <summary>An array type, or a generic one with its arguments, over live types. Reflection
/// can load retained IL to close it, so it is made after the conversion.</summary>
internal sealed record ConstructedType(TypeDesc Type, TypeDesc[]? Arguments);

/// <summary>The reflection objects behind an emitted image's reference tokens. Every image with
/// the converter carries the base class; only Reflection.Emit allocates the implementation.</summary>
internal abstract class LiveReferences
{
    internal abstract object Member(int token);
    internal abstract string KeyOf(TypeReferenceHandle handle, string name);

    /// <summary>The type behind a type reference, possibly a builder.</summary>
    internal abstract Type? Find(TypeDesc type);

    /// <summary>The binding of an array type, or of a generic one with its arguments.</summary>
    internal abstract object Constructed(TypeDesc type, TypeDesc[]? arguments);

    /// <summary>The vtable slot of the base image a method overrides, 0xFFFF for none, or 0xFFFE
    /// where the loader has to compare types. It looks through the emitted classes between the
    /// two first.</summary>
    internal abstract uint OverriddenSlot(ClassInfo type, MethodInfo method);

    /// <summary>Writes the side table of the baked types.</summary>
    internal abstract void Describe(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<string, uint> methodImports,
        Dictionary<ClassInfo, uint> typeIndex, Dictionary<MethodInfo, uint> methodIndex, IEnumerable<ClassInfo> classes);
}

internal sealed class EmittedReferences : LiveReferences
{
    // The slots every vtable starts with, in order. Object itself has no layout in the manifest.
    private static readonly string[] s_objectSlots = ["Finalize():Void", "ToString():String", "Equals(Object):Boolean", "GetHashCode():Int32"];

    private readonly RuntimeImports _imports;
    private readonly Func<int, object?> _resolve;

    internal Dictionary<string, List<string>> Vtables = null!;
    internal Dictionary<string, List<string>> AbstractSlots = null!;
    internal readonly List<int> Types = new();
    internal readonly List<string> Names = new();
    internal readonly List<int> Tokens = new();
    internal readonly List<string?> Ancestors = new();

    internal EmittedReferences(RuntimeImports imports, Func<int, object?> resolve)
    {
        _imports = imports;
        _resolve = resolve;
        // A signature can state object without a type reference.
        imports.Types.Add("System.Object", typeof(object));
    }

    internal override object Member(int token) => _resolve(token)
        ?? throw new InvalidOperationException($"Emitted image: token {token:x8} has no operand");

    /// <summary>The import key of a type reference. A type of the base image keeps the name its
    /// manifest uses; any other gets one the manifest cannot contain.</summary>
    internal override string KeyOf(TypeReferenceHandle handle, string name)
    {
        var type = Member(SRME.GetToken(handle));
        for (int n = RuntimeEmit.IsEmitted((Type)type) ? 1 : 0; ; n++)
        {
            string key = n == 0 ? name : $"{name}#{n}";
            if (_imports.Types.TryAdd(key, type) || ReferenceEquals(_imports.Types[key], type))
                return key;
        }
    }

    internal override Type? Find(TypeDesc type) =>
        _imports.Types.TryGetValue(type.ExternalName!, out var live) ? live as Type : null;

    internal override object Constructed(TypeDesc type, TypeDesc[]? arguments) => new ConstructedType(type, arguments);

    /// <summary>The reflection object behind each import; null where the loader builds the type.</summary>
    internal object?[] Operands()
    {
        var operands = _imports.Bindings.ToArray();
        for (int i = 0; i < operands.Length; i++)
            operands[i] = operands[i] switch
            {
                ConstructedType type => Construct(type),
                { } operand => RuntimeEmit.OperandOf(operand),
                _ => null,
            };
        return operands;
    }

    private Type Construct(ConstructedType type)
    {
        if (type.Arguments is null)
            return TypeOf(type.Type);
        var arguments = new Type[type.Arguments.Length];
        for (int i = 0; i < arguments.Length; i++)
            arguments[i] = TypeOf(type.Arguments[i]);
        return EmitRuntime.MakeGenericType(TypeOf(type.Type), arguments);
    }

    private Type TypeOf(TypeDesc type) => type.Kind switch
    {
        TypeKind.Primitive => Type.GetType("System." + type.Primitive)!,
        TypeKind.SZArray => TypeOf(type.Element!).MakeArrayType(),
        TypeKind.MDArray => TypeOf(type.Element!).MakeArrayType(type.Rank),
        TypeKind.External or TypeKind.ExternalGeneric when _imports.Types.TryGetValue(type.ExternalName!, out var live) =>
            live is ConstructedType constructed ? Construct(constructed) : (Type)RuntimeEmit.OperandOf(live),
        TypeKind.Class => (Type)Member(SRME.GetToken(type.Class!.Handle)),
        _ => throw new NotSupportedException($"Emitted image: {type} is not supported inside a constructed type yet"),
    };

    // The manifest name of the nearest ancestor in the base image, or null for Object.
    private string? AncestorOf(ClassInfo type) =>
        PatchConverter.AotAncestorName(type) is not { } name ? null
            : _imports.Types.TryGetValue(name, out var live) && live is Type ancestor && RuntimeEmit.IsEmitted(ancestor)
                ? RuntimeEmit.AncestorOf(ancestor) : name;

    internal override uint OverriddenSlot(ClassInfo type, MethodInfo method)
    {
        if (!method.IsVirtual || method.IsNewSlot)
            return 0xFFFF;
        string key = method.SigKey;
        int slot = -1;
        if (AncestorOf(type) is { } name && Vtables.TryGetValue(name, out var slots))
        {
            slot = slots.LastIndexOf(key);
            // The manifest can spell a type of the signature another way: a nested one without
            // the type around it, a generic one of the runtime by its mangled name.
            if (slot < 0 && slots.Exists(s => s.StartsWith(method.Name + "(", StringComparison.Ordinal)))
                return 0xFFFE;
        }
        if (slot < 0)
            slot = Array.IndexOf(s_objectSlots, key);
        return slot < 0 ? 0xFFFF : (uint)slot;
    }

    internal override void Describe(Compilation compilation, BpiWriter w,
        Dictionary<string, uint> typeImports, Dictionary<string, uint> methodImports,
        Dictionary<ClassInfo, uint> typeIndex, Dictionary<MethodInfo, uint> methodIndex, IEnumerable<ClassInfo> classes)
    {
        var module = compilation.AppModule;
        var reader = module.Reader;
        Names.Add(module.AssemblyName);
        foreach (var c in classes)
            Names.Add(RawSignatureProvider.TypeDefinitionName(reader, c.Handle));

        int Text(string text)
        {
            Names.Add(text);
            return Names.Count - 1;
        }
        int Name(StringHandle name) => Text(reader.GetString(name));
        TypeDesc TypeOf(EntityHandle handle, ClassInfo c) => handle.Kind switch
        {
            HandleKind.TypeDefinition => compilation.GetTypeDescForDefinition(module, (TypeDefinitionHandle)handle),
            HandleKind.TypeReference => compilation.ExternalTypeRef(module, (TypeReferenceHandle)handle),
            _ => reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(compilation.SigProvider, c.Context),
        };
        int Accessor(MethodDefinitionHandle handle) =>
            !handle.IsNil && methodIndex.TryGetValue(module.MethodMap[handle], out uint index) ? (int)index : -1;

        foreach (var c in classes)
        {
            var definition = reader.GetTypeDefinition(c.Handle);
            var properties = definition.GetProperties();
            var events = definition.GetEvents();
            var interfaces = definition.GetInterfaceImplementations();
            var implementations = definition.GetMethodImplementations();
            string? ancestor = AncestorOf(c);
            Tokens.Add(SRME.GetToken(c.Handle));
            Ancestors.Add(ancestor);
            var layout = ancestor is null ? null : Vtables.GetValueOrDefault(ancestor);
            var abstracts = ancestor is null ? null : AbstractSlots.GetValueOrDefault(ancestor);
            Types.AddRange([SRME.GetToken(c.Handle), (int)definition.Attributes, ancestor is null ? 0 : layout?.Count ?? -1,
                interfaces.Count, implementations.Count, abstracts?.Count ?? 0, properties.Count, events.Count]);
            foreach (var handle in interfaces)
                Types.Add(unchecked((int)PatchConverter.TypeRefOf(compilation, w, typeImports, typeIndex,
                    TypeOf(reader.GetInterfaceImplementation(handle).Interface, c), c.FullName, "interface")));
            foreach (var handle in implementations)
            {
                var row = reader.GetMethodImplementation(handle);
                var body = module.MethodMap[(MethodDefinitionHandle)row.MethodBody];
                Types.Add(unchecked((int)PatchConverter.MethodRefOf(compilation, w, typeImports, methodImports,
                    methodIndex, body, row.MethodDeclaration)));
                Types.Add((int)methodIndex[body]);
            }
            foreach (string slot in abstracts ?? [])
            {
                int index = int.Parse(slot, CultureInfo.InvariantCulture);
                Types.Add(index);
                Types.Add(Text(layout![index].Substring(0, layout[index].IndexOf('('))));
            }
            foreach (var handle in properties)
            {
                var property = reader.GetPropertyDefinition(handle);
                var type = property.DecodeSignature(compilation.SigProvider, c.Context).ReturnType;
                uint typeRef = PatchConverter.TypeRefOf(compilation, w, typeImports, typeIndex, type, c.FullName, "property");
                var accessors = property.GetAccessors();
                Types.AddRange([Name(property.Name), (int)property.Attributes, SRME.GetToken(handle),
                    unchecked((int)typeRef), Accessor(accessors.Getter), Accessor(accessors.Setter)]);
            }
            foreach (var handle in events)
            {
                var row = reader.GetEventDefinition(handle);
                uint typeRef = PatchConverter.TypeRefOf(compilation, w, typeImports, typeIndex, TypeOf(row.Type, c), c.FullName, "event");
                var accessors = row.GetAccessors();
                Types.AddRange([Name(row.Name), (int)row.Attributes, SRME.GetToken(handle),
                    unchecked((int)typeRef), Accessor(accessors.Adder), Accessor(accessors.Remover), Accessor(accessors.Raiser)]);
            }
        }
        foreach (var handle in reader.CustomAttributes)
        {
            var parent = reader.GetCustomAttribute(handle).Parent;
            if (parent.Kind is HandleKind.TypeDefinition or HandleKind.MethodDefinition or HandleKind.FieldDefinition
                or HandleKind.PropertyDefinition or HandleKind.EventDefinition)
                Types.Add(SRME.GetToken(parent));
        }
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            foreach (var parameter in method.GetParameters())
                if (reader.GetParameter(parameter).GetCustomAttributes().Count != 0)
                    Types.Add(SRME.GetToken(handle) | int.MinValue);
            int modifiers = compilation.RuntimeImports!.Modifiers;
            method.DecodeSignature(compilation.SigProvider, GenericContext.Empty);
            if (compilation.RuntimeImports.Modifiers != modifiers)
                Types.Add(SRME.GetToken(handle) | 1 << 30);
        }
    }
}
