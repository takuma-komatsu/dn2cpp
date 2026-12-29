using System.Globalization;
using Godot;
using GodotTools.Export;
using OS = FixtureOS;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
bool supportsRuntimeIL = typeof(Dn2CppOptimizationOptions).GetProperty("RuntimeIL") is not null;
Check(supportsRuntimeIL || !args.Contains("--require-runtime-il"), "--require-runtime-il requires a Godot fork with Runtime IL support");
string work = args[0];
Directory.CreateDirectory(work);
File.WriteAllText(Path.Combine(work, "Game.dll"), "published input");
GodotSharpDirs.ProjectCsProjPath = Path.Combine(work, "Game.csproj");
string[] names = ["trim_godot_classes", "shared_generics", "compress_metadata"];
string[] flags = ["--reflection-trim-level", "conservative", "--trim-godot-classes", "--no-shared-generics", "--no-metadata-compression"];
string[][] extras = [[], ["--reflection-trim-level", "conservative", "--trim-godot-classes", "--shared-generics", "--no-ildiet"], ["--no-shared-generics"], ["--no-metadata-compression"]];
bool?[] values = [null, true, false];
string[] levels = ["high", "medium", "low"];
int runs = 0;
foreach (string platform in OS.PlatformFeatureMap.Keys)
{
    var editor = new EditorExportPlatform(platform);
    var probe = new ExportProbe(platform, work);
    var definitions = probe._GetExportOptions(editor);
    foreach (string name in names.Append("il_prestripping").Append("runtime_il"))
    {
        string key = "dotnet/dn2cpp/" + name;
        var definition = definitions.SingleOrDefault(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] == key);
        if (name == "runtime_il" && !supportsRuntimeIL)
        {
            Check(definition is null, platform + " exposes runtime_il without Dn2CppOptimizationOptions.RuntimeIL");
            continue;
        }
        if (definition is null) throw new InvalidOperationException(platform + " missing " + key);
        Check((bool)definition["default_value"] == (name != "runtime_il"), platform + " default " + name);
        Check((int)((Godot.Collections.Dictionary)definition["option"])["type"] == (int)Variant.Type.Bool, "boolean option");
        foreach (int backend in new[] { 0, 1, 2 })
        {
            probe.Preset["dotnet/export_backend"] = backend;
            Check(probe._GetExportOptionVisibility(editor, key) == (backend == 2), platform + " visibility " + name);
        }
    }
    const string strippingKey = "dotnet/dn2cpp/stripping_level";
    const string reflectionKey = "dotnet/dn2cpp/reflection_trim_level";
    const string oldEnumKey = "dotnet/dn2cpp/reflection_trimming";
    const string oldBoolKey = "dotnet/dn2cpp/trim_reflection";
    Check(!definitions.Any(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] is oldEnumKey or oldBoolKey),
        "retired settings are not exposed");
    var reflectionDefinition = definitions.Single(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] == reflectionKey);
    var reflectionOption = (Godot.Collections.Dictionary)reflectionDefinition["option"];
    Check((int)reflectionDefinition["default_value"] == 0 && (int)reflectionOption["type"] == (int)Variant.Type.Int
        && (int)reflectionOption["hint"] == (int)PropertyHint.Enum && (string)reflectionOption["hint_string"] == "Use Stripping Level,None,Conservative,Aggressive",
        platform + " reflection trimming follows the stripping level by default");
    const string presetExtraKey = "dotnet/dn2cpp/extra_transpile_args";
    var strippingDefinition = definitions.Single(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] == strippingKey);
    var strippingOption = (Godot.Collections.Dictionary)strippingDefinition["option"];
    Check((int)strippingDefinition["default_value"] == 0, platform + " default stripping level");
    Check((int)strippingOption["type"] == (int)Variant.Type.Int, "stripping enum option");
    Check((int)strippingOption["hint"] == (int)PropertyHint.Enum && (string)strippingOption["hint_string"] == "High,Medium,Low", "stripping choices");
    foreach (int backend in new[] { 0, 1, 2 })
    {
        probe.Preset["dotnet/export_backend"] = backend;
        Check(probe._GetExportOptionVisibility(editor, strippingKey) == (backend == 2), platform + " stripping visibility");
        Check(probe._GetExportOptionVisibility(editor, reflectionKey) == (backend == 2), platform + " reflection visibility");
    }
    const string overrideMemoryKey = "dotnet/dn2cpp/override_initial_memory";
    const string initialMemoryKey = "dotnet/dn2cpp/initial_memory_mb";
    var memoryDefinitions = definitions
        .Where(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] is overrideMemoryKey or initialMemoryKey)
        .ToDictionary(item => (string)((Godot.Collections.Dictionary)item["option"])["name"]);
    Check(memoryDefinitions.Count == (platform == "web" ? 2 : 0), platform + " initial-memory options are Web-only");
    if (platform == "web")
    {
        var overrideDefinition = memoryDefinitions[overrideMemoryKey];
        var memoryDefinition = memoryDefinitions[initialMemoryKey];
        var memoryOption = (Godot.Collections.Dictionary)memoryDefinition["option"];
        Check((int)((Godot.Collections.Dictionary)overrideDefinition["option"])["type"] == (int)Variant.Type.Bool
            && !(bool)overrideDefinition["default_value"] && (bool)overrideDefinition["update_visibility"],
            "initial-memory override defaults off and refreshes visibility");
        Check((int)memoryOption["type"] == (int)Variant.Type.Int && (int)memoryDefinition["default_value"] == 64
            && (int)memoryOption["hint"] == (int)PropertyHint.Range && (string)memoryOption["hint_string"] == "32,2048",
            "initial memory value option");
        foreach (int backend in new[] { 0, 1, 2 })
        foreach (bool? enabled in values)
        {
            probe.Preset.Clear();
            probe.Preset["dotnet/export_backend"] = backend;
            if (enabled.HasValue) probe.Preset[overrideMemoryKey] = enabled.Value;
            Check(probe._GetExportOptionVisibility(editor, overrideMemoryKey) == (backend == 2), "initial-memory override visibility");
            Check(probe._GetExportOptionVisibility(editor, initialMemoryKey) == (backend == 2 && enabled == true),
                "initial memory value visible only with the override");
        }
    }
    foreach (bool? classes in values)
    foreach (bool? shared in values)
    foreach (bool? compression in values)
    foreach (bool? ildiet in values)
    foreach (string[] extra in extras)
    {
        probe.Preset.Clear();
        bool?[] selected = [classes, shared, compression, ildiet];
        string[] keys = [.. names, "il_prestripping"];
        for (int i = 0; i < keys.Length; i++)
            if (selected[i].HasValue)
                probe.Preset["dotnet/dn2cpp/" + keys[i]] = selected[i]!.Value;
        ProjectSettings.Extra = extra;
        string[] actual = probe.Generate();
        CheckStripping(actual, "high");
        var expected = new List<string>();
        if (classes ?? true) expected.Add("--trim-godot-classes");
        if (!(shared ?? true)) expected.Add("--no-shared-generics");
        if (!(compression ?? true)) expected.Add("--no-metadata-compression");
        if (!(ildiet ?? true)) expected.Add("--no-ildiet");
        expected.AddRange(extra);
        string[] switches = actual.Where(arg => flags.Contains(arg) || arg is "--shared-generics" or "--no-ildiet").ToArray();
        Check(switches.SequenceEqual(expected), $"{platform}: expected {string.Join(' ', expected)}, got {string.Join(' ', switches)}");
        Check(actual.Contains("--dotnet-module") && actual.Contains("--auto-ref"), "base transpile arguments");
        Check(actual.Contains("--direct-pinvoke") == (platform is "web" or "ios"), "target argument path");
        Check(actual.Contains("com") == (platform == "windows"), "Windows argument path");
        runs++;
    }
    foreach (string? mode in new string?[] { null, "strict", "precise" })
    {
        probe.Preset.Clear();
        ProjectSettings.Extra = mode is null ? [] : ["--fp-mode", mode];
        string[] actual = probe.Generate();
        Check(actual.Count(value => value == "--fp-mode") == (mode is null ? 0 : 1), "floating-point mode is opt-in");
        if (mode is not null)
        {
            int index = Array.IndexOf(actual, "--fp-mode");
            Check(index + 1 < actual.Length && actual[index + 1] == mode, platform + " floating-point mode reaches CLI");
        }
        runs++;
    }
    foreach (int? level in new int?[] { null, 0, 1, 2 })
    foreach (bool? ildiet in values)
    foreach (bool duplicate in new[] { false, true })
    {
        probe.Preset.Clear();
        if (level.HasValue) probe.Preset[strippingKey] = level.Value;
        if (ildiet.HasValue) probe.Preset["dotnet/dn2cpp/il_prestripping"] = ildiet.Value;
        string expectedLevel = levels[level ?? 0];
        ProjectSettings.Extra = duplicate ? ["--stripping-level", expectedLevel, "--ildiet-skip-assembly", "Library"] : [];
        if (duplicate)
            probe.Preset[presetExtraKey] = new[] { "--stripping-level", expectedLevel, "--reflection-root", "Game.Type" };
        string[] actual = probe.Generate();
        CheckStripping(actual, expectedLevel);
        Check(actual.Contains("--no-ildiet") == (ildiet == false), "stripping level independent of prestripping");
        Check(actual.Contains("Library") == duplicate && actual.Contains("Game.Type") == duplicate,
            "matching project and preset pairs deduplicate without dropping unrelated arguments");
        runs++;
    }
    for (int level = 0; level < levels.Length; level++)
    foreach (int? setting in new int?[] { null, 0, 1, 2, 3 })
    {
        probe.Preset.Clear();
        probe.Preset[strippingKey] = level;
        if (setting is int value) probe.Preset[reflectionKey] = value;
        probe.Preset[oldEnumKey] = 1;
        probe.Preset[oldBoolKey] = true;
        ProjectSettings.Extra = [];
        string[] expected = setting switch
        {
            1 => ["none"],
            2 => ["conservative"],
            3 => ["aggressive"],
            _ => [],
        };
        string[] ReflectionValues()
        {
            string[] actual = probe.Generate();
            return actual.Select((arg, index) => (arg, index))
                .Where(pair => pair.arg == "--reflection-trim-level")
                .Select(pair => actual[pair.index + 1]).ToArray();
        }
        Check(ReflectionValues().SequenceEqual(expected), platform + " stripping level and reflection override");
        ProjectSettings.Extra = ["--reflection-trim-level", "none"];
        probe.Preset[presetExtraKey] = new[] { "--reflection-trim-level", "aggressive" };
        Check(ReflectionValues().SequenceEqual([.. expected, "none", "aggressive"]),
            platform + " project and preset flags follow the reflection selection");
        runs++;
    }
    foreach (object invalid in new object[] { -1, 4, 4_294_967_297L, true, "Aggressive" })
    {
        probe.Preset.Clear();
        probe.Preset[reflectionKey] = invalid;
        ProjectSettings.Extra = [];
        ExpectInvalid(() => probe.Generate(), "Reflection Trim Level");
        runs++;
    }
    foreach (long invalid in new long[] { -1, 3, 4_294_967_298 })
    {
        probe.Preset.Clear();
        probe.Preset[strippingKey] = invalid;
        ProjectSettings.Extra = [];
        ExpectInvalid(() => probe.Generate(), "Stripping Level");
        runs++;
    }
    for (int level = 0; level < levels.Length; level++)
    foreach (string? invalid in new[] { null, "unknown", levels[(level + 1) % levels.Length], levels[(level + 2) % levels.Length] })
    foreach (bool inPreset in new[] { false, true })
    {
        string[] extra = invalid is null ? ["--stripping-level"] : ["--stripping-level", invalid];
        probe.Preset.Clear();
        probe.Preset[strippingKey] = level;
        ProjectSettings.Extra = inPreset ? [] : extra;
        if (inPreset)
            probe.Preset[presetExtraKey] = extra;
        ExpectInvalid(() => probe.Generate(), "extra_transpile_args");
        runs++;
    }
}
Console.WriteLine($"PASS: export option definitions, visibility and argument generation ({runs} platform/preset/extra-argument cases)");

