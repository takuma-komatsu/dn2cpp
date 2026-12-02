using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Dn2Cpp.Runtime
{
    // Internal copy of Dn2Cpp.Runtime.HotPathAttribute (matched by full name only).
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
    internal sealed class HotPathAttribute : Attribute
    {
        public bool SkipBoundsChecks { get; set; }
        public bool NoAlloc { get; set; }
    }
}

namespace HotPathNoAllocVirtBad
{
    using Dn2Cpp.Runtime;

    internal abstract class Shape
    {
        public abstract int Sides();
    }

    internal sealed class Triangle : Shape
    {
        public override int Sides() => 3;
    }

    internal sealed class Square : Shape
    {
        public override int Sides() => 4;
    }

    internal sealed class Key : IEquatable<Key>
    {
        internal static object? Retained;

        public bool Equals(Key? other)
        {
            Retained = new object();
            return other is not null;
        }
    }

    internal sealed class AllocatingAssembly : Assembly
    {
        public override bool Equals(object? other)
        {
            Key.Retained = new object();
            return ReferenceEquals(this, other);
        }

        public override int GetHashCode() => 0;
    }

    /// <summary>A [HotPath(NoAlloc = true)] method that dispatches dynamically:
    /// <c>s.Sides()</c> is a virtual (here abstract) call resolved through the
    /// receiver's vtable, whose target is not statically provable. Transpiling
    /// this must FAIL (error: / exit 2), naming the method and the dispatch. The
    /// receiver's runtime type is chosen at run time so no devirtualization is
    /// possible. The program is never built to native.</summary>
    internal static class Program
    {
        [HotPath(NoAlloc = true)]
        private static int CountSides(Shape s)
        {
            return s.Sides();
        }

        [HotPath(NoAlloc = true)]
        private static bool EqualTyped(Key left, Key right) =>
            EqualityComparer<Key>.Default.Equals(left, right);

        [HotPath(NoAlloc = true)]
        private static bool EqualErased(Key left, Key right) =>
            ((System.Collections.IEqualityComparer)EqualityComparer<Key>.Default).Equals(left, right);

        [HotPath(NoAlloc = true)]
        private static int SearchFirst(Array values, object value) => Array.IndexOf(values, value);

        [HotPath(NoAlloc = true)]
        private static int SearchLast(Array values, object value) => Array.LastIndexOf(values, value);

        [HotPath(NoAlloc = true)]
        private static bool EqualAssemblies(Assembly left, Assembly right) => left == right;

        [HotPath(NoAlloc = true)]
        private static void RunInitializer(RuntimeTypeHandle type) => RuntimeHelpers.RunClassConstructor(type);

        private static void Main(string[] args)
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            Shape s = args.Length > 100 ? new Square() : new Triangle();
            Console.WriteLine(CountSides(s));
            Console.WriteLine(EqualTyped(new Key(), new Key()));
            Console.WriteLine(EqualErased(new Key(), new Key()));
            Console.WriteLine(SearchFirst(new object[] { new Key() }, new Key()));
            Console.WriteLine(SearchLast(new object[] { new Key() }, new Key()));
            var assembly = (AllocatingAssembly)RuntimeHelpers.GetUninitializedObject(typeof(AllocatingAssembly));
            Console.WriteLine(EqualAssemblies(assembly, typeof(Program).Assembly));
            RunInitializer(typeof(Key).TypeHandle);
        }
    }
}
