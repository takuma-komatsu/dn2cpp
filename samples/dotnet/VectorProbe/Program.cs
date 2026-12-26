using System;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace VectorProbe;

// Portable vector results diffed against real .NET. Hardware-dependent
// observations go to stderr for separate checks.
internal static partial class Program
{
    private static void Main(string[] args)
    {
        // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        if (args.Length != 0 && args[0] == "unsupported-aligned-order")
        {
            UnsupportedAlignedBoundary.RunOrdered();
            return;
        }
        if (args.Length != 0 && args[0] == "unsupported-aligned-boundary")
        {
            UnsupportedAlignedBoundary.Run();
            return;
        }
        if (args.Length != 0 && args[0] == "concrete-elements-only")
        {
            ConcreteElements(strictExceptions: true);
            VectorAlignmentFaults();
            return;
        }
        if (args.Length != 0 && args[0] == "value-semantics-only")
        {
            VectorValueSemantics();
            VectorCopyBounds();
            FixedValueSemantics();
            FixedWidthValueSmoke();
            FixedUnsupportedValueSemantics();
            VectorUnsupportedSemantics();
            return;
        }
        if (args.Length != 0 && args[0] == "floating-point")
        {
            FloatingPoint();
            NumericsArithmetic();
            PortableVectors();
            return;
        }
        if (args.Length != 0 && args[0] == "acceleration")
        {
            VectorAcceleration();
            return;
        }
        if (args.Length != 0 && args[0] == "fma-support")
        {
            Console.WriteLine(System.Runtime.Intrinsics.X86.Avx2.IsSupported
                && System.Runtime.Intrinsics.X86.Fma.IsSupported
                && System.Runtime.Intrinsics.X86.Bmi1.IsSupported
                && System.Runtime.Intrinsics.X86.Bmi2.IsSupported ? "avx2"
                : System.Runtime.Intrinsics.Arm.AdvSimd.Arm64.IsSupported ? "arm64" : "none");
            return;
        }

        Vector128<int> a = Vector128.Create(1, 2, 3, 4);   // element list
        Vector128<int> b = Vector128.Create(10);           // broadcast
        PrintI32("a", a);
        PrintI32("b", b);
        PrintI32("a+b", a + b);
        PrintI32("b-a", b - a);
        PrintI32("a*b", a * b);
        PrintI32("a*3", a * 3);                            // vector * scalar
        Console.WriteLine("count=" + Vector128<int>.Count);
        Console.WriteLine("sum(a)=" + Vector128.Sum(a));
        Console.WriteLine("dot=" + Vector128.Dot(a, b));

        // Bitwise and shift.
        Vector128<int> x = Vector128.Create(0xF0, 0x0F, 0xFF, 0x00);
        Vector128<int> y = Vector128.Create(0x3C, 0x3C, 0x3C, 0x3C);
        PrintI32("x&y", x & y);
        PrintI32("x|y", x | y);
        PrintI32("x^y", x ^ y);
        PrintI32("x<<2", x << 2);
        PrintI32("~x", ~x);

        // Lane access.
        Vector128<int> w = Vector128.Create(5, 6, 7, 8);
        Console.WriteLine("w[2]=" + w.GetElement(2));
        PrintI32("w.With(1,99)", w.WithElement(1, 99));
        Console.WriteLine("toScalar=" + w.ToScalar());

        // Comparison masks and MSB extraction.
        Vector128<int> p = Vector128.Create(1, 5, 3, 9);
        Vector128<int> q = Vector128.Create(4, 4, 4, 4);
        Vector128<int> gt = Vector128.GreaterThan(p, q);
        Vector128<int> eq = Vector128.Equals(p, Vector128.Create(1, 4, 3, 4));
        Console.WriteLine("gt msb=" + gt.ExtractMostSignificantBits());
        Console.WriteLine("eq msb=" + eq.ExtractMostSignificantBits());
        Console.WriteLine("eqAll=" + (p == Vector128.Create(1, 5, 3, 9)));
        Console.WriteLine("neq=" + (p != q));
        PrintI32("cond", Vector128.ConditionalSelect(gt, p, q));

        // Sub-word lanes.
        Vector128<byte> bytes = Vector128.Create(
            (byte)1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16);
        Console.WriteLine("byteSum=" + (int)Vector128.Sum(bytes));
        Console.WriteLine("byte[7]=" + (int)bytes.GetElement(7));

        // float -> int, over whole values so the conversion is exact.
        Vector128<float> fa = Vector128.Create(1.0f, 2.0f, 3.0f, 4.0f);
        Vector128<float> fb = Vector128.Create(2.0f, 2.0f, 2.0f, 2.0f);
        PrintI32("conv(fa*fb)", Vector128.ConvertToInt32(fa * fb));

        // A wider register width.
        Vector256<int> va = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
        Vector256<int> vb = Vector256.Create(2);
        Console.WriteLine("v256 count=" + Vector256<int>.Count);
        Console.WriteLine("v256 sum=" + Vector256.Sum(va + vb));
        Console.WriteLine("v256[5]=" + (va + vb).GetElement(5));

        // Saturating arithmetic: lanes clamp at the type bounds.
        Vector128<int> satA = Vector128.Create(int.MaxValue, int.MaxValue - 5, int.MinValue, 100);
        Vector128<int> satB = Vector128.Create(10, 10, -10, -50);
        PrintI32("addSat", Vector128.AddSaturate(satA, satB));          // [MAX, MAX, MIN, 50]
        PrintI32("subSat", Vector128.SubtractSaturate(
            Vector128.Create(int.MinValue, 0, int.MaxValue, 5),
            Vector128.Create(10, int.MinValue, -10, 3)));               // [MIN, MAX, MAX, 2]
        Vector128<byte> bsat = Vector128.AddSaturate(
            Vector128.Create((byte)250, 200, 0, 100, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12),
            Vector128.Create((byte)10, 100, 5, 50, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
        Console.WriteLine("bSat=[" + (int)bsat.GetElement(0) + "," + (int)bsat.GetElement(1)
            + "," + (int)bsat.GetElement(2) + "," + (int)bsat.GetElement(3) + "]");   // [255,255,5,150]

        PrintI32("min", Vector128.Min(p, q));
        PrintI32("max", Vector128.Max(p, q));
        PrintI32("minN", Vector128.MinNative(p, q));
        PrintI32("clampN", Vector128.ClampNative(p, Vector128.Create(2), Vector128.Create(6)));

        // Float rounding; the results are whole, so the int conversion stays exact.
        Vector128<float> rf = Vector128.Create(1.4f, -1.5f, 2.5f, -2.6f);
        PrintI32("floor", ToI(Vector128.Floor(rf)));     // [1,-2,2,-3]
        PrintI32("ceil", ToI(Vector128.Ceiling(rf)));    // [2,-1,3,-2]
        PrintI32("round", ToI(Vector128.Round(rf)));     // banker's: [1,-2,2,-3]
        PrintI32("trunc", ToI(Vector128.Truncate(rf)));  // toward zero: [1,-1,2,-2]

        // Float category predicates, printed as MSB masks.
        Vector128<float> spec = Vector128.Create(1.0f, float.NaN, float.PositiveInfinity, -2.0f);
        Console.WriteLine("isNaN=" + Vector128.IsNaN(spec).ExtractMostSignificantBits());
        Console.WriteLine("isFinite=" + Vector128.IsFinite(spec).ExtractMostSignificantBits());
        Console.WriteLine("isInf=" + Vector128.IsInfinity(spec).ExtractMostSignificantBits());
        // IsNegative reads the sign bit, and a NaN's is not stable across emitters,
        // so these lanes must stay sign-unambiguous.
        Vector128<float> negspec = Vector128.Create(1.0f, -3.0f, float.PositiveInfinity, -2.0f);
        Console.WriteLine("isNeg=" + Vector128.IsNegative(negspec).ExtractMostSignificantBits());
        Vector128<float> zspec = Vector128.Create(0.0f, -0.0f, 1.0f, 0.0f);
        Console.WriteLine("isZeroF=" + Vector128.IsZero(zspec).ExtractMostSignificantBits());

        Vector128<int> ipred = Vector128.Create(0, -3, 4, 7);
        Console.WriteLine("intIsZero=" + Vector128.IsZero(ipred).ExtractMostSignificantBits());
        Console.WriteLine("intIsNeg=" + Vector128.IsNegative(ipred).ExtractMostSignificantBits());
        Console.WriteLine("intIsEven=" + Vector128.IsEvenInteger(ipred).ExtractMostSignificantBits());
        Console.WriteLine("intIsOdd=" + Vector128.IsOddInteger(ipred).ExtractMostSignificantBits());

        // Element search and mask population.
        Vector128<int> sv = Vector128.Create(5, 7, 5, 9);
        Console.WriteLine("count5=" + Vector128.Count(sv, 5));
        Console.WriteLine("idx5=" + Vector128.IndexOf(sv, 5));
        Console.WriteLine("lidx5=" + Vector128.LastIndexOf(sv, 5));
        Console.WriteLine("idx8=" + Vector128.IndexOf(sv, 8));
        Console.WriteLine("all5=" + Vector128.All(sv, 5));
        Console.WriteLine("any9=" + Vector128.Any(sv, 9));
        Console.WriteLine("all7=" + Vector128.All(Vector128.Create(7, 7, 7, 7), 7));
        Vector128<int> abs1 = Vector128.Create(-1, 0, -1, 5);
        Console.WriteLine("cntABS=" + Vector128.CountWhereAllBitsSet(abs1));
        Console.WriteLine("idxABS=" + Vector128.IndexOfWhereAllBitsSet(abs1));
        Console.WriteLine("lidxABS=" + Vector128.LastIndexOfWhereAllBitsSet(abs1));
        Console.WriteLine("anyABS=" + Vector128.AnyWhereAllBitsSet(abs1));
        Console.WriteLine("allABS=" + Vector128.AllWhereAllBitsSet(Vector128<int>.AllBitsSet));

        // CopySign: IEEE for float, magnitude-of-a-with-sign-of-b for signed int.
        PrintI32("copysignF", ToI(Vector128.CopySign(
            Vector128.Create(3.0f, 4.0f, 5.0f, 6.0f), Vector128.Create(-1.0f, 1.0f, -2.0f, 2.0f))));
        PrintI32("copysignI", Vector128.CopySign(
            Vector128.Create(3, 4, 5, 6), Vector128.Create(-1, 1, -2, 2)));

        // Transcendentals, scaled and rounded to ints so the output is stable.
        Vector128<float> cosv = Vector128.Cos(Vector128.Create(0.0f, 0.5f, 1.0f, 2.0f));
        Console.WriteLine("cos100=[" + R100(cosv.GetElement(0)) + "," + R100(cosv.GetElement(1))
            + "," + R100(cosv.GetElement(2)) + "," + R100(cosv.GetElement(3)) + "]");
        Vector128<float> expv = Vector128.Exp(Vector128.Create(0.0f, 1.0f, 2.0f, -1.0f));
        Console.WriteLine("exp100=[" + R100(expv.GetElement(0)) + "," + R100(expv.GetElement(1))
            + "," + R100(expv.GetElement(2)) + "," + R100(expv.GetElement(3)) + "]");
        // Pythagorean triples keep Hypot exactly integral.
        PrintI32("hypot", ToI(Vector128.Hypot(
            Vector128.Create(3.0f, 5.0f, 8.0f, 0.0f), Vector128.Create(4.0f, 12.0f, 6.0f, 7.0f))));

        // All whole-valued, so the printed output stays bit-exact.
        Vector128<int> nn = Vector128.Create(3, -4, 0, -7);
        PrintI32("neg", -nn);
        PrintI32("absI", Vector128.Abs(nn));
        PrintI32("sqrtI", ToI(Vector128.Sqrt(Vector128.Create(4.0f, 9.0f, 16.0f, 25.0f))));
        PrintI32("fma", ToI(Vector128.FusedMultiplyAdd(
            Vector128.Create(2.0f, 3.0f, 4.0f, 5.0f), Vector128.Create(3.0f, 3.0f, 3.0f, 3.0f),
            Vector128.Create(1.0f, 1.0f, 1.0f, 1.0f))));                 // a*b+c = [7,10,13,16]
        PrintI32("andnot", Vector128.AndNot(                              // a & ~b
            Vector128.Create(0xFF, 0x0F, 0xF0, 0xFF), Vector128.Create(0x0F, 0x0F, 0x0F, 0x0F)));
        Vector128<int> sh = Vector128.Create(-16, 64, -128, 256);
        PrintI32("shrL", Vector128.ShiftRightLogical(sh, 2));             // unsigned-fill
        PrintI32("shrA", Vector128.ShiftRightArithmetic(sh, 2));          // sign-fill: [-4,16,-32,64]
        Vector128<int> cl = Vector128.Create(1, 5, 3, 9);
        Vector128<int> cr = Vector128.Create(4, 4, 4, 4);
        Console.WriteLine("lt msb=" + Vector128.LessThan(cl, cr).ExtractMostSignificantBits());
        Console.WriteLine("le msb=" + Vector128.LessThanOrEqual(cl, cr).ExtractMostSignificantBits());
        Console.WriteLine("ge msb=" + Vector128.GreaterThanOrEqual(cl, cr).ExtractMostSignificantBits());

        Console.WriteLine("gtAll=" + Vector128.GreaterThanAll(Vector128.Create(5, 6, 7, 8), cr));
        Console.WriteLine("gtAny=" + Vector128.GreaterThanAny(Vector128.Create(5, 1, 1, 1), cr));
        Console.WriteLine("ltAll=" + Vector128.LessThanAll(cl, Vector128.Create(10, 10, 10, 10)));
        Console.WriteLine("ltAny=" + Vector128.LessThanAny(Vector128.Create(9, 9, 2, 9), cr));

        // Whole-valued, so the float division stays exact.
        PrintI32("divF", ToI(Vector128.Create(12.0f, 20.0f, 30.0f, 56.0f)
            / Vector128.Create(3.0f, 4.0f, 5.0f, 8.0f)));                 // [4,5,6,7]
        PrintI32("divI", Vector128.Create(20, 21, 30, 41)
            / Vector128.Create(4, 7, 5, 8));                             // integer division: [5,3,6,5]

        // 16-bit lanes, which is the Highway SaturatedAdd/Sub path.
        PrintI16("addSat16", Vector128.AddSaturate(
            Vector128.Create((short)30000, -30000, 100, 200, 0, 1, 2, 3),
            Vector128.Create((short)5000, -5000, 50, 60, 0, 1, 2, 3)));   // [32767,-32768,150,260,0,2,4,6]
        PrintI16("subSat16", Vector128.SubtractSaturate(
            Vector128.Create((short)-30000, 30000, 100, 200, 0, 1, 2, 3),
            Vector128.Create((short)5000, -5000, 50, 60, 0, 1, 2, 3)));   // [-32768,32767,50,140,0,0,0,0]

        // Sign-unambiguous lanes only: -0.0f folds to +0.0f through some emitters, so
        // the sign-bit-sensitive IsPositive would diverge on it.
        Vector128<float> posspec = Vector128.Create(1.0f, -2.0f, float.PositiveInfinity, -3.0f);
        Console.WriteLine("isPos=" + Vector128.IsPositive(posspec).ExtractMostSignificantBits());
        Console.WriteLine("intIsPos=" + Vector128.IsPositive(Vector128.Create(0, -3, 4, 7)).ExtractMostSignificantBits());
        Vector128<float> infspec = Vector128.Create(float.PositiveInfinity, float.NegativeInfinity, 1.0f, float.PositiveInfinity);
        Console.WriteLine("isPosInf=" + Vector128.IsPositiveInfinity(infspec).ExtractMostSignificantBits());
        Console.WriteLine("isNegInf=" + Vector128.IsNegativeInfinity(infspec).ExtractMostSignificantBits());

        AsVectorReinterprets();
        AsVector234Conversions();
        BoxedVectorIdentity();
        QuaternionPlaneReinterprets();
        VectorToStrings();
        // APPENDED LAST: the earlier gate output remains an unchanged prefix.
        VectorCopyTargets();
        if (args.Length != 0 && args[0] == "before-storage-safety") return;
        VectorStorageSafety();
        if (args.Length != 0 && args[0] == "before-value-semantics")
            return;
        VectorExistingSemantics();
        if (args.Length != 0 && args[0] == "before-floating-point")
            return;
        FloatingPoint();
        if (args.Length > 0 && args[0] == "before-explicit") return;
        ExplicitReinterprets.Run();
        VectorValueSemantics();
        VectorCopyBounds();
        FixedValueSemantics();
        FixedWidthValueSmoke();
        FixedUnsupportedValueSemantics();
        VectorUnsupportedSemantics();
        ConcreteElements();
        MultiplyAddEstimates();
        AngleConversions();
        Trigonometry();
        PredicateCopy();
        VectorLogSection();
        MagnitudeSelectionSection();
        VectorAsSection();
        ConcreteReductionsSection();
        Console.WriteLine("-- vector probe complete --");
        if (args.Length > 0 && args[0] == "before-integer-selection") return;
        IntegerSelectionSection();
        VectorAsCallableSection();
        NumericsArithmetic();
        if (args.Length > 0 && args[0] == "before-portable-vectors") return;
        PortableVectors();

        var de = new CultureInfo("de-DE");
        var vn = new Vector<float>(1.5f);
        object boxed = vn;
        Vector<float>? nullable = vn;
        string expected = vn.ToString("F2", de);
        Console.WriteLine("vector interpolation de=" + (string.Create(de, $"{vn:F2}") == expected)
            + "," + (string.Create(de, $"{boxed:F2}") == expected)
            + "," + (string.Create(de, $"{nullable:F2}") == expected));
    }

    private static void PortableVectors()
    {
        Console.WriteLine("-- portable vector operations --");
        ConcreteVectorOperations();
        VectorConversions();
        VectorSequences();
        VectorLaneChecks();
    }

    private static unsafe void VectorAlignmentFaults()
    {
        // The JIT can issue a faulting instruction. Compare the managed IL
        // checks under the software CLR before inspecting the canary.
        int* buffer = stackalloc int[40];
        int* unaligned = (int*)(((nuint)buffer + 63) & ~(nuint)63) + 1;
        *unaligned = 99;
        try
        {
            Vector.StoreAligned(Vector<int>.Zero, unaligned);
            throw new InvalidOperationException("Misaligned Vector store accepted");
        }
        catch (AccessViolationException) { }
        try
        {
            _ = Vector512.LoadAlignedNonTemporal(unaligned);
            throw new InvalidOperationException("Misaligned fixed load accepted");
        }
        catch (AccessViolationException) { }
        if (*unaligned != 99) throw new InvalidOperationException("Misaligned store changed memory");
        Console.WriteLine("vector alignment guards OK");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string BoxedVectorText(object value) => value.ToString();

    private static string UnsignedMaxText(int lanes)
    {
        string lane = IntPtr.Size == 4 ? "4294967295" : "18446744073709551615";
        string text = "<" + lane;
        for (int i = 1; i < lanes; i++) text += ", " + lane;
        return text + ">";
    }

    private static void VectorFormatting(Vector<nuint> max)
    {
        var fixedMax = Vector64.Create(nuint.MaxValue);
        string fixedText = UnsignedMaxText(8 / IntPtr.Size);
        string numericsText = UnsignedMaxText(Vector<nuint>.Count);
        string failures = "";
        if (BoxedVectorText(fixedMax) != fixedText) failures += " boxed Vector64<nuint>";
        if (BoxedVectorText(max) != numericsText) failures += " boxed Vector<nuint>";
        if ($"{fixedMax}" != fixedText) failures += " interpolated Vector64<nuint>";
        if ($"{max}" != numericsText) failures += " interpolated Vector<nuint>";
        try { _ = BoxedVectorText(default(Vector128<bool>)); failures += " boxed Vector128<bool>"; }
        catch (NotSupportedException) { }
        try { _ = BoxedVectorText(default(Vector<char>)); failures += " boxed Vector<char>"; }
        catch (NotSupportedException) { }
        try { _ = $"{default(Vector128<bool>)}"; failures += " interpolated Vector128<bool>"; }
        catch (NotSupportedException) { }
        try { _ = $"{default(Vector<char>)}"; failures += " interpolated Vector<char>"; }
        catch (NotSupportedException) { }
        if (failures.Length != 0) throw new InvalidOperationException("Vector formatting failed for" + failures);
    }

    private static void VectorLaneChecks()
    {
        Vector<float> nan = new Vector<float>(float.NaN);
        if (Vector.GreaterThanOrEqualAny(nan, Vector<float>.Zero)
            || Vector2.LessThanOrEqualAll(new Vector2(float.NaN), Vector2.One)
            || Vector512.GreaterThanOrEqualAll(Vector512.Create(1d).WithElement(7, double.NaN), Vector512<double>.Zero))
            throw new InvalidOperationException("Unordered comparison matched");

        var max = new Vector<nuint>(nuint.MaxValue);
        if (!Vector.GreaterThanAll(max, Vector<nuint>.One) || Vector.Abs(max)[0] != nuint.MaxValue
            || Vector.MaxNumber(max, Vector<nuint>.One)[0] != nuint.MaxValue)
            throw new InvalidOperationException("Unsigned native lane sign");
        VectorFormatting(max);

        var bits = new Vector3(-1f, 1f, -0f);
        if (BitConverter.SingleToInt32Bits((bits >> 1).X) != unchecked((int)0xDFC00000)
            || BitConverter.SingleToInt32Bits((bits >>> 1).X) != 0x5FC00000
            || BitConverter.SingleToInt32Bits((bits << 33).Y) != 0x7F000000
            || (Vector64.Create((byte)1) << -1)[0] != 128
            || (Vector128.Create((short)-2) >> 16)[0] != -2)
            throw new InvalidOperationException("Lane shift width or sign");

        var copy = +new Vector<float>(-0f);
        if (BitConverter.SingleToInt32Bits(copy[0]) != int.MinValue)
            throw new InvalidOperationException("Unary plus changed sign");
        try { _ = Vector<char>.Count; throw new InvalidOperationException("Char count"); }
        catch (NotSupportedException) { }
        try { _ = Vector128.As<bool, int>(default); throw new InvalidOperationException("Boolean reinterpretation"); }
        catch (NotSupportedException) { }
        try { _ = Vector128.AsInt32<bool>(default); throw new InvalidOperationException("Boolean source alias"); }
        catch (NotSupportedException) { }
        try { default(Vector<char>).CopyTo((char[])null); throw new InvalidOperationException("Null destination"); }
        catch (NullReferenceException) { }
        try { default(Vector128<bool>).CopyTo(new bool[1], 1); throw new InvalidOperationException("Destination index"); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "startIndex") { }
        Func<bool[], int, Vector128<bool>> create = Vector128.Create<bool>;
        try { _ = create(null, -1); throw new InvalidOperationException("Source index"); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "index") { }
        try { _ = Vector128.Create((decimal[])null, 0); throw new InvalidOperationException("Null source"); }
        catch (NullReferenceException) { }
        try { _ = Vector128.Create<int[]>((int[])null); throw new InvalidOperationException("Array-valued lane"); }
        catch (NotSupportedException) { }
        try { _ = new Vector<int>((int[])null, -1); throw new InvalidOperationException("Negative index"); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "index") { }
        try { _ = Vector128.Create(new int[4], 1); throw new InvalidOperationException("Short subarray"); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "index") { }
        try { _ = new Vector<int>(new ReadOnlySpan<byte>(new byte[16], 0, 15)); throw new InvalidOperationException("Short byte span"); }
        catch (ArgumentOutOfRangeException e) when (e.ParamName == "values") { }
        Console.WriteLine("vector lane and source checks OK");
    }

    private static void NumericsArithmetic()
    {
        Console.WriteLine("numerics dot2=" + Vector2.Dot(new Vector2(3, -2), new Vector2(4, 5)));
        float negativeZero = BitConverter.Int32BitsToSingle(int.MinValue);
        Console.WriteLine("numerics scalar3,4=" + FloatingBits(Vector.ToScalar(new Vector3(negativeZero, 1, 2)))
            + "," + Vector.ToScalar(new Vector4(3, 4, 5, 6)));

        var singles = Vector.SquareRoot(new Vector<float>(2f).WithElement(1, negativeZero)
            .WithElement(2, -1f).WithElement(3, float.PositiveInfinity));
        Console.WriteLine("numerics sqrt f32=" + FloatingBits(singles[0]) + "," + FloatingBits(singles[1])
            + "," + FloatingBits(singles[2]) + "," + FloatingBits(singles[3]));
        Func<Vector<double>, Vector<double>> squareRoot = Vector.SquareRoot;
        Console.WriteLine("numerics sqrt f64=" + FloatingBits(squareRoot(new Vector<double>(2))[0]));

        // Single precision would round the second input up to a perfect square.
        var integers = Vector.SquareRoot(new Vector<int>(-1).WithElement(1, (1 << 30) - 1));
        Console.WriteLine("numerics sqrt i32=" + integers[0] + "," + integers[1]);
        Console.WriteLine("numerics sqrt u64=" + Vector.SquareRoot(new Vector<ulong>(ulong.MaxValue))[0]);

        // 5 / 3 differs by one ulp from multiplying by the rounded reciprocal.
        var quotient = new Vector3(5, -6, negativeZero) / 3f;
        Console.WriteLine("numerics divide v3=" + FloatingBits(quotient.X) + "," + FloatingBits(quotient.Y)
            + "," + FloatingBits(quotient.Z));
        var dividend = new Vector<int>(-7).WithElement(1, int.MinValue);
        foreach (int divisor in new[] { 3, 0, -1 })
        {
            string label = "numerics divide i32 by " + divisor + "=";
            try { Console.WriteLine(label + Vector.Divide(dividend, divisor)[0]); }
            catch (ArithmeticException error) { Console.WriteLine(label + error.GetType().Name); }
        }

        var unsigned = new Vector<nuint>(nuint.MaxValue);
        ulong expectedRoot = IntPtr.Size == 8 ? 4294967296UL : 65535UL;
        Console.WriteLine("numerics nuint sqrt,divide=" + ((ulong)Vector.SquareRoot(unsigned)[0] == expectedRoot)
            + "," + (Vector.Divide(unsigned, (nuint)2)[1] == (nuint.MaxValue >> 1)));

        try { _ = Vector64.Sqrt(default(Vector64<char>)); }
        catch (NotSupportedException error) { Console.WriteLine("vector64 sqrt char=" + error.GetType().Name); }
    }

    private static void VectorCopyTargets()
    {
        Console.WriteLine("-- vector copy targets --");
        Vector128<ushort> words = Vector128.Create(
            (ushort)0x0102, 0x0304, 0x0506, 0x0708, 0x090A, 0x0B0C, 0x0D0E, 0x0F10);

        // Fixed-width vectors spell CopyTo as static extension helpers, so their IL
        // includes the vector as the first explicit argument.
        ushort[] plain = new ushort[8];
        words.CopyTo(plain);
        Console.WriteLine("array=" + plain[0] + "," + plain[3] + "," + plain[7]);

        ushort[] offset = new ushort[10];
        words.CopyTo(offset, 1);
        Console.WriteLine("offset=" + offset[0] + "," + offset[1] + "," + offset[8] + "," + offset[9]);

        byte[] span = new byte[20];
        words.AsByte().CopyTo(span.AsSpan(2, 16));
        Console.WriteLine("span=" + span[0] + "," + span[2] + "," + span[17] + "," + span[19]);

        // Keep the pre-existing System.Numerics instance signature covered too.
        Vector<int> numerics = new Vector<int>(7);
        int[] instance = new int[Vector<int>.Count + 1];
        numerics.CopyTo(instance, 1);
        Console.WriteLine("instance=" + instance[0] + "," + instance[1] + "," + instance[instance.Length - 1]);

        Console.WriteLine("-- vector copy faults --");
        CopyFault("v64 array short", () => Vector64.Create(1, 2).CopyTo(new int[1]));
        CopyFault("v128 array null", () => words.CopyTo((ushort[])null!));
        CopyFault("v256 offset negative", () => Vector256.Create(1).CopyTo(new int[8], -1));
        CopyFault("v256 offset short", () => Vector256.Create(1).CopyTo(new int[8], 1));
        CopyFault("v512 span short", () => Vector512.Create(1).CopyTo(new int[15].AsSpan()));

        CopyFault("numerics array short", () => numerics.CopyTo(new int[Vector<int>.Count - 1]));
        CopyFault("numerics offset negative", () => numerics.CopyTo(instance, -1));
        CopyFault("numerics offset short", () => numerics.CopyTo(instance, 2));
        CopyFault("numerics span short", () => numerics.CopyTo(new int[Vector<int>.Count - 1].AsSpan()));
    }

    private static void CopyFault(string label, Action action)
    {
        try
        {
            action();
            Console.WriteLine(label + "=none");
        }
        catch (Exception ex)
        {
            Console.WriteLine(label + "=" + ex.GetType().Name);
        }
    }

    private static void VectorToStrings()
    {
        Console.WriteLine("-- vector tostring --");
        Vector64<int> v64 = Vector64.Create(1, 2);
        Vector128<float> v128 = Vector128.Create(1.5f, 2.5f, 3.5f, 4.5f);
        Vector256<int> v256 = Vector256.Create(1, 2, 3, 4, 5, 6, 7, 8);
        Vector512<int> v512 = Vector512.Create(1, 2, 3, 4, 5, 6, 7, 8,
            9, 10, 11, 12, 13, 14, 15, 16);
        Console.WriteLine("v64=" + v64.ToString());
        Console.WriteLine("v128=" + v128.ToString());
        Console.WriteLine("v256=" + v256.ToString());
        Console.WriteLine("v512=" + v512.ToString());

        Vector<float> vn = new Vector<float>(1.5f);
        Console.WriteLine("vn=" + vn.ToString());
        Console.WriteLine("vn F2=" + vn.ToString("F2"));
        Console.WriteLine("vn de=" + vn.ToString("F2", new CultureInfo("de-DE")));

        object boxedFixed = v64;
        object boxedNumerics = vn;
        Console.WriteLine("boxed v64=" + boxedFixed.ToString());
        Console.WriteLine("boxed vn=" + boxedNumerics.ToString());
        Console.WriteLine("generic v64=" + GenericToString(v64));
        Console.WriteLine("generic vn=" + GenericToString(vn));
        Console.WriteLine($"interp v64={v64}");
        Console.WriteLine($"interp vn={vn:F2}");
    }

    private static string GenericToString<T>(T value) => value!.ToString()!;

    // Quaternion/Plane.Equals pivot through the internal AsVector128 reinterpret and
    // the lane-wise ops return through AsQuaternion/AsPlane — both directions of the
    // 16-byte System.Numerics struct <-> Vector128<float> reinterpret. These bodies
    // enter the emit set from the LOAD SET (a serializer's well-known formatter table
    // names the family), so they must compile even in a program that never uses them.
    private static void QuaternionPlaneReinterprets()
    {
        var q1 = new Quaternion(1f, 2f, 3f, 4f);
        var q2 = new Quaternion(1f, 2f, 3f, 4f);
        var q3 = new Quaternion(1f, 2f, 3f, 5f);
        Console.WriteLine("q== " + (q1 == q2) + " " + q1.Equals(q3) + " " + (q1 != q3));
        Console.WriteLine("qneg " + Quaternion.Negate(q1));
        Console.WriteLine("qconj " + Quaternion.Conjugate(q1));
        Console.WriteLine("qadd " + Quaternion.Add(q1, q3));
        var p1 = new Plane(2f, 4f, 8f, 16f);
        var p2 = new Plane(2f, 4f, 8f, 16f);
        var p3 = new Plane(2f, 4f, 8f, 17f);
        Console.WriteLine("p== " + (p1 == p2) + " " + p1.Equals(p3) + " " + (p1 != p3));
        Console.WriteLine("pdot " + Plane.Dot(p1, new Vector4(1f, 1f, 1f, 1f)));
    }

    // A boxed vector's type identity, which must be exact PER INSTANTIATION even
    // though the whole Vector64/128/256/512<T> and Vector<T> families collapse onto
    // one C++ struct per width. That holds because a vector is a headerless POD the
    // runtime never allocates: the only way one becomes an object is a generated
    // `box`, which stamps the per-instantiation ti_ the type token names. A
    // regression here is a COLLAPSE (one handle answering for two element types),
    // which is what the `is` cross-checks below are for.
    private static void BoxedVectorIdentity()
    {
        // This is the only place the intrinsic generics' NAME surface is diffed
        // against real .NET: an intrinsic type is outside the emit set, so its
        // type-info is the minimal row TypeMetadataEmitter writes, and the three
        // names below compose from the genericDef/genericArgs that row carries.
        object bi = Vector128.Create(1, 2, 3, 4);
        object bf = Vector128.Create(1.0f, 2.0f, 3.0f, 4.0f);
        Console.WriteLine("boxv128i is i=" + (bi is Vector128<int>) + " is f=" + (bi is Vector128<float>));
        Console.WriteLine("boxv128f is i=" + (bf is Vector128<int>) + " is f=" + (bf is Vector128<float>));
        Console.WriteLine("boxv128i eq=" + (bi.GetType() == typeof(Vector128<int>)));
        Console.WriteLine("boxv128f eq=" + (bf.GetType() == typeof(Vector128<float>)));
        Console.WriteLine("boxv128 distinct=" + (bi.GetType() != bf.GetType()));
        // A second width, so a per-width collapse shows up as well as a per-element one.
        object b64 = Vector64.Create(1, 2);
        Console.WriteLine("boxv64i is64=" + (b64 is Vector64<int>) + " is128=" + (b64 is Vector128<int>));
        // The tightest cell: Vector<T> shares the 128-bit struct with Vector128<T>, so
        // same width, same struct, different CLR type.
        object bn = new Vector<int>(7);
        Console.WriteLine("boxvnum isN=" + (bn is Vector<int>) + " is128=" + (bn is Vector128<int>));
        // The payload must survive too — an identity fix that moved it is worse.
        Console.WriteLine("unboxv128i=" + ((Vector128<int>)bi).GetElement(2));
        // GetGenericArguments reads the same two row members the names do, so it is
        // the cheapest way to catch a half-filled row.
        Type ti = bi.GetType();
        Console.WriteLine("v128i Name=" + ti.Name + " Namespace=" + ti.Namespace);
        Console.WriteLine("v128i ToString=" + ti.ToString());
        Console.WriteLine("v128i FullName=" + ti.FullName);
        Console.WriteLine("v128i args=" + ti.GetGenericArguments().Length
            + " [0]=" + ti.GetGenericArguments()[0].Name
            + " def=" + ti.GetGenericTypeDefinition().FullName
            + " defshared=" + (ti.GetGenericTypeDefinition() == bf.GetType().GetGenericTypeDefinition()));
        Console.WriteLine("v128f ToString=" + bf.GetType().ToString());
        Console.WriteLine("v64i ToString=" + b64.GetType().ToString());
        Console.WriteLine("vnum ToString=" + bn.GetType().ToString());
    }

    // Vector<T>'s AsVector<elem> reinterprets. Vector<T>'s width is
    // HARDWARE-DEPENDENT in real .NET while dn2cpp fixes it at 16 bytes, so this
    // section must never observe it: every source is a BROADCAST (lane 0 speaks for
    // the register at any width) and every assertion is a round-trip equality or a
    // low-lane read. Little-endian is assumed, as every supported target is.
    private static void AsVectorReinterprets()
    {
        // A reinterpret preserves BITS, not value: 0x01020304 read back as bytes is
        // 04,03,02,01, which a conversion would not produce.
        var i32 = new Vector<int>(0x01020304);
        var asB = Vector.AsVectorByte(i32);
        Console.WriteLine("asVectorByte lanes0..3=" + asB[0] + "," + asB[1] + "," + asB[2] + "," + asB[3]);
        var asSB = Vector.AsVectorSByte(i32);
        Console.WriteLine("asVectorSByte lane0=" + asSB[0]);
        var asU16 = Vector.AsVectorUInt16(i32);
        Console.WriteLine("asVectorUInt16 lanes0..1=" + asU16[0] + "," + asU16[1]);
        var asI16 = Vector.AsVectorInt16(i32);
        Console.WriteLine("asVectorInt16 lane0=" + asI16[0]);
        var asU32 = Vector.AsVectorUInt32(i32);
        Console.WriteLine("asVectorUInt32 lane0=" + asU32[0]);

        // Across the float/int boundary, both directions.
        var fbits = new Vector<int>(BitConverter.SingleToInt32Bits(1.5f));
        Console.WriteLine("asVectorSingle lane0=" + Vector.AsVectorSingle(fbits)[0]);
        Console.WriteLine("single->int32 bits=" + (Vector.AsVectorInt32(new Vector<float>(1.5f))[0]
            == BitConverter.SingleToInt32Bits(1.5f)));
        var dbits = new Vector<long>(BitConverter.DoubleToInt64Bits(2.25));
        Console.WriteLine("asVectorDouble lane0=" + Vector.AsVectorDouble(dbits)[0]);
        var i64 = new Vector<long>(0x0102030405060708L);
        Console.WriteLine("asVectorInt64 lane0=" + Vector.AsVectorInt64(i64)[0]);
        Console.WriteLine("asVectorUInt64 lane0=" + Vector.AsVectorUInt64(i64)[0]);

        // A reinterpret is its own inverse, so each must restore the exact vector at
        // any register width. For the pointer-width-dependent AsVectorNInt/NUInt the
        // round-trip is the only assertion available.
        Console.WriteLine("rt byte    =" + (Vector.AsVectorInt32(Vector.AsVectorByte(i32)) == i32));
        Console.WriteLine("rt sbyte   =" + (Vector.AsVectorInt32(Vector.AsVectorSByte(i32)) == i32));
        Console.WriteLine("rt int16   =" + (Vector.AsVectorInt32(Vector.AsVectorInt16(i32)) == i32));
        Console.WriteLine("rt uint16  =" + (Vector.AsVectorInt32(Vector.AsVectorUInt16(i32)) == i32));
        Console.WriteLine("rt int32   =" + (Vector.AsVectorInt32(Vector.AsVectorInt32(i32)) == i32));
        Console.WriteLine("rt uint32  =" + (Vector.AsVectorInt32(Vector.AsVectorUInt32(i32)) == i32));
        Console.WriteLine("rt int64   =" + (Vector.AsVectorInt32(Vector.AsVectorInt64(i32)) == i32));
        Console.WriteLine("rt uint64  =" + (Vector.AsVectorInt32(Vector.AsVectorUInt64(i32)) == i32));
        Console.WriteLine("rt nint    =" + (Vector.AsVectorInt32(Vector.AsVectorNInt(i32)) == i32));
        Console.WriteLine("rt nuint   =" + (Vector.AsVectorInt32(Vector.AsVectorNUInt(i32)) == i32));
        Console.WriteLine("rt single  =" + (Vector.AsVectorInt32(Vector.AsVectorSingle(i32)) == i32));
        Console.WriteLine("rt double  =" + (Vector.AsVectorInt32(Vector.AsVectorDouble(i32)) == i32));
    }

    // Vector2/3/4 <-> Vector128 conversions: pure byte reinterprets pivoting through
    // Vector128<float>. The SAFE forms zero-extend the unused lanes on both sides, so
    // those zeros are observed; the *Unsafe forms leave the padding UNDEFINED in real
    // .NET, so only the prefix a source actually filled may be printed.
    private static void AsVector234Conversions()
    {
        // Safe widen: the zeros are the assertion.
        Vector3 s23 = new Vector2(1f, 2f).AsVector3();
        Console.WriteLine("v2->v3   =" + s23.X + "," + s23.Y + "," + s23.Z);
        Vector4 s24 = new Vector2(1f, 2f).AsVector4();
        Console.WriteLine("v2->v4   =" + s24.X + "," + s24.Y + "," + s24.Z + "," + s24.W);
        Vector4 s34 = new Vector3(1f, 2f, 3f).AsVector4();
        Console.WriteLine("v3->v4   =" + s34.X + "," + s34.Y + "," + s34.Z + "," + s34.W);

        // Unsafe widen: prefix only.
        Vector3 u23 = new Vector2(5f, 6f).AsVector3Unsafe();
        Console.WriteLine("v2->v3!  =" + u23.X + "," + u23.Y);
        Vector4 u24 = new Vector2(5f, 6f).AsVector4Unsafe();
        Console.WriteLine("v2->v4!  =" + u24.X + "," + u24.Y);
        Vector4 u34 = new Vector3(5f, 6f, 7f).AsVector4Unsafe();
        Console.WriteLine("v3->v4!  =" + u34.X + "," + u34.Y + "," + u34.Z);

        // Narrow: exact prefix, no padding.
        Vector2 n42 = new Vector4(1f, 2f, 3f, 4f).AsVector2();
        Console.WriteLine("v4->v2   =" + n42.X + "," + n42.Y);
        Vector3 n43 = new Vector4(1f, 2f, 3f, 4f).AsVector3();
        Console.WriteLine("v4->v3   =" + n43.X + "," + n43.Y + "," + n43.Z);
        Vector2 n32 = new Vector3(1f, 2f, 3f).AsVector2();
        Console.WriteLine("v3->v2   =" + n32.X + "," + n32.Y);

        // The Vector128<float> pivot: safe, so all four lanes are defined.
        Console.WriteLine("v2->v128 =" + LanesF(new Vector2(8f, 9f).AsVector128()));
        Console.WriteLine("v3->v128 =" + LanesF(new Vector3(8f, 9f, 10f).AsVector128()));
        Console.WriteLine("v4->v128 =" + LanesF(new Vector4(1f, 2f, 3f, 4f).AsVector128()));

        // Back out of the pivot, reading the low prefix.
        Vector128<float> p = Vector128.Create(1f, 2f, 3f, 4f);
        Vector2 q2 = p.AsVector2();
        Console.WriteLine("v128->v2 =" + q2.X + "," + q2.Y);
        Vector3 q3 = p.AsVector3();
        Console.WriteLine("v128->v3 =" + q3.X + "," + q3.Y + "," + q3.Z);
        Vector4 q4 = p.AsVector4();
        Console.WriteLine("v128->v4 =" + q4.X + "," + q4.Y + "," + q4.Z + "," + q4.W);

        // A reinterpret is its own inverse on the defined lanes.
        Vector4 rt4 = new Vector4(11f, 22f, 33f, 44f).AsVector128().AsVector4();
        Console.WriteLine("rt v4v128=" + rt4.X + "," + rt4.Y + "," + rt4.Z + "," + rt4.W);
        Vector2 rt2 = new Vector2(7f, 8f).AsVector3().AsVector2();
        Console.WriteLine("rt v2v3  =" + rt2.X + "," + rt2.Y);
    }

    private static string LanesF(Vector128<float> v) =>
        v.GetElement(0) + "," + v.GetElement(1) + "," + v.GetElement(2) + "," + v.GetElement(3);

    private static void PrintI16(string label, Vector128<short> v)
    {
        string s = label + "=[";
        for (int i = 0; i < Vector128<short>.Count; i++)
            s += (i > 0 ? "," : "") + (int)v.GetElement(i);
        Console.WriteLine(s + "]");
    }

    // Exact only for whole-valued inputs, which every caller passes.
    private static Vector128<int> ToI(Vector128<float> v) => Vector128.ConvertToInt32(v);

    // Absorbs the sub-ULP gap between libm and the BCL's vectorized approximation,
    // and makes the printed value independent of float formatting.
    private static int R100(float v) => (int)Math.Round((double)v * 100.0);

    private static void PrintI32(string label, Vector128<int> v)
    {
        Console.WriteLine(label + "=[" + v.GetElement(0) + "," + v.GetElement(1)
            + "," + v.GetElement(2) + "," + v.GetElement(3) + "]");
    }
}