int additionalArgumentRuns = 0;
foreach (string platform in OS.PlatformFeatureMap.Keys)
{
    var editor = new EditorExportPlatform(platform);
    var probe = new ExportProbe(platform, work);
    var definitions = probe._GetExportOptions(editor);
    foreach (string name in new[] { "extra_transpile_args", "extra_ildiet_args" })
    {
        string key = "dotnet/dn2cpp/" + name;
        var definition = definitions.Single(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] == key);
        Check(((string[])definition["default_value"]).Length == 0, platform + " default " + name);
        Check((int)((Godot.Collections.Dictionary)definition["option"])["type"] == (int)Variant.Type.PackedStringArray, "argument array option");
        foreach (int backend in new[] { 0, 1, 2 })
        {
            probe.Preset["dotnet/export_backend"] = backend;
            Check(probe._GetExportOptionVisibility(editor, key) == (backend == 2), platform + " visibility " + name);
        }
    }

    probe.Preset.Clear();
    ProjectSettings.Extra = [];
    string[] missing = probe.Generate();
    probe.Preset["dotnet/dn2cpp/extra_transpile_args"] = Array.Empty<string>();
    probe.Preset["dotnet/dn2cpp/extra_ildiet_args"] = Array.Empty<string>();
    Check(probe.Generate().SequenceEqual(missing), platform + " absent and empty arguments match");
    additionalArgumentRuns += 2;

    string[] projectArgs = ["--fp-mode", "strict", "--direct-pinvoke", "project native library"];
    string[] presetArgs = ["--fp-mode", "precise", "--link-xml", @"C:\game data\link.xml", "--unknown-transpiler-option"];
    string[] ildietArgs = ["--work-budget", "1234", "--unknown-ildiet-option", "literal \"quotes\" and spaces", ""];
    ProjectSettings.Extra = ["--stripping-level", "high", .. projectArgs];
    probe.Preset["dotnet/dn2cpp/extra_transpile_args"] = new[] { "--stripping-level", "high" }.Concat(presetArgs).ToArray();
    probe.Preset["dotnet/dn2cpp/extra_ildiet_args"] = ildietArgs;
    string[] actual = probe.Generate();
    string[] expected = [.. missing[..^2], .. projectArgs, .. presetArgs,
        .. ildietArgs.SelectMany(argument => new[] { "--ildiet-arg", argument }), .. missing[^2..]];
    Check(actual.SequenceEqual(expected), platform + " project/preset order and literal argument boundaries");
    CheckStripping(actual, "high");
    additionalArgumentRuns++;

}
Console.WriteLine($"PASS: preset CLI argument defaults, visibility, ordering and literal tokens ({additionalArgumentRuns} cases)");

