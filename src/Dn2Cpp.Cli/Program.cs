using Dn2Cpp;
using Dn2Cpp.DotnetModule;
using Dn2Cpp.Godot;
using Dn2Cpp.UnrealSharp;

bool generateBindings = false;
bool checkWasmImports = false;
string checkWasmSide = "";
string checkWasmMain = "";
string? checkWasmGlue = null;
var checkWasmPeers = new List<string>();
bool setWasmMemory = false;
string setWasmMemoryMain = "";
string setWasmMemoryMiB = "";
bool printRuntimeDir = false;
string extensionApiPath = "";
string input = "";
string outDir = ".";
bool gdExtension = false;
bool dotnetModule = false;
bool unrealSharp = false;
var unrealSharpLoadOrder = new List<string>();
bool measure = false;
bool verbose = false;
bool autoRef = false;
bool useILDiet = true;
StrippingLevel strippingLevel = StrippingLevel.High;
string? ildietOutput = null;
var ildietSkipAssemblies = new List<string>();
var ildietArguments = new List<string>();
var linkXmlFiles = new List<string>();
bool sharedGenerics = true;
bool obfuscate = false;
bool hotupdateBase = false;
bool emitPatch = false;
string baseAbiPath = "";
uint patchVersion = 0;
bool patchRegCode = true;
List<string>? hotupdateRefs = null;
var references = new List<string>();
var noDefaultRefs = new List<string>();
var noAdoptAsync = new List<string>();
var cutMethods = new List<string>();
bool trimReflection = false;
bool compressMetadata = true;
var reflectionRoots = new List<string>();
var reflectionMetadataFormats = new List<string>();
var noManifestResources = new List<string>();
var manifestResourceRoots = new List<string>();
var directPInvokes = new List<string>();
var projectRoots = new List<string>();
var linkFeatures = new List<string>();
bool trimGodotClasses = false;
var godotClassRoots = new List<string>();
bool shadowStack = false;
FloatingPointMode floatingPointMode = FloatingPointMode.Strict;
int maxDegreeOfParallelism = 0;
string? isaSurfaceDump = null;
string godotApiPath = "";

