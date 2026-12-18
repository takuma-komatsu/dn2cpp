using System;
using System.Runtime.CompilerServices;

namespace NonescapingBoxSubset;

internal static class Program
{
    private static int _effects;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsNull<T>(T value) => value == null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Branch<T>(T value) => value == null ? 10 : 20;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Observe<T>(T value)
    {
        _effects++;
        return value;
    }

    private static string Check<T>(T value) => $"{IsNull(Observe(value))}/{Branch(Observe(value))}";

    internal static void Run()
    {
        Console.WriteLine("== nonescaping boxes ==");
        Console.WriteLine($"null results: {Check(42)}:{Check((string)null)}:{Check((int?)null)}:{Check((int?)42)}");
        Console.WriteLine($"null operands: {_effects}");
    }

    private static void Count<T>(T value, string name)
    {
        _ = IsNull(value);
        _ = Branch(value);
        int result = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 32; i++)
            result += (IsNull(value) ? 1 : 0) + Branch(value);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"null-check bytes {name}: {bytes}; outcome: {result}");
    }

    internal static void ReportNativeAllocations()
    {
        Count(42, "int");
        Count((int?)42, "nullable");
    }
}
