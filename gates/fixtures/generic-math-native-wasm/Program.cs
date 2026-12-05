using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace GenericMathNativeWasm;

internal static partial class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Fields<T> where T : unmanaged
    {
        public T Before;
        public T Value;
        public T After;
    }

    private static void Check(string label, bool condition)
    {
        if (!condition) throw new InvalidOperationException("native32: " + label);
        Console.WriteLine(label + "=True");
    }

    private static uint ReadHighBits(ref nuint word) => (uint)((word << 1) >> 28);

    private static uint SelectedHighBits(bool first, nuint a, nuint b)
        => (uint)((first ? a : b) >> 28);

    private static uint SumHighBits(nuint a, nuint b) => (uint)((a + b) >> 28);

    private static double SumAsDouble(nuint a, nuint b) => (double)(a + b);

    private static uint SumAsCheckedUInt32(nuint a, nuint b) => checked((uint)unchecked(a + b));

    private static int SelectVolatile(bool first, nint a, ref nint b)
        => (int)((first ? a : Volatile.Read(ref b)) >> 28);

    private static uint SelectAtomic(bool first, nuint a, ref nuint b)
        => (uint)((first ? a : Interlocked.Exchange(ref b, 0)) >> 28);

    private static int SelectCheckedSigned(bool first, nint a, long b)
        => (int)((first ? a : checked((nint)b)) >> 28);

    private static uint SelectCheckedUnsigned(bool first, nuint a, ulong b)
        => (uint)((first ? a : checked((nuint)b)) >> 28);

    private static unsafe bool GreaterThanMaskedPointer(nuint value, byte* address)
        => value > ((nuint)address & value);

    private static bool NegativeAfterNegation(nint a, nint b) => unchecked(-(a + b)) < 0;

    private static unsafe bool LessThanMaskedPointer(nint a, nint b, byte* address)
        => ((nint)address & a) < (a + b);

    // Consume the conditional result before returning, so the alternatives
    // actually join on the IL evaluation stack.
    private static unsafe nint SelectPointerDifference(bool first, nint offset, byte* a, byte* b)
        => (first ? offset : (nint)a - (nint)b) + 1;

    private static unsafe nint SelectAddressDifference(bool first, nint offset, nint a, byte* b)
        => (first ? offset : a - (nint)b) + 1;

    private static unsafe long WidePointerDifference(byte* a, byte* b) => a - b;

    private static void Run<T>(string label, bool signed, T min, T max, T high, T negativeOne,
        T signedMax, T before, T after) where T : unmanaged, IBinaryInteger<T>
    {
        Endian(label, signed, min, max, high, negativeOne, signedMax, before, after);
        Parsing(label, signed, min, max, high, negativeOne, signedMax, before, after);
        return;
    }

    private static unsafe void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        bool oracle = args.Length == 1 && args[0] == "--oracle32";
        if (oracle)
        {
            // The CLR host's native integer width cannot be the wasm32 oracle.
            Check("generic native width=4", sizeof(int) == 4 && sizeof(uint) == 4);
            Bind<int>(int.Parse, int.TryParse, int.Parse, int.TryParse, int.Parse, int.TryParse);
            Run<int>("signed", true, int.MinValue, int.MaxValue, int.MinValue, -1,
                int.MaxValue, 0x12345678, unchecked((int)0xFEDCBA98));
            Bind<uint>(uint.Parse, uint.TryParse, uint.Parse, uint.TryParse, uint.Parse, uint.TryParse);
            Run<uint>("unsigned", false, 0, uint.MaxValue, 0x80000000, 0,
                int.MaxValue, 0x12345678, 0xFEDCBA98);
        }
        else
        {
            Check("generic native width=4", IntPtr.Size == 4 && UIntPtr.Size == 4
                && sizeof(nint) == 4 && sizeof(nuint) == 4);
            Bind<nint>(nint.Parse, nint.TryParse, nint.Parse, nint.TryParse, nint.Parse, nint.TryParse);
            Run<nint>("signed", true, int.MinValue, int.MaxValue, int.MinValue, -1,
                int.MaxValue, 0x12345678, unchecked((int)0xFEDCBA98));
            // Keep both the value and canary comparisons in T, including the high bit.
            Bind<nuint>(nuint.Parse, nuint.TryParse, nuint.Parse, nuint.TryParse, nuint.Parse, nuint.TryParse);
            Run<nuint>("unsigned", false, 0, uint.MaxValue, 0x80000000U, 0,
                int.MaxValue, 0x12345678, 0xFEDCBA98U);
        }
        Console.WriteLine("generic native32 end");
        if (oracle)
        {
            Atomics<int>("signed", 0x12345678, unchecked((int)0xFEDCBA98));
            Atomics<uint>("unsigned", 0x12345678, 0xFEDCBA98);
        }
        else
        {
            Atomics<nint>("signed", 0x12345678, unchecked((int)0xFEDCBA98));
            Atomics<nuint>("unsigned", 0x12345678, 0xFEDCBA98U);
        }
        bool parsed = Decimal128.TryParse("0.99999999999999999999999999999999995", CultureInfo.InvariantCulture, out var tie);
        Check("decimal128 round tie", parsed && tie == Decimal128.One);
        Check("decimal128 from double", (Decimal128)0.1 == Decimal128.Parse(
            "0.1000000000000000055511151231257827", CultureInfo.InvariantCulture));
        Check("decimal128 exact binary fraction", (Decimal128)(3d / 2048) == Decimal128.Parse(
            "0.00146484375", CultureInfo.InvariantCulture));
        Console.WriteLine("half long=" + (float)Half.Parse("1.00048828125000000000000001", CultureInfo.InvariantCulture));
        Console.WriteLine("bfloat16 long=" + (float)BFloat16.Parse("1.00390625000000000000000001", CultureInfo.InvariantCulture));
        // One above the midpoint between the two adjacent BFloat16 values.
        Check("bfloat16 wide integer round up", BitConverter.SingleToInt32Bits(
            (float)BFloat16.Parse("18518801667747479553", CultureInfo.InvariantCulture)) == 0x5F810000);
        uint word = 0xE1234567;
        nuint nativeWord = word;
        Console.WriteLine("native high bits=" + (oracle ? (word << 1) >> 28 : ReadHighBits(ref nativeWord)));
        long wide = 0x1C2468ACE;
        Console.WriteLine("native signed high bits=" + (oracle ? (int)wide >> 28 : (int)((nint)wide >> 28)));
        Check("native integer bounds", oracle || (nint.MinValue == int.MinValue && nint.MaxValue == int.MaxValue
            && nuint.MinValue == 0 && nuint.MaxValue == uint.MaxValue));
        const uint high = 0xC2468ACE;
        bool first = args.Length == (oracle ? 1 : 0);
        Console.WriteLine("native join high bits=" + (oracle ? (first ? high : 0u) >> 28 : SelectedHighBits(first, high, 0)));
        Console.WriteLine("native sum high bits=" + (oracle ? high >> 28 : SumHighBits(high, 0)));
        const uint signedMax = 0x7FFF_FFFF;
        Console.WriteLine("native sum to double="
            + (oracle ? (double)(signedMax + 1u) : SumAsDouble(signedMax, 1)));
        Console.WriteLine("native sum to checked uint="
            + (oracle ? checked(signedMax + 1u) : SumAsCheckedUInt32(signedMax, 1)));
        int signedWord = unchecked((int)high);
        if (oracle)
        {
            uint atomic = high;
            Check("native producers join", (Volatile.Read(ref signedWord) >> 28) == -4
                && (Interlocked.Exchange(ref atomic, 0) >> 28) == 12 && atomic == 0
                && (checked((int)(long)signedWord) >> 28) == -4
                && (checked((uint)(ulong)high) >> 28) == 12);
        }
        else
        {
            nint volatileWord = signedWord;
            nuint atomic = high;
            Check("native producers join", SelectVolatile(!first, 0, ref volatileWord) == -4
                && SelectAtomic(!first, 0, ref atomic) == 12 && atomic == 0
                && SelectCheckedSigned(!first, 0, signedWord) == -4
                && SelectCheckedUnsigned(!first, 0, high) == 12);
        }
        uint address = high;
        Console.WriteLine("native unsigned order=" + (oracle
            ? high > (address & high)
            : GreaterThanMaskedPointer(high, (byte*)address)));
        int max = (int)signedMax;
        Check("native neg still negative", oracle
            ? unchecked(-(max + 1)) < 0
            : NegativeAfterNegation(max, 1));
        Console.WriteLine("native signed order=" + LessThanMaskedPointer(-1, 0, (byte*)1));
        byte* start = stackalloc byte[4];
        byte* end = start + 3;
        Check("native pointer difference join", SelectPointerDifference(!first, 0, start, end) == -2
            && SelectAddressDifference(!first, 0, (nint)start, end) == -2
            && WidePointerDifference(start, end) == -3);
        return;
    }
}
