#nullable disable
using System;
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