const string wasmOptimizationKey = "dotnet/dn2cpp/wasm_optimization_level";
int wasmOptimizationRuns = 0;
ProjectSettings.Extra = [];
foreach (string platform in OS.PlatformFeatureMap.Keys)
{
    var editor = new EditorExportPlatform(platform);
    var probe = new ExportProbe(platform, work);
    var definitions = probe._GetExportOptions(editor)
        .Where(item => (string)((Godot.Collections.Dictionary)item["option"])["name"] == wasmOptimizationKey).ToArray();
    Check(definitions.Length == (platform == "web" ? 1 : 0), platform + " wasm optimization is Web-only");
    if (platform != "web")
    {
        probe.Preset[wasmOptimizationKey] = 0;
        Check(probe.Configure().Length == 0, platform + " ignores the Web-only optimization level");
        wasmOptimizationRuns++;
        continue;
    }

    var option = (Godot.Collections.Dictionary)definitions[0]["option"];
    Check((int)definitions[0]["default_value"] == 2 && (int)option["type"] == (int)Variant.Type.Int,
        "wasm optimization defaults to O2");
    Check((int)option["hint"] == (int)PropertyHint.Enum && (string)option["hint_string"] == "O1:1,O2:2,O3:3",
        "wasm optimization choices");
    foreach (int backend in new[] { 0, 1, 2 })
    {
        probe.Preset["dotnet/export_backend"] = backend;
        Check(probe._GetExportOptionVisibility(editor, wasmOptimizationKey) == (backend == 2), "wasm optimization visibility");
    }

    probe.Preset.Clear();
    string[] transpileArguments = probe.Generate();
    foreach (long? level in new long?[] { null, 1, 2, 3 })
    {
        probe.Preset.Clear();
        if (level.HasValue) probe.Preset[wasmOptimizationKey] = level.Value;
        Check(probe.Configure().SequenceEqual(new[] { "-DDN2CPP_WASM_OPTIMIZATION_LEVEL=" + (level ?? 2) }),
            "selected or missing wasm optimization level reaches configure");
        Check(probe.Generate().SequenceEqual(transpileArguments), "wasm optimization leaves transpile arguments unchanged");
        wasmOptimizationRuns++;
    }
    probe.Preset.Remove(wasmOptimizationKey);
    Check(probe.Configure().SequenceEqual(new[] { "-DDN2CPP_WASM_OPTIMIZATION_LEVEL=2" }),
        "default configure overwrites the previously selected level");
    wasmOptimizationRuns++;
    foreach (long invalid in new long[] { -1, 0, 4, 4_294_967_298 })
    {
        probe.Preset[wasmOptimizationKey] = invalid;
        ExpectInvalid(() => probe.Configure(), "Wasm Optimization Level");
        wasmOptimizationRuns++;
    }
    probe.Preset[wasmOptimizationKey] = true;
    ExpectInvalid(() => probe.Configure(), "Wasm Optimization Level");
    wasmOptimizationRuns++;
}
var defaultWasmArguments = new List<string>();
new Dn2CppOptimizationOptions(_ => null).AppendWasmConfigureArguments(defaultWasmArguments);
Check(defaultWasmArguments.SequenceEqual(new[] { "-DDN2CPP_WASM_OPTIMIZATION_LEVEL=2" }), "default optimization options use O2");
wasmOptimizationRuns++;
Console.WriteLine($"PASS: Web wasm optimization defaults, visibility, validation and configure arguments ({wasmOptimizationRuns} cases)");

