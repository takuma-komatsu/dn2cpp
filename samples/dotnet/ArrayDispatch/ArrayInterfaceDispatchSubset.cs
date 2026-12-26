#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;

// an array carries a real IEnumerable<T> interface-dispatch map, so a *runtime*
// cast (IEnumerable<T>)obj — where the static type is object/Array and the boundary
// wrap can't see the T[] — resolves on the array itself: the cast succeeds and foreach /
// GetEnumerator dispatch through the array's GetEnumerator (which wraps it into the
// SZArrayEnumerable<T> enumerator). Exact element type only here; covariance is.

namespace ArrayInterfaceDispatchSubset
{
    static class Program
    {
        // The array arrives typed as object, so the cast is a real castclass IEnumerable<T>
        // (not a statically-wrapped boundary) — this is the path the array's own map serves.
        static int SumViaRuntimeCast(object boxedIntArray)
        {
            IEnumerable<int> e = (IEnumerable<int>)boxedIntArray;
            int s = 0;
            foreach (int x in e)
                s += x;
            return s;
        }

        static string JoinViaRuntimeCast(object boxedStringArray)
        {
            IEnumerable<string> e = (IEnumerable<string>)boxedStringArray;
            string r = "";
            foreach (string w in e)
                r += (r.Length == 0 ? "" : ",") + w;
            return r;
        }internal static int Run()
        {
            object ints = new int[] { 3, 4, 5, 6 };
            object strs = new string[] { "a", "b", "c" };

            Console.WriteLine("sum=" + SumViaRuntimeCast(ints));      // 18
            Console.WriteLine("join=" + JoinViaRuntimeCast(strs));    // a,b,c

            // `is IEnumerable<T>` on a boxed array (runtime type test through the map).
            Console.WriteLine("intIsEnum=" + (ints is IEnumerable<int>) +
                " strIsEnum=" + (strs is IEnumerable<string>) +
                " intIsStrEnum=" + (ints is IEnumerable<string>));

            // A second, independent foreach over the same array enumerates from the start
            // (each GetEnumerator hands back a fresh cursor — array semantics).
            int again = 0;
            foreach (int x in (IEnumerable<int>)ints)
                again += x;
            Console.WriteLine("again=" + again);                     // 18
            return 0;
        }

        sealed class HashTrace : IEqualityComparer
        {
            public string Seen = "";
            public new bool Equals(object x, object y) => object.Equals(x, y);

            public int GetHashCode(object obj)
            {
                int value = (int)obj;
                Seen += value;
                return value;
            }
        }

#if !STRING_VARIANCE_ONLY
        sealed class TextComparer : IEqualityComparer
        {
            public new bool Equals(object x, object y) => x?.ToString() == y?.ToString();
            public int GetHashCode(object obj) => 0;
        }

        internal static void RunStructural()
        {
            int[] a = { 1, 2 };
            int[] equal = { 1, 2 };
            int[] greater = { 1, 3 };
            IStructuralEquatable eq = a;
            var comparer = EqualityComparer<object>.Default;
            Console.WriteLine("sz structural=" + eq.Equals(equal, comparer)
                + "/" + ((IStructuralComparable)a).CompareTo(greater, Comparer<object>.Default)
                + "/" + StructuralComparisons.StructuralEqualityComparer.Equals(a, equal)
                + "/" + StructuralComparisons.StructuralComparer.Compare(a, greater));

            // HashCode is seeded per process. Compare equal inputs and trace the suffix it visits.
            var trace = new HashTrace();
            IStructuralEquatable digits = new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 };
            digits.GetHashCode(trace);
            Console.WriteLine("sz hash=" + (eq.GetHashCode(comparer) == ((IStructuralEquatable)equal).GetHashCode(comparer))
                + "/" + trace.Seen);

            Array left = Array.CreateInstance(typeof(Guid), 1);
            Array right = Array.CreateInstance(typeof(Guid), 1);
            IStructuralEquatable created = left;
            Console.WriteLine("sz factory=" + created.Equals(right, comparer)
                + "/" + (created.GetHashCode(comparer) == ((IStructuralEquatable)right).GetHashCode(comparer))
                + "/" + ((IStructuralComparable)left).CompareTo(right, Comparer<object>.Default));

            // A direct Guid.ToString() call would retain the override independently.
            string[] text = { "00000000-0000-0000-0000-000000000000" };
            Console.WriteLine("sz factory text=" + created.Equals(text, new TextComparer()));

            int[] emptySz = Array.Empty<int>();
            Array emptyNonSz = Array.CreateInstance(typeof(int), new[] { 0 }, new[] { 7 });
            var structural = StructuralComparisons.StructuralEqualityComparer;
            Console.WriteLine("sz/non-sz empty=" + structural.Equals(emptySz, emptyNonSz)
                + "/" + (structural.GetHashCode(emptySz) == structural.GetHashCode(emptyNonSz)));
        }
#else
        // Only the array's structural operations box the element.
        struct StructuralElement : IComparable
        {
            public static int EqualsCalls, HashCalls, CompareCalls;

            public override bool Equals(object obj)
            {
                EqualsCalls++;
                return obj is StructuralElement;
            }

            public override int GetHashCode()
            {
                HashCalls++;
                return 17;
            }

            public int CompareTo(object other)
            {
                CompareCalls++;
                return 0;
            }
        }

        internal static void RunStructuralElement()
        {
            var a = new StructuralElement[1];
            var b = new StructuralElement[1];
            IStructuralEquatable eq = a;
            bool equal = eq.Equals(b, EqualityComparer<object>.Default);
            eq.GetHashCode(EqualityComparer<object>.Default);
            int order = ((IStructuralComparable)a).CompareTo(b, Comparer<object>.Default);
            Console.WriteLine("sz struct=" + equal + "/" + order + " calls=" + StructuralElement.EqualsCalls
                + "/" + StructuralElement.HashCalls + "/" + StructuralElement.CompareCalls);
        }
#endif
    }
}