for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--generate-bindings" && i + 1 < args.Length)
    {
        generateBindings = true;
        extensionApiPath = args[++i];
    }
    else if (args[i] == "--check-wasm-imports")
    {
        // Wasm side-module import-closure check (WasmSymbols): report every SIDE
        // import neither MAIN nor its JS glue can satisfy, before emscripten's
        // lazy stub turns it into an unnamed TypeError at first call. Exit 0 =
        // closed; 3 = unsatisfied symbols found (one per line on stdout, in
        // import-section order); 2 = malformed input or a glue lacking
        // wasmImports (an `error:` line on stderr — the check could not run).
        checkWasmImports = true;
        if (i + 2 >= args.Length)
        {
            Console.Error.WriteLine("error: --check-wasm-imports expects <side.wasm> <main.wasm> [<main.js>]");
            return 2;
        }
        checkWasmSide = args[++i];
        checkWasmMain = args[++i];
        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            checkWasmGlue = args[++i];
    }
    else if (args[i] == "--set-wasm-initial-memory")
    {
        // Rewrite an exported Web page's main module to start with <MiB> of
        // linear memory (WasmSymbols.SetInitialMemory). Exit 0 = rewritten or
        // already that size (a one-line report on stdout); 2 = refused or
        // unreadable, the file untouched (an `error:` line on stderr).
        setWasmMemory = true;
        if (i + 2 >= args.Length)
        {
            Console.Error.WriteLine("error: --set-wasm-initial-memory expects <main.wasm> <MiB>");
            return 2;
        }
        setWasmMemoryMain = args[++i];
        setWasmMemoryMiB = args[++i];
    }
    else if (args[i] == "--peer-module" && i + 1 < args.Length)
    {
        // Another side module staged on the same page: its exports join the
        // provided sets (the loader pools every global library's exports), its
        // own imports are the caller's separate --check-wasm-imports run. Only
        // meaningful with --check-wasm-imports; repeatable.
        checkWasmPeers.Add(args[++i]);
    }
    else if (args[i] == "-o" && i + 1 < args.Length)
    {
        outDir = args[++i];
    }
    else if (args[i] == "-r" && i + 1 < args.Length)
    {
        references.Add(args[++i]);
    }
    else if (args[i] == "--no-default-ref" && i + 1 < args.Length)
    {
        // Suppress one conditional default reference — a shim assembly shipped beside
        // this CLI that would otherwise be injected because the BCL assembly it serves
        // is in the load set (AssemblyLoadSet.InjectDefaultRefs). Repeatable, one shim per
        // occurrence; there is deliberately no blanket form, so a shim added to the
        // table later injects and forces a decision instead of being switched off by a
        // flag somebody wrote years earlier. A FLAG, never an environment variable: it
        // changes the emitted C++ (self-host fixpoint discipline). Unknown names are
        // rejected in TranspileDriver.Run, the point both CLIs share.
        noDefaultRefs.Add(args[++i]);
    }
    else if (args[i] == "--gdextension")
    {
        gdExtension = true;
    }
    else if (args[i] == "--unrealsharp")
    {
        unrealSharp = true;
    }
    else if (args[i] == "--unrealsharp-load-order" && i + 1 < args.Length)
    {
        unrealSharpLoadOrder.Add(args[++i]);
    }
    else if (args[i] == "--dotnet-module")
    {
        dotnetModule = true;
    }
    else if (args[i] == "--godot-api" && i + 1 < args.Length)
    {
        // The extension_api.json driving the GDExtension call map and class
        // tables. A FLAG because it changes the C++ a successful transpile
        // emits (the flag-not-env doctrine); DN2CPP_GODOT_API remains the
        // documented fallback for callers that cannot pass a flag, and the
        // default stays extension_api.json in the working directory
        // (resolution order in GodotBackend).
        godotApiPath = args[++i];
    }
    else if (args[i] == "--measure")
    {
        // Self-hosting feasibility harness: transpile the input and report every
        // reachable unsupported-IL / unmapped-intrinsic gap (instead of stopping at
        // the first), rather than emitting C++. See gates/selfhost-measure.sh.
        measure = true;
    }
    else if (args[i] == "--jobs")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("error: --jobs expects a positive integer");
            return 1;
        }
        string value = args[++i];
        if (!int.TryParse(value, out int jobs) || jobs <= 0)
        {
            Console.Error.WriteLine($"error: --jobs expects a positive integer, got '{value}'");
            return 1;
        }
        maxDegreeOfParallelism = jobs;
    }
    else if (args[i] == "--fp-mode")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("error: --fp-mode expects strict or precise");
            return 1;
        }
        string value = args[++i];
        if (value == "strict")
            floatingPointMode = FloatingPointMode.Strict;
        else if (value == "precise")
            floatingPointMode = FloatingPointMode.Precise;
        else
        {
            Console.Error.WriteLine($"error: --fp-mode expects strict or precise, got '{value}'");
            return 1;
        }
    }
    else if (args[i] == "--verbose")
    {
        // Expand the end-of-run reports that print a count by default into their
        // per-item detail. A flag rather than an env var for consistency; it
        // changes no emitted byte.
        verbose = true;
    }
    else if (args[i] == "--hotupdate-base")
    {
        // Hot-update base build: emit the ABI-contract hash constant into the
        // base binary and write the base-abi.json sidecar (docs/BPI-FORMAT.md).
        hotupdateBase = true;
    }
    else if (args[i] == "--emit-patch" && i + 1 < args.Length)
    {
        // Hot-update converter mode: bake the given patch assembly into a
        // Baked Patch Image instead of transpiling to C++ (docs/BPI-FORMAT.md).
        emitPatch = true;
        input = args[++i];
    }
    else if (args[i] == "--base-abi" && i + 1 < args.Length)
    {
        // The base build's ABI sidecar the converter stamps into the BPI.
        baseAbiPath = args[++i];
    }
    else if (args[i] == "--patch-version" && i + 1 < args.Length)
    {
        // Deployment ordering key stamped into the BPI header; a directory
        // load applies BPIs in ascending patchVersion order (0 = unversioned).
        // Parsed via int (a version number is small and non-negative) so the CLI
        // stays inside the self-host transpilable subset, and via TryParse (the
        // --max-heap-mb form) so a malformed value is a one-line error rather
        // than a raw FormatException.
        if (int.TryParse(args[++i], out int pv) && pv >= 0)
            patchVersion = (uint)pv;
        else
        {
            Console.Error.WriteLine($"error: --patch-version expects a non-negative integer, got '{args[i]}'");
            return 1;
        }
    }
    else if (args[i] == "--patch-regcode")
    {
        // Bake the BPI in the register code format (Header.flags bit0): same
        // abstract simulation as the stack encoding, the eval temp at depth d
        // becomes register argCount+localCount+d (docs/BPI-FORMAT.md "Register
        // code format"). This is the default; the flag makes it explicit.
        patchRegCode = true;
    }
    else if (args[i] == "--patch-stackcode")
    {
        // Bake the BPI in the stack-machine code format (Header.flags
        // bit0 clear) instead of the default register encoding.
        patchRegCode = false;
    }
    else if (args[i] == "--hotupdate-refs" && i + 1 < args.Length)
    {
        // Hot-update base build: a text file of extra patch-bindable roots
        // (one per line, '#' comments allowed) to force-emit even when the
        // base program never uses them: closed generic instantiations
        // ("OpenDef[arg,...]" — HybridCLR's AOTGenericReferences), generic
        // method instantiations ("DeclType::Method[arg,...]"), and plain
        // methods ("DeclType::Method", e.g. an engine-shim method only patch
        // code calls). docs/BPI-FORMAT.md.
        // ReadAllText + Split (not ReadAllLines): the intercepted ReadAllText is
        // in the self-host transpilable subset, ReadAllLines' StreamReader path is
        // not. The Where below drops empty lines (incl. the trailing newline).
        hotupdateRefs = File.ReadAllText(args[++i]).Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .ToList();
    }
    else if (args[i] == "--print-runtime-dir")
    {
        // Print where the C++ runtime sources live and exit. An installed tool
        // finds them beside the CLI (the package lays runtime/ and third_party/
        // out as siblings there); a repo-checkout or relocated CLI finds the
        // checkout's runtime/ by walking up from the executable directory.
        printRuntimeDir = true;
    }
    else if (args[i] == "--auto-ref")
    {
        // Eagerly load the transitive shared-framework reference closure before Build()
        // (from the passed CoreLib's directory) so external generic instantiations
        // resolve, instead of requiring every transitive dependency via explicit -r.
        // Opt-in while drift vs. the explicit-ref output is being measured.
        autoRef = true;
    }
    else if (args[i] == "--stripping-level")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("error: --stripping-level expects high, medium or low");
            return 1;
        }
        string value = args[++i];
        if (value == "high")
            strippingLevel = StrippingLevel.High;
        else if (value == "medium")
            strippingLevel = StrippingLevel.Medium;
        else if (value == "low")
            strippingLevel = StrippingLevel.Low;
        else
        {
            Console.Error.WriteLine($"error: --stripping-level expects high, medium or low, got '{value}'");
            return 1;
        }
    }
    else if (args[i] == "--no-ildiet")
    {
        useILDiet = false;
    }
    else if (args[i] == "--ildiet-skip-assembly" && i + 1 < args.Length)
    {
        ildietSkipAssemblies.Add(args[++i]);
    }
    else if (args[i] == "--ildiet-output" && i + 1 < args.Length)
    {
        ildietOutput = args[++i];
    }
    else if (args[i] == "--ildiet-arg")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("error: --ildiet-arg expects an argument");
            return 1;
        }
        ildietArguments.Add(args[++i]);
    }
    else if (args[i] == "--link-xml" && i + 1 < args.Length)
    {
        linkXmlFiles.Add(args[++i]);
    }
    else if (args[i] == "--project-root" && i + 1 < args.Length)
    {
        projectRoots.Add(args[++i]);
    }
    else if (args[i] == "--link-feature" && i + 1 < args.Length)
    {
        string feature = args[++i];
        if (feature != "com" && feature != "sre" && feature != "remoting")
        {
            Console.Error.WriteLine($"error: --link-feature expects com, sre, or remoting, got '{feature}'");
            return 1;
        }
        linkFeatures.Add(feature);
    }
    else if (args[i] == "--no-adopt-async" && i + 1 < args.Length)
    {
        // Opt OUT of custom-async-task adoption for one assembly (simple name,
        // repeatable): its [AsyncMethodBuilder] task types are NOT mapped onto the
        // intrinsic Task family — the library's real IL transpiles through the
        // general pipeline instead, making its whole API surface work, not just the
        // await plumbing. Adoption stays the default because `-r SomeLib.dll` must
        // never explode on task types the program does not touch. A name matching no
        // loaded module is a hard error: a typo falling back to adoption fails later
        // with the confusing "X::Member has no intrinsic mapping".
        noAdoptAsync.Add(args[++i]);
    }
    else if (args[i] == "--cut" && i + 1 < args.Length)
    {
        // Cut one method by name ("DeclType::Method", repeatable): its body is
        // never transpiled — the subtree only it reaches falls out of the tree —
        // and every call site is neutralized to the default result. The same
        // semantics as the backend bounded sets (docs/ARCHITECTURE.md §2), as a
        // per-run CLI lever: the carve-out a library-specific cut needs (e.g.
        // GDTask's TaskTracker -> StackTrace subtree) without baking library
        // names into dn2cpp. A spec resolving to no loaded method is a hard
        // error — a typo silently becoming a no-op cut is a footgun.
        cutMethods.Add(args[++i]);
    }
    else if (args[i] == "--trim-reflection")
    {
        // Strip the reflection member metadata (field / method / property tables, and
        // everything only they name: accessor thunks, invoker thunks, parameter and
        // generic-argument pools, attribute factories) of every class the program cannot
        // plausibly reflect over — everything outside the app module that is neither named
        // by a type token, nor a delegate, nor on a kept class's base chain, nor a
        // --reflection-root. Reading a stripped type's members at run time throws a
        // catchable PlatformNotSupportedException naming the type and this flag; it never
        // answers an empty member list. Constructors are NOT stripped (Type.GetConstructor
        // over a run-time-chosen type is a live cross-assembly path), and neither is any
        // of the rest of a type: name, base, interfaces, layout, vtable, Type object, enum
        // members and the ToString/Equals/GetHashCode/Finalize slots all stay.
        //
        // Off by default, and a FLAG rather than an environment variable: it changes the
        // C++ a successful transpile emits, and the self-host fixpoint requires that no
        // environment variable can do that.
        trimReflection = true;
    }
    else if (args[i] == "--no-metadata-compression")
    {
        compressMetadata = false;
    }
    else if (args[i] == "--reflection-metadata" && i + 1 < args.Length)
    {
        reflectionMetadataFormats.Add(args[++i]);
    }
    else if (args[i] == "--reflection-root" && i + 1 < args.Length)
    {
        // Keep one type's reflection metadata under --trim-reflection (repeatable). Named by
        // its full name ("MyGame.Save.Record"), or — for a generic — by its arity-stripped
        // definition name ("System.Collections.Generic.List"), which covers every
        // instantiation at once. A root matching no loaded type is a hard error: a typo
        // silently becoming a no-op root would surface as a PlatformNotSupportedException
        // in a shipped game, where the diagnostic reaches nobody.
        reflectionRoots.Add(args[++i]);
    }
    else if (args[i] == "--no-manifest-resources" && i + 1 < args.Length)
    {
        // Drop one assembly's embedded manifest resources from the image (repeatable,
        // named by assembly simple name). The dropped assembly's registry row keeps a
        // "resources dropped" bit, so a run-time query that misses throws a catchable
        // PlatformNotSupportedException instead of the null that means "no such
        // resource" in real .NET. A name matching no loaded assembly is a hard error:
        // a typo silently becoming a no-op drop would keep shipping the very bytes
        // this flag sheds. A FLAG, never an environment variable: it changes the C++
        // a successful transpile emits (self-host fixpoint discipline).
        noManifestResources.Add(args[++i]);
    }
    else if (args[i] == "--manifest-resource-root" && i + 1 < args.Length)
    {
        // Keep one resource under --no-manifest-resources (repeatable), named by its
        // exact manifest name ("System.Private.CoreLib.Strings.resources") — the
        // escape hatch for the one resource a program really reads out of an assembly
        // whose other blobs it wants shed. A root matching no embedded resource of any
        // dropped assembly is a hard error, for the --reflection-root reason.
        manifestResourceRoots.Add(args[++i]);
    }
    else if (args[i] == "--direct-pinvoke" && i + 1 < args.Length)
    {
        // Keep one module or module!entrypoint on the static-link path. The default
        // for user imports is lazy binding through the registered resolver and then
        // the platform loader. '*' selects every import for static-only targets.
        directPInvokes.Add(args[++i]);
    }
    else if (args[i] == "--trim-godot-classes")
    {
        // Applied to the loaded registry whether or not ILDiet rewrote it.
        trimGodotClasses = true;
    }
    else if (args[i] == "--godot-class-root" && i + 1 < args.Length)
    {
        // Retain the concrete wrapper for dynamically named engine types.
        // Both ILDiet and --trim-godot-classes validate the GodotSharp type name.
        godotClassRoots.Add(args[++i]);
    }
    else if (args[i] == "--max-heap-mb" && i + 1 < args.Length)
    {
        // A ceiling on the transpiler's own managed heap: past it the transpile
        // fails with an actionable error naming the phase, instead of taking the
        // machine into swap. Off unless asked for; DN2CPP_MAX_HEAP_MB is the same
        // lever for callers that cannot pass a flag (this wins over it).
        if (int.TryParse(args[++i], out int maxHeapMb) && maxHeapMb > 0)
            MemoryGuard.LimitBytes = (long)maxHeapMb * 1024 * 1024;
        else
        {
            Console.Error.WriteLine($"error: --max-heap-mb expects a positive integer, got '{args[i]}'");
            return 1;
        }
    }
    else if (args[i] == "--shared-generics")
    {
        // Canonical shared generics: group generic instantiations whose C++
        // layout coincides (enum / sub-8-byte integer args -> width-preserving
        // placeholders, reference args -> the single CnRef placeholder) under
        // a canonical owner instantiation, emit the owner's struct layout and
        // method bodies once per group, and bind each grouped instantiation's
        // calls/vtables to them. Bodies that would bake the instantiation's
        // identity read it from an rgctx table at run time, or fall back to
        // per-instantiation compilation. This is the default; the flag is
        // accepted as a no-op for compatibility with earlier opt-in usage.
        sharedGenerics = true;
    }
    else if (args[i] == "--obfuscate")
    {
        obfuscate = true;
    }
    else if (args[i] == "--no-shared-generics")
    {
        // Escape hatch: compile every generic instantiation monomorphically
        // (the pre-sharing behavior, byte-identical output).
        sharedGenerics = false;
    }
    else if (args[i] == "--shadow-stack")
    {
        // Opt-in shadow stack: plant a Dn2CppShadowFrame RAII guard in every
        // compiled body's prologue, buying exact throw traces on every platform —
        // emitter-stamped frame names that survive -O2 inlining and exist on WASM,
        // where the PAL backtrace reports nothing — for a per-call push/pop cost.
        // Off by default, and a FLAG rather than an environment variable: it changes
        // the C++ a successful transpile emits.
        shadowStack = true;
    }
    else if (args[i] == "--dump-isa-surface" && i + 1 < args.Length)
    {
        // Diagnostic: write the platform-ISA contract surface (families, tokens, helper
        // names) of the loaded CoreLib as TSV and stop before reachability; emits no C++.
        isaSurfaceDump = args[++i];
    }
    else if (args[i].StartsWith('-'))
    {
        Console.Error.WriteLine($"error: unrecognized option '{args[i]}'");
        return 1;
    }
    else if (string.IsNullOrEmpty(input))
    {
        input = args[i];
    }
    else
    {
        Console.Error.WriteLine($"error: unexpected argument '{args[i]}' (input already set to '{input}')");
        return 1;
    }
}

