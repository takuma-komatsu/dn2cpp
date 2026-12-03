#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;

namespace OrdinalCultureComparerSubset
{
    internal static class Program
    {
        private static void InsertionSort(string[] a, IComparer<string> c)
        {
            for (int i = 1; i < a.Length; i++)
            {
                string key = a[i];
                int j = i - 1;
                while (j >= 0 && c.Compare(a[j], key) > 0)
                {
                    a[j + 1] = a[j];
                    j--;
                }
                a[j + 1] = key;
            }
        }

        internal static void Run()
        {
            IComparer<string> cmp = StringComparer.CurrentCulture;

            string[] words = { "banana", "apple", "cherry", "date", "blueberry", "avocado" };
            InsertionSort(words, cmp);
            foreach (string w in words)
                Console.WriteLine(w);
            Console.WriteLine("--");

            // Sign of the comparer on representative pairs (ordinal == culture here).
            Console.WriteLine(cmp.Compare("apple", "banana") < 0);   // True
            Console.WriteLine(cmp.Compare("banana", "apple") > 0);   // True
            Console.WriteLine(cmp.Compare("apple", "apple") == 0);   // True
            Console.WriteLine(cmp.Compare("apple", "avocado") < 0);  // True
            Console.WriteLine(cmp.Compare("ab", "abc") < 0);         // True (prefix shorter first)
        }

        internal static void RunDispatch(string right, string value)
        {
            CheckDispatch("invariant", StringComparer.InvariantCulture, right, value);
            CheckDispatch("current", StringComparer.CurrentCulture, right, value);
        }

        private static void CheckDispatch(string name, StringComparer comparer, string right, string value)
        {
            IComparer<string> order = comparer;
            IEqualityComparer<string> equality = comparer;
            IComparer objectOrder = comparer;
            IEqualityComparer objectEquality = comparer;

            Console.WriteLine($"{name} compare {Math.Sign(comparer.Compare("a", right))} " +
                $"{Math.Sign(order.Compare("a", right))} {Math.Sign(objectOrder.Compare("a", right))}");
            Console.WriteLine($"{name} equals {comparer.Equals("a", value)} " +
                $"{equality.Equals("a", value)} {objectEquality.Equals("a", value)}");
            int hash = comparer.GetHashCode(value);
            Console.WriteLine($"{name} hash {hash == equality.GetHashCode(value)} {hash == objectEquality.GetHashCode(value)}");
        }
    }
}
