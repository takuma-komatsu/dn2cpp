using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal RuntimeImports? RuntimeImports { get; private set; }

    // Only the patch module contributes executable bodies. Reference PEs
    // describe imports, never extra modules to scan for roots or initializers.
    internal static Compilation ReadPatch(PEReader image, TranspileOptions options,
        string? entry, GenericContext? closed, RuntimeImports imports)
    {
        var model = new Compilation(options) { RuntimeImports = imports };
        model.LoadModule("<memory>", false, false, image);
        model.BuildModel(closed);
        var module = model.AppModule;
        int token = module.PE.PEHeaders.CorHeader!.EntryPointTokenOrRelativeVirtualAddress;
        foreach (var method in module.MethodMap.Values)
        {
            if (closed is null && (entry is null ? SRME.GetToken(method.Handle) == token
                    : method.DeclaringClass.FullName + "::" + method.Name == entry))
            {
                if (model.EntryPoint is not null)
                    throw new NotSupportedException($"RunIL: ambiguous entry method {entry}");
                model.EntryPoint = method;
                model.Reachable.Add(method);
            }
            if (closed is not null || method.IsVirtual || method.Name == ".cctor")
                model.Reachable.Add(method);
        }
        if (closed is null && model.EntryPoint is null)
            throw new NotSupportedException($"RunIL: missing entry {entry ?? "Main"} (specify Type::Method for a library)");

        // Follow just the intra-image call edges. The normal AOT reachability
        // pass would pull the entire compiler into every converter image.
        for (int i = 0; i < model.Reachable.Order.Count; ++i)
        {
            var method = model.Reachable.Order[i];
            if (method.Rva == 0)
                continue;
            foreach (var op in ILDecoder.Decode(module.PE.GetMethodBody(method.Rva).GetILBytes()!.ToImmutableArrayCompat()))
                if (op.OpCode is ILOpCode.Call or ILOpCode.Callvirt or ILOpCode.Newobj or ILOpCode.Ldftn
                    && SRME.EntityHandle(op.Token) is { Kind: HandleKind.MethodDefinition } target
                    && module.MethodMap.TryGetValue((MethodDefinitionHandle)target, out var called))
                    model.Reachable.Add(called);
        }
        return model;
    }
}

internal static partial class PatchConverter
{
    // Conversion is serialized by the native loader. Keep only the last
    // manifest, so different closures do not reparse every vtable and slot.
    private sealed class Contract
    {
        internal readonly string Json;
        internal readonly ulong Hash;
        internal readonly Dictionary<string, string> Instantiations;
        internal readonly Dictionary<string, string> Defaults;
        internal readonly Dictionary<string, List<string>> Vtables;
        internal readonly Dictionary<string, List<string>> Interfaces;

        internal Contract(string json, ulong expected)
        {
            RequireManifestVersion(json);
            Json = json;
            Hash = ReadManifestHash(json);
            if (Hash != expected)
                throw new NotSupportedException("RunIL: base ABI mismatch, use this image's base-abi.json");
            Instantiations = ReadManifestInstantiations(json);
            Defaults = ReadManifestDefaultRefs(json);
            Vtables = ReadManifestVtables(json);
            Interfaces = ReadManifestInterfaces(json);
        }
    }

    private static Contract? _lastContract;

