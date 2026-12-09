using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Public string views over raw UTF-16: MemoryMarshal's null-terminated span
// (including a null pointer), the pinnable reference read as bytes, and the
// Marshal Uni allocation round trips with their zero-and-free releases.
namespace StringNullTerminatedSubset
{
    internal static unsafe class Program
    {
        internal static void Run()
        {
            Console.WriteLine("== null-terminated string views ==");
            string value = "A\0あ😀";
            fixed (char* p = value)
                Console.WriteLine("utf16=" + value.Length + ":" + MemoryMarshal.CreateReadOnlySpanFromNullTerminated(p).Length);
            Console.WriteLine("null span=" + MemoryMarshal.CreateReadOnlySpanFromNullTerminated((char*)null).Length);
            ref char first = ref Unsafe.AsRef(in value.GetPinnableReference());
            Console.WriteLine("byte view=" + Unsafe.As<char, byte>(ref first));
            IntPtr co = Marshal.StringToCoTaskMemUni("coあ");
            Console.WriteLine("co=" + Marshal.PtrToStringUni(co));
            Marshal.ZeroFreeCoTaskMemUnicode(co);
            IntPtr global = Marshal.StringToHGlobalUni("globalあ");
            Console.WriteLine("global=" + Marshal.PtrToStringUni(global));
            Marshal.ZeroFreeGlobalAllocUnicode(global);
            Marshal.ZeroFreeCoTaskMemUnicode(IntPtr.Zero);
            Marshal.ZeroFreeGlobalAllocUnicode(IntPtr.Zero);
            RunLongLiteral();
            Console.WriteLine("null-terminated string views end");
        }

        private static void RunLongLiteral()
        {
            const string s16 = "0123456789ABCDEF";
            const string s64 = s16 + s16 + s16 + s16;
            const string s256 = s64 + s64 + s64 + s64;
            const string s1024 = s256 + s256 + s256 + s256;
            const string s4096 = s1024 + s1024 + s1024 + s1024;
            const string s16384 = s4096 + s4096 + s4096 + s4096;
            const string s65536 = s16384 + s16384 + s16384 + s16384;
            string value = s65536 + "\0\uD800x\uDC00!";
            fixed (char* p = value)
                Console.WriteLine("long literal=" + value.Length + ":" + (int)p[0] + ":" + (int)p[65535]
                    + ":" + (int)p[65536] + ":" + (int)p[65537] + ":" + (int)p[65538]
                    + ":" + (int)p[65539] + ":" + (int)p[65540] + ":" + (int)p[value.Length]
                    + ":" + ReferenceEquals(string.IsInterned(value), value));
        }
    }
}