if (unrealSharp && (generateBindings || checkWasmImports || setWasmMemory || printRuntimeDir))
{
    Console.Error.WriteLine("error: --unrealsharp cannot be combined with a utility command");
    return 1;
}
if (unrealSharpLoadOrder.Count > 0 && !unrealSharp)
{
    Console.Error.WriteLine("error: --unrealsharp-load-order requires --unrealsharp");
    return 1;
}

if (printRuntimeDir)
{
    // Walk up from the executable directory to the nearest runtime/CMakeLists.txt.
    // Installed tool: found immediately (tools/<tfm>/any/runtime). Repo checkout
    // (bin/<cfg>/<tfm>) or the self-hosted binary under artifacts/: found at the
    // repository root. The result is the -S argument for the native cmake build.
    string? probe = AppContext.BaseDirectory;
    while (!string.IsNullOrEmpty(probe))
    {
        string runtimeDir = Path.Combine(probe, "runtime");
        if (File.Exists(Path.Combine(runtimeDir, "CMakeLists.txt")))
        {
            Console.WriteLine(Path.GetFullPath(runtimeDir));
            return 0;
        }
        // GetDirectoryName alone walks up: the first step merely drops
        // BaseDirectory's trailing separator (re-probing the same level once,
        // harmlessly), each later step ascends, and the root yields null.
        // Deliberately no TrimEnd — it is outside the self-host subset.
        probe = Path.GetDirectoryName(probe);
    }
    Console.Error.WriteLine($"error: no runtime/CMakeLists.txt found at or above {AppContext.BaseDirectory}");
    return 1;
}

