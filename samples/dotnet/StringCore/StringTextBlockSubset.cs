using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;

// Text on both sides of the runtime's sixteen-unit blocks with another scalar at every
// position: search, replace, split, order and UTF-8 both ways, short destinations
// included. UTF-8 read through a pointer replaces malformed input as Encoding.UTF8 does,
// and a Replace that changes nothing returns its receiver.
namespace StringTextBlockSubset
{
    internal static unsafe class Program
    {
        private static uint s_hash;

        internal static void Run()
        {
            Console.WriteLine("== string text blocks ==");
            foreach (string mark in new[] { ",", "é", "あ", "😀", "\uD800" })
            {
                uint search = 0, text = 0, utf8 = 0;
                for (int n = 1; n <= 40; n++)
                    for (int at = 0; at < n; at++)
                    {
                        string s = new string('a', at) + mark + new string('b', n - at - 1);
                        s_hash = search;
                        Mix(s.IndexOf(mark[0]), s.LastIndexOf(mark[0]), s.IndexOf('b'), s.LastIndexOf('a'));
                        Mix(s.IndexOfAny(new[] { 'b', mark[0] }), s.IndexOf(mark, at / 2, StringComparison.Ordinal));
                        Mix(string.CompareOrdinal(s, s.Replace(mark[0], 'z')), s.EndsWith(s.Substring(at), StringComparison.Ordinal) ? 1 : 0);
                        search = s_hash;
                        s_hash = text;
                        Mix(s.Replace(mark, ""));
                        Mix(s.Replace("ab", "xyz"));
                        foreach (string part in s.Split(mark[0], 'b'))
                            Mix(part);
                        text = s_hash;
                        s_hash = utf8;
                        byte[] bytes = Encoding.UTF8.GetBytes(s);
                        foreach (byte b in bytes)
                            Mix(b);
                        Mix(Encoding.UTF8.GetString(bytes));
                        Mix((int)Utf8.FromUtf16(s, bytes.AsSpan(0, bytes.Length - 1), out int read, out int written), read, written);
                        utf8 = s_hash;
                    }
                Console.WriteLine($"blocks {(int)mark[0]:X4}={search:x8}:{text:x8}:{utf8:x8}");
            }
            foreach (byte[] bytes in new[] { new byte[] { 0xC0, 0x80 }, new byte[] { 0xED, 0xA0, 0x80 }, new byte[] { 0xF4, 0x90, 0x80, 0x80 }, new byte[] { 0xE2, 0x41 } })
                fixed (byte* p = bytes)
                {
                    Console.Write("malformed " + Convert.ToHexString(bytes) + "=");
                    foreach (char c in Marshal.PtrToStringUTF8((IntPtr)p, bytes.Length))
                        Console.Write(((int)c).ToString("X4") + " ");
                    Console.WriteLine();
                }
            string word = new string('w', 20);
            Console.WriteLine("replace identity=" + ReferenceEquals(word.Replace('x', 'y'), word) + ":" + ReferenceEquals(word.Replace('w', 'w'), word)
                + ":" + ReferenceEquals(word.Replace("w", "w"), word) + ":" + ReferenceEquals(word.Replace("wx", ""), word));
            Console.WriteLine("string text blocks end");
        }

        private static void Mix(params ReadOnlySpan<int> values)
        {
            foreach (int value in values)
                s_hash = (s_hash ^ (uint)value) * 16777619;
        }

        private static void Mix(string s)
        {
            Mix(s.Length);
            foreach (char c in s)
                Mix(c);
        }
    }
}
