using System;
using System.Numerics;

namespace VectorProbe;

internal static partial class Program
{
    private static unsafe void ConcreteVectorOperations()
    {
        var a = new Vector4(2, -2, 2, -2);
        var b = new Vector4(2, 2, 2, -5);
        if (a.Length() != 4 || a.LengthSquared() != 16 || Vector4.Distance(a, b) != 5 || Vector4.DistanceSquared(a, b) != 25
            || Vector4.Normalize(a) != new Vector4(0.5f, -0.5f, 0.5f, -0.5f) || !float.IsNaN(Vector4.Normalize(Vector4.Zero).X))
            throw new InvalidOperationException("Vector4 geometry");

        var pair = new Vector2(-0f, 7);
        var triple = new Vector3(pair, BitConverter.UInt32BitsToSingle(0xffc12345));
        Func<Vector3, uint> mask = Vector.ExtractMostSignificantBits;
        if (Vector.ExtractMostSignificantBits(pair) != 1 || mask(triple) != 5 || Vector.ExtractMostSignificantBits(a) != 10)
            throw new InvalidOperationException("Concrete vector sign bits");

        Func<Vector<float>, Vector<float>, Vector<int>> equals = Vector.Equals;
        var lanes = equals(new Vector<float>(-0f).WithElement(1, float.NaN), new Vector<float>(0f).WithElement(1, float.NaN));
        if (lanes[0] != -1 || lanes[1] != 0) throw new InvalidOperationException("Static vector equality mask");

        float* storage = stackalloc float[12];
        float* p = (float*)(((nuint)storage + 15) & ~(nuint)15);
        for (int i = 0; i < 8; i++) p[i] = 42;
        Vector.Store(pair, p + 1);
        if (p[0] != 42 || BitConverter.SingleToInt32Bits(p[1]) != int.MinValue || p[2] != 7 || p[3] != 42)
            throw new InvalidOperationException("Vector2 store width");

        // Vector3 needs only eight-byte alignment and must leave the fourth lane untouched.
        Vector.StoreAligned(triple, p + 2);
        if (BitConverter.SingleToInt32Bits(p[2]) != int.MinValue || p[3] != 7 || BitConverter.SingleToUInt32Bits(p[4]) != 0xffc12345 || p[5] != 42)
            throw new InvalidOperationException("Vector3 aligned store");
        try
        {
            Vector.StoreAlignedNonTemporal(pair, p + 5);
            throw new InvalidOperationException("Vector2 misaligned store accepted");
        }
        catch (AccessViolationException) { }
        if (p[5] != 42 || p[6] != 42) throw new InvalidOperationException("Misaligned store wrote its destination");

        Vector.StoreUnsafe(new Vector3(1, 2, 3), ref p[0], 1);
        Vector.StoreUnsafe(pair, ref p[5]);
        if (p[0] != 42 || p[1] != 1 || p[2] != 2 || p[3] != 3 || BitConverter.SingleToUInt32Bits(p[4]) != 0xffc12345
            || BitConverter.SingleToInt32Bits(p[5]) != int.MinValue || p[6] != 7 || p[7] != 42)
            throw new InvalidOperationException("Concrete vector store offsets");
        Vector.StoreAligned(a, p);
        if (p[0] != a.X || p[1] != a.Y || p[2] != a.Z || p[3] != a.W)
            throw new InvalidOperationException("Vector4 aligned store");
        Console.WriteLine("concrete vector operations OK");
    }
}
