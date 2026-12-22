using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace VectorProbe;

internal static partial class Program
{
    // CreateSequence cancels to +0 at these lanes. In a software harmonic
    // sequence the separately rounded start of an upper half survives cancellation.
    private static void SequenceCancellation()
    {
        const double start = -0.30000000000000004;
        Console.WriteLine("vector sequence cancellation="
            + FloatingBits(Vector256.CreateSequence(-0.5f, 0.1f)[5]) + ","
            + FloatingBits(Vector256.CreateSequence(start, 0.1)[3]) + ","
            + FloatingBits(Vector512.CreateSequence(-1f, 0.1f)[10]) + ","
            + FloatingBits(Vector512.CreateSequence(-0.5, 0.1)[5]));
        Func<double, double, Vector512<double>> harmonic = Vector512.CreateHarmonicSequence;
        Console.Error.WriteLine("harmonic 256="
            + FloatingBits(Vector256.CreateHarmonicSequence(-0.5f, 0.1f)[5]) + ","
            + FloatingBits(Vector256.CreateHarmonicSequence(start, 0.1)[3]));
        Console.Error.WriteLine("harmonic 512 lower="
            + FloatingBits(Vector512.CreateHarmonicSequence(-0.5f, 0.1f)[5]) + ","
            + FloatingBits(harmonic(start, 0.1)[3]));
        Console.Error.WriteLine("harmonic 512 upper="
            + FloatingBits(Vector512.CreateHarmonicSequence(-1f, 0.1f)[10]) + ","
            + FloatingBits(harmonic(-0.5, 0.1)[5]));
    }

    private static void VectorSequences()
    {
        var a = Vector256<int>.Indices;
        var b = Vector256.CreateSequence(8, 1);
        Func<Vector256<int>, Vector256<int>, (Vector256<int>, Vector256<int>)> zip = Vector256.Zip;
        var (lo, hi) = zip(a, b);
        var (even, odd) = Vector256.Unzip(lo, hi);
        if (lo[6] != 3 || lo[7] != 11 || hi[0] != 4 || hi[7] != 15
            || even != a || odd != b || Vector256.Reverse(hi)[6] != 12)
            throw new Exception("vector interleaving across halves");

        // Single-lane zip selects the left input twice. Concat selects words.
        var x = Vector64.Create(0x1122334455667788UL);
        var y = Vector64.Create(0x0102030405060708UL);
        if (Vector64.ZipLower(x, y) != x || Vector64.ZipUpper(x, y) != x
            || Vector64.UnzipEven(x, y) != x || Vector64.UnzipOdd(x, y) != Vector64<ulong>.Zero
            || Vector64.ConcatLowerLower(x, y)[0] != 0x0506070855667788UL
            || Vector64.ConcatLowerUpper(x, y)[0] != 0x0102030455667788UL
            || Vector64.ConcatUpperLower(x, y)[0] != 0x0506070811223344UL
            || Vector64.ConcatUpperUpper(x, y)[0] != 0x0102030411223344UL)
            throw new Exception("single-lane vector rearrangement");

        var signs = Vector<nint>.SignSequence;
        if (signs[0] != 1 || signs[16 / IntPtr.Size - 1] != -1
            || Vector64.CreateAlternatingSequence(3L, 4L)[0] != 3
            || Vector.CreateSequence(int.MaxValue, 1)[1] != int.MinValue
            || Vector512.CreateGeometricSequence(ushort.MaxValue, ushort.MaxValue)[31] != 1
            || !float.IsPositiveInfinity(Vector128.CreateGeometricSequence(1e-30f, 1e20f)[2])
            || Vector128.CreateHarmonicSequence(1.5f, -0.5f)[2] != 2f)
            throw new Exception("vector sequence values");
        try
        {
            _ = Vector64.CreateHarmonicSequence(1, -1);
            throw new Exception("integer harmonic sequence accepted a zero divisor");
        }
        catch (DivideByZeroException) { }

        if (Vector2.Pi.Y != float.Pi || Vector3.E.Z != float.E || Vector4.Tau.W != float.Tau
            || Vector64<float>.Epsilon[1] != float.Epsilon || Vector<short>.NegativeOne[1] != -1
            || Vector128<float>.NegativeZero.AsUInt32()[2] != 0x80000000U
            || Vector256<double>.NaN.AsUInt64()[3] != 0xFFF8000000000000UL
            || Vector512<double>.PositiveInfinity[7] != double.PositiveInfinity
            || Vector<double>.NegativeInfinity[0] != double.NegativeInfinity)
            throw new Exception("vector constants");
        Console.WriteLine("vector sequences OK");
    }
}
