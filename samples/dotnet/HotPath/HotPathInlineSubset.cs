#nullable disable
extern alias runtimeHints;
using System;
using CppIntrinsics = runtimeHints::Dn2Cpp.Runtime.CppIntrinsics;
using System.Runtime.CompilerServices;
using Dn2Cpp.Runtime;

namespace HotPathInlineSubset
{
    // The hot body must retain its translation unit's optimization flags.
    internal static class Program
    {
        [HotPath(OptimizationLevel = HotPathOptimizationLevel.Speed)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int HotTinyAdd(int a, int b) => a + b;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int ColdTinyAdd(int a, int b) => a + b;

        [ForceInlining]
        private static unsafe int LastStackValue(int count)
        {
            int* values = stackalloc int[count];
            for (int i = 0; i < count; i++)
                values[i] = i + 1;
            return values[count - 1];
        }

        [ForceInlining]
        private static unsafe int Fibonacci(int n)
        {
            // A native optimizer can resolve this indirect call back to SumPrevious.
            delegate* managed<int, int> previous = &SumPrevious;
            return n < 2 ? n : previous(n);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SumPrevious(int n) => Fibonacci(n - 1) + Fibonacci(n - 2);

        // The rejection invocation selects this otherwise unreachable method via link.xml.
        [ForceInlining]
        [HotPath(FastMath = true)]
        private static float ForceWithFastMath(float value) => value * value;

        [ForceInlining]
        private static bool IsKnown(int value) => CppIntrinsics.IsKnownConstant(value);

        // The Speed caller is optimized even when testing a Debug CLI. Use the native
        // compiler's own answer for a literal, and the managed false fallback on CLR.
        [InlineCpp("""
            #if defined(__clang__) || defined(__GNUC__)
            return __builtin_constant_p(37);
            #else
            return false;
            #endif
            """)]
        private static bool LiteralReference() => false;

        private static int ReadInput(ref int reads)
        {
            reads++;
            return Environment.TickCount;
        }

        [HotPath(OptimizationLevel = HotPathOptimizationLevel.Speed)]
        internal static void __GateKnownConstantEntry()
        {
            int reads = 0;
            Func<int, bool> indirect = CppIntrinsics.IsKnownConstant;
            Console.WriteLine("constant hint matches compiler: " + (IsKnown(37) == LiteralReference()));
            Console.WriteLine("runtime hint: " + IsKnown(ReadInput(ref reads)) + ", reads: " + reads);
            Console.WriteLine("indirect hint: " + indirect(37));
            try
            {
                _ = CppIntrinsics.IsKnownConstant(Array.Empty<int>()[0]);
            }
            catch (IndexOutOfRangeException)
            {
                Console.WriteLine("hint argument threw");
            }
        }

        internal static void __GateEntry()
        {
            int acc = 0;
            for (int i = 0; i < 10; i++)
                acc = HotTinyAdd(acc, LastStackValue(ColdTinyAdd(i, 1)));
            if (Fibonacci(10) != acc)
                throw new InvalidOperationException("Mutually recursive Fibonacci result differed.");
            Console.WriteLine(acc);
        }
    }
}
