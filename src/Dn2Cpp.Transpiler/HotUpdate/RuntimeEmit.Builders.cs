using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;
using ReflectedField = System.Reflection.FieldInfo;
using ReflectedMethod = System.Reflection.MethodInfo;
using ReflectedModule = System.Reflection.Module;

namespace Dn2Cpp;

/// <summary>The assembly a program defines. It only names things: each top-level type lives in
/// an image of its own, because a type is usable as soon as it is created.</summary>
internal sealed class EmitAssembly : AssemblyBuilder
{
    private readonly AssemblyName _name;
    private EmitModule? _module;

    internal EmitAssembly(AssemblyName name)
    {
        _name = (AssemblyName)name.Clone();
        // What the runtime reports for a name that leaves them open.
        _name.Version ??= new Version(0, 0, 0, 0);
        _name.CultureInfo ??= CultureInfo.InvariantCulture;
        if (_name.GetPublicKeyToken() is null)
            _name.SetPublicKeyToken([]);
    }

    public override string FullName => _name.FullName;
    public override AssemblyName GetName(bool copiedName) => (AssemblyName)_name.Clone();
    public override ReflectedModule ManifestModule => _module
        ?? throw new InvalidOperationException("The dynamic assembly has no module");
    public override ReflectedModule[] GetModules(bool getResourceModules) => _module is null ? [] : [_module];

    [RequiresUnreferencedCode("Types might be removed")]
    public override Type[] GetTypes() => _module?.GetTypes() ?? [];

    [RequiresUnreferencedCode("Types might be removed")]
    public override Type? GetType(string name, bool throwOnError, bool ignoreCase)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _module?.GetType(name, throwOnError, ignoreCase) ?? (throwOnError
            ? throw new TypeLoadException($"Could not load type '{name}' from assembly '{FullName}'.") : null);
    }

    protected override ModuleBuilder DefineDynamicModuleCore(string name)
    {
        if (_module is not null)
            throw new InvalidOperationException("Dynamic assemblies support one module");
        return _module = new EmitModule(this, name);
    }

    // The manifest module answers to one fixed name, whatever name defined it.
    protected override ModuleBuilder? GetDynamicModuleCore(string name) =>
        name == EmitModule.ManifestName ? _module : null;

    protected override void SetCustomAttributeCore(ConstructorInfo con, ReadOnlySpan<byte> binaryAttribute)
    {
    }
}

internal sealed class EmitModule : ModuleBuilder
{
    internal const string ManifestName = "RefEmit_InMemoryManifestModule";

    private readonly EmitAssembly _assembly;
    private readonly string _name;
    private readonly List<EmitUnit> _units = new();

    internal EmitModule(EmitAssembly assembly, string name)
    {
        _assembly = assembly;
        _name = name;
    }

    public override Assembly Assembly => _assembly;
    public override string Name => "<In Memory Module>";
    public override string ScopeName => _name;
    public override string FullyQualifiedName => ManifestName;

    protected override TypeBuilder DefineTypeCore(string name, TypeAttributes attr,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type? parent, Type[]? interfaces, PackingSize packingSize, int typesize)
    {
        lock (RuntimeEmit.Gate)
        {
            foreach (var defined in _units)
                if (((TypeBuilder)defined.Definitions[0]!).FullName == name)
                    throw new ArgumentException("Duplicate type name within an assembly.");
            var unit = new EmitUnit(_assembly.GetName(false), _name, null);
            var type = unit.Module.DefineType(name, attr, parent, packingSize, typesize);
            if (interfaces is not null)
                foreach (var implemented in interfaces)
                    type.AddInterfaceImplementation(implemented);
            _units.Add(unit);
            return type;
        }
    }

    [RequiresUnreferencedCode("Types might be removed")]
    public override Type[] GetTypes()
    {
        lock (RuntimeEmit.Gate)
        {
            var types = new List<Type>();
            foreach (var unit in _units)
                foreach (TypeBuilder type in unit.Definitions)
                    types.Add((Type)RuntimeEmit.Live(type));
            return types.ToArray();
        }
    }

