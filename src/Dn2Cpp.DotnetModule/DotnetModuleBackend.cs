using System.Text;

namespace Dn2Cpp.DotnetModule;

/// <summary>Godot .NET-module backend: emits the <c>godotsharp_game_main_init</c>
/// export the engine's mono module loads as a NativeAOT-style drop-in, bootstrapping
/// the transpiled real GodotSharp bridge (NativeFuncs / ManagedCallbacks /
/// ScriptManagerBridge) instead of a console <c>main</c> or GDExtension tables.
/// The input is the game assembly built by the real Godot.NET.Sdk, transpiled
/// against the real GodotSharp.dll (passed with -r); no shims are involved.</summary>
internal sealed class DotnetModuleBackend : IEmitBackend
{
    private readonly bool _trimGodotClasses;
    private readonly IReadOnlyList<string> _godotClassRoots;

    public DotnetModuleBackend(bool trimGodotClasses = false, IReadOnlyList<string>? godotClassRoots = null)
    {
        _trimGodotClasses = trimGodotClasses;
        _godotClassRoots = godotClassRoots ?? Array.Empty<string>();
    }

    /// <summary>Real GodotSharp's engine interop surface: one declaration per slot of
    /// the table, each invoking its <c>delegate* unmanaged</c> field by <c>calli</c>.</summary>
    private const string NativeFuncsType = "Godot.NativeInterop.NativeFuncs";
    private const string SyncContextType = "Godot.GodotSynchronizationContext";
    private const string NativeStringType = "Godot.NativeInterop.godot_string";
    private const string NativeStringNameType = "Godot.NativeInterop.godot_string_name";
    private const string NativePackedStringArrayType = "Godot.NativeInterop.godot_packed_string_array";
    private const string MarshalingLayoutCallback = "godotsharp_initialize_marshaling_information";
    private const string StringSizeCallback = "godotsharp_string_size";
    private const string PackedStringSizeCallback = "godotsharp_packed_string_array_size";
    private const string ScriptTrampolineType = "GodotInternal";
    private const string CollectScriptTrampolines = "GetGodotClassTrampolines";
    private const string ScriptTrampolineTypeGetter = "GetGodotClassGodotInternalType";
    private static readonly (string Type, string Method, int Parameters) s_initialize = (NativeFuncsType, "Initialize", 2);
    private static readonly (string Type, string Method, int Parameters) s_initializeMarshaling =
        ("Godot.NativeInterop.Marshaling", "Initialize", 0);
    private static readonly (string Type, string Method, int Parameters) s_createCallbacks = ("Godot.Bridge.ManagedCallbacks", "Create", 1);
    private static readonly (string Type, string Method, int Parameters) s_lookupScripts = ("Godot.Bridge.ScriptManagerBridge", "LookupScriptsInAssembly", 1);
    private static readonly (string Type, string Method, int Parameters) s_syncCtor = (SyncContextType, ".ctor", 0);
    private static readonly (string Type, string Method, int Parameters) s_syncExecute = (SyncContextType, "ExecutePendingContinuations", 0);
    private static readonly (string Type, string Method, int Parameters) s_syncPost = (SyncContextType, "Post", 2);
    private static readonly (string Type, string Method, int Parameters) s_syncSend = (SyncContextType, "Send", 2);
    private static readonly (string Type, string Method, int Parameters) s_logException = ("Godot.NativeInterop.ExceptionUtils", "LogException", 1);
    private static readonly (string Type, string Method, int Parameters) s_pushError = ("Godot.NativeInterop.ExceptionUtils", "PushError", 1);
    private static readonly (string Parent, string Name) s_unmanagedCallbacks = (NativeFuncsType, "UnmanagedCallbacks");

    private static bool UsesMarshalingOffsets(Version version) => version switch
    {
        { Major: 4, Minor: 7, Build: 2, Revision: 0 } => false,
        { Major: 4, Minor: 8, Build: 0, Revision: 0 } => true,
        _ => throw new NotSupportedException("--dotnet-module: unsupported GodotSharp version "
            + version + "; use matching Godot 4.7.2-stable or 4.8-stable assemblies and templates."),
    };

    public void ConfigureILDiet(ILDietRootPolicy policy, IReadOnlyList<string> paths, TranspileOptions options)
    {
        if (options.HotupdateBase)
            return;
        var metadata = new GodotILDietMetadata(paths);
        policy.RewriteAssemblies.Add("GodotSharp");
        foreach (string assembly in metadata.Assemblies)
            if (assembly != "GodotSharp")
                policy.ConditionalMembers.Add((assembly, "Godot.GodotObject"));
        policy.SuppressedSeedTypes.AddRange(metadata.GeneratedScriptHelpers());
        policy.RegistrationAttributes.Add(("GodotSharp", "Godot.AssemblyHasScriptsAttribute"));
        // The parameterless registration contract scans every top-level script;
        // project discovery cannot narrow the set that the runtime registers.
        policy.TypeRoots.AddRange(metadata.LookupScriptTypes());
        policy.ConstructorRegistries.Add(("GodotSharp", "Godot.Constructors", ".cctor"));
        foreach (string type in new[] { "Godot.GodotObject", "Godot.RefCounted" }.Concat(_godotClassRoots))
        {
            if (!metadata.IsEngineWrapper(type))
                throw new NotSupportedException("--dotnet-module: engine wrapper " + type
                    + " not found in GodotSharp (check --godot-class-root and the GodotSharp reference)");
            policy.TypeRoots.Add(("GodotSharp", type));
        }
        foreach (var root in new[] { s_initialize, s_createCallbacks, s_lookupScripts,
            s_syncCtor, s_syncExecute, s_syncPost, s_syncSend, s_logException, s_pushError })
            policy.MethodRoots.Add(("GodotSharp", root.Type, root.Method));
        if (metadata.GodotSharpVersion is { } version && UsesMarshalingOffsets(version))
        {
            policy.MethodRoots.Add(("GodotSharp", s_initializeMarshaling.Type, s_initializeMarshaling.Method));
            policy.ConditionalNestedMethods.Add((ScriptTrampolineType, CollectScriptTrampolines));
        }
        foreach (string type in new[] { NativeStringType, NativeStringNameType, NativePackedStringArrayType,
            s_unmanagedCallbacks.Parent + "+" + s_unmanagedCallbacks.Name })
            policy.TypeRoots.Add(("GodotSharp", type));
        GodotProjectScripts.Configure(policy, metadata, options);
    }

    public bool CompactStaticDelegateRegistry(MethodInfo method) =>
        method is { Name: ".cctor", IsStatic: true, Module.AssemblyName: "GodotSharp",
            DeclaringClass.FullName: "Godot.Constructors" };

    public string RuntimeHeader => "dn2cpp_dotnetmodule.h";

    public ICallIntrinsics? CallIntrinsics { get; } = new DotnetModuleCallIntrinsics();

