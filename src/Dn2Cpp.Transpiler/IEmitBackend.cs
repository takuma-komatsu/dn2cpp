using System.Text;

namespace Dn2Cpp;

/// <summary>Target-specific code generation hooks consulted by <see cref="CppEmitter"/>.
/// Implementations live alongside the runtime they target — the console backend
/// here in the core, the Godot backend in Dn2Cpp.Godot — keeping the core
/// emitter free of any target knowledge.</summary>
internal interface IEmitBackend
{
    /// <summary>Declares backend roots and metadata rewriting rules before the
    /// transpiler model exists.</summary>
    void ConfigureILDiet(ILDietRootPolicy policy, IReadOnlyList<string> paths, TranspileOptions options) { }

    /// <summary>Checks the companion's publication contract without changing emission.</summary>
    void ValidateILDiet(TranspileOptions options)
    {
        bool rewritten = false;
        foreach (var assembly in options.ILDietAssemblyModes)
        {
            if (assembly.RegistryRewritten && assembly.Mode != "rewritten")
                throw new InvalidOperationException("ILDiet registry rewrite requires a rewritten assembly: " + assembly.Name);
            rewritten |= assembly.RegistryRewritten;
            if (options.Verbose)
                Console.WriteLine("ILDiet: backend assembly " + assembly.Name + " mode=" + assembly.Mode
                    + " registryRewritten=" + (assembly.RegistryRewritten ? "true" : "false"));
        }
        if (rewritten != options.ILDietRegistriesRewritten
            || options.ILDietFallback != "none" && rewritten)
            throw new InvalidOperationException("ILDiet backend publication state is inconsistent");
    }

    /// <summary>Runtime header the generated translation unit includes.</summary>
    string RuntimeHeader { get; }

    /// <summary>Optional per-call intrinsic translator, or null for none.</summary>
    ICallIntrinsics? CallIntrinsics { get; }

    /// <summary>True to skip emitting a method body — e.g. an engine shim method
    /// whose calls are replaced inline by <see cref="CallIntrinsics"/>. Such
    /// placeholders are never referenced as real functions, so only members that
    /// genuinely need a definition (notably constructors, for base-construction
    /// chains) should be emitted.</summary>
    bool ShouldSkipMethodBody(ClassInfo cls, MethodInfo m);

    /// <summary>True to synthesize a real, invoker-compatible body for a
    /// skipped-body method in a hot-update base build. The interpreter binds a
    /// patch's method imports through reflection metadata (fnPtr + invoker),
    /// which a body-less method leaves null — so a backend whose intrinsics
    /// replace calls inline (the engine shims) opts the skipped surface in
    /// here, and the emitter renders each method's body from the intrinsic's
    /// own call lowering (<see cref="MethodCompiler.CompileIntrinsicCallWrapper"/>;
    /// a shape the lowering cannot express is skipped and stays bodyless).
    /// Consulted only for reachable methods <see cref="ShouldSkipMethodBody"/>
    /// skipped, and only under <c>--hotupdate-base</c> — never in a normal
    /// build. Default: none.</summary>
    bool WantsSyntheticBody(ClassInfo cls, MethodInfo m) => false;

    /// <summary>True for a method that IS emitted but whose body is a
    /// compile-time placeholder: the backend's intrinsics replace every call
    /// site inline, so the emitted body is dead code that computes nothing
    /// (e.g. <c>return default</c>). A hot-update base build excludes such
    /// methods (and constructors) from the reflection fnPtr/invoker wiring, so
    /// a patch import fails at load as a standard unresolved import instead of
    /// silently binding the placeholder and getting a default value. Never
    /// consulted in a normal build, whose output stays byte-identical.
    /// Default: none.</summary>
    bool HasPlaceholderBody(ClassInfo cls, MethodInfo m) => false;

    /// <summary>True when the backend's own contract retains whatever a reflection site in
    /// <paramref name="caller"/> can reach, so an unrecognized target there is reported as
    /// covered rather than as a user remedy. Changes no admission. Default: none.</summary>
    bool CoversReflectionSite(MethodInfo caller) => false;

