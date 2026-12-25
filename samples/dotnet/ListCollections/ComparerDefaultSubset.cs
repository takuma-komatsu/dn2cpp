#nullable enable
using System;
using System.Collections.Generic;

namespace ComparerDefaultSubset
{
    // Comparer<T>.Default, whose real getter routes through reflection +
    // CreateInstanceForAnotherGenericParameter; the emitter names T's one comparer
    // object instead. Tested directly and through a generic helper (the real use
    // case: T closed by monomorphization to int/string/double/enum).
    internal static class Program
    {
        private enum Color { Red = 2, Green = 5, Blue = 9 }

        private enum Mask : uint { Low = 1, High = 0x80000000 }

        // The canonical pattern that needs Comparer<T>.Default in generic code.
        private static T MinOf<T>(IList<T> items)
        {
            Comparer<T> cmp = Comparer<T>.Default;
            T best = items[0];
            for (int i = 1; i < items.Count; i++)
                if (cmp.Compare(items[i], best) < 0)
                    best = items[i];
            return best;
        }

        internal static int __GateEntry()
        {
            Comparer<int> ci = Comparer<int>.Default;
            Console.WriteLine(ci.Compare(3, 5));            // -1
            Console.WriteLine(ci.Compare(9, 2));            // 1
            Console.WriteLine(ci.Compare(4, 4));            // 0

            Comparer<string> cs = Comparer<string>.Default;
            Console.WriteLine(cs.Compare("a", "b") < 0);    // True
            Console.WriteLine(cs.Compare("b", "a") > 0);    // True

            Comparer<double> cd = Comparer<double>.Default;
            Console.WriteLine(cd.Compare(2.5, 1.5) > 0);    // True

            Console.WriteLine(MinOf(new List<int> { 5, 3, 8, 1, 9 }));            // 1
            Console.WriteLine(MinOf(new List<string> { "pear", "fig", "apple" })); // apple
            Console.WriteLine(MinOf(new List<long> { 40L, 10L, 30L }));           // 10
            // Print the underlying value (enum-name ToString is a separate gap);
            // the point here is that Comparer<Color>.Default picks the min (Red=2).
            Console.WriteLine((int)MinOf(new List<Color> { Color.Blue, Color.Red, Color.Green })); // 2

            return 0;
        }

        // A body that several T share must still return T's own object and order by T.
        private static string Shared<T>(Comparer<T> direct, T low, T high) =>
            ReferenceEquals(direct, Comparer<T>.Default) + "/" + Comparer<T>.Default.Compare(low, high);

        internal static void ObjectEntry()
        {
            Console.WriteLine("one default comparer per T: " + Shared(Comparer<int>.Default, -1, 1) + " "
                + Shared(Comparer<Color>.Default, Color.Red, Color.Blue) + " "
                + Shared(Comparer<Mask>.Default, Mask.Low, Mask.High) + " "
                + Shared(Comparer<string>.Default, "a", "b") + " "
                + Shared(Comparer<Version>.Default, new Version(1, 0), new Version(2, 0)) + " "
                + Shared(Comparer<int?>.Default, null, 1));
        }
    }
}