    /// <summary>Real-GodotSharp cuts (merged into the bounded-method set — subtree
    /// cut at reachability, call/ldftn sites neutralized). On the embedded game
    /// path the ALC-reload machinery is runtime-dead
    /// (AlcReloadCfg.IsAlcReloadingEnabled is only ever set by the hostfxr editor
    /// host), so cutting these roots keeps AssemblyLoadContext /
    /// ConditionalWeakTable / DependentHandle out of the tree.
    ///
    /// <para>Stack-frame decoration is deliberately NOT cut: StackTrace / StackFrame are
    /// core degraded intrinsics, so GodotSharp's DebuggingUtils / ExceptionUtils reach the
    /// same answers by running. GD.PushError/PushWarning still deliver the message; only
    /// the caller file/line/method decoration degrades, there being no stack to walk.</para></summary>
    private static readonly (string Type, string Method)[] s_boundedMethods =
    {
        // ALC-reload bookkeeping registries (would subscribe OnAlcUnloading): no-op.
        ("Godot.Bridge.ScriptManagerBridge", "AddTypeForAlcReloading"),
        ("Godot.Bridge.ScriptManagerBridge", "TrackAlcForUnloading"),
        // GodotPlugins.Game.Main's engine-handle DllImport resolver body (reached
        // only as the delegate target of the NativeLibrary.SetDllImportResolver
        // registration, itself cut lane-neutrally in CoreIntrinsics; its Windows
        // arm calls Win32.GetModuleHandle, an unmodeled InternalCall).
        ("Godot.NativeInterop.GodotDllImportResolver", "OnResolveDllImport"),
        // --- ManagedCallbacks cuts (the engine's mono-module callback table takes
        // the address of these; a cut entry becomes a no-op stub with the same
        // shape — see the bounded branch of Ldftn in MethodCompiler). Each is
        // editor/debugger-only machinery on the embedded game path:
        // the ALC-reload script-reload callback (scans loaded assemblies via
        // AppDomain.GetAssemblies; reloading is permanently off, like the
        // AddTypeForAlcReloading/TrackAlcForUnloading cuts above);
        ("Godot.Bridge.ScriptManagerBridge", "TryReloadRegisteredScriptWithClass"),
        // the delegate serialization callbacks (Delegate.Method/GetInvocationList
        // reflection + BinaryWriter persistence, for editor-reload state). The Try*
        // pair reports false, which the engine handles as an unserializable
        // delegate. The rest of the DelegateUtils family (DelegateEquals /
        // DelegateHash / GetArgumentCount / InvokeWithVariantArgs) transpiles REAL —
        // engine-side Callable identity, dedup and dispatch need it.
        ("Godot.DelegateUtils", "TrySerializeDelegateWithGCHandle"),
        ("Godot.DelegateUtils", "TryDeserializeDelegateWithGCHandle"),
        // the inner (non-GCHandle) serialize pair called by the generated
        // SaveGodotObjectData/RestoreGodotObjectData overrides of a [Signal] script
        // class (editor hot-reload state capture, dead on the embedded game path).
        // Cutting here keeps the Delegate.Method/BinaryWriter/AppDomain subtree out
        // while the runtime delegate callbacks stay real.
        ("Godot.DelegateUtils", "TrySerializeDelegate"),
        ("Godot.DelegateUtils", "TryDeserializeDelegate"),
        // GD.OnCoreApiAssemblyLoaded's task-scheduler install (main-thread
        // continuation marshalling). Un-cutting is impossible, not merely
        // undesirable: GodotTaskScheduler derives from the intrinsic-mapped
        // System.Threading.Tasks.TaskScheduler (an opaque Dn2CppObject* with no
        // fields, vtable or layout), so no transpiled class can extend it. Its job
        // is mirrored natively instead — GodotTaskScheduler's two-stage Activate
        // maps to the two per-frame main-thread calls in the host's frame callback:
        // dn2cpp_sched_pump() and the SynchronizationContext drain (EmitEpilogue's
        // dn2cpp_dm_sync_ctx owns the singleton the cut install would have created).
        // With the install cut the scheduler stays null and the per-frame Activate
        // is unreachable, so cut it too and TaskScheduler.TryExecuteTask with its
        // ConditionalWeakTable/DependentHandle subtree stays out of the tree.
        ("Godot.Dispatcher", "InitializeDefaultGodotTaskScheduler"),
        ("Godot.GodotTaskScheduler", "Activate"),
        // Dispatcher.SynchronizationContext's real getter reads the cut
        // scheduler's field (NRE by construction here). Call sites are
        // intercepted first (DotnetModuleCallIntrinsics pushes the native
        // singleton), so like the CustomGCHandle rows this bound only cuts the
        // body; the call never sees the neutralization.
        ("Godot.Dispatcher", "get_SynchronizationContext"),
        // Variant -> GodotObject[] conversion builds the typed array via
        // Activator.CreateInstance(arrayType, length) — runtime array creation from
        // a Type, which dn2cpp does not model; the converter reports null for that
        // rare target shape. (RuntimeTypeConversionHelper is in the global namespace.)
        ("RuntimeTypeConversionHelper", "<ConvertToObjectOfType>g__ConvertToSystemArrayOfGodotObject|3_0"),
        // Delegate collectibility scan (walks GetInvocationList + Method
        // reflection). An AOT image has no collectible AssemblyLoadContext, so
        // "not collectible" is the permanently-correct answer, not a degrade.
        ("Godot.DelegateUtils", "IsDelegateCollectible"),
    };

    /// <summary>The cuts above, plus the CustomGCHandle wrappers — bounded for the
    /// reachability cut ONLY: their call sites are taken first by
    /// <see cref="DotnetModuleCallIntrinsics"/> and forwarded to the Dn2CppGCHandle
    /// model, so the bounded call-site neutralization never sees them. Projected from
    /// the intrinsic's own method list so the two cannot drift. (An <c>ldftn</c> of one
    /// would get the bounded no-op stub; real GodotSharp only calls them directly.)</summary>
    public IEnumerable<(string Type, string Method)> AdditionalBoundedMethods =>
        s_boundedMethods.Concat(DotnetModuleCallIntrinsics.s_customGCHandleMethods
            .Select(m => (DotnetModuleCallIntrinsics.CustomGCHandleType, m)));

    // Resolved by AdditionalRootMethods (which Compilation calls before the first
    // reachability drain, so well before EmitEpilogue) so the epilogue can name
    // the transpiled bootstrap functions directly.
    private MethodInfo? _nativeFuncsInitialize;
    private MethodInfo? _marshalingInitialize;
    private MethodInfo? _managedCallbacksCreate;
    private MethodInfo? _lookupScriptsInAssembly;
    private MethodInfo? _syncCtxCtor;
    private MethodInfo? _syncCtxExecute;
    private ClassInfo? _unmanagedCallbacks;
    private ClassInfo? _nativeString;
    private ClassInfo? _nativeStringName;
    private ClassInfo? _nativePackedStringArray;
    private ClassInfo? _exceptionClass;
    private MethodInfo? _logException;
    private MethodInfo? _pushError;
    private int? _frameCallbackSlot;
    private int? _shutdownCallbackSlot;
    private string _appAssemblyName = "";

    /// <summary>The source-generated <c>GodotPlugins.Game.Main</c> class carries the
    /// managed-host bootstrap (the <c>godotsharp_game_main_init</c> UnmanagedCallersOnly
    /// entry and its DllImportResolver machinery). The emitted C++ export below replaces
    /// it wholesale, so none of its bodies may be transpiled.</summary>
    public bool ShouldSkipMethodBody(ClassInfo cls, MethodInfo m)
        => cls.FullName == "GodotPlugins.Game.Main";

    /// <summary>The script bridge and delegate serialization reach script types and their
    /// members through the script contract below, not through a type a call site
    /// names.</summary>
    public bool CoversReflectionSite(MethodInfo caller)
        => caller.Module.AssemblyName == "GodotSharp"
            && caller.DeclaringClass.FullName is "Godot.Bridge.ScriptManagerBridge" or "Godot.DelegateUtils";

    /// <summary>4.7 declares core enum results as long in GodotSharp but
    /// returns int32_t from native glue. 4.8 widens the native Error results
    /// too, so the managed signature is already correct.</summary>
    public string? CalliAbiType(MethodInfo enclosing, TypeDesc declared)
    {
        if (_marshalingInitialize is not null || enclosing.Module.AssemblyName != "GodotSharp"
            || enclosing.DeclaringClass.FullName != NativeFuncsType)
            return null;
        return declared.Kind == TypeKind.Class && declared.Class is { IsEnum: true }
            ? "int32_t" : null;
    }

    public string? DirectStaticDelegatePointerHelper(MethodInfo enclosing)
    {
        if (_marshalingInitialize is null || !enclosing.IsStatic
            || TrampolineCollectorType(enclosing.Name) is not { } collectorType)
            return null;
        var cls = enclosing.DeclaringClass;
        var reader = cls.Module.Reader;
        if (cls.Handle.IsNil)
            return null;
        var def = reader.GetTypeDefinition(cls.Handle);
        return !def.GetDeclaringType().IsNil && reader.StringComparer.Equals(def.Name, ScriptTrampolineType)
            && enclosing.Signature.ParameterTypes is [{ Class: { } collector }]
            && collector.Module.AssemblyName == "GodotSharp"
            && collector.FullName == "Godot.Bridge." + collectorType
            ? "dn2cpp_dm_static_trampoline" : null;
    }

    private static string? TrampolineCollectorType(string method) => method switch
    {
        "GetGodotMethodTrampolines" => "MethodTrampolineCollector",
        "GetGodotPropertyTrampolines" => "PropertyTrampolineCollector",
        "GetGodotRaiseSignalTrampolines" => "RaiseSignalTrampolineCollector",
        _ => null,
    };