if (!supportsRuntimeIL)
{
    Console.Error.WriteLine("NOTE: Legacy Godot fork without Runtime IL support. Only the original export options were checked.");
    return;
}

string converter = Path.Combine(work, "Dn2Cpp.Transpiler.dll");
File.Delete(converter);
const string runtimeKey = "dotnet/dn2cpp/runtime_il";
const string extraKey = "dotnet/dn2cpp/extra_transpile_args";
var game = new ExportProbe("windows", work);
string[] ordinary = game.Generate();
Check(!ordinary.Contains("--runtime-il") && !ordinary.Any(arg => arg.EndsWith("Dn2Cpp.Transpiler.dll")),
    "existing presets omit the converter");
Check(ordinary.Count(arg => arg.EndsWith("Dn2Cpp.Runtime.dll")) == 1 && ordinary.Contains("Dn2Cpp.Runtime.dll"),
    "the bundled shim replaces a published copy");
game.Preset[runtimeKey] = false;
Check(game.Generate().SequenceEqual(ordinary), "Runtime IL defaults off");
ProjectSettings.Extra = ["--ildiet-arg", "--runtime-il"];
Check(game.Generate().SequenceEqual([.. ordinary[..^2], "--ildiet-arg", "--runtime-il", .. ordinary[^2..]]),
    "an ILDiet value cannot enable the converter");
