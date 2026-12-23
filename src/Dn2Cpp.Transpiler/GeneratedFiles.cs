namespace Dn2Cpp;

// The source set replaced when emission starts. Success-only sidecars such
// as base-abi.json have a separate lifetime in TranspileDriver.
internal static class GeneratedFiles
{
    internal const string Header = "generated.h";
    internal const string HeaderInclude = "#include \"" + Header + "\"";
    internal const string Primary = "generated.cpp";
    internal const string Hot = "generated_hot.cpp";
    internal const string HotFast = "generated_hot_fast.cpp";
    internal const string Fast = "generated_fast.cpp";
    internal const string InlineCpp = "generated_inlinecpp.cpp";
    internal const string PlatformIsa = "generated_platform_isa.cpp";
    internal const string FloatingPointMode = "generated-fp-mode.txt";
    internal const string ObfuscationTargets = "obfuscation-targets.json";

    internal static string[] FixedNames => new[]
    {
        Hot, HotFast, Fast, InlineCpp, PlatformIsa, Header, Primary, FloatingPointMode, ObfuscationTargets,
    };

    private const string LegacyPrefix = "generated_";
    private const string BodyPrefix = LegacyPrefix + "b";
    private const string MetadataPrefix = LegacyPrefix + "m";
    private const string DataPrefix = LegacyPrefix + "data_";
    private const string Extension = ".cpp";
    internal const string ChunkPattern = LegacyPrefix + "*" + Extension;

    internal static string Body(int index) => $"{BodyPrefix}{index}{Extension}";
    internal static string Metadata(int index) => $"{MetadataPrefix}{index}{Extension}";
    internal static string Data(int index) => $"{DataPrefix}{index}{Extension}";

    // The glob also finds user files. Only canonical positive Int32 suffixes
    // in these families are reserved, including the legacy generated_N.cpp.
    internal static bool IsNumberedChunk(string name)
    {
        if (!name.EndsWith(Extension, StringComparison.Ordinal))
            return false;
        int end = name.Length - Extension.Length;
        int start = end;
        while (start > 0 && char.IsAsciiDigit(name[start - 1]))
            start--;
        return start < end && name[start] != '0'
            && name[..start] is BodyPrefix or MetadataPrefix or DataPrefix or LegacyPrefix
            && int.TryParse(name[start..end], out _);
    }
}
