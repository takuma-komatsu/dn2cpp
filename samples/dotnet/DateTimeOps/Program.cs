using System;
using System.Globalization;

namespace DateTimeOps
{
    // Auto-merged gate driver: runs each consolidated sample's Run() in
    // order. Each section keeps its own namespace so reflected type names
    // and other namespace-sensitive output stay identical to the originals.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            if (args.Length > 0 && args[0] == "exact-offset-only")
            {
                DateTimeParse.Program.RunExactOffsets(showClocks: true);
                return;
            }
            if (args.Length > 0 && args[0] == "missing-date-defaults-only")
            {
                DateTimeParse.Program.RunMissingDateDefaults();
                return;
            }
            if (args.Length > 0 && args[0] == "dtfi-refusals")
            {
                DateTimeFormatInfoSubset.Program.RunRefusals();
                DateTimePrivateSubset.Program.RunLeapSecondPolicy();
                return;
            }
            if (args.Length > 0 && args[0] == "private-datetime-only")
            {
                DateTimePrivateSubset.Program.Run();
                return;
            }
            if (args.Length > 0 && args[0] == "daylight-only")
            {
                DateTimeDaylightSubset.Program.Run();
                DateTimeOffsetSubset.Program.RunLocalTimeOverlap();
                DateTimeParse.Program.RunExactOffsets(showClocks: true);
                return;
            }
            if (args.Length > 0 && args[0] == "binary-only")
            {
                DateTimeBoundaryParitySubset.Program.RunBinary();
                return;
            }

            DateTimeSubset.Program.__GateEntry();
            DateTimeNow.Program.__GateEntry();
            DateTimeParse.Program.__GateEntry();
            DateTimeFormat.Program.__GateEntry();
            DateTimeTz.Program.__GateEntry();
            DateTimeTzInfo.Program.__GateEntry();
            DateTimeOffsetSubset.Program.__GateEntry();
            DateOnlySubset.Program.__GateEntry();
            TimeOnlySubset.Program.__GateEntry();
            TryFormatDatesSubset.Program.__GateEntry();
            TimeSpanConstrained.Program.__GateEntry();
            DateTimeThrowSubset.Program.__GateEntry();
            TzSerializedString.Program.__GateEntry();
            ParseExactDotElision.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-date-validation")
                return;
            DateTimeArgumentFieldsSubset.Program.Run();
            DateTimeBoundaryParitySubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-date-binary")
                return;
            DateTimeBoundaryParitySubset.Program.RunBinary();
            if (args.Length > 0 && args[0] == "before-date-exact-spans")
                return;
            DateTimeBoundaryParitySubset.Program.RunExactSpans();
            if (args.Length > 0 && args[0] == "before-date-utf8")
                return;
            TryFormatDatesSubset.Program.RunUtf8();
            if (args.Length > 0 && args[0] == "before-daylight")
                return;
            DateTimeDaylightSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-dtfi-names")
                return;
            DateTimeFormatInfoSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-datetime-intercepts")
                return;
            DateTimeFormatInfoSubset.Program.RunIntercepts();
            DateOnlySubset.Program.RunDeconstruct();
            DateTimePrivateSubset.Program.Run();
            DateTimePrivateSubset.Program.RunCultureNames();
            if (args.Length > 0 && args[0] == "before-dtfi-name-edges")
                return;
            DateTimeFormatInfoSubset.Program.RunNameEdges();
            if (args.Length > 0 && args[0] == "before-dtfi-timespan-patterns")
                return;
            DateTimeFormatInfoSubset.Program.RunTimeSpanPatterns();
            DateTimeOffsetSubset.Program.RunUtcNormalization();
            if (args.Length > 0 && args[0] == "before-dto-local-time")
                return;
            DateTimeOffsetSubset.Program.RunLocalTime();
            if (args.Length > 0 && args[0] == "before-missing-date-defaults")
                return;
            DateTimeParse.Program.RunMissingDateDefaults();
            if (args.Length > 0 && args[0] == "before-exact-offset-parse")
                return;
            DateTimeParse.Program.RunExactOffsets(showClocks: false);
            ParseExactDotElision.Program.RunMissingOffset();
            if (args.Length > 0 && args[0] == "before-dtfi-public-arrays")
                return;
            DateTimeFormatInfoSubset.Program.RunPublicNameArrays();
            DateTimeParse.Program.RunGeneralOffset();
            DateTimeExactFormatsSubset.Run();
            DateTimePublicSurfaceSubset.Run();
            DateTimeBoundaryParitySubset.Program.RunTimeSpanFaults();
            DateTimeBoundaryParitySubset.Program.RunTimeSpanArithmetic();
            DateTimeBoundaryParitySubset.Program.RunClockArithmetic();
        }
    }
}