    /// <summary>Emits the tail of the translation unit: the program entry point
    /// (console) or the target's registration tables (GDExtension).
    /// <paramref name="cctors"/> are the module initializers to run before managed code,
    /// in dependency order; every other initializer runs behind its first-use guards, so
    /// an engine entry the backend emits guards the initializer it triggers
    /// (<see cref="CppEmitter.InitializerGuard"/>).</summary>
    void EmitEpilogue(CppEmitter emitter, StringBuilder sb, IReadOnlyList<MethodInfo> cctors);

    /// <summary>Classes a backend instantiates outside the normal C# call graph
    /// (e.g. Godot's ClassDB create_instance_func, driven by GDScript `.new()` /
    /// scene or resource deserialization — never runs a `newobj`). Without an
    /// explicit seed here, Compilation.ReachAllocatedType never runs for these
    /// types, so their virtual/interface dispatch and ToString/Equals/GetHashCode/
    /// Finalize wiring silently goes unwired. Called once, after class/method
    /// discovery and before the first reachability drain. Default: none
    /// (ConsoleBackend is unaffected).</summary>
    IEnumerable<ClassInfo> ExternallyAllocatedClasses(Compilation c) => Array.Empty<ClassInfo>();

    /// <summary>Methods a backend's emitted epilogue calls directly, outside the
    /// normal C# call graph (e.g. an engine-init export bootstrapping a transpiled
    /// interop layer that no app-module root reaches). Seeded as reachability
    /// roots next to the program roots. Ordering guarantee: called once, after
    /// class/method discovery and before the first reachability drain — and
    /// therefore always before <see cref="EmitEpilogue"/> — so an implementation
    /// may resolve and cache here the members its epilogue names
    /// (DotnetModuleBackend caches the bootstrap chain and the ManagedCallbacks
    /// frame-callback slot; GodotBackend seeds the engine-callback surface).
    /// Default: none (ConsoleBackend is unaffected).</summary>
    IEnumerable<MethodInfo> AdditionalRootMethods(Compilation c) => Array.Empty<MethodInfo>();

    /// <summary>Classes whose custom attributes a backend's runtime reads where no site
    /// names the owner (a registration walk over types it discovers at run time). The rows
    /// on each class and on its declared methods are constructed as a recognized read of
    /// that owner constructs them. Called once with the other backend seeds. Default:
    /// none.</summary>
    IEnumerable<ClassInfo> AttributeReadClasses(Compilation c) => Array.Empty<ClassInfo>();

    /// <summary>Owners whose member tables the backend reads through runtime-discovered types.
    /// Queried after reachability so allocation-derived owners are included. Keeps metadata, not bodies.</summary>
    IEnumerable<ClassInfo> ReflectionMemberMetadataRoots => Array.Empty<ClassInfo>();

    /// <summary>Classes whose constructor tables the backend's runtime reads on a type it
    /// discovers at run time, since the Aggressive level keeps only rooted tables.
    /// Queried with <see cref="ReflectionMemberMetadataRoots"/>. Keeps rows, not bodies.</summary>
    IEnumerable<ClassInfo> ReflectionConstructorRoots => Array.Empty<ClassInfo>();

    /// <summary>Runtime reflection demands introduced by an allocated type. Called once
    /// per allocation identity during reachability draining, after the initial backend
    /// seeds. A named static field keeps only the rows declared under its name on an
    /// otherwise trimmed owner (see <see cref="Compilation.KeepsNamedStaticFieldRow"/>).
    /// Default: none.</summary>
    BackendAllocationRoots? AllocatedTypeRoots(Compilation c, ClassInfo allocated) => null;

    /// <summary>Assemblies whose assembly-level custom attributes a backend's runtime reads
    /// where no site names the assembly, constructed like
    /// <see cref="AttributeReadClasses"/>. Default: none.</summary>
    IEnumerable<Module> AttributeReadAssemblies(Compilation c) => Array.Empty<Module>();

