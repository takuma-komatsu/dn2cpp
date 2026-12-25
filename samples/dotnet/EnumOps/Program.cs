using System;
using System.Globalization;

namespace EnumOps
{
    // Auto-merged gate driver: runs each consolidated sample's Run() in
    // order. Each section keeps its own namespace so reflected type names
    // and other namespace-sensitive output stay identical to the originals.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            EnumFlagsSubset.Program.__GateEntry();
            EnumInterpSubset.Program.__GateEntry();
            EnumToStringSubset.Program.__GateEntry();
            EnumValueToStringSubset.Program.__GateEntry();
            ExternalEnumSubset.Program.__GateEntry();
            EnumParseWsSubset.Program.__GateEntry();
            EnumTryParseTypeSubset.Program.__GateEntry();
            EnumToObjectSubset.Program.__GateEntry();
            EnumSpanFormatSubset.Program.__GateEntry();
            EnumSpanFormattableSubset.Program.__GateEntry();
            EnumToStringVirtualSubset.Program.__GateEntry();
            EnumBoxedValueSubset.Program.__GateEntry();
            EnumUnboxCompatSubset.Program.__GateEntry();
            EnumCctorRuntimeTypeSubset.Program.__GateEntry();
            EnumWide64Subset.Program.__GateEntry();
            EnumParseSpanSubset.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-enum-join")
                return;
            EnumJoinSubset.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-default-comparison")
                return;
            Console.WriteLine("== default comparison validation ==");
            EnumCompareToSubset.Program.__GateEntry();
            Console.WriteLine("default comparison validation end");
            if (args.Length > 0 && args[0] == "before-narrow-storage")
                return;
            NarrowEnumStorage.Run();
            if (args.Length > 0 && args[0] == "before-enum-aliases")
                return;
            EnumAliasSubset.Run();
            if (args.Length > 0 && args[0] == "before-enum-lookup")
                return;
            EnumLookupSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-enum-corelib")
                return;
            EnumCoreLibQueriesSubset.Program.Run();
            EnumStaticIntegerFormatSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-enum-values")
                return;
            EnumLookupSubset.ValueLookup.Run();
            EnumSpanFormatSubset.Program.RunFormatDelegate();
            EnumCctorRuntimeTypeSubset.Program.RunRuntimeHandles();
            if (args.Length > 0 && args[0] == "before-enum-hasflag")
                return;
            EnumFlagsSubset.Program.RunOperands();
        }
    }
}
