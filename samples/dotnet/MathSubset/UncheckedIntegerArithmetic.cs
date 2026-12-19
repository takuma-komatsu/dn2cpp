using System;
using System.Runtime.CompilerServices;

namespace UncheckedIntegerArithmetic;

internal static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int AddI4(int a, int b) => unchecked(a + b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int SubI4(int a, int b) => unchecked(a - b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int MulI4(int a, int b) => unchecked(a * b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint MulU4(uint a, uint b) => unchecked(a * b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long AddI8(long a, long b) => unchecked(a + b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long SubI8(long a, long b) => unchecked(a - b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MulI8(long a, long b) => unchecked(a * b);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong MulU8(ulong a, ulong b) => unchecked(a * b);

    internal static void __GateEntry()
    {
        Console.WriteLine("== unchecked integer arithmetic ==");
        Console.WriteLine("i4 add=" + AddI4(int.MaxValue, 1));
        Console.WriteLine("i4 sub=" + SubI4(int.MinValue, 1));
        Console.WriteLine("i4 mul=" + MulI4(int.MaxValue, 3));
        Console.WriteLine("u4 hash mul=" + MulU4(2166136261u, 16777619u));
        Console.WriteLine("i8 add=" + AddI8(long.MaxValue, 1));
        Console.WriteLine("i8 sub=" + SubI8(long.MinValue, 1));
        Console.WriteLine("i8 mul=" + MulI8(long.MaxValue, 3));
        Console.WriteLine("u8 mul=" + MulU8(ulong.MaxValue, 3));
        Console.WriteLine("unchecked integer arithmetic end");
    }

    // Same-width unchecked casts emit no IL, so the conversion consumes the argument directly.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void RunIntegerConversions(uint value, ulong wide, int negative)
    {
        Console.WriteLine("signed i4 to double=" + (double)unchecked((int)value));
        try { Console.WriteLine("signed i4 to sbyte=" + checked((sbyte)unchecked((int)value))); }
        catch (OverflowException) { Console.WriteLine("signed i4 to sbyte=OverflowException"); }
        try { Console.WriteLine("signed i4 to ulong=" + checked((ulong)unchecked((int)value))); }
        catch (OverflowException) { Console.WriteLine("signed i4 to ulong=OverflowException"); }
        Console.WriteLine("signed i8 to float=" + (float)unchecked((long)wide));
        Console.WriteLine("unsigned i4 to double=" + (double)unchecked((uint)negative));
        try { Console.WriteLine("unsigned i8 to long=" + checked((long)wide)); }
        catch (OverflowException) { Console.WriteLine("unsigned i8 to long=OverflowException"); }
    }
}