ProjectSettings.Extra = [];
game.Preset[runtimeKey] = true;
ExpectInvalid(() => game.Generate(), "Dn2Cpp.Transpiler.dll");
File.WriteAllText(converter, "converter");
string[] withRuntimeIL = game.Generate();
Check(withRuntimeIL.Count(arg => arg == "--runtime-il") == 1 && withRuntimeIL.Where(arg => arg != "--runtime-il").SequenceEqual(ordinary),
    "Runtime IL leaves stripping and reflection arguments unchanged");
ProjectSettings.Extra = ["--runtime-il"];
game.Preset[extraKey] = new[] { "--runtime-il", "--retain-il", "Game::Box`1" };
Check(game.Generate().SequenceEqual([.. withRuntimeIL[..^2], "--retain-il", "Game::Box`1", .. withRuntimeIL[^2..]]),
    "one switch and an explicit retained definition");
game.Preset[runtimeKey] = false;
game.Preset.Remove(extraKey);
Check(game.Generate().Contains("--runtime-il"), "explicit project opt-in survives an unchecked preset");
ProjectSettings.Extra = [];
game.Preset[extraKey] = new[] { "--retain-il", "Game::Box`1" };
File.Delete(converter);
ExpectInvalid(() => game.Generate(), "Dn2Cpp.Transpiler.dll");
game.Preset[extraKey] = new[] { "--retain-il", "Game::Box`1", "-r", "custom/Dn2Cpp.Transpiler.dll" };
Check(game.Generate().Contains("Game::Box`1"), "explicit converter reference");
Console.WriteLine("PASS: Runtime IL opt-in, explicit roots and toolchain compatibility");

static void CheckStripping(string[] arguments, string level)
{
    Check(arguments.Count(value => value == "--stripping-level") == 1, "one stripping-level argument");
    int index = Array.IndexOf(arguments, "--stripping-level");
    Check(index + 1 < arguments.Length && arguments[index + 1] == level, "selected stripping level reaches CLI");
}

