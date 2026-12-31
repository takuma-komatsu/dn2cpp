#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace ListEnumSubset
{
    // a generic method enumerating a List<T> through the IEnumerable<T>
    // interface (foreach). This boxes List<T>.Enumerator (a struct) as
    // IEnumerator<T> and dispatches MoveNext/Current/Dispose through the
    // interface — previously unsupported (the value type had no interface
    // dispatch table, and the slot would have called the impl with the box
    // header instead of the unboxed payload). The empty-list fast path returns
    // the static SZGenericArrayEnumerator<T>.Empty, a type reached only through
    // a static field load. Together these were the "List<T> enumeration"
    // segfault gap that gates Concat/Join over List<T> and LINQ.
    internal static class Program
    {
        // Enumerate via the interface, not the concrete struct enumerator.
        private static int SumVia<T>(IEnumerable<T> items, Func<T, int> sel)
        {
            int sum = 0;
            int n = 0;
            foreach (T x in items)
            {
                sum += sel(x);
                n++;
            }
            return sum * 100 + n;
        }

        internal static int __GateEntry()
        {
            List<int> xs = new List<int>();
            xs.Add(1);
            xs.Add(2);
            xs.Add(3);
            xs.Add(4);
            Console.WriteLine(SumVia<int>(xs, v => v));         // 10*100+4 = 1004

            List<int> empty = new List<int>();
            Console.WriteLine(SumVia<int>(empty, v => v));      // 0 (Empty enumerator path)

            List<string> ws = new List<string>();
            ws.Add("ab");
            ws.Add("cde");
            ws.Add("f");
            Console.WriteLine(SumVia<string>(ws, s => s.Length)); // 6*100+3 = 603

            return 0;
        }

        private enum Level : ushort { Low = 3, High = 9 }
        private struct Unboxed
        {
            public int Value;
            public override string ToString() => "value " + Value;
        }
        private struct Stored
        {
            public int Value;
            public override bool Equals(object? other) => other is Stored stored && stored.Value == Value;
            public override int GetHashCode() => Value;
        }
        private sealed class ElementAttribute(Type type) : Attribute { public readonly Type Type = type; }
        [Element(typeof(Range))]
        private sealed class Row { public Stored Cell; public KeyValuePair<int, GCHandle> Pair; }

        // Nothing in this program names an array of the enum's underlying type or of the structs.
        // Only fields have the types of Row, and only an attribute names Range.
        internal static void RunRuntimeArrays()
        {
            string seen = "";
            foreach (object value in Enum.GetValuesAsUnderlyingType(typeof(Level)))
                seen += value + "/";
            IList values = typeof(Level).GetEnumValuesAsUnderlyingType();
            Console.WriteLine("underlying values=" + seen + values.Count + "/" + values[1] + "/" + values.GetType().Name);
            Console.WriteLine("factory search=" + SearchNew(typeof(Unboxed)));
            var fields = new Row().GetType().GetFields();
            Console.WriteLine("factory elements=" + ReadNew(typeof(Unboxed))
                + " " + ReadNew(fields[0].FieldType) + " " + ReadNew(fields[1].FieldType)
                + " " + ReadNew(((ElementAttribute)Attribute.GetCustomAttribute(typeof(Row), typeof(ElementAttribute))!).Type));
        }

        private static int SearchNew(Type element)
        {
            IList made = Array.CreateInstance(element, 1);
            return made.IndexOf(made[0]);
        }

        private static string ReadNew(Type element)
        {
            Array made = Array.CreateInstance(element, 2);
            object first = ((IList)made)[0]!, second = made.GetValue(1)!;
            return first + "/" + first.Equals(second) + "/" + (first.GetHashCode() == second.GetHashCode());
        }
    }
}