if (checkWasmPeers.Count > 0 && !checkWasmImports)
{
    Console.Error.WriteLine("error: --peer-module is only meaningful with --check-wasm-imports");
    return 1;
}
if (setWasmMemory && checkWasmImports)
{
    Console.Error.WriteLine("error: --set-wasm-initial-memory and --check-wasm-imports are separate runs");
    return 2;
}
if (checkWasmImports)
{
    try
    {
        return WasmSymbols.PrintUnsatisfied(checkWasmSide, checkWasmMain, checkWasmGlue, checkWasmPeers) == 0 ? 0 : 3;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 2;
    }
}
if (setWasmMemory)
{
    if (!int.TryParse(setWasmMemoryMiB, out int mib) || mib <= 0)
    {
        Console.Error.WriteLine($"error: --set-wasm-initial-memory expects a positive integer MiB, got '{setWasmMemoryMiB}'");
        return 2;
    }
    try
    {
        Console.Write(WasmSymbols.SetInitialMemory(setWasmMemoryMain, mib) + "\n");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"error: {ex.Message}");
        return 2;
    }
}

// --generate-bindings already takes the API dump as its own argument, so a
// --godot-api riding along has nothing to name — and this block returns before
// the transpile-path checks below, so without this guard the flag would be
// silently ignored (the said-out-loud policy of the checks below).
if (generateBindings && !string.IsNullOrEmpty(godotApiPath))
{
    Console.Error.WriteLine("error: --godot-api is meaningless with --generate-bindings, which takes the extension_api.json as its own argument");
    return 1;
}
if (generateBindings)
{
    try
    {
        // Optional positional arg overrides the shims output path. The default is
        // the canonical shared-shim location (src/GodotSharpShim); both godot
        // samples consume it via a GodotSharp.csproj ProjectReference. (Writing into
        // the GodotSample dir would let the sample's own .cs glob compile it and
        // collide with the referenced GodotSharp types.)
        string shimsPath = string.IsNullOrEmpty(input) ? "src/GodotSharpShim/GodotShims.g.cs" : input;
        Console.WriteLine($"[dn2cpp] Generating engine shims from {extensionApiPath}...");
        BindingGenerator.Run(extensionApiPath, shimsPath);
        Console.WriteLine($"[dn2cpp] Done! Generated:\n  - {shimsPath}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"error during generation: {ex}");
        return 3;
    }
}

if (string.IsNullOrEmpty(input))
{
    Console.Error.WriteLine("Usage: dn2cpp <assembly.dll> [-o <output-dir>] [-r <ref.dll>] [--no-default-ref <DnZlib|DnBrotli|DnZstd|DnHttp>] [--direct-pinvoke <module[!entrypoint]|*>] [--auto-ref] [--stripping-level <high|medium|low>] [--no-ildiet] [--ildiet-output <dir>] [--ildiet-skip-assembly <name>] [--ildiet-arg <argument>] [--link-xml <file>] [--project-root <dir>] [--link-feature <com|sre|remoting>] [--jobs <n>] [--fp-mode <strict|precise>] [--no-shared-generics] [--obfuscate] [--shadow-stack] [--no-metadata-compression] [--reflection-metadata <type>=native|packed] [--trim-reflection] [--reflection-root <Type.Full.Name>] [--no-manifest-resources <Assembly>] [--manifest-resource-root <manifest.name>] [--trim-godot-classes] [--godot-class-root <Godot.Full.Name>] [--max-heap-mb <n>] [--verbose] [--dump-isa-surface <file>] [--gdextension [--godot-api <extension_api.json>]] [--dotnet-module] [--unrealsharp --unrealsharp-load-order <file>...] [--hotupdate-base] [--emit-patch <patch.dll> --base-abi <base-abi.json> [--patch-version <n>] [--patch-stackcode]] [--generate-bindings <extension_api.json>] [--check-wasm-imports <side.wasm> <main.wasm> [<main.js>] [--peer-module <peer.wasm>]...] [--set-wasm-initial-memory <main.wasm> <MiB>] [--print-runtime-dir]");
    return 1;
}

// One backend per transpile: --gdextension and --dotnet-module name different
// lanes (shim-based GDExtension vs. real-GodotSharp mono-module drop-in), so
// asking for both is a mistake said out loud rather than silently resolved.
if ((gdExtension && dotnetModule) || (unrealSharp && (gdExtension || dotnetModule)))
{
    Console.Error.WriteLine("error: --gdextension, --dotnet-module and --unrealsharp are mutually exclusive (one backend per transpile)");
    return 1;
}
if (unrealSharp && (unrealSharpLoadOrder.Count == 0 || trimReflection || hotupdateBase || emitPatch))
{
    Console.Error.WriteLine("error: --unrealsharp requires --unrealsharp-load-order and does not support --trim-reflection or hot-update images");
    return 1;
}
// --godot-api names the dump only the GDExtension backend reads — on any other
// backend it would be silently ignored, so asking is a mistake said out loud.
if (!string.IsNullOrEmpty(godotApiPath) && !gdExtension)
{
    Console.Error.WriteLine("error: --godot-api requires --gdextension (it locates the extension_api.json driving the GDExtension call map)");
    return 1;
}
// --trim-godot-classes is a statement about the real GodotSharp's constructor
// registry, which only the --dotnet-module lane transpiles — elsewhere there is
// nothing to trim, so asking is a mistake said out loud.
if (trimGodotClasses && !dotnetModule)
{
    Console.Error.WriteLine("error: --trim-godot-classes requires --dotnet-module (it trims the real GodotSharp engine-wrapper registry)");
    return 1;
}
if (godotClassRoots.Count != 0 && (!dotnetModule || (!useILDiet && !trimGodotClasses)))
{
    Console.Error.WriteLine("error: --godot-class-root requires --dotnet-module with ILDiet or --trim-godot-classes");
    return 1;
}
// A hot-update base build must keep every wrapper patch code could bind against
// — the same whole-surface contract that disables --trim-reflection there.
// Warn + disable rather than hard error, mirroring that flag's handling.
if (trimGodotClasses && hotupdateBase)
{
    Console.Error.WriteLine(
        "[dn2cpp] --trim-godot-classes is ignored under --hotupdate-base: a patch "
        + "may bind against any engine wrapper, so the base image keeps them all.");
    trimGodotClasses = false;
}

if (emitPatch && obfuscate)
{
    Console.Error.WriteLine("error: --obfuscate does not support hot-update patch emission");
    return 2;
}

if (emitPatch)
{
    return PatchConverter.Run(input, references, baseAbiPath, outDir, patchVersion, patchRegCode);
}

// Method-body chunk size for the split C++ output (~1MB default). DN2CPP_SPLIT_BYTES
// overrides it — a gate forces small chunks to exercise multi-TU builds; 0 disables
// splitting (single generated.cpp). Read here in the full CLI only; the self-hosted
// console CLI keeps the default and adds no environment dependency.
int splitBytes = 1 << 20;
if (EnvKnobs.Int(EnvKnobs.SplitBytes) is { } splitOverride)
    splitBytes = splitOverride;

// Pure .NET console output by default; the Godot backend layers GDExtension
// registration tables on top, and the .NET-module backend emits the engine mono
// module's godotsharp_game_main_init export. The pipeline itself lives in the
// shared backend-agnostic driver.
IEmitBackend backend = unrealSharp ? new UnrealSharpBackend(unrealSharpLoadOrder)
    : dotnetModule ? new DotnetModuleBackend(trimGodotClasses, godotClassRoots)
    : gdExtension ? new GodotBackend(string.IsNullOrEmpty(godotApiPath) ? null : godotApiPath)
    : new ConsoleBackend();
return TranspileDriver.Run(new TranspileOptions
{
    Input = input,
    References = references,
    NoDefaultRefs = noDefaultRefs,
    OutDir = outDir,
    Measure = measure,
    MaxDegreeOfParallelism = maxDegreeOfParallelism,
    Verbose = verbose,
    Backend = backend,
    SplitBytes = splitBytes,
    AutoRef = autoRef,
    SharedGenerics = sharedGenerics,
    Obfuscate = obfuscate,
    HotupdateBase = hotupdateBase,
    HotupdateRefs = hotupdateRefs,
    NoAdoptAsync = noAdoptAsync,
    CutMethods = cutMethods,
    TrimReflection = trimReflection,
    CompressMetadata = compressMetadata,
    ReflectionRoots = reflectionRoots,
    ReflectionMetadataFormats = reflectionMetadataFormats,
    NoManifestResources = noManifestResources,
    ManifestResourceRoots = manifestResourceRoots,
    DirectPInvokes = directPInvokes,
    UseILDiet = useILDiet,
    StrippingLevel = strippingLevel,
    ILDietOutput = ildietOutput,
    ILDietSkipAssemblies = ildietSkipAssemblies,
    ILDietArguments = ildietArguments,
    LinkXmlFiles = linkXmlFiles,
    ProjectRoots = projectRoots,
    LinkFeatures = linkFeatures,
    ShadowStack = shadowStack,
    FloatingPointMode = floatingPointMode,
    IsaSurfaceDump = isaSurfaceDump,
});
