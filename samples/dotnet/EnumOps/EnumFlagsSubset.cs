#nullable disable
using System;
using System.Collections.Generic;

namespace EnumFlagsSubset
{
    [Flags]
    internal enum Access
    {
        None = 0,
        Read = 1,
        Write = 2,
        Execute = 4,
    }

    [Flags]
    internal enum Wide : long
    {
        Low = 1,
        High = 1L << 40,
    }

    // Enum.HasFlag is lowered by the emitter rather than dispatching the real body
    // (which reaches GetMethodTable / InternalCall).
    internal static class Program
    {
        // A non-constant flag forces a real Enum.HasFlag call (Roslyn inlines a
        // constant-flag HasFlag itself).
        private static bool Has(Access a, Access flag) => a.HasFlag(flag);

        internal static void __GateEntry()
        {
            Access a = Access.Read | Access.Execute;

            Console.WriteLine(Has(a, Access.Read));    // True
            Console.WriteLine(Has(a, Access.Write));   // False
            Console.WriteLine(Has(a, Access.Execute)); // True
            Console.WriteLine(Has(a, Access.None));    // True (HasFlag(None) is always true)

            // Constant flag (Roslyn may inline this directly).
            Console.WriteLine(a.HasFlag(Access.Read | Access.Execute)); // True
            Console.WriteLine(a.HasFlag(Access.Read | Access.Write));   // False

            Console.WriteLine((int)a); // 5
        }

        private static bool HasWide(Wide value, Wide flag) => value.HasFlag(flag);

        private static bool HasGeneric<T>(T value, T flag) where T : struct, Enum => value.HasFlag(flag);

        private static string HasBoxed(Enum value, Enum flag)
        {
            try
            {
                return value.HasFlag(flag).ToString();
            }
            catch (Exception e)
            {
                return $"{e.GetType().Name}: {e.Message}";
            }
        }

        internal static void RunOperands()
        {
            Console.WriteLine("== enum HasFlag operands ==");
            Console.WriteLine($"wide: {HasWide(Wide.Low, Wide.High)} {HasWide(Wide.High, Wide.High)}");
            Console.WriteLine($"generic: {HasGeneric(Wide.Low, Wide.High)} {HasGeneric(Access.Read, Access.Read)}");
            Console.WriteLine($"boxed: {HasBoxed(Wide.Low, Wide.High)} {HasBoxed(Access.Read, Access.Read)}");
            Access a = Access.Read;
            Console.WriteLine($"receiver read first: {a.HasFlag(a = Access.Write)}");
            Console.WriteLine($"other enum: {HasBoxed(Access.Read, Wide.Low)}");
            Console.WriteLine($"null receiver: {HasBoxed(null, Access.Read)}");
            Console.WriteLine($"null flag: {HasBoxed(Access.Read, null)}");
            Console.WriteLine($"wide hash: {Wide.High.GetHashCode()} {EqualityComparer<Wide>.Default.GetHashCode(Wide.High)}");
            Console.WriteLine("enum HasFlag operands end");
        }
    }
}