    [RequiresUnreferencedCode("Types might be removed")]
    public override Type? GetType(string className, bool throwOnError, bool ignoreCase)
    {
        ArgumentException.ThrowIfNullOrEmpty(className);
        foreach (var type in GetTypes())
            if (string.Equals(type.FullName, className, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                return type;
        return throwOnError
            ? throw new TypeLoadException($"Could not load type '{className}' from assembly '{_assembly.FullName}'.") : null;
    }

    protected override void CreateGlobalFunctionsCore()
    {
    }

    protected override void SetCustomAttributeCore(ConstructorInfo con, ReadOnlySpan<byte> binaryAttribute)
    {
    }

    private static NotSupportedException Unsupported(string member) =>
        new($"ModuleBuilder.{member} is not supported by the runtime converter");

    protected override EnumBuilder DefineEnumCore(string name, TypeAttributes visibility, Type underlyingType) =>
        throw Unsupported(nameof(DefineEnum));

    protected override MethodBuilder DefineGlobalMethodCore(string name, MethodAttributes attributes,
        CallingConventions callingConvention, Type? returnType, Type[]? requiredReturnTypeCustomModifiers,
        Type[]? optionalReturnTypeCustomModifiers, Type[]? parameterTypes, Type[][]? requiredParameterTypeCustomModifiers,
        Type[][]? optionalParameterTypeCustomModifiers) =>
        throw Unsupported(nameof(DefineGlobalMethod));

    protected override FieldBuilder DefineInitializedDataCore(string name, byte[] data, FieldAttributes attributes) =>
        throw Unsupported(nameof(DefineInitializedData));

    protected override FieldBuilder DefineUninitializedDataCore(string name, int size, FieldAttributes attributes) =>
        throw Unsupported(nameof(DefineUninitializedData));

    [RequiresUnreferencedCode("P/Invoke marshalling may dynamically access members that could be trimmed.")]
    protected override MethodBuilder DefinePInvokeMethodCore(string name, string dllName, string entryName,
        MethodAttributes attributes, CallingConventions callingConvention, Type? returnType, Type[]? parameterTypes,
        CallingConvention nativeCallConv, CharSet nativeCharSet) =>
        throw Unsupported(nameof(DefinePInvokeMethod));

    protected override ReflectedMethod GetArrayMethodCore(Type arrayClass, string methodName,
        CallingConventions callingConvention, Type? returnType, Type[]? parameterTypes) =>
        throw Unsupported(nameof(GetArrayMethod));

    // Every type has a metadata image of its own, so no token is valid module-wide.
    public override int GetTypeMetadataToken(Type type) => throw Unsupported(nameof(GetTypeMetadataToken));
    public override int GetFieldMetadataToken(ReflectedField field) => throw Unsupported(nameof(GetFieldMetadataToken));
    public override int GetMethodMetadataToken(ReflectedMethod method) => throw Unsupported(nameof(GetMethodMetadataToken));
    public override int GetMethodMetadataToken(ConstructorInfo constructor) => throw Unsupported(nameof(GetMethodMetadataToken));
    public override int GetSignatureMetadataToken(SignatureHelper signature) => throw Unsupported(nameof(GetSignatureMetadataToken));
    public override int GetStringMetadataToken(string stringConstant) => throw Unsupported(nameof(GetStringMetadataToken));
}

/// <summary>One image: a top-level type with its nested types, or the host of one DynamicMethod.
/// The stock persisted builders write it to memory once; it is never unloaded.</summary>
internal sealed class EmitUnit
{
    private const string ModuleImplementation = "System.Reflection.Emit.ModuleBuilderImpl";
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly ConditionalWeakTable<ReflectedModule, EmitUnit> s_units = new();
    // Every created type, with the manifest name of its nearest ancestor in the base image.
    private static readonly Dictionary<Type, string?> s_live = new();
    // The builders of the types that images name but nobody created yet.
    private static readonly Dictionary<Type, TypeBuilder> s_declared = new();

    private readonly PersistedAssemblyBuilder _assembly;
    private byte[]? _image;
    private Dictionary<int, object>? _operands;
    private Dictionary<int, Type>? _types;
    private Dictionary<TypeBuilder, Type>? _declared;
    private bool _creating;

    internal readonly ModuleBuilder Module;
    internal readonly EmitMethod? Method;

    internal EmitUnit(AssemblyName assembly, string module, EmitMethod? method)
    {
        _assembly = new PersistedAssemblyBuilder(assembly, typeof(object).Assembly);
        Module = _assembly.DefineDynamicModule(module);
        Method = method;
        s_units.Add(Module, this);
    }

    internal static EmitUnit? Of(ReflectedModule module) => s_units.TryGetValue(module, out var unit) ? unit : null;

    internal static bool IsLive(Type type) => s_live.ContainsKey(type);

    internal static string? AncestorOf(Type type) => s_live[type];

    /// <summary>The builder behind a declared handle, or null once the type is created.</summary>
    internal static TypeBuilder? BuilderOf(Type declared) => s_declared.GetValueOrDefault(declared);

    internal TypeInfo Create(TypeBuilder builder, TypeInfo created)
    {
        // Completing the unit's other types comes back here.
        if (_creating)
            return created;
        foreach (TypeBuilder type in Definitions)
            if (type.DeclaringType is null && !ReferenceEquals(type, Definitions[0]))
                throw new NotSupportedException(
                    $"Emitted type {type.FullName}: TypeBuilder.Module holds one type, define this one on the ModuleBuilder of the assembly");
        Bake();
        return TypeOf(builder)!.GetTypeInfo();
    }

    internal void Bake()
    {
        if (_types is not null)
            return;
        if (_image is null)
        {
            _creating = true;
            try
            {
                foreach (TypeBuilder type in Definitions)
                    type.CreateTypeInfo();
            }
            finally
            {
                _creating = false;
            }
            var stream = new MemoryStream();
            _assembly.Save(stream);
            _operands = ReadOperands();
            _image = stream.ToArray();
        }
        foreach (TypeBuilder type in Definitions)
        {
            // The converter's model lists no generic definition, so it could not refuse one.
            if (type.IsGenericTypeDefinition)
                throw new NotSupportedException($"Emitted type {type.FullName}: a generic type is not supported yet");
            RequireCreated(type.BaseType);
            // Asking a builder adds its base's interfaces to the ones it saves.
            foreach (var implemented in type.GetInterfaces())
                RequireCreated(implemented);
        }
        var operands = _operands!;
        var converted = PatchConverter.ConvertEmitted(_image,
            token => operands.TryGetValue(token, out var operand) ? RuntimeEmit.Live(operand) : DefinedType(token));
        var declared = new Type?[converted.Tokens.Length];
        if (_declared is not null)
            foreach (var (builder, type) in _declared)
                declared[Array.IndexOf(converted.Tokens, builder.MetadataToken)] = type;
        var loaded = EmitRuntime.Load(converted.Blob, converted.Bindings, converted.Fields, converted.Types,
            converted.Names, declared);
        var types = new Dictionary<int, Type>();
        for (int i = 0; i < loaded.Length; i++)
        {
            types.Add(converted.Tokens[i], loaded[i]);
            s_live.Add(loaded[i], converted.Ancestors[i]);
        }
        _types = types;
        foreach (var type in declared)
            if (type is not null)
                s_declared.Remove(type);
        _declared = null;
        _image = null;
        _operands = null;
    }

    // A type is laid out over its base and interfaces, so those come first. Every other
    // reference can wait until it is used.
    private void RequireCreated(Type? type)
    {
        if (type is TypeBuilder builder && Of(builder.Module) is { } unit && unit != this && unit.TypeOf(builder) is null)
            throw RuntimeEmit.NotCreated(builder);
    }

    private Type? DefinedType(int token)
    {
        foreach (TypeBuilder type in Definitions)
            if (type.MetadataToken == token)
                return Declare(type);
        return null;
    }

    /// <summary>The live type, or the handle that stands for it until it is created. Creating
    /// the type completes the same handle.</summary>
    internal Type Declare(TypeBuilder type)
    {
        if (TypeOf(type) is { } live)
            return live;
        _declared ??= new();
        if (!_declared.TryGetValue(type, out var declared))
        {
            _declared.Add(type, declared = EmitRuntime.Declare(type.FullName!));
            s_declared.Add(declared, type);
        }
        return declared;
    }

    // The engine keeps the object behind every reference token it wrote.
    private Dictionary<int, object> ReadOperands()
    {
        var operands = new Dictionary<int, object>();
        foreach (var (type, handle) in (Dictionary<Type, EntityHandle>)ModuleField("_typeReferences"))
            operands[SRME.GetToken(handle)] = type;
        foreach (var (member, handle) in (Dictionary<object, EntityHandle>)ModuleField("_memberReferences"))
            operands[SRME.GetToken(handle)] = member;
        return operands;
    }

    /// <summary>The builders of the image: the top-level type, then the nested ones.</summary>
    internal IList Definitions => (IList)ModuleField("_typeDefinitions");

    [DynamicDependency("_typeDefinitions", ModuleImplementation, "System.Reflection.Emit")]
    [DynamicDependency("_typeReferences", ModuleImplementation, "System.Reflection.Emit")]
    [DynamicDependency("_memberReferences", ModuleImplementation, "System.Reflection.Emit")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The dependencies above keep the fields")]
    private object ModuleField(string name) =>
        Module.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Module)!;

    internal Type? TypeOf(TypeBuilder type) =>
        _types is not null && _types.TryGetValue(type.MetadataToken, out var live) ? live : null;

    // The loader numbers the rows of an image on from the last one's, all by one distance.
    private static bool SameRow(MemberInfo candidate, Type live, MemberInfo member, TypeBuilder type) =>
        candidate.MetadataToken - live.MetadataToken == member.MetadataToken - type.MetadataToken;

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Emitted types keep every member")]
    internal ReflectedMethod? MethodOf(MethodBuilder method)
    {
        var type = (TypeBuilder)method.DeclaringType!;
        if (TypeOf(type) is { } live)
            foreach (var candidate in live.GetMethods(Declared))
                if (SameRow(candidate, live, method, type))
                    return candidate;
        return null;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Emitted types keep every member")]
    internal ConstructorInfo? ConstructorOf(ConstructorBuilder constructor)
    {
        var type = (TypeBuilder)constructor.DeclaringType!;
        if (TypeOf(type) is { } live)
            foreach (var candidate in live.GetConstructors(Declared))
                if (SameRow(candidate, live, constructor, type))
                    return candidate;
        return null;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Emitted types keep every member")]
    internal ReflectedField? FieldOf(FieldBuilder field)
    {
        var type = (TypeBuilder)field.DeclaringType!;
        if (TypeOf(type) is { } live)
            foreach (var candidate in live.GetFields(Declared))
                if (SameRow(candidate, live, field, type))
                    return candidate;
        return null;
    }
}
