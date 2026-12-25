using Dn2Cpp;

// Console-only dn2cpp CLI: the pure-.NET console transpiler with no Dn2Cpp.Godot
// dependency. This is the self-host target for console-closure measurement —
// transpiling *this* exe reaches only what a normal console transpile actually
// runs (ConsoleBackend), without the Godot lane's --generate-bindings /
// BindingGenerator.Run subtree that the full CLI statically roots but never
// executes on the console path (=, out of console-self-host scope).
//
// Supports only the console transpile arguments, including the shared
// preservation controls. There is no --gdextension / --generate-bindings here;
// the GDExtension path lives in the full `dn2cpp` CLI. The transpile pipeline
// itself is the shared backend-agnostic Dn2Cpp.TranspileDriver, so this CLI's
// console output is byte-identical to the full CLI's ConsoleBackend path.

// A native build of this CLI starts with the host's culture, which must not reach the
// emitted text: U+2212 before a negative number, for one, is not C++.
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

string input = "";
string outDir = ".";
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
bool shadowStack = false;
bool fastLinq = false;
FloatingPointMode floatingPointMode = FloatingPointMode.Strict;
ReflectionTrimLevel? reflectionTrimLevel = null;
bool compressMetadata = true;
int maxDegreeOfParallelism = 0;
var references = new List<string>();
var noDefaultRefs = new List<string>();
var projectRoots = new List<string>();
var linkFeatures = new List<string>();
var reflectionMetadataFormats = new List<string>();
var reflectionRoots = new List<string>();

for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "-o" && i + 1 < args.Length)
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
        // is in the load set. Repeatable, one shim per occurrence, no blanket form (a
        // shim added later must inject and force a decision, not be silently covered by
        // an old flag). A FLAG, never an environment variable: it changes the emitted
        // C++. Unknown names are rejected in the shared TranspileDriver.
        noDefaultRefs.Add(args[++i]);
    }
    else if (args[i] == "--measure")
    {
        // self-hosting feasibility harness: transpile the input and report every
        // reachable unsupported-IL / unmapped-intrinsic gap (instead of stopping at
        // the first), rather than emitting C++. See gates/selfhost-measure-console.sh.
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
        // per-item detail. Mirrors the full CLI so one command line works on both.
        verbose = true;
    }
    else if (args[i] == "--auto-ref")
    {
        // Eagerly load the transitive shared-framework reference closure before Build()
        // so external generic instantiations resolve without explicit -r for every
        // transitive dependency. Opt-in while drift is being measured.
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
    else if (args[i] == "--reflection-trim-level")
    {
        string value = i + 1 < args.Length ? args[++i] : "";
        reflectionTrimLevel = value.ToLowerInvariant() switch
        {
            "none" => ReflectionTrimLevel.None,
            "conservative" => ReflectionTrimLevel.Conservative,
            "aggressive" => ReflectionTrimLevel.Aggressive,
            _ => null,
        };
        if (reflectionTrimLevel is null)
        {
            Console.Error.WriteLine($"error: --reflection-trim-level expects none, conservative or aggressive, got '{value}'");
            return 1;
        }
    }
    else if (args[i] == "--reflection-root")
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("error: --reflection-root expects a type name");
            return 1;
        }
        reflectionRoots.Add(args[++i]);
    }
    else if (args[i] == "--no-metadata-compression")
    {
        compressMetadata = false;
    }
    else if (args[i] == "--reflection-metadata" && i + 1 < args.Length)
    {
        reflectionMetadataFormats.Add(args[++i]);
    }
    else if (args[i] == "--obfuscate")
    {
        obfuscate = true;
    }
    else if (args[i] == "--no-shared-generics")
    {
        // Escape hatch: compile every generic instantiation monomorphically
        // instead of the default canonical shared-generics grouping.
        sharedGenerics = false;
    }
    else if (args[i] == "--shadow-stack")
    {
        // Opt-in shadow stack: a Dn2CppShadowFrame guard in every compiled
        // body's prologue buys exact throw traces (surviving -O2 inlining, working
        // on WASM) for a per-call cost. A FLAG, never an environment variable: it
        // changes the emitted C++ (self-host fixpoint discipline).
        shadowStack = true;
    }
    else if (args[i] == "--fast-linq")
    {
        // System.Linq's speed-optimized variant instead of the default
        // size-optimized one. A flag, never an environment variable: it changes
        // the emitted C++ (self-host fixpoint discipline).
        fastLinq = true;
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

if (string.IsNullOrEmpty(input))
{
    Console.Error.WriteLine("Usage: dn2cpp-console <assembly.dll> [-o <output-dir>] [-r <ref.dll>] [--no-default-ref <DnZlib|DnBrotli|DnZstd|DnHttp>] [--auto-ref] [--stripping-level <high|medium|low>] [--no-ildiet] [--ildiet-output <dir>] [--ildiet-skip-assembly <name>] [--ildiet-arg <argument>] [--link-xml <file>] [--project-root <dir>] [--link-feature <com|sre|remoting>] [--jobs <n>] [--fp-mode <strict|precise>] [--no-shared-generics] [--obfuscate] [--shadow-stack] [--fast-linq] [--reflection-trim-level <none|conservative|aggressive>] [--reflection-root <Type.Full.Name>] [--no-metadata-compression] [--reflection-metadata <type>=native|packed] [--measure] [--verbose]");
    return 1;
}

return TranspileDriver.RunConsole(new TranspileOptions
{
    Input = input,
    References = references,
    NoDefaultRefs = noDefaultRefs,
    OutDir = outDir,
    Measure = measure,
    MaxDegreeOfParallelism = maxDegreeOfParallelism,
    Verbose = verbose,
    AutoRef = autoRef,
    SharedGenerics = sharedGenerics,
    Obfuscate = obfuscate,
    ShadowStack = shadowStack,
    FastLinq = fastLinq,
    FloatingPointMode = floatingPointMode,
    UseILDiet = useILDiet,
    StrippingLevel = strippingLevel,
    ReflectionTrimLevel = reflectionTrimLevel,
    ReflectionRoots = reflectionRoots,
    ILDietOutput = ildietOutput,
    ILDietSkipAssemblies = ildietSkipAssemblies,
    ILDietArguments = ildietArguments,
    LinkXmlFiles = linkXmlFiles,
    ProjectRoots = projectRoots,
    LinkFeatures = linkFeatures,
    ReflectionMetadataFormats = reflectionMetadataFormats,
    CompressMetadata = compressMetadata,
});
