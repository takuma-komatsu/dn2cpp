using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace TypeofMissingAsmBad;

internal static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsComplex(object value) => value is Complex;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Type ComplexArray() => typeof(Complex[]);

    private static void Main()
    {
        Type t = typeof(Complex);
        Console.WriteLine(t is null ? "<null>" : t.FullName);
        Console.WriteLine(IsComplex(new object()));
        Console.WriteLine(ComplexArray().GetElementType());
    }
}
