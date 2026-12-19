using System;
using System.Globalization;

namespace HotPath
{
    // Auto-merged gate driver: runs each consolidated sample's __GateEntry() in
    // order. Each section keeps its own namespace so namespace-sensitive output
    // stays identical to a standalone build.
    internal static class Program
    {
        private static void Main()
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            if (Environment.GetEnvironmentVariable("DN2CPP_INLINE_CPP_WITNESS") == "1")
            {
                HotPathInlineCppSubset.Program.__GateWitnessEntry();
                return;
            }
            HotPathBasicSubset.Program.__GateEntry();
            HotPathGenericSubset.Program.__GateEntry();
            HotPathMixedSubset.Program.__GateEntry();
            HotPathInlineSubset.Program.__GateEntry();
            HotPathBoundsSubset.Program.__GateEntry();
            HotPathNoAllocSubset.Program.__GateEntry();
            HotPathFastMathSubset.Program.__GateEntry();
            HotPathNoAliasSubset.Program.__GateEntry();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_REFLECTION_NOALLOC") == "1")
                return;
            HotPathNoAllocSubset.Program.__GateReflectionEntry();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_COVARIANT_STORES") == "1")
                return;
            HotPathBoundsSubset.Program.__GateCovariantEntry();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_VECTOR_ADDRESS") == "1")
                return;
            HotPathBoundsSubset.Program.__GateAddressEntry();
            if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_READONLY_BYREF") == "1")
                return;
            HotPathNoAllocSubset.Program.__GateReadonlyEntry();
            HotPathInlineCppSubset.Program.__GateEntry();
            HotPathInlineSubset.Program.__GateKnownConstantEntry();
            HotPathConstSubset.Program.__GateEntry();
        }
    }
}
