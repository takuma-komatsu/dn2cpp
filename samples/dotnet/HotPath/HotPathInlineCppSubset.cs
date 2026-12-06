#nullable disable
using System;
using System.Globalization;
using System.Reflection;
using Dn2Cpp.Runtime;

namespace HotPathInlineCppSubset
{
    internal enum Tint : byte
    {
        Red = 1,
        Blue = 200,
    }

    internal struct Pair
    {
        public int Left;
        public long Right;
    }

    // CoreCLR runs the C# bodies and the native build the C++ ones; the default
    // section must print the same either way.
    [InlineCppPreamble("""
        #include <cmath>
        static float inline_cpp_square(float x) { return x * x; }
        """)]
    internal static unsafe class Program
    {
        [InlineCpp("""
            float sum = 0;
            for (int32_t i = 0; i < $count; i++)
                sum += inline_cpp_square(*$values++);
            return std::sqrt(sum);
            """)]
        private static float Norm(float* values, int count)
        {
            float sum = 0;
            for (int i = 0; i < count; i++)
                sum += values[i] * values[i];
            return MathF.Sqrt(sum);
        }

        // Each placeholder has its parameter's C# width and signedness.
        [InlineCpp("""
            return int32_t(sizeof($b) + sizeof($s) * 10 + sizeof($c) * 100 + sizeof($t) * 1000 + sizeof($flag) * 10000)
                + $b + $s + $c + static_cast<int32_t>($t) + ($flag ? 100000 : 0);
            """)]
        private static int Widths(byte b, sbyte s, char c, Tint t, bool flag) =>
            sizeof(byte) + sizeof(sbyte) * 10 + sizeof(char) * 100 + sizeof(Tint) * 1000 + sizeof(bool) * 10000
            + b + s + c + (int)t + (flag ? 100000 : 0);

        [InlineCpp("""
            *$high += $value >> 16;
            *$low = $value & 0xFFFF;
            """)]
        private static void Split(int value, ref int high, out int low)
        {
            high += value >> 16;
            low = value & 0xFFFF;
        }

        [InlineCpp("""
            auto swapped = $pair;
            swapped.f_Left = static_cast<int32_t>($pair.f_Right);
            swapped.f_Right = $pair.f_Left;
            return swapped;
            """)]
        private static Pair Swap(Pair pair) => new Pair { Left = (int)pair.Right, Right = pair.Left };

        [InlineCpp("return $value / 2;")]
        private static nuint Half(nuint value) => value / 2;

        // A body local named like an emitted parameter leaves the placeholder alone.
        [InlineCpp("""
            float a0 = 0.25f;
            return a0 * $sample;
            """)]
        private static float Quarter(float sample) => 0.25f * sample;

        [InlineCpp("return *$value / 2;")]
        private static nuint HalfIn(in nuint value) => value / 2;

        // Pointers and byrefs point to the natural type: int32_t** and bool*.
        [InlineCppPreamble("""
            static int32_t inline_cpp_flag(int32_t value, bool* positive)
            {
                *positive = value > 0;
                return value;
            }
            """)]
        [InlineCpp("return inline_cpp_flag(**$cells, $positive);")]
        private static int FirstCell(int** cells, out bool positive)
        {
            positive = **cells > 0;
            return **cells;
        }

        // C# keeps the combining mark U+0302 in the name and drops the formatting character U+200C.
        [InlineCpp("return $θ̂\u200Cx * 2;")]
        private static float Twice(float θ̂\u200Cx) => θ̂\u200Cx * 2;

        // The C# bodies differ, so only the native witness run prints these.
        [InlineCpp("return 7;")]
        private static int Seven() => 0;

        [InlineCpp("""
            int32_t status = 2;
            return status;
            """)]
        private static bool Truthy() => false;

        // Not beforefieldinit: entering the C++ body runs the initializer first, as a call does.
        private static class Initialized
        {
            static Initialized() => Console.WriteLine("initializer ran");

            [InlineCpp("return 1;")]
            internal static int One() => 1;
        }

        internal static void __GateEntry()
        {
            Console.WriteLine("== inline C++ bodies ==");
            float* values = stackalloc float[3];
            values[0] = 1;
            values[1] = 2;
            values[2] = 2;
            Console.WriteLine("norm " + Norm(values, 3).ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("widths " + Widths(200, -5, 'A', Tint.Blue, true));
            int high = 1;
            Split(0x50007, ref high, out int low);
            Console.WriteLine("split " + high + " " + low);
            Pair swapped = Swap(new Pair { Left = 5, Right = -9 });
            Console.WriteLine("swap " + swapped.Left + " " + swapped.Right);
            Console.WriteLine("half " + (Half(nuint.MaxValue) == nuint.MaxValue / 2));
            Console.WriteLine("initialized " + Initialized.One());
            Console.WriteLine("quarter " + Quarter(8).ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("half in " + (HalfIn(nuint.MaxValue) == nuint.MaxValue / 2));
            int cell = 42;
            int* row = &cell;
            Console.WriteLine("first cell " + FirstCell(&row, out bool positive) + " " + positive);
            Console.WriteLine("twice " + Twice(1.5f).ToString(CultureInfo.InvariantCulture));
            Console.WriteLine("inline C++ bodies end");
        }

        internal static void __GateWitnessEntry()
        {
            Func<int> viaDelegate = Seven;
            delegate*<int> viaPointer = &Seven;
            object viaReflection = typeof(Program).GetMethod(nameof(Seven), BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, null);
            bool truthy = Truthy();
            byte raw = *(byte*)&truthy;
            Console.WriteLine("direct " + Seven());
            Console.WriteLine("delegate " + viaDelegate());
            Console.WriteLine("pointer " + viaPointer());
            Console.WriteLine("reflection " + viaReflection);
            Console.WriteLine("bool byte " + raw);
        }
    }

    // Each rejection case roots one of these through link.xml; nothing else reaches them.
    internal static class Rejected
    {
        [InlineCpp("return 0;")]
        private static int TextLength(string text) => text.Length;

        [InlineCpp("return $missing;")]
        private static int UnknownPlaceholder(int value) => value;

        [HotPath]
        [InlineCpp("return $value;")]
        private static int WithHotPath(int value) => value;
    }
}