    /// <summary>Backend-specific bounded methods, merged with the core BCL set in
    /// <see cref="CoreIntrinsics"/> (see <see cref="Compilation.IsBoundedMethod"/>):
    /// each (declaring type full name, method name) pair names a method whose
    /// subtree is cut at reachability and which is neutralized at call/ldftn
    /// sites — args dropped, default result pushed, address-of replaced by a
    /// no-op stub of the same shape. Read once at Compilation construction,
    /// before the first reachability drain. Default: none.</summary>
    IEnumerable<(string Type, string Method)> AdditionalBoundedMethods
        => Array.Empty<(string, string)>();

    /// <summary>The C++ type a <c>calli</c> function pointer must spell in return
    /// position for <paramref name="declared"/>, or null to keep the signature's own
    /// mapping. A standalone signature describes the managed declaration, not
    /// necessarily the ABI of the callee it names: a register-width target absorbs a
    /// narrower return, wasm32 traps on it. The emitter casts the result back to the
    /// declared type. Implementations must identify the declaring module as well as
    /// the type: another assembly may define the same fully-qualified name. Default:
    /// the declaration is the ABI.</summary>
    string? CalliAbiType(MethodInfo enclosing, TypeDesc declared) => null;

    /// <summary>For an external SDK's known static callback collector, nominate
    /// a helper taking the delegate and returning its raw managed entry address.
    /// The emitter substitutes it only for a complete, unaliased IL chain
    /// Delegate.Method.MethodHandle.GetFunctionPointer().</summary>
    string? DirectStaticDelegatePointerHelper(MethodInfo enclosing) => null;

    /// <summary>Engine-wrapper allowlist trim (<c>--trim-godot-classes</c>): a backend
    /// whose engine layer registers one "native class name → allocate managed wrapper"
    /// lambda per engine class in a single registry cctor (GodotSharp's
    /// <c>Godot.Constructors..cctor</c>, 955 entries) nominates that cctor here, and
    /// <see cref="Compilation"/> defers the cctor's <c>ldftn</c> edges instead of
    /// reaching them — releasing a lambda only when user code (outside the registry's
    /// own module) actually names its wrapper class, and redirecting the rest to the
    /// nearest released ancestor's lambda at emit. The spec carries the registry cctor,
    /// the wrapper root class bounding eligibility (a class is trimmable iff it lives
    /// in the cctor's module and derives from the root), and the floor classes released
    /// unconditionally (the redirect terminators plus any <c>--godot-class-root</c>).
    /// Called once, after class/method discovery and before the first reachability
    /// drain — the nomination must be installed before the cctor can be scanned.
    /// Default: null (disabled; ConsoleBackend and GodotBackend are unaffected — the
    /// shim lane has no registry cctor and no equivalent problem).</summary>
    GodotClassTrimSpec? GodotClassTrim(Compilation c) => null;

    /// <summary>Nominates a generated registry for straight-line delegate-row
    /// compaction after reachability. Other initializers keep ordinary lowering.</summary>
    bool CompactStaticDelegateRegistry(MethodInfo method) => false;
}

/// <summary>The <see cref="IEmitBackend.GodotClassTrim"/> nomination: the registry
/// cctor whose ldftn edges are deferred, the wrapper root bounding which classes the
/// trim may touch, and the unconditionally-released floor (see the hook's doc).</summary>
internal sealed record GodotClassTrimSpec(
    MethodInfo RegistryCctor, ClassInfo WrapperRoot, IReadOnlyList<ClassInfo> Floor);

/// <summary>Methods invoked, attribute owners read and static fields looked up by exact
/// name by a backend for a new receiver.</summary>
internal sealed record BackendAllocationRoots(
    IReadOnlyList<MethodInfo> Methods, IReadOnlyList<ClassInfo> AttributeReadClasses,
    IReadOnlyList<FieldInfo> NamedStaticFields);