static void ExpectInvalid(Action action, string diagnostic)
{
    try { action(); }
    catch (InvalidOperationException exception) when (exception.Message.Contains(diagnostic)) { return; }
    throw new InvalidOperationException("expected an actionable rejection: " + diagnostic);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

sealed class ExportProbe(string platform, string work)
{
    private enum ExportBackend { HostRuntime, NativeAot, Dn2Cpp }
    public Dictionary<string, object> Preset { get; } = new();
    private Variant GetOption(string name) => new(Preset.GetValueOrDefault(name));
    private readonly string _godotPlatform = platform;
    private readonly Toolchain _toolchain = new(work);
    private readonly string? _declangPath = null;
    private const string ExtraTranspileArgsSetting = "dotnet/dn2cpp/extra_transpile_args";
    private string[] _arguments = [];
    private static IEnumerable<string> FindManagedDependencies(string directory, string assembly) =>
        [Path.Combine(directory, "Dn2Cpp.Runtime.dll")];
    private static void RecreateDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, true);
        Directory.CreateDirectory(path);
    }
    private void RunTool(string tool, List<string> arguments, string step) => _arguments = arguments.ToArray();
    public string[] Generate()
    {
        string platform = _godotPlatform;
        // INSERT_READ_OPTIONS
        Transpile(work, "Game", Path.Combine(work, "il"), Path.Combine(work, "generated"), ilPrestripping, optimizationOptions,
            extraTranspileArgs, extraILDietArgs);
        return _arguments;
    }
    public string[] Configure()
    {
        string platform = _godotPlatform;
        // INSERT_READ_OPTIONS
        bool targetsWeb = platform == OS.Platforms.Web;
        var configureArgs = new List<string>();
        // INSERT_WASM_CONFIGURE
        return configureArgs.ToArray();
    }
    // INSERT_OPTIONS
    // INSERT_VISIBILITY
    // INSERT_TRANSPILE
}

sealed class Toolchain(string work)
{
    public string CoreLibRefFor(string platform) => "CoreLib.dll";
    public string RuntimeShim => "Dn2Cpp.Runtime.dll";
    public string RuntimeILConverter => Path.Combine(work, "Dn2Cpp.Transpiler.dll");
    public string Dn2CppExe => "dn2cpp";
}
static class Dn2CppToolchain { public const string EditorGodotSharpAssembly = "GodotSharp.dll"; }
static class GodotSharpDirs { public static string ProjectCsProjPath = ""; }
static class ProjectSettings
{
    public static string[] Extra = [];
    public static bool HasSetting(string key) => Extra.Length != 0;
    public static Variant GetSetting(string key) => new(Extra);
}
static class FixtureOS
{
    public static bool IsMacOS => true;
    public static bool IsWindows => false;
    public static Dictionary<string, string> PlatformFeatureMap = new[] { "windows", "linuxbsd", "macos", "android", "ios", "web" }.ToDictionary(p => p);
    public static class Platforms
    {
        public const string Windows = "windows", MacOS = "macos", Android = "android", iOS = "ios", Web = "web";
    }
}
namespace Godot
{
    sealed class EditorExportPlatform(string name) { public string GetOsName() => name; }
    enum PropertyHint { Enum, GlobalFile, None, Range }
    readonly struct Variant(object? value)
    {
        public enum Type { Nil, Bool, Int, String, PackedStringArray }
        public Type VariantType => value switch
        {
            null => Type.Nil,
            int or long => Type.Int,
            string => Type.String,
            string[] => Type.PackedStringArray,
            _ => Type.Bool,
        };
        public bool AsBool() => (bool)value!;
        public string[] AsStringArray() => (string[])value!;
        public static explicit operator int(Variant variant) => unchecked((int)(long)variant);
        public static explicit operator long(Variant variant) => variant.Value switch
        {
            long wide => wide,
            bool boolean => boolean ? 1 : 0,
            _ => (int)variant.Value!,
        };
        private object? Value => value;
    }
    static class GD { public static void Print(string message) { } }
    static class OS { public static string GetName() => "macos"; }
}
namespace Godot.Collections
{
    sealed class Array<T> : List<T> { }
    sealed class Dictionary : Dictionary<string, object> { }
}