    // The byte image is persistent. Import keys and field token/attribute
    // pairs are consumed during binding without extending the file format.
    internal static object[] ConvertRuntime(byte[] image, byte[][]? references, string manifest,
        string? entry, string[]? arguments, string? existingType, ulong expected)
    {
        ArgumentNullException.ThrowIfNull(image);
        var contract = _lastContract;
        if (contract is null || !ReferenceEquals(contract.Json, manifest))
            _lastContract = contract = new Contract(manifest, expected);
        var defaults = contract.Defaults;
        var imports = new RuntimeImports { ExistingType = existingType };
        if (references is not null)
        {
            foreach (var bytes in references)
            {
                ArgumentNullException.ThrowIfNull(bytes);
                using var pe = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(bytes));
                var reader = pe.GetMetadataReader();
                string name = reader.GetString(reader.GetAssemblyDefinition().Name);
                CheckDefaultRefSymmetry(new[] { name + ".dll" }, defaults);
                var types = new HashSet<string>(StringComparer.Ordinal);
                foreach (var type in reader.TypeDefinitions)
                {
                    string owner = RawSignatureProvider.TypeDefinitionName(reader, type);
                    types.Add(owner);
                    var definition = reader.GetTypeDefinition(type);
                    foreach (var method in definition.GetMethods())
                        types.Add(owner + "::method:" + reader.GetString(reader.GetMethodDefinition(method).Name));
                    foreach (var field in definition.GetFields())
                        types.Add(owner + "::field:" + reader.GetString(reader.GetFieldDefinition(field).Name));
                }
                if (!imports.References.TryAdd(name, types))
                    throw new NotSupportedException($"RunIL: duplicate reference {name}");
            }
        }
        GenericContext? closed = null;
        if (arguments is not null)
        {
            var args = new TypeDesc[arguments.Length];
            for (int i = 0; i < args.Length; i++)
                args[i] = Compilation.WellKnownPrimitive(arguments[i]) ?? TypeDesc.MakeExternal(arguments[i]);
            closed = entry is null ? new GenericContext(args, Array.Empty<TypeDesc>())
                : new GenericContext(Array.Empty<TypeDesc>(), args);
        }
        using var input = new PEReader(ImmutableCollectionsMarshal.AsImmutableArray(image));
        var compilation = Compilation.ReadPatch(input, new TranspileOptions
        {
            ExternalGenericResolver = (definition, args) =>
                imports.GenericType(definition, args,
                    ResolveExternalGeneric(contract.Instantiations, definition.ExternalName!, args)),
            ConvertingPatch = true,
            SharedGenerics = false,
        }, entry, closed, imports);
        CheckDefaultRefSymmetry(new[] { compilation.AppModule.AssemblyName + ".dll" }, defaults);
        var writer = new BpiWriter { Runtime = imports };
        byte[] blob = Bake(compilation, writer, contract.Vtables, contract.Interfaces,
            contract.Hash, 0, true, closed is not null);
        return new object[] { blob, imports.Bindings.ToArray(), imports.Fields.ToArray() };
    }
}

// Parallel to the in-memory import table. A binding names the scoped
// definition and ordered, closed arguments as pairs of assembly and name.
internal sealed class RuntimeImports
{
    internal string? ExistingType;
    internal readonly List<int> Fields = new();
    internal readonly Dictionary<string, HashSet<string>> References = new(StringComparer.Ordinal);
    internal readonly List<string[]?> Bindings = new();
    internal readonly Dictionary<string, string[]> Types = new(StringComparer.Ordinal);

    internal void Reference(TypeDesc owner, string member, string kind, bool genericMethod)
    {
        string assembly = owner.ExternalAssembly!;
        string name = owner.ExternalName!;
        if (genericMethod || !Compilation.IsFrameworkAssemblyName(assembly))
            Bind(name, new[] { assembly, name });
        if (References.TryGetValue(assembly, out var types)
            && !types.Contains(name + "::" + kind + ":" + member))
            throw new NotSupportedException($"RunIL: {assembly} is missing metadata for {name}::{member}");
    }

    private void Bind(string key, string[] binding)
    {
        if (Types.TryGetValue(key, out var other) && !other.SequenceEqual(binding))
            throw new NotSupportedException($"RunIL: ambiguous import {key}");
        Types[key] = binding;
    }

    internal TypeDesc GenericType(TypeDesc definition, TypeDesc[] arguments, TypeDesc? compiled)
    {
        // The manifest supplies a registry name, not the assembly identity
        // of each argument. Bind even compiled TypeSpecs by scoped handles.
        string key = compiled?.ExternalName ?? AbiContract.InstantiationKey(definition.ExternalName!, arguments);
        Bind(key, Describe(definition, arguments));
        return compiled ?? TypeDesc.MakeExternalGeneric(key, arguments);
    }

    // A MethodSpec's declaring type is already bound by its type import.
    internal string[] Describe(TypeDesc? owner, TypeDesc[] arguments)
    {
        int start = owner is null ? 0 : 2;
        var binding = new string[start + 2 * arguments.Length];
        void Append(int offset, TypeDesc type)
        {
            string assembly = type.ExternalAssembly ?? "";
            string name = type.Kind == TypeKind.Primitive ? "System." + type.Primitive
                : type.Kind == TypeKind.External ? type.ExternalName!
                : throw new NotSupportedException($"RunIL: unsupported generic argument {type}, pre-generate with --hotupdate-refs");
            if (References.TryGetValue(assembly, out var types) && !types.Contains(name))
                throw new NotSupportedException($"RunIL: {assembly} is missing metadata for {name}");
            binding[offset] = assembly;
            binding[offset + 1] = name;
        }
        if (owner is not null)
            Append(0, owner);
        for (int i = 0; i < arguments.Length; i++)
            Append(start + 2 * i, arguments[i]);
        return binding;
    }
}
