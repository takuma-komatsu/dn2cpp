#nullable disable
using System;
using System.Collections.Generic;
using System.Text;

namespace CharSubset
{
    // System.Char classification/casing (IsDigit/IsLetter/IsWhiteSpace/
    // IsLetterOrDigit/IsUpper/IsLower/ToUpper/ToLower), ASCII/invariant, plus the
    // 1-char ToString. These avoid the BCL globalization closure the real methods
    // pull in.
    internal static class Program
    {
        // Count digits and build an upper-cased copy, exercising char in a loop.
        private static void Analyze(string s)
        {
            int digits = 0;
            var up = new StringBuilder();
            foreach (char c in s)
            {
                if (char.IsDigit(c))
                {
                    digits++;
                }

                up.Append(char.ToUpper(c));
            }
            Console.WriteLine(digits);
            Console.WriteLine(up.ToString());
        }

        internal static void __GateEntry()
        {
            Console.WriteLine(char.IsDigit('5'));        // True
            Console.WriteLine(char.IsLetter('A'));       // True
            Console.WriteLine(char.IsLetterOrDigit('_'));// False
            Console.WriteLine(char.IsWhiteSpace('\t'));  // True
            Console.WriteLine(char.IsUpper('a'));        // False
            Console.WriteLine(char.IsLower('a'));        // True
            Console.WriteLine(char.ToUpper('a'));        // A
            Console.WriteLine(char.ToLower('Z'));        // z
            Console.WriteLine('q'.ToString());           // q

            Analyze("abc123XY");                         // 3 / ABC123XY
        }

        internal static void RunValueMethods()
        {
            Console.WriteLine("== Char value methods ==");
            var comparer = EqualityComparer<char>.Default;
            foreach (char value in new[] { '\0', 'A', '\u8000', '\uD800', '\uFFFF' })
            {
                char other = (char)(value ^ 1);
                object boxed = value;
                Console.WriteLine($"char {(int)value}: equals={value.Equals(value)}/{value.Equals(other)}, hashes="
                    + $"{value.GetHashCode()}/{boxed.GetHashCode()}/{comparer.GetHashCode(value)}/{ConstrainedHash(value)}");
            }

            // Equal code units sit beside different neighbors in the packed array.
            char[] values = { '\u8000', 'A', '\u8000', 'B' };
            Span<char> span = values;
            Console.WriteLine($"packed chars: {values[0].Equals(values[2])}/{span[0].Equals(span[1])}, {span[2].GetHashCode()}");
            char local = '\u8000';
            PrintReference("local ref", ref local);
            PrintReference("packed ref", ref values[2]);
            Console.WriteLine("Char value methods end");
        }

        private static void PrintReference(string name, ref char value)
        {
            const char expected = '\u8000';
            Console.WriteLine($"{name}: {value.Equals(expected)}/{ConstrainedRefEquals(ref value, expected)}, "
                + $"{value.GetHashCode()}/{ConstrainedRefHash(ref value)}");
        }

        private static int ConstrainedHash<T>(T value) where T : struct => value.GetHashCode();

        private static int ConstrainedRefHash<T>(ref T value) where T : struct => value.GetHashCode();

        private static bool ConstrainedRefEquals<T>(ref T value, T other) where T : struct, IEquatable<T> =>
            value.Equals(other);
    }
}