    /// <summary>The transpiled bootstrap chain the emitted export calls: engine
    /// interop-table install, managed-callback table fill, script registration.
    /// None of these is reachable from an app-module root (the game assembly's
    /// classes only call inward), so they are seeded explicitly.</summary>
    public IEnumerable<MethodInfo> AdditionalRootMethods(Compilation c)
    {
        _appAssemblyName = c.AppModule.AssemblyName;
        _nativeFuncsInitialize = ResolveRoot(c, s_initialize);
        Version version = _nativeFuncsInitialize.Module.Reader.GetAssemblyDefinition().Version;
        bool usesOffsets = UsesMarshalingOffsets(version);
        if (usesOffsets)
            _marshalingInitialize = ResolveRoot(c, s_initializeMarshaling);
        _managedCallbacksCreate = ResolveRoot(c, s_createCallbacks);
        _lookupScriptsInAssembly = ResolveRoot(c, s_lookupScripts);
        // The main-thread SynchronizationContext singleton: the epilogue's
        // dn2cpp_dm_sync_ctx/pump call the ctor and ExecutePendingContinuations
        // directly. Post and Send are reached only by an ordinary virtual call
        // on a base-typed SynchronizationContext reference, and this class is
        // never newobj'd in managed IL (ExternallyAllocatedClasses is its only
        // instantiation site) — root all four explicitly so they emit whether
        // or not the app's own call graph reaches them.
        _syncCtxCtor = ResolveRoot(c, s_syncCtor);
        _syncCtxExecute = ResolveRoot(c, s_syncExecute);
        var syncCtxPost = ResolveRoot(c, s_syncPost);
        var syncCtxSend = ResolveRoot(c, s_syncSend);
        // The struct whose size the emitted entry's interop-size probe reports (see
        // EmitEpilogue). Resolved here, with the other roots, so a missing/renamed
        // one fails at the same loud place they do rather than inside the emit.
        _unmanagedCallbacks = ResolveNestedStruct(c, s_unmanagedCallbacks.Parent, s_unmanagedCallbacks.Name);
        CheckCallbackLayout(_unmanagedCallbacks, usesOffsets ? 226 : 237);
        CheckCallbackLayout(_managedCallbacksCreate.DeclaringClass, usesOffsets ? 43 : 37);
        if (HasInstanceField(_unmanagedCallbacks, MarshalingLayoutCallback) != usesOffsets
            || HasInstanceField(_unmanagedCallbacks, StringSizeCallback) == usesOffsets
            || HasInstanceField(_unmanagedCallbacks, PackedStringSizeCallback) == usesOffsets)
            throw new NotSupportedException("--dotnet-module: GodotSharp "
                + version + " does not declare its expected marshaling callbacks.");
        _nativeString = ResolveType(c, NativeStringType);
        _nativeStringName = ResolveType(c, NativeStringNameType);
        _nativePackedStringArray = ResolveType(c, NativePackedStringArrayType);
        // The ManagedCallbacks slot the emitted entry wraps (the per-frame
        // callback), resolved BY NAME from the model — the same structural
        // resolution UnmanagedCallbacks gets above — so a GodotSharp re-pin that
        // reorders the struct moves the patch with it instead of silently
        // wrapping whatever callback now sits at the old index.
        _frameCallbackSlot = ResolveInstanceFieldOrdinal(
            _managedCallbacksCreate.DeclaringClass, "ScriptManagerBridge_FrameCallback");
        _shutdownCallbackSlot = ResolveInstanceFieldOrdinal(
            _managedCallbacksCreate.DeclaringClass, "DisposablesTracker_OnGodotShuttingDown");
        // The host-boundary error sink (dn2cpp_core.h). GodotSharp's own bridge
        // callbacks end in `catch (Exception e) { ExceptionUtils.LogException(e); }`,
        // so dn2cpp's own boundaries route through the same pair: script-debugger
        // routing when one is attached, GD.PushError otherwise. PushError carries the
        // boundary NAME, which LogException has no parameter for.
        _logException = ResolveRoot(c, s_logException);
        _pushError = ResolveRoot(c, s_pushError);
        _exceptionClass = c.FindClassByFullName("System.Exception")
            ?? throw new NotSupportedException(
                "--dotnet-module: type System.Exception not found (no CoreLib in the load set?)");
        var roots = new List<MethodInfo>
        {
            _nativeFuncsInitialize, _managedCallbacksCreate, _lookupScriptsInAssembly,
            _syncCtxCtor, _syncCtxExecute, syncCtxPost, syncCtxSend,
            _logException, _pushError,
        };
        if (_marshalingInitialize is not null)
            roots.Add(_marshalingInitialize);
        foreach (var script in ScriptClasses(c))
            if (!script.IsAbstract)
                foreach (var m in script.Methods)
                    if (m.Name == ".ctor" && !m.IsStatic && m.Rva != 0)
                        roots.Add(m);
        foreach (var cls in ScriptChains(c))
            AddScriptBridgeRoots(c, cls, roots);
        return roots;
    }

    private readonly HashSet<ClassInfo> _scriptBridgeClasses = new();

    private static bool IsScriptBridgeMethod(MethodInfo method) => method.IsStatic && method.Rva != 0
        && method.Name is "GetGodotMethodList" or "GetGodotSignalList"
            or "GetGodotPropertyList" or "GetGodotPropertyDefaultValues"
            or "InvokeGodotClassStaticMethod";

    private bool AddScriptBridgeRoots(Compilation c, ClassInfo cls, List<MethodInfo> methods)
    {
        if (!_scriptBridgeClasses.Add(cls))
            return false;
        foreach (var method in cls.EnsureMembers().Methods)
            if (IsScriptBridgeMethod(method))
                methods.Add(method);
        if (_marshalingInitialize is not null)
            AddScriptTrampolineRoots(c, cls, methods);
        return true;
    }

