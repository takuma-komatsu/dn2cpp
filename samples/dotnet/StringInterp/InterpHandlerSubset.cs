#nullable enable
// The DefaultInterpolatedStringHandler 3/4-arg constructors and the
// `string.Create(IFormatProvider?, Span<char>, ref handler)` factory Roslyn emits for an
// interpolated string over a stack-allocated buffer — the shape `KeyValuePair.ToString`
// takes. The provider applies to the holes even when the handler owns its buffer.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
namespace InterpHandlerSubset;


class Program
{
    internal static void __GateEntry()
    {
        // KeyValuePair.ToString over a spread of key/value type shapes.
        Console.WriteLine(new KeyValuePair<int, string>(7, "hi"));
        Console.WriteLine(new KeyValuePair<string, int>("k", 42));
        Console.WriteLine(new KeyValuePair<double, bool>(3.5, true));

        // Direct ToString, and the same pair through a statically-typed hole.
        var kvp = new KeyValuePair<int, int>(1, 2);
        Console.WriteLine(kvp.ToString());
        Console.WriteLine($"pair={kvp}");

        // KeyValuePair arriving from Dictionary enumeration.
        var d = new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 };
        foreach (var e in d)
            Console.WriteLine(e);

        // Nested KeyValuePair (inner ToString runs through the same path).
        Console.WriteLine(new KeyValuePair<int, KeyValuePair<int, int>>(9, new KeyValuePair<int, int>(3, 4)));

