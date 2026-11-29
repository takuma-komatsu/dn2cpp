using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace MiniBcl;

public static class FeatureGuards
{
    [FeatureGuard(typeof(RequiresDynamicCodeAttribute))]
    public static bool CanGenerateCode => RuntimeFeature.IsDynamicCodeSupported;

    [FeatureGuard(typeof(RequiresUnreferencedCodeAttribute))]
    public static bool CanInspectMembers => true;

    public static int LibraryValue() => CanGenerateCode ? GenerateValue(42) : 17;

    public static int GenerateValue(int value) => value + 1;
}
