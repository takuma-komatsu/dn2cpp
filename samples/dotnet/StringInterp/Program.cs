using System;
using System.Globalization;

namespace StringInterp
{
    // Gate driver. Each section keeps its own namespace so reflected type names
    // stay identical to the standalone samples.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            ConcatSubset.Program.__GateEntry();
            ConcatValueSubset.Program.__GateEntry();
            ConcatJoinListSubset.Program.__GateEntry();
            InterpSubset.Program.__GateEntry();
            InterpHandlerSubset.Program.__GateEntry();
            InterpolationNewobjSubset.Program.__GateEntry();
            AppendFormatSubset.Program.__GateEntry();
            CustomFormatSubset.Program.__GateEntry();
            InterpHandlerSubset.Program.__ToStringGate();
            if (args.Length > 0 && args[0] == "before-concat-sequences")
                return;
            ConcatSequenceSubset.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-comma-scaling")
                return;
            CustomFormatSubset.Program.__CommaScalingGate();
            if (args.Length > 0 && args[0] == "before-custom-matrix")
                return;
            CustomFormatSubset.Program.__SectionMatrixGate();
            if (args.Length > 0 && args[0] == "before-standard-nul")
                return;
            CustomFormatSubset.Program.__StandardNulGate();
            if (args.Length > 0 && args[0] == "before-standard-decimal")
                return;
            CustomFormatSubset.Program.__StandardDecimalGate();
            InterpHandlerSubset.Program.__SpanTryWriteGate();
            Console.WriteLine($"padded hex={0xAB:X20} {0xABul:x32}");
            if (args.Length > 0 && args[0] == "before-generic-enum")
                return;
            InterpHandlerSubset.Program.__SharedEnumInterpolationGate();
            if (args.Length > 0 && args[0] == "before-negative-holes")
                return;
            InterpHandlerSubset.Program.__NegativeHoleGate();
            Console.WriteLine($"long precisions: {0.1:E100} {1e300:G60} {1e300:F500}");
            CustomFormatSubset.Program.__GenericCultureFieldsGate();
            InterpHandlerSubset.Program.__BoxedFormatGate();
            InterpHandlerSubset.Program.__CreateProviderGate();
            CustomFormatSubset.Program.__StandardNumericGate();
        }
    }
}
