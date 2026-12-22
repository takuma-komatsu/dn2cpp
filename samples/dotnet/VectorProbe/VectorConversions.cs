using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace VectorProbe;

internal static partial class Program
{
    private static void VectorConversions()
    {
        // The accelerated path wraps the unrepresentable magnitude. The
        // software path calls Int32.CopySign and reports the overflow.
        try
        {
            var positive = Vector.CopySign(new Vector<int>(int.MinValue), Vector<int>.One);
            if (!Vector.IsHardwareAccelerated || positive[0] != int.MinValue)
                throw new InvalidOperationException("Vector.CopySign minimum");
        }
        catch (OverflowException error)
        {
            if (Vector.IsHardwareAccelerated || error.Message != "Negating the minimum value of a twos complement number is invalid.")
                throw;
        }
        try
        {
            _ = Vector64.CopySign(Vector64.Create(int.MinValue), Vector64<int>.One);
            throw new InvalidOperationException("Vector64.CopySign minimum");
        }
        catch (OverflowException) { }
        Console.WriteLine("vector copy sign minimum OK");

        float belowHalf = BitConverter.Int32BitsToSingle(0x3EFFFFFF);
        var input = Vector128.Create(-0.5f, 2.5f, -1.25f, belowHalf);
        for (int mode = 0; mode <= 4; ++mode)
        {
            var rounded = Vector128.Round(input, (MidpointRounding)mode);
            Console.WriteLine("vector round " + mode + "=" + FloatingBits(rounded[0]) + ","
                + FloatingBits(rounded[1]) + "," + FloatingBits(rounded[2]) + "," + FloatingBits(rounded[3]));
        }
        var concrete = Vector3.Round(new Vector3(1, 2, -2.5f), MidpointRounding.AwayFromZero);
        var doubles = Vector.Round(new Vector<double>(-0.25), MidpointRounding.ToPositiveInfinity);
        Console.WriteLine("vector round v3,f64=" + concrete.Z + "," + FloatingBits(doubles[0]));
        try { _ = Vector64.Round(Vector64.Create(1.0), (MidpointRounding)(-1)); }
        catch (ArgumentException e) { Console.WriteLine("vector round invalid=" + e.GetType().Name + "," + e.ParamName); }

        var edges = Vector128.Create(float.NaN, float.PositiveInfinity, float.NegativeInfinity, -3.75f);
        var i32 = Vector128.ConvertToInt32(edges);
        var u32 = Vector128.ConvertToUInt32(edges);
        Console.WriteLine("vector convert i32,u32=" + i32[0] + "," + i32[1] + "," + i32[2] + ","
            + u32[0] + "," + u32[1] + "," + u32[3]);
        var wide = Vector128.Create(double.NaN, double.MaxValue);
        var i64 = Vector128.ConvertToInt64(wide);
        var u64 = Vector128.ConvertToUInt64(wide);
        Console.WriteLine("vector convert i64,u64=" + i64[0] + "," + i64[1] + "," + u64[0] + "," + u64[1]);

        // Native overflow depends on the target ISA. Keep this cross-target oracle in range.
        Console.WriteLine("vector convert native=" + Vector.ConvertToInt32Native(new Vector<float>(-3.75f))[0]
            + "," + Vector128.ConvertToUInt32Native(Vector128.Create(2147483648f))[1]
            + "," + Vector64.ConvertToInt64Native(Vector64.Create(-5.5))[0]
            + "," + Vector512.ConvertToUInt64Native(Vector512.Create(9223372036854775808.0))[7]);

        var signed = Vector256.NarrowWithSaturation(Vector256.Create(int.MinValue).WithElement(7, 42),
            Vector256.Create(int.MaxValue).WithElement(0, -43));
        var unsigned = Vector.NarrowWithSaturation(new Vector<ulong>(ulong.MaxValue), new Vector<ulong>(7));
        Console.WriteLine("vector narrow integers=" + signed[0] + "," + signed[7] + "," + signed[8] + ","
            + signed[15] + "," + unsigned[0] + "," + unsigned[Vector<ulong>.Count]);
        var floats = Vector128.NarrowWithSaturation(wide, Vector128.Create(-double.MaxValue,
            BitConverter.Int64BitsToDouble(long.MinValue)));
        Console.WriteLine("vector narrow f64=" + FloatingBits(floats[0]) + "," + FloatingBits(floats[1])
            + "," + FloatingBits(floats[2]) + "," + FloatingBits(floats[3]));
    }
}