        NonGenericAppendFormatted();
    }

    internal static void __ToStringGate()
    {
        var handler = new DefaultInterpolatedStringHandler(8, 0);
        handler.AppendLiteral("kept");
        Console.WriteLine("handler tostring 1=" + handler.ToString());
        Console.WriteLine("handler tostring 2=" + handler.ToString());
        Console.WriteLine("handler clear=" + handler.ToStringAndClear());
        Console.WriteLine("handler after clear='" + handler.ToString() + "'");
    }

    // An enum-capable integer hole instantiates CoreLib's float and double flag-name arms.
    internal static void __SpanTryWriteGate()
    {
        Span<char> span = stackalloc char[8];
        int value = 42;
        bool ok = span.TryWrite($"{value}", out int written);
        Console.WriteLine("span trywrite int=" + ok + " " + written + " " + span.Slice(0, written).ToString());
    }

    internal static void __SharedEnumInterpolationGate()
    {
        Console.WriteLine("== Generic enum interpolation ==");
        Console.WriteLine($"1 byte={Try(() => I8.Signed)}|{Try(() => U8.A)}|{Try(() => (byte)0)}");
        Console.WriteLine($"2 bytes={Try(() => I16.Short)}|{Try(() => U16.UShort)}");
        Console.WriteLine($"4 bytes={Try(() => I32.Int)}|{Try(() => U32.UInt)}|{Try(() => 0u)}");
        Console.WriteLine($"8 bytes={Try(() => I64.Long)}|{Try(() => U64.ULong)}");
    }

    // Each of these writes the digits into its own buffer, behind the culture's sign.
    internal static void __NegativeHoleGate()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NegativeSign = "~~";
        CultureInfo.CurrentCulture = culture;
        Span<char> span = stackalloc char[8];
        (-7).TryFormat(span, out int written);
        Console.WriteLine($"negative holes: {-5} {long.MinValue} {new StringBuilder().Append($"{-6}")} {span[..written]}");
        // A provider or a radix takes precedence over the culture.
        Console.WriteLine($"negative joins: {string.Join(' ', new[] { -5, 6 })} {string.Join(' ', new[] { -7L })}"
            + $" builder: {new StringBuilder().Append(-5).Append(-7L).Insert(0, -8)} convert: {Convert.ToString(-5)} {Convert.ToString((short)-6)}"
            + $" {Convert.ToString(-7L, CultureInfo.InvariantCulture)} {Convert.ToString(-9, 10)}"
            + $" {Convert.ToString(-1.5f, CultureInfo.InvariantCulture)}");
        Console.WriteLine(-10);
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    private static string Try<T>(Func<T> f) => $"{f()}";

    private readonly struct Money(int value) : IFormattable
    {
        public override string ToString() => "plain" + value;
        public string ToString(string? format, IFormatProvider? provider) =>
            provider is null ? "fmt(" + (format ?? "null") + ")" : "unexpected provider";
    }

    // Not an IFormattable, so a hole never calls the overload that takes a format.
    private readonly struct Sku(int id)
    {
        public override string ToString() => "sku" + id;
        public string ToString(string format) => id.ToString(format);
    }

    private struct Unnamed;

    internal static void __BoxedFormatGate()
    {
        object i = 255, d = 1.5, date = new DateTime(2026, 12, 26);
        object flags = InterpSubset.Perm.Read | InterpSubset.Perm.Execute;
        Console.WriteLine($"boxed holes={i:X4}|{d:F2}|{date:yyyy}|{flags:D}");
        object amount = 1.5m, duration = TimeSpan.FromSeconds(65), id = Guid.Empty;
        Console.WriteLine($"boxed aligned=[{amount,6:F2}]|{duration:g}|{id:N}");

        Enum asEnum = (Enum)flags;
        InterpSubset.Perm? optional = (InterpSubset.Perm)flags;
        object colors = InterpSubset.Color.Green | InterpSubset.Color.Blue;
        Console.WriteLine($"enum holes={asEnum:X}|{optional:D}|{colors:G}|{colors:F}");
        try { Console.WriteLine($"invalid enum hole={flags:Q}"); }
        catch (FormatException) { Console.WriteLine("invalid enum hole=FormatException"); }

        var money = new Money(4);
        IFormattable formattable = money;
        Console.WriteLine($"money holes={money}|{money:abc}|{formattable:iface}|{Try(() => money)}");
        Console.WriteLine("money format=" + string.Format("{0}|{0:abc}", money));
        var sku = new Sku(7);
        Console.WriteLine($"overload holes=[{sku,5}]|{sku:D3}|{new Unnamed()}");
    }

    private sealed class HoleFormatter : IFormatProvider, ICustomFormatter
    {
        public object? GetFormat(Type? type) => type == typeof(ICustomFormatter) ? this : null;

        public string Format(string? format, object? value, IFormatProvider? provider) =>
            ReferenceEquals(this, provider) ? format + ":" + value : "wrong provider";
    }

    internal static void __CreateProviderGate()
    {
        CultureInfo.CurrentCulture = new CultureInfo("de-DE");
        Console.WriteLine("create invariant=" + string.Create(CultureInfo.InvariantCulture, $"{1234.5}"));
        Console.WriteLine("create null=" + string.Create(null, $"{1234.5}"));
        var nfi = new NumberFormatInfo { NegativeSign = "~", NumberDecimalSeparator = ":" };
        object boxed = 1.5m;
        Console.WriteLine("create buffer=" + string.Create(nfi, stackalloc char[16], $"{-7}|[{boxed,6:F2}]"));
        Console.WriteLine("create custom=" + string.Create(new HoleFormatter(), $"{42:D4}"));
        // Roslyn also constructs handlers via newobj inside a try block.
        try
        {
            Console.WriteLine("create currency=" + string.Create(new CultureInfo("en-US"), $"{1234.5:C}"));
        }
        finally
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        }
    }

    private enum I8 : sbyte { Signed = sbyte.MinValue }
    private enum U8 : byte { A }
    private enum I16 : short { Short = short.MinValue }
    private enum U16 : ushort { UShort = ushort.MaxValue }
    private enum I32 : int { Int = int.MinValue }
    private enum U32 : uint { UInt = uint.MaxValue }
    private enum I64 : long { Long = long.MinValue }
    private enum U64 : ulong { ULong = ulong.MaxValue }

    // The handler's five NON-GENERIC AppendFormatted overloads: the C# compiler picks
    // one by the hole's static type, and the ReadOnlySpan<char> and object ones are
    // exercised here. This bucket's snapshot is frozen because other sections diverge
    // from real .NET, so these lines were checked against it by compiling standalone.
    private static void NonGenericAppendFormatted()
    {
        ReadOnlySpan<char> span = "spanhole".AsSpan();
        ReadOnlySpan<char> slice = "0123456789".AsSpan(2, 4); // "2345"

        // AppendFormatted(ReadOnlySpan<char>)
        Console.WriteLine($"span=[{span}]");
        Console.WriteLine($"slice=[{slice}]");
        Console.WriteLine($"empty=[{ReadOnlySpan<char>.Empty}]");

        // AppendFormatted(ReadOnlySpan<char>, int alignment, string format). An alignment
        // narrower than the value does not truncate: padding is a minimum, not a width.
        Console.WriteLine($"[{span,12}]");
        Console.WriteLine($"[{span,-12}]");
        Console.WriteLine($"[{span,3}]");
        Console.WriteLine($"[{slice,8}]|[{slice,-8}]");

        // A span hole and a string hole of the same text pad identically — the property
        // that makes sharing one aligned-append correct.
        Console.WriteLine($"[{"spanhole",12}]" == $"[{span,12}]");

        // The hole's static type is object, so the compiler binds the non-generic object
        // overload rather than AppendFormatted<T>.
        object o = "boxedstring";
        object oi = 42;
        object onull = null;
        Console.WriteLine($"obj=[{o}]");
        Console.WriteLine($"obj-int=[{oi}]");
        Console.WriteLine($"obj-null=[{onull}]");
        Console.WriteLine($"obj-align=[{o,15}]|[{o,-15}]");
        // An object hole dispatches the runtime type's ToString override.
        object ov = new Overrider();
        Console.WriteLine($"obj-override=[{ov}]");
    }

    private sealed class Overrider
    {
        public override string ToString() => "overridden!";
    }
}
