using System;
using System.Globalization;

namespace StringCore
{
    // Gate driver. Each section keeps its own namespace so reflected type names
    // stay identical to the standalone samples.
    internal static class Program
    {
        internal static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

            if (args.Length > 0 && args[0] == "ordinal-comparer")
            {
                OrdinalCultureComparerSubset.Program.RunDispatch("B", "a\0");
                return;
            }

            StringMethodSubset.Program.Run();
            StringCompareSubset.Program.Run();
            StringComparisonFoldSubset.Program.Run();
            StringIndexOfCmpSubset.Program.Run();
            StringTrimIndexSubset.Program.Run();
            StringPadSubset.Program.Run();
            StringSplitSubset.Program.Run();
            StringSplitMoreSubset.Program.Run();
            StringReplaceNormalizeSubset.Program.Run();
            StringJoinSubset.Program.Run();
            StringSpanSubset.Program.Run();
            StringCopyToSubset.Program.Run();
            StringCtorMiscSubset.Program.Run();
            StringSurfaceSubset.Program.Run();
            StringFromCharsSubset.Program.Run();
            StringCreateSubset.Program.Run();
            StringEnumerableSubset.Program.Run();
            StringLinqSubset.Program.Run();
            StringInternSubset.Program.Run();
            StringCultureSpanSubset.Program.Run();
            StringValidationThrowSubset.Program.Run();
            StringNullFaultSubset.Program.Run();
            JoinCallResultSubset.Program.Run();
            OrdinalCultureComparerSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-join-sequences")
                return;
            StringJoinSubset.Program.RunSequences();
            StringJoinSubset.Program.RunOperandShapes();
            StringJoinSubset.Program.RunAppendFaults();
            if (args.Length > 0 && args[0] == "before-indexed-compare")
                return;
            IndexedCultureCompareSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-copyto-faults")
                return;
            StringCopyToSubset.Program.RunFaults();
            if (args.Length > 0 && args[0] == "before-window-faults")
                return;
            StringValidationThrowSubset.Program.RunWindows();
            if (args.Length > 0 && args[0] == "before-array-ctors")
                return;
            StringFromCharsSubset.Program.RunArrays();
            if (args.Length > 0 && args[0] == "before-remove-padding")
                return;
            StringPadSubset.Program.RunFaults();
            if (args.Length > 0 && args[0] == "before-empty-char-sources")
                return;
            StringFromCharsSubset.Program.RunEmptySources();
            if (args.Length > 0 && args[0] == "before-comparison-faults")
                return;
            StringComparisonFoldSubset.Program.RunFaults();
            if (args.Length > 0 && args[0] == "before-search-range-faults")
                return;
            StringTrimIndexSubset.Program.RunFaults();
            if (args.Length > 0 && args[0] == "before-argument-fields")
                return;
            StringValidationThrowSubset.Program.RunArgumentFields();
            if (args.Length > 0 && args[0] == "before-span-flag-faults")
                return;
            StringValidationThrowSubset.Program.RunSpanAndFlagFaults();
            if (args.Length > 0 && args[0] == "before-boolean-compare")
                return;
            IndexedCultureCompareSubset.Program.RunBooleanEquality();
            if (args.Length > 0 && args[0] == "before-format-diagnostics")
                return;
            StringCompositeFormatSubset.Program.Run();
            if (args.Length > 0 && args[0] == "before-argument-roots")
                return;
            StringValidationThrowSubset.Program.RunArgumentRoots();
            if (args.Length > 0 && args[0] == "before-null-terminated")
                return;
            StringNullTerminatedSubset.Program.Run();
            StringComparisonFoldSubset.Program.RunCharContains();
            if (args.Length > 0 && args[0] == "before-span-and-rune-split")
                return;
            StringSplitMoreSubset.Program.RunSpanAndRune();
            StringSurfaceCoverageSubset.Run();
            OrdinalCultureComparerSubset.Program.RunDispatch("b", new string('a', 1));
            if (args.Length > 0 && args[0] == "before-text-blocks")
                return;
            StringTextBlockSubset.Program.Run();
            StringJoinSubset.Program.RunOnlyOperand();
            StringCompareSubset.Program.RunSurrogateOrdering();
        }
    }
}
