using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace VectorProbe;

internal static partial class Program
{
    private static string CopySignResult(Func<long> operation)
    {
        try { return operation().ToString(); }
        catch (OverflowException error) when (error.Message == "Negating the minimum value of a twos complement number is invalid.")
        {
            return nameof(OverflowException);
        }
    }

    private static void CopySignMinimum()
    {
        // Each accelerated path wraps the minimum. Scalar CopySign rejects its positive magnitude.
        string numerics = CopySignResult(() => Vector.CopySign(new Vector<int>(int.MinValue), Vector<int>.One)[0]);
        string fixed64 = CopySignResult(() => Vector64.CopySign(Vector64.Create(int.MinValue), Vector64<int>.One)[0]);
        Console.Error.WriteLine("copy sign Vector,64=" + numerics + "," + fixed64);
        if (numerics != (Vector.IsHardwareAccelerated ? int.MinValue.ToString() : nameof(OverflowException)))
            throw new InvalidOperationException("Vector.CopySign minimum");
        if (fixed64 != (Vector64.IsHardwareAccelerated ? int.MinValue.ToString() : nameof(OverflowException)))
            throw new InvalidOperationException("Vector64.CopySign minimum");
        Console.WriteLine("vector copy sign minimum OK");
    }

    private static void VectorAcceleration()
    {
        Console.Error.WriteLine("accelerated Vector,64,128,256,512=" + Vector.IsHardwareAccelerated + ","
            + Vector64.IsHardwareAccelerated + "," + Vector128.IsHardwareAccelerated + ","
            + Vector256.IsHardwareAccelerated + "," + Vector512.IsHardwareAccelerated);
        Console.Error.WriteLine("pointer=" + IntPtr.Size + " int=" + Vector<int>.Count + "," + Vector64<int>.Count
            + "," + Vector128<int>.Count + "," + Vector256<int>.Count + "," + Vector512<int>.Count
            + " nint=" + Vector<nint>.Count + "," + Vector64<nint>.Count + "," + Vector128<nint>.Count
            + "," + Vector256<nint>.Count + "," + Vector512<nint>.Count);
        Console.Error.WriteLine("PackedSimd=" + System.Runtime.Intrinsics.Wasm.PackedSimd.IsSupported
            + " AdvSimd.Arm64=" + System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported);
        CopySignMinimum();
        Func<Vector64<int>, Vector64<int>, Vector64<int>> copy = Vector64.CopySign;
        var last = Vector64.Create(-7, int.MinValue);
        var negative = copy(last, Vector64.Create(1, -1));
        Console.WriteLine("vector copy sign mixed=" + negative[0] + "," + negative[1]);
        Console.Error.WriteLine("copy sign 64 zero last=" + CopySignResult(() => copy(last, Vector64<int>.Zero)[1]));
        Console.Error.WriteLine("copy sign 64 sbyte,short,long,nint="
            + CopySignResult(() => Vector64.CopySign(Vector64.Create(sbyte.MinValue), Vector64<sbyte>.One)[0]) + ","
            + CopySignResult(() => Vector64.CopySign(Vector64.Create(short.MinValue), Vector64<short>.One)[0]) + ","
            + CopySignResult(() => Vector64.CopySign(Vector64.Create(long.MinValue), Vector64<long>.One)[0]) + ","
            + CopySignResult(() => Vector64.CopySign(Vector64.Create(nint.MinValue), Vector64<nint>.One)[0]));
        Console.Error.WriteLine("copy sign 128,256,512 last="
            + CopySignResult(() => Vector128.CopySign(Vector128<int>.Zero.WithElement(3, int.MinValue), Vector128<int>.One)[3]) + ","
            + CopySignResult(() => Vector256.CopySign(Vector256<int>.Zero.WithElement(7, int.MinValue), Vector256<int>.One)[7]) + ","
            + CopySignResult(() => Vector512.CopySign(Vector512<int>.Zero.WithElement(15, int.MinValue), Vector512<int>.One)[15]));
        SequenceCancellation();
    }

    private static void VectorConversions()
    {
        CopySignMinimum();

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
