using System;
using System.Globalization;

namespace MathSubset
{
    // Consolidated gate driver: runs each math section's __GateEntry() in
    // order. Each section keeps its own namespace so its output and any
    // namespace-sensitive behavior stay identical to the original standalone
    // sample.
    internal static class Program
    {
        private static void Main(string[] args)
        {
            // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            if (args.Length > 0 && args[0] == "single-arithmetic-only")
            {
                FloatingPointComparisons.Program.RunSingleArithmetic();
                return;
            }

            MathIntMinMaxClamp.Program.__GateEntry();
            MathTrigSubset.Program.__GateEntry();
            MathRoundSubset.Program.__GateEntry();
            MathMinMaxSemantics.Program.__GateEntry();
            MathExceptionSemantics.Program.__GateEntry();
            IntDivideFaults.Program.__GateEntry();
            MathHyperbolicInverse.Program.__GateEntry();
            MathIeeeBits.Program.__GateEntry();
            MathRoundDigits.Program.__GateEntry();
            MathBigMul.Program.__GateEntry();
            MathEstimates.Program.__GateEntry();
            MathDecimalOps.Program.__GateEntry();
            MathFSweep.Program.__GateEntry();
            DoubleSingleStatics.Program.__GateEntry();
            DoubleSinglePiTrig.Program.__GateEntry();
            HalfBasics.Program.__GateEntry();
            HalfStatics.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-default-comparison")
                return;
            Console.WriteLine("== default comparison validation ==");
            MathGenericClampBounds.Program.Run();
            Console.WriteLine("default comparison validation end");
            if (args.Length > 0 && args[0] == "before-scalar-divrem")
                return;
            Dn2Cpp.ScalarDivRemSubset.Run();
            if (args.Length > 0 && args[0] == "before-unchecked-arithmetic")
                return;
            UncheckedIntegerArithmetic.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-integer-hash-wrapping")
                return;
            IntegerHashWrapping.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-floating-point-comparisons")
                return;
            FloatingPointComparisons.Program.__GateEntry();
            if (args.Length > 0 && args[0] == "before-mixed-bigmul")
                return;
            MathBigMul.Program.RunNullOutput();
            if (args.Length > 0 && args[0] == "before-primitive-bigmul")
                return;
            Dn2Cpp.PrimitiveBigMulSubset.Run();
            if (args.Length > 0 && args[0] == "before-mixed-width-bigmul")
                return;
            Dn2Cpp.MathMixedBigMulSubset.Run();
            if (args.Length > 0 && args[0] == "before-single-arithmetic")
                return;
            FloatingPointComparisons.Program.RunSingleArithmetic();
            IntDivideFaults.Program.RunBoxedIntrinsics();
            UncheckedIntegerArithmetic.Program.RunIntegerConversions(uint.MaxValue, 1UL << 63, -1);
            if (args.Length > 0 && args[0] == "before-unsigned-conversions")
                return;
            IntegerHashWrapping.Program.RunUnsignedConversions();
        }
    }
}