    // Godot 4.8 reflects into a generated nested helper for a script that runs.
    // On a closed generic script it first invokes the generated type getter: a
    // GetNestedType call would return the open helper, not this specialization.
    private void AddScriptTrampolineRoots(Compilation c, ClassInfo cls, List<MethodInfo> methods)
    {
        if (cls.Handle.IsNil || Compilation.ContainsGenericVar(cls) || Compilation.ContainsCanonPlaceholder(cls))
            return;
        var module = cls.Module;
        var reader = module.Reader;
        foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetNestedTypes())
        {
            var definition = reader.GetTypeDefinition(handle);
            if (!reader.StringComparer.Equals(definition.Name, ScriptTrampolineType))
                continue;
            int arity = definition.GetGenericParameters().Count;
            var helper = arity == 0 ? module.ClassMap[handle]
                : arity == cls.Context.TypeArgs.Length ? c.Instantiate(module, handle, cls.Context.TypeArgs)
                : null;
            var collector = helper?.EnsureMembers().Methods.FirstOrDefault(m =>
                m.Name == CollectScriptTrampolines && m.IsStatic && m.Rva != 0
                && m.Signature.ParameterTypes.Length == 2);
            if (collector is null)
                continue;
            _scriptBridgeClasses.Add(helper!);
            methods.Add(collector);
            if (arity != 0)
                foreach (var getter in cls.Methods)
                    if (getter.Name == ScriptTrampolineTypeGetter && getter.IsStatic && getter.Rva != 0
                        && getter.Signature.ParameterTypes.Length == 0)
                        methods.Add(getter);
        }
    }

    public BackendAllocationRoots? AllocatedTypeRoots(Compilation c, ClassInfo allocated)
    {
        if (allocated.Module.AssemblyName == "GodotSharp")
        {
            if (IsTypedCollection(c, allocated))
                _typedCollections.Add(allocated);
            return TypedCollectionRoots(c, allocated);
        }
        if (_scriptBridgeClasses.Contains(allocated) || !DerivesFromGodotObject(allocated))
            return null;
        // Code-created objects enter ScriptManagerBridge without assembly script
        // registration. Their generated metadata and static dispatchers use the same
        // bridge contract, including the user base chain.
        var methods = new List<MethodInfo>();
        var attributes = new List<ClassInfo>();
        for (var cls = allocated; cls is not null && cls.Module.AssemblyName != "GodotSharp"; cls = cls.BaseClass)
        {
            if (AddScriptBridgeRoots(c, cls, methods))
                attributes.Add(cls);
        }
        return new BackendAllocationRoots(methods, attributes, Array.Empty<FieldInfo>());
    }

    // A typed collection hands the engine each element type's native class name, which
    // GodotObject.InternalGetClassNativeBaseName reads by an exact-name GetField of an
    // engine class's NativeName. Only that row and its initializer are kept.
    private static BackendAllocationRoots? TypedCollectionRoots(Compilation c, ClassInfo allocated)
    {
        if (!IsTypedCollection(c, allocated))
            return null;
        List<FieldInfo>? fields = null;
        foreach (var argument in allocated.Context.TypeArgs)
            if (argument is { Kind: TypeKind.Class, Class: { } element } && IsEngineClass(element)
                && NativeNameField(element) is { } field)
                (fields ??= new List<FieldInfo>()).Add(field);
        return fields is null ? null
            : new BackendAllocationRoots(Array.Empty<MethodInfo>(), Array.Empty<ClassInfo>(), fields);
    }

    private static bool IsTypedCollection(Compilation c, ClassInfo cls) => cls.GenericArity != 0
        && !Compilation.ContainsCanonPlaceholder(cls) && !Compilation.ContainsGenericVar(cls)
        && c.GenericDefFullName(cls) is "Godot.Collections.Array" or "Godot.Collections.Dictionary";

    // The glue converts an untyped engine collection to a typed one by looking up the
    // typed collection's constructor on a type it reads from a script signature.
    private readonly HashSet<ClassInfo> _typedCollections = new();

    public IEnumerable<ClassInfo> ReflectionConstructorRoots => _typedCollections;

    private static bool IsEngineClass(ClassInfo cls) => cls.Module.AssemblyName == "GodotSharp"
        && (cls.FullName == "Godot.GodotObject" || DerivesFromGodotObject(cls));

    private static FieldInfo? NativeNameField(ClassInfo cls)
    {
        foreach (var field in cls.EnsureMembers().Fields)
            if (field.Name == "NativeName" && field.IsStatic && !field.IsLiteral)
                return field;
        return null;
    }

    // LookupScriptsInAssembly uses the explicit AssemblyHasScriptsAttribute type
    // list, or scans top-level ScriptPath classes for its parameterless constructor.
    // Retained metadata outside that registration contract is not a script root.
    // The bridge reads every attribute row of the assembly and each registered
    // type. A script instance is allocated with
    // GetUninitializedObject and constructed by invoking the instance constructor whose
    // arity the engine passes. Class info reads every row of each instance method and
    // invokes the generated static Get*List / GetGodotPropertyDefaultValues members on
    // the script type and its user bases. ScriptManagerBridge.CallStatic binds each
    // level's generated InvokeGodotClassStaticMethod through CreateDelegate; those
    // bodies are explicit bridge roots even when the runtime Type is unknown.
    // Everything else the engine
    // calls on a script (InvokeGodotClassMethod, Set/GetGodotClassPropertyValue,
    // Save/RestoreGodotObjectData and their siblings) overrides a GodotObject virtual
    // that CSharpInstanceBridge calls, so it is reached as a used slot of the allocated
    // script types.

    /// <summary>The app module's non-generic scripts registered by
    /// LookupScriptsInAssembly.</summary>
    private static List<ClassInfo> ScriptClasses(Compilation c)
    {
        var registration = GodotScriptRegistration.Read(c.AppModule.Reader, c.AttrProvider);
        var result = new List<ClassInfo>();
        foreach (var cls in c.Classes.ToList())
            if (cls.Module == c.AppModule && cls.GenericArity == 0 && !cls.Handle.IsNil
                && !cls.IsInterface && !cls.IsValueType && DerivesFromGodotObject(cls) && HasScriptPath(cls)
                && registration.Includes(!cls.Module.Reader.GetTypeDefinition(cls.Handle).GetDeclaringType().IsNil,
                    type => type is { Kind: TypeKind.Class } && type.Class == cls))
                result.Add(cls);
        return result;
    }

    /// <summary>The script classes and their bases up to the first GodotSharp class.</summary>
    private static List<ClassInfo> ScriptChains(Compilation c)
    {
        var result = new List<ClassInfo>();
        var seen = new HashSet<ClassInfo>();
        foreach (var script in ScriptClasses(c))
            for (var k = script; k is not null && k.Module.AssemblyName != "GodotSharp"; k = k.BaseClass)
                if (seen.Add(k))
                    result.Add(k);
        return result;
    }

    private static bool DerivesFromGodotObject(ClassInfo cls)
    {
        for (var b = cls.BaseClass; b is not null; b = b.BaseClass)
            if (b.FullName == "Godot.GodotObject" && b.Module.AssemblyName == "GodotSharp")
                return true;
        return false;
    }

    private static bool HasScriptPath(ClassInfo cls)
    {
        var reader = cls.Module.Reader;
        foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetCustomAttributes())
            if (Compilation.AttributeTypeName(reader, reader.GetCustomAttribute(handle)) == "Godot.ScriptPathAttribute")
                return true;
        return false;
    }

    /// <summary>GodotSynchronizationContext is constructed by the emitted C++
    /// (the epilogue's <c>dn2cpp_dm_sync_ctx</c>), not by any managed newobj the
    /// reachability scan could see — without this its vtable/type-info would not
    /// emit and the virtual Post/Send dispatch would land on nothing. The concrete
    /// script classes are allocated by the script bridge.</summary>
    public IEnumerable<ClassInfo> ExternallyAllocatedClasses(Compilation c)
    {
        var result = new List<ClassInfo>();
        if (c.FindClassByFullName(SyncContextType) is { } ctx)
            result.Add(ctx);
        foreach (var script in ScriptClasses(c))
            if (!script.IsAbstract)
                result.Add(script);
        return result;
    }

    public IEnumerable<ClassInfo> AttributeReadClasses(Compilation c) => ScriptChains(c);

    public IEnumerable<ClassInfo> ReflectionMemberMetadataRoots => _scriptBridgeClasses;

    public IEnumerable<Module> AttributeReadAssemblies(Compilation c) => new[] { c.AppModule };

    /// <summary>The <c>--trim-godot-classes</c> nomination (see
    /// <see cref="IEmitBackend.GodotClassTrim"/>): the real GodotSharp's
    /// <c>Godot.Constructors..cctor</c> is the registry whose per-class allocate
    /// lambdas root the whole engine-wrapper surface; <c>Godot.GodotObject</c> bounds
    /// eligibility (registry module + GodotObject-derived = an engine wrapper); the
    /// floor is GodotObject (native name "Object") and RefCounted — the guaranteed
    /// redirect terminators — plus every <c>--godot-class-root</c>, each resolved with
    /// a hard error: a typo silently becoming a no-op root would surface only as an
    /// ancestor-typed wrapper in a shipped game.</summary>
    public GodotClassTrimSpec? GodotClassTrim(Compilation c)
    {
        if (!_trimGodotClasses)
            return null;
        var registry = c.FindClassByFullName("Godot.Constructors")
            ?? throw new NotSupportedException(
                "--trim-godot-classes: type Godot.Constructors not found — "
                + "is the real GodotSharp.dll passed with -r?");
        var cctor = registry.EnsureMembers().StaticCctor
            ?? throw new NotSupportedException(
                "--trim-godot-classes: Godot.Constructors has no static constructor "
                + "(unexpected GodotSharp shape)");
        var wrapperRoot = ResolveEngineWrapper(c, registry, "Godot.GodotObject", flag: null);
        var floor = new List<ClassInfo>
        {
            wrapperRoot,
            ResolveEngineWrapper(c, registry, "Godot.RefCounted", flag: null),
        };
        foreach (var root in _godotClassRoots)
            floor.Add(ResolveEngineWrapper(c, registry, root, flag: "--godot-class-root"));
        return new GodotClassTrimSpec(cctor, wrapperRoot, floor);
    }

    /// <summary>Resolves one engine-wrapper class for the trim spec, hard-failing on
    /// a name that is not a loaded GodotSharp GodotObject-derived class. <paramref
    /// name="flag"/> names the CLI flag in the diagnostic for user-passed roots;
    /// null marks the built-in floor classes (whose absence means a GodotSharp
    /// shape this backend does not understand).</summary>
    private static ClassInfo ResolveEngineWrapper(Compilation c, ClassInfo registry, string fullName, string? flag)
    {
        string what = flag is null ? "--trim-godot-classes" : $"{flag} {fullName}";
        var cls = c.FindClassByFullName(fullName)
            ?? throw new NotSupportedException(
                $"{what}: no loaded assembly declares type {fullName}");
        if (cls.Module != registry.Module)
            throw new NotSupportedException(
                $"{what}: {fullName} is not declared in GodotSharp (found in {cls.Module.AssemblyName})");
        bool derivesFromGodotObject = false;
        for (var b = cls; b is not null; b = b.BaseClass)
            if (b.FullName == "Godot.GodotObject")
            {
                derivesFromGodotObject = true;
                break;
            }
        if (!derivesFromGodotObject)
            throw new NotSupportedException(
                $"{what}: {fullName} is not an engine wrapper (does not derive from Godot.GodotObject)");
        return cls;
    }

    /// <summary>Resolve a NESTED value type by its enclosing type and simple name. A
    /// nested type's <see cref="ClassInfo.FullName"/> is its BARE simple name — the
    /// enclosing chain lives in <c>CppNamePrefix</c>, not in the full name — so
    /// <see cref="Compilation.FindClassByFullName"/> is namespace-blind here and could
    /// hand back any same-named nested type from any loaded assembly. Re-check the
    /// enclosing chain rather than trusting the hit (<c>EndsWith</c>, not equality: a
    /// C++-name collision can prepend a module discriminator to the prefix).</summary>
    private static ClassInfo ResolveNestedStruct(Compilation c, string enclosingFullName, string name)
    {
        var cls = c.FindClassByFullName(name);
        if (cls is null || !cls.CppNamePrefix.EndsWith(enclosingFullName + ".", StringComparison.Ordinal))
            throw new NotSupportedException(
                $"--dotnet-module: nested type {enclosingFullName}.{name} not found — " +
                "is the real GodotSharp.dll passed with -r?");
        return cls;
    }

    private static ClassInfo ResolveType(Compilation c, string fullName)
        => c.FindClassByFullName(fullName)
            ?? throw new NotSupportedException(
                $"--dotnet-module: type {fullName} not found — is the real GodotSharp.dll passed with -r?");

    private static bool HasInstanceField(ClassInfo cls, string fieldName)
        => cls.Fields.Any(f => !f.IsStatic && !f.IsLiteral && f.Name == fieldName);

    private static void CheckCallbackLayout(ClassInfo cls, int expectedCount)
    {
        var fields = cls.Fields.Where(f => !f.IsStatic && !f.IsLiteral).ToArray();
        if (!cls.IsValueType || cls.IsAutoLayout || cls.IsExplicitLayout
            || fields.Length != expectedCount || fields.Any(f => !f.Type.IsFunctionPointer))
            throw new NotSupportedException("--dotnet-module: " + cls.FullName
                + " is not the expected sequential table of " + expectedCount + " function pointers.");
    }

    private static FieldInfo ResolveInstanceField(ClassInfo cls, string fieldName)
        => cls.Fields.FirstOrDefault(f => !f.IsStatic && !f.IsLiteral && f.Name == fieldName)
            ?? throw new NotSupportedException(
                $"--dotnet-module: field {cls.FullName}.{fieldName} not found (GodotSharp shape changed?)");

    /// <summary>The 0-based ordinal of <paramref name="fieldName"/> among
    /// <paramref name="cls"/>'s instance fields — for a sequential-layout struct of
    /// function pointers (ManagedCallbacks) that IS the <c>void*[]</c> index the
    /// emitted entry patches. Hard error when the field is absent: falling back to
    /// a counted constant would wrap the wrong callback with no diagnostic.</summary>
    private static int ResolveInstanceFieldOrdinal(ClassInfo cls, string fieldName)
    {
        int ordinal = 0;
        foreach (var f in cls.Fields)
        {
            if (f.IsStatic || f.IsLiteral)
                continue;
            if (f.Name == fieldName)
                return ordinal;
            ordinal++;
        }
        throw new NotSupportedException(
            $"--dotnet-module: field {cls.FullName}.{fieldName} not found (GodotSharp shape changed?)");
    }

    private static MethodInfo ResolveRoot(Compilation c, (string Type, string Method, int Parameters) root)
        => ResolveRoot(c, root.Type, root.Method, root.Parameters);

    private static MethodInfo ResolveRoot(Compilation c, string typeFullName, string methodName, int paramCount)
    {
        var cls = c.FindClassByFullName(typeFullName)
            ?? throw new NotSupportedException(
                $"--dotnet-module: type {typeFullName} not found — is the real GodotSharp.dll passed with -r?");
        return cls.Methods.FirstOrDefault(m =>
                m.Name == methodName && m.Rva != 0 && m.Signature.ParameterTypes.Length == paramCount)
            ?? throw new NotSupportedException(
                $"--dotnet-module: method {typeFullName}.{methodName} ({paramCount} parameter(s)) not found");
    }

    public void EmitEpilogue(CppEmitter emitter, StringBuilder sb, IReadOnlyList<MethodInfo> cctors)
    {
        var initialize = _nativeFuncsInitialize
            ?? throw new InvalidOperationException("AdditionalRootMethods did not run before EmitEpilogue");
        var create = _managedCallbacksCreate!;
        var lookup = _lookupScriptsInAssembly!;
        string initializeSym = emitter.RequireDefinedBodySymbol(
            initialize, "--dotnet-module godotsharp_game_main_init interop install");
        string createSym = emitter.RequireDefinedBodySymbol(
            create, "--dotnet-module managed-callbacks table create");
        string lookupSym = emitter.RequireDefinedBodySymbol(
            lookup, "--dotnet-module script-class registration lookup");
        // An epilogue is emitted TEXT, not a compiled body, so the named-symbol backstop
        // cannot see it: without this check a --cut on one of the report entry points
        // gives a green transpile whose C++ does not link.
        string pushErrorSym = emitter.RequireDefinedBodySymbol(
            _pushError ?? throw new InvalidOperationException(
                "AdditionalRootMethods did not run before EmitEpilogue"),
            "--dotnet-module host-boundary report (ExceptionUtils.PushError)");
        string logExceptionSym = emitter.RequireDefinedBodySymbol(
            _logException ?? throw new InvalidOperationException(
                "AdditionalRootMethods did not run before EmitEpilogue"),
            "--dotnet-module host-boundary report (ExceptionUtils.LogException)");
        // The epilogue enters each member it calls with no IL call site, so the call first
        // runs the initializer that entering the member triggers. Guard and call form one
        // statement, as a braceless if needs.
        string Entered(MethodInfo m, string call) =>
            emitter.InitializerGuard(m) is { } ensure ? $"{{ {ensure}(); {call} }}" : call;

        sb.AppendLine("// ---- Godot .NET-module entry (mono-module NativeAOT drop-in ABI) ----");
        sb.AppendLine("// The engine loads this library in place of the hostfxr-managed game");
        sb.AppendLine("// assembly and calls godotsharp_game_main_init once at module init.");
        sb.AppendLine("//");
        sb.AppendLine("// The module-initializer pass, deferred to the first engine frame (see");
        sb.AppendLine("// dn2cpp_dm_set_deferred_cctor_pass): the engine copies the managed-callback");
        sb.AppendLine("// table into GDMonoCache only after the entry returns, so a module");
        sb.AppendLine("// initializer that reaches back into the engine during init (an");
        sb.AppendLine("// Engine-singleton wrapper, a method-bind resolve on a wrapped object) would");
        sb.AppendLine("// jump through a still-null callback slot. Every other static constructor");
        sb.AppendLine("// runs at its first trigger, as in .NET, so an engine wrapper class this");
        sb.AppendLine("// build lacks (editor-only, disabled module) fails only when touched.");
        sb.AppendLine("//");
        sb.AppendLine("// Each module initializer runs isolated, and a failure is reported through");
        sb.AppendLine("// the shared host-boundary reporter (dn2cpp_core.h), naming the module: no");
        sb.AppendLine("// use site names `<Module>`, so nothing else would surface it.");
        sb.AppendLine("static void dn2cpp_dm_run_startup_cctors()");
        sb.AppendLine("{");
        emitter.EmitModuleInitializerCalls(sb, cctors);
        sb.AppendLine("}");
        sb.AppendLine();
        var syncCtxCls = (_syncCtxCtor ?? throw new InvalidOperationException(
            "AdditionalRootMethods did not run before EmitEpilogue")).DeclaringClass;
        string ctxT = syncCtxCls.CppStructName;
        // Every method symbol this epilogue spells goes through
        // RequireDefinedBodySymbol, for the reason given at pushErrorSym above.
        string syncCtxCtorSym = emitter.RequireDefinedBodySymbol(
            _syncCtxCtor, "--dotnet-module main-thread SynchronizationContext ctor");
        string syncCtxExecuteSym = emitter.RequireDefinedBodySymbol(
            _syncCtxExecute!, "--dotnet-module main-thread SynchronizationContext frame drain");
        sb.AppendLine("// ---- main-thread SynchronizationContext bootstrap + drain ----");
        sb.AppendLine("// The native owner of the singleton the cut GodotTaskScheduler install");
        sb.AppendLine("// would have created (see dn2cpp_dotnetmodule.h). The cache is a static in");
        sb.AppendLine("// this image's __DATA, which self-roots mode registers with the collector.");
        sb.AppendLine($"static {ctxT}* g_dn2cpp_dm_sync_ctx = nullptr;");
        sb.AppendLine("Dn2CppObject* dn2cpp_dm_sync_ctx()");
        sb.AppendLine("{");
        sb.AppendLine("    if (g_dn2cpp_dm_sync_ctx == nullptr)");
        sb.AppendLine("    {");
        sb.AppendLine($"        auto* __ctx = ({ctxT}*)dn2cpp_alloc(sizeof({ctxT}));");
        sb.AppendLine($"        ((Dn2CppObject*)__ctx)->type = {emitter.TypeInfoRef(syncCtxCls, "main-thread SynchronizationContext singleton")};");
        sb.AppendLine($"        {Entered(_syncCtxCtor, $"{syncCtxCtorSym}(__ctx);")}");
        sb.AppendLine("        g_dn2cpp_dm_sync_ctx = __ctx;");
        sb.AppendLine("        // The creating thread's Current — by construction the engine main");
        sb.AppendLine("        // thread: the module entry is the first caller, before any script");
        sb.AppendLine("        // or worker code runs. Its Send can then take the");
        sb.AppendLine("        // `Current == this` inline fast path instead of deadlocking.");
        sb.AppendLine("        dn2cpp_sync_ctx_set((Dn2CppObject*)__ctx);");
        sb.AppendLine("    }");
        sb.AppendLine("    return (Dn2CppObject*)g_dn2cpp_dm_sync_ctx;");
        sb.AppendLine("}");
        sb.AppendLine("static void dn2cpp_dm_sync_ctx_pump()");
        sb.AppendLine("{");
        sb.AppendLine($"    {Entered(_syncCtxExecute!, $"{syncCtxExecuteSym}(({ctxT}*)dn2cpp_dm_sync_ctx());")}");
        sb.AppendLine("}");
        sb.AppendLine();
        string excT = (_exceptionClass ?? throw new InvalidOperationException(
            "AdditionalRootMethods did not run before EmitEpilogue")).CppStructName;
        sb.AppendLine("// ---- host boundary error sink (see dn2cpp_core.h) ----");
        sb.AppendLine("// This lane's half of the shared contract: a managed fault the engine");
        sb.AppendLine("// cannot be allowed to unwind through gets reported the way real");
        sb.AppendLine("// GodotSharp reports one — through its own ExceptionUtils, so the script");
        sb.AppendLine("// debugger picks it up when attached and GD.PushError delivers it to the");
        sb.AppendLine("// engine's error log otherwise. The extra PushError line carries the");
        sb.AppendLine("// boundary NAME: LogException has no parameter for it, and \"which node");
        sb.AppendLine("// method\" is the half that makes the report actionable.");
        sb.AppendLine("static void dn2cpp_dm_boundary_sink(const char* __where, Dn2CppObject* __exc)");
        sb.AppendLine("{");
        sb.AppendLine("    char __buf[640];");
        sb.AppendLine("    int __n = std::snprintf(__buf, sizeof(__buf),");
        sb.AppendLine("        \"dn2cpp: unhandled managed exception in %s\", __where != nullptr ? __where : \"<unknown>\");");
        sb.AppendLine("    if (__n < 0) __n = 0;");
        sb.AppendLine("    if (__n > (int)sizeof(__buf) - 1) __n = (int)sizeof(__buf) - 1;");
        sb.AppendLine($"    {Entered(_pushError!, $"{pushErrorSym}(dn2cpp_string_from_utf8(__buf, (int32_t)__n));")}");
        sb.AppendLine("    if (__exc != nullptr)");
        sb.AppendLine($"        {Entered(_logException!, $"{logExceptionSym}(({excT}*)__exc);")}");
        sb.AppendLine("}");
        sb.AppendLine();
        var unmanagedCallbacks = _unmanagedCallbacks
            ?? throw new InvalidOperationException("AdditionalRootMethods did not run before EmitEpilogue");
        var nativeString = _nativeString!;
        var nativeStringName = _nativeStringName!;
        var nativePackedStringArray = _nativePackedStringArray!;
        string stringPtrField = ResolveInstanceField(nativeString, "_ptr").CppName;
        string packedBufferField = ResolveInstanceField(nativePackedStringArray, "_ptr").CppName;
        string methodBindGetField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_method_bind_get_method").CppName;
        string singletonField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_engine_get_singleton").CppName;
        string stringNewField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_string_new_with_utf16_chars").CppName;
        string stringNameNewField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_string_name_new_from_string").CppName;
        string ptrcallField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_method_bind_ptrcall").CppName;
        bool usesOffsets = _marshalingInitialize is not null;
        string packedDestroyField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_packed_string_array_destroy").CppName;
        string stringDestroyField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_string_destroy").CppName;
        string stringNameDestroyField = ResolveInstanceField(unmanagedCallbacks, "godotsharp_string_name_destroy").CppName;
        // Both entries below are the drop-in's public surface: the engine dlopens the
        // library and dlsyms godotsharp_game_main_init out of it. The two toolchains
        // spell the export differently, and a bare __attribute__ fails to compile on
        // MSVC. Same split, same reason, as DN2CPP_UCO_EXPORT (CppEmitter) and
        // DN2CPP_RT_EXPORT (runtime/core/dn2cpp.h): keyed on _WIN32, not _MSC_VER —
        // MinGW-w64 defines _WIN32 without _MSC_VER, and the visibility attribute does
        // not put a symbol in a Windows DLL's export table.
        sb.AppendLine("#if defined(_WIN32) && !defined(__CYGWIN__)");
        sb.AppendLine("#define DN2CPP_DM_EXPORT extern \"C\" __declspec(dllexport)");
        sb.AppendLine("#else");
        sb.AppendLine("#define DN2CPP_DM_EXPORT extern \"C\" __attribute__((visibility(\"default\")))");
        sb.AppendLine("#endif");
        sb.AppendLine();
        sb.AppendLine("#ifndef DN2CPP_GC_INCREMENTAL_DEFAULT");
        sb.AppendLine("#define DN2CPP_GC_INCREMENTAL_DEFAULT 1");
        sb.AppendLine("#endif");
        sb.AppendLine();
        sb.AppendLine("// Configure the runtime before managed initialization. Every");
        sb.AppendLine("// callback member and native value layout below comes from the loaded");
        sb.AppendLine("// GodotSharp model; no engine table index or hand-written value size is baked in.");
        sb.AppendLine("static void dn2cpp_dm_configure_host(");
        sb.AppendLine("    const void** __raw, int32_t __raw_size)");
        sb.AppendLine("{");
        sb.AppendLine($"    using __Callbacks = {unmanagedCallbacks.CppStructName};");
        sb.AppendLine($"    using __String = {nativeString.CppStructName};");
        sb.AppendLine($"    using __StringName = {nativeStringName.CppStructName};");
        sb.AppendLine($"    using __PackedStrings = {nativePackedStringArray.CppStructName};");
        sb.AppendLine("    // Leave the size diagnostic to NativeFuncs.Initialize, without touching a mismatched table.");
        sb.AppendLine("    if (__raw == nullptr || __raw_size != (int32_t)sizeof(__Callbacks)) return;");
        sb.AppendLine("    const __Callbacks* __f = reinterpret_cast<const __Callbacks*>(__raw);");
        sb.AppendLine($"    auto __string_new = reinterpret_cast<void (*)(__String*, const char16_t*)>(__f->{stringNewField});");
        sb.AppendLine($"    auto __string_name_new = reinterpret_cast<void (*)(__StringName*, const __String*)>(__f->{stringNameNewField});");
        sb.AppendLine($"    auto __method_bind_get = reinterpret_cast<void* (*)(const __StringName*, const __StringName*)>(__f->{methodBindGetField});");
        sb.AppendLine($"    auto __singleton_get = reinterpret_cast<void* (*)(const __String*)>(__f->{singletonField});");
        sb.AppendLine($"    auto __ptrcall = reinterpret_cast<void (*)(void*, void*, const void**, void*)>(__f->{ptrcallField});");
        sb.AppendLine($"    auto __packed_destroy = reinterpret_cast<void (*)(__PackedStrings*)>(__f->{packedDestroyField});");
        sb.AppendLine($"    auto __string_destroy = reinterpret_cast<void (*)(__String*)>(__f->{stringDestroyField});");
        sb.AppendLine($"    auto __string_name_destroy = reinterpret_cast<void (*)(__StringName*)>(__f->{stringNameDestroyField});");
        sb.AppendLine("    if (__string_new == nullptr || __string_name_new == nullptr || __method_bind_get == nullptr");
        sb.AppendLine("        || __singleton_get == nullptr || __ptrcall == nullptr");
        sb.AppendLine("        || __packed_destroy == nullptr || __string_destroy == nullptr || __string_name_destroy == nullptr)");
        sb.AppendLine("        return;");
        if (usesOffsets)
        {
            string layoutField = ResolveInstanceField(unmanagedCallbacks, MarshalingLayoutCallback).CppName;
            sb.AppendLine($"    auto __layout = reinterpret_cast<void (*)(size_t*, size_t*, size_t*, size_t*)>(__f->{layoutField});");
            sb.AppendLine("    if (__layout == nullptr) return;");
            sb.AppendLine("    size_t __refcount_offset{}, __capacity_offset{}, __size_offset{}, __data_offset{};");
            sb.AppendLine("    __layout(&__refcount_offset, &__capacity_offset, &__size_offset, &__data_offset);");
            sb.AppendLine("    if (__data_offset < __size_offset || __data_offset - __size_offset < sizeof(uint64_t)) return;");
            sb.AppendLine("    // CowData stores a uint64_t count, even when its layout offsets are wasm32 size_t.");
            sb.AppendLine("    auto __cowdata_size = [&](const void* __data) {");
            sb.AppendLine("        uint64_t __size{};");
            sb.AppendLine("        if (__data != nullptr)");
            sb.AppendLine("            std::memcpy(&__size, static_cast<const char*>(__data) - (__data_offset - __size_offset), sizeof(__size));");
            sb.AppendLine("        return __size;");
            sb.AppendLine("    };");
        }
        else
        {
            string stringSizeField = ResolveInstanceField(unmanagedCallbacks, StringSizeCallback).CppName;
            string packedSizeField = ResolveInstanceField(unmanagedCallbacks, PackedStringSizeCallback).CppName;
            sb.AppendLine($"    auto __string_size = reinterpret_cast<int64_t (*)(const __String*)>(__f->{stringSizeField});");
            sb.AppendLine($"    auto __packed_size = reinterpret_cast<int64_t (*)(const __PackedStrings*)>(__f->{packedSizeField});");
            sb.AppendLine("    if (__string_size == nullptr || __packed_size == nullptr) return;");
        }
        sb.AppendLine("    auto __lookup = [&](const char16_t* __class, const char16_t* __method, void*& __instance) {");
        sb.AppendLine("        __String __class_text{}, __method_text{};");
        sb.AppendLine("        __StringName __class_name{}, __method_name{};");
        sb.AppendLine("        __string_new(&__class_text, __class);");
        sb.AppendLine("        __string_new(&__method_text, __method);");
        sb.AppendLine("        __string_name_new(&__class_name, &__class_text);");
        sb.AppendLine("        __string_name_new(&__method_name, &__method_text);");
        sb.AppendLine("        void* __bind = __method_bind_get(&__class_name, &__method_name);");
        sb.AppendLine("        __instance = __singleton_get(&__class_text);");
        sb.AppendLine("        __string_name_destroy(&__method_name);");
        sb.AppendLine("        __string_name_destroy(&__class_name);");
        sb.AppendLine("        __string_destroy(&__method_text);");
        sb.AppendLine("        __string_destroy(&__class_text);");
        sb.AppendLine("        return __bind;");
        sb.AppendLine("    };");
        sb.AppendLine("#ifdef __EMSCRIPTEN__");
        sb.AppendLine("    void* __web_os;");
        sb.AppendLine("    void* __check = __lookup(u\"OS\", u\"is_userfs_persistent\", __web_os);");
        sb.AppendLine("    uint8_t __persistent = 0;");
        sb.AppendLine("    if (__check != nullptr && __web_os != nullptr)");
        sb.AppendLine("        __ptrcall(__check, __web_os, nullptr, &__persistent);");
        sb.AppendLine("    if (__persistent) {");
        sb.AppendLine("        void* __bridge;");
        sb.AppendLine("        void* __sync = __lookup(u\"JavaScriptBridge\", u\"force_fs_sync\", __bridge);");
        sb.AppendLine("        if (__sync != nullptr && __bridge != nullptr)");
        sb.AppendLine("            dn2cpp_dm_set_web_fs_sync(__ptrcall, __sync, __bridge);");
        sb.AppendLine("    }");
        sb.AppendLine("#endif");
        sb.AppendLine("    void* __os;");
        sb.AppendLine("    void* __bind = __lookup(u\"OS\", u\"get_cmdline_user_args\", __os);");
        sb.AppendLine("    if (__bind != nullptr && __os != nullptr) {");
        sb.AppendLine("        __PackedStrings __args{};");
        sb.AppendLine("        __ptrcall(__bind, __os, nullptr, &__args);");
        sb.AppendLine($"        const __String* __items = static_cast<const __String*>(__args.{packedBufferField});");
        sb.AppendLine(usesOffsets ? "        uint64_t __count = __cowdata_size(__items);"
            : "        int64_t __count = __packed_size(&__args);");
        sb.AppendLine("        if (__items == nullptr) __count = 0;");
        sb.AppendLine("        static constexpr char32_t __prefix[] = U\"--dn2cpp-gc-incremental=\";");
        sb.AppendLine("        constexpr size_t __prefix_len = sizeof(__prefix) / sizeof(__prefix[0]) - 1;");
        sb.AppendLine("        for (decltype(__count) __i = 0; __i < __count; ++__i) {");
        sb.AppendLine($"            const char32_t* __p = reinterpret_cast<const char32_t*>(__items[__i].{stringPtrField});");
        sb.AppendLine("            if (__p == nullptr) continue;");
        sb.AppendLine(usesOffsets ? "            uint64_t __size = __cowdata_size(__p);"
            : "            int64_t __size = __string_size(&__items[__i]);");
        sb.AppendLine("            size_t __len = __size > 0 ? (size_t)(__size - 1) : 0;");
        sb.AppendLine("            if (__len < __prefix_len) continue;");
        sb.AppendLine("            size_t __j = 0;");
        sb.AppendLine("            while (__j < __prefix_len && __p[__j] == __prefix[__j]) ++__j;");
        sb.AppendLine("            if (__j != __prefix_len) continue;");
        sb.AppendLine("            if (__len == __prefix_len + 1 && (__p[__j] == U'0' || __p[__j] == U'1'))");
        sb.AppendLine("                dn2cpp_gc_set_incremental_startup_override(__p[__j] == U'1' ? 1 : 0);");
        sb.AppendLine("            else");
        sb.AppendLine("                std::fprintf(stderr, \"[dn2cpp] invalid --dn2cpp-gc-incremental value; expected 0 or 1\\n\");");
        sb.AppendLine("        }");
        sb.AppendLine("        __packed_destroy(&__args);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("// ---- interop-table size probe ----");
        sb.AppendLine("// The entry below hands interop_funcs_size_bytes to NativeFuncs.Initialize, which");
        sb.AppendLine("// compares it against sizeof(UnmanagedCallbacks) and throws when they differ. The");
        sb.AppendLine("// engine knows that size because it built the table; a test host does not — and it");
        sb.AppendLine("// cannot discover the size by probing, because Initialize latches its `initialized`");
        sb.AppendLine("// flag BEFORE it validates, so a second call reports \"Already initialized.\" and the");
        sb.AppendLine("// real answer is gone. Nor is it a constant worth hard-coding: the table is a struct");
        sb.AppendLine("// of function pointers, so it is half the size on a 32-bit target (wasm32) as on a");
        sb.AppendLine("// 64-bit one. Export it, and a host can ask.");
        sb.AppendLine("DN2CPP_DM_EXPORT");
        sb.AppendLine("int32_t dn2cpp_dm_interop_size(void)");
        sb.AppendLine("{");
        sb.AppendLine($"    return (int32_t)sizeof({unmanagedCallbacks.CppStructName});");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("DN2CPP_DM_EXPORT");
        sb.AppendLine("int8_t godotsharp_game_main_init(void* godot_dll_handle, void* out_managed_callbacks,");
        sb.AppendLine("                                 const void** interop_funcs, int32_t interop_funcs_size_bytes)");
        sb.AppendLine("{");
        sb.AppendLine("    (void)godot_dll_handle; // symbol resolution is static — no DllImportResolver needed");
        sb.AppendLine("    if (interop_funcs == nullptr || out_managed_callbacks == nullptr) return 0;");
        sb.AppendLine("    // Real-time host defaults, set before dn2cpp_runtime_init reads them (the");
        sb.AppendLine("    // same set the GDExtension init applies): bounded GC pauses via Boehm's");
        sb.AppendLine("    // incremental mode, finalizers drained manually on the engine's main");
        sb.AppendLine("    // thread (per-frame, via the wrapped FrameCallback below) instead of a");
        sb.AppendLine("    // background finalizer thread — Godot object lifecycle is main-thread-affine —");
        sb.AppendLine("    // and self-roots mode: a windowed engine process loads hundreds of system");
        sb.AppendLine("    // frameworks, which overflows Boehm's per-image root-set table (\"Too many");
        sb.AppendLine("    // root sets\" abort), so only our image's __DATA is registered.");
        sb.AppendLine("    dn2cpp_gc_set_incremental_default(DN2CPP_GC_INCREMENTAL_DEFAULT);");
        sb.AppendLine("    dn2cpp_dm_configure_host(interop_funcs, interop_funcs_size_bytes);");
        sb.AppendLine("    dn2cpp_gc_set_manual_finalizer_drain(1);");
        sb.AppendLine("    dn2cpp_gc_set_self_roots_default(1);");
        sb.AppendLine("    // A game may hand [UnmanagedCallersOnly] function pointers to a native");
        sb.AppendLine("    // library (an audio middleware's I/O vtable) that invokes them from");
        sb.AppendLine("    // threads it spawned itself — threads Boehm has never seen, whose first");
        sb.AppendLine("    // managed allocation would abort the collector. Enable the prologue's");
        sb.AppendLine("    // register-on-entry (RAII unregister at thread exit) for every such entry.");
        sb.AppendLine("    dn2cpp_set_native_callback_gc_registration(1);");
        // Runtime + string-literal init only: the module-initializer pass is deferred to
        // the first frame (see dn2cpp_dm_run_startup_cctors), and every other initializer
        // runs at its first trigger.
        emitter.EmitInitCalls(sb, Array.Empty<MethodInfo>());
        sb.AppendLine("    // The engine calls this on a thread Boehm has not seen; register it.");
        sb.AppendLine("    dn2cpp_dotnetmodule_thread_guard();");
        sb.AppendLine("    Dn2CppTaskEntryScope __entryScope;");
        sb.AppendLine("    dn2cpp_dm_trace(\"interop received (size=%d)\", (int)interop_funcs_size_bytes);");
        sb.AppendLine("    try {");
        sb.AppendLine("        // Install the engine's interop function table FIRST: static");
        sb.AppendLine("        // constructors (StringName caches, method binds) already call");
        sb.AppendLine("        // through it, so it must be live before any cctor can trigger.");
        sb.AppendLine($"        {Entered(initialize, $"{initializeSym}((intptr_t)interop_funcs, interop_funcs_size_bytes);")}");
        if (_marshalingInitialize is { } marshaling)
        {
            string symbol = emitter.RequireDefinedBodySymbol(marshaling, "--dotnet-module marshaling initialization");
            sb.AppendLine($"        {Entered(marshaling, $"{symbol}();")}");
        }
        sb.AppendLine($"        {Entered(create, $"{createSym}((intptr_t)out_managed_callbacks);")}");
        // The slot index is resolved by name in AdditionalRootMethods; the emitted
        // comment's slot-layout note describes the current GodotSharp pin, but the
        // INDEX itself always comes from the model.
        int frameSlot = _frameCallbackSlot
            ?? throw new InvalidOperationException("AdditionalRootMethods did not run before EmitEpilogue");
        sb.AppendLine($"        // Wrap the ScriptManagerBridge_FrameCallback slot (field index {frameSlot} of");
        sb.AppendLine("        // ManagedCallbacks, 0-based: SignalAwaiter_SignalCallback + six");
        sb.AppendLine("        // DelegateUtils_* slots precede it) so every engine frame first runs");
        sb.AppendLine("        // the runtime's per-frame work (thread guard + finalizer drain), then");
        sb.AppendLine("        // the managed callback Create just wrote into the slot.");
        sb.AppendLine("        dn2cpp_dm_set_managed_frame_callback(");
        sb.AppendLine($"            reinterpret_cast<void (*)()>((uintptr_t)((const void**)out_managed_callbacks)[{frameSlot}]));");
        sb.AppendLine($"        ((const void**)out_managed_callbacks)[{frameSlot}] = (const void*)&dn2cpp_dm_frame_callback;");
        int shutdownSlot = _shutdownCallbackSlot
            ?? throw new InvalidOperationException("AdditionalRootMethods did not run before EmitEpilogue");
        sb.AppendLine("        // Finish pending finalizers before the tracker disposes interop helpers.");
        sb.AppendLine("        dn2cpp_dm_set_managed_shutdown_callback(");
        sb.AppendLine($"            reinterpret_cast<void (*)()>((uintptr_t)((const void**)out_managed_callbacks)[{shutdownSlot}]));");
        sb.AppendLine($"        ((const void**)out_managed_callbacks)[{shutdownSlot}] = (const void*)&dn2cpp_dm_shutdown_callback;");
        sb.AppendLine("        dn2cpp_dm_trace(\"managed callbacks written\");");
        sb.AppendLine("        // The main thread must create the context, before any user code (an");
        sb.AppendLine("        // attribute ctor run by the lookup could create it on a worker): a");
        sb.AppendLine("        // script's _EnterTree runs before frame 1 and may capture Current.");
        sb.AppendLine("        (void)dn2cpp_dm_sync_ctx();");
        sb.AppendLine("        // Register the script classes of the managed game assembly.");
        string gameAssembly = $"dn2cpp_asm_wrap(\"{_appAssemblyName}\", DN2CPP_ASM_KIND_ASSEMBLY)";
        sb.AppendLine($"        {Entered(lookup, $"{lookupSym}({gameAssembly});")}");
        sb.AppendLine("        // Run the module initializers on the first engine frame — the");
        sb.AppendLine("        // engine-side callback cache is not live until this entry returns.");
        sb.AppendLine("        dn2cpp_dm_set_deferred_cctor_pass(&dn2cpp_dm_run_startup_cctors);");
        sb.AppendLine("        // Per-frame drain of the main-thread SynchronizationContext.");
        sb.AppendLine("        dn2cpp_dm_set_sync_ctx_pump(&dn2cpp_dm_sync_ctx_pump);");
        sb.AppendLine("        // Install the boundary reporter LAST, and that ordering is the");
        sb.AppendLine("        // contract, not tidiness: the sink calls GodotSharp code that needs");
        sb.AppendLine("        // the interop table installed and its own statics live. Registering");
        sb.AppendLine("        // it only once every step above has succeeded is what keeps the");
        sb.AppendLine("        // catch below on the stderr fallback — the one channel a half-built");
        sb.AppendLine("        // managed side cannot take away. It also tells the core there is now");
        sb.AppendLine("        // a host frame able to survive a managed fault, which is what makes");
        sb.AppendLine("        // dn2cpp_sched_pump report instead of aborting the engine.");
        sb.AppendLine("        dn2cpp_set_boundary_exception_sink(&dn2cpp_dm_boundary_sink);");
        sb.AppendLine("        dn2cpp_dm_trace(\"init ok\");");
        sb.AppendLine("        return 1;");
        sb.AppendLine("    } catch (Dn2CppException& __ex) {");
        sb.AppendLine("        dn2cpp_report_boundary_exception(__ex.obj, \"godotsharp_game_main_init\");");
        sb.AppendLine("        return 0;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
    }
}
