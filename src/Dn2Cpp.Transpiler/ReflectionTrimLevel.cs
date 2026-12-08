namespace Dn2Cpp;

/// <summary>The reflection member-table policy, independent of managed code reachability.</summary>
public enum ReflectionTrimLevel
{
    None,
    Conservative,
    Aggressive,
}

internal static class ReflectionTrimLevelPolicy
{
    internal static bool IsValid(this ReflectionTrimLevel level) =>
        level is ReflectionTrimLevel.None or ReflectionTrimLevel.Conservative or ReflectionTrimLevel.Aggressive;

    internal static ReflectionTrimLevel DefaultFor(StrippingLevel level) => level switch
    {
        StrippingLevel.Low => ReflectionTrimLevel.None,
        StrippingLevel.Medium => ReflectionTrimLevel.Conservative,
        StrippingLevel.High => ReflectionTrimLevel.Aggressive,
        _ => throw new NotSupportedException("Unknown stripping level: " + level),
    };
}
