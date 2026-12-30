using System;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// SUBJECT: Activator.CreateInstance<T>(). The generic factory's real body
// reflects, so it is lowered inline to `new T()`: a reference type allocates and
// runs its parameterless ctor, a value type is the zero value plus an explicit
// struct ctor if it has one. Reachability cuts the real body and reaches T's ctor
// and allocated type instead. The `new T()` / new() constraint idiom is the same
// subject — Roslyn lowers it to this call.
namespace ActivatorSubset
{
    // Reference type with the implicit parameterless ctor (field initializer only).
    class Widget { public int X = 42; public override string ToString() => $"Widget(X={X})"; }

    // Reference type with an explicit parameterless ctor.
    class Counter { public int N; public Counter() { N = 7; } public override string ToString() => $"Counter(N={N})"; }

    // Value type — default-initialized.
    struct Point { public int X, Y; public override string ToString() => $"Point({X},{Y})"; }

    // Value type with an explicit parameterless ctor (C# 10+).
    struct WithCtor { public int V; public WithCtor() { V = 99; } public override string ToString() => $"WithCtor(V={V})"; }

    // An object-pool policy's shape: `new T()` where T's ctor is named from nowhere
    // else. For an intrinsic-mapped T the lowering must route to the intrinsic
    // construction, not name a ctor symbol an intrinsic type never transpiles.
    sealed class Policy<T> where T : class, new()
    {
        public T Create() => new T();
    }

    static class Program
    {
        // `new T()` under a new() constraint — Roslyn lowers it to Activator.CreateInstance<T>().
        static T Make<T>() where T : new() => new T();

        internal static void Run()
        {
            // Direct generic Activator.CreateInstance<T>().
            Console.WriteLine("== CreateInstance<T> ==");
            Console.WriteLine(Activator.CreateInstance<Widget>());   // Widget(X=42)
            Console.WriteLine(Activator.CreateInstance<Counter>());  // Counter(N=7)
            Console.WriteLine(Activator.CreateInstance<Point>());    // Point(0,0)
            Console.WriteLine(Activator.CreateInstance<int>());      // 0
            Console.WriteLine(Activator.CreateInstance<WithCtor>()); // WithCtor(V=99)

            // The `new T()` / new() constraint idiom.
            Console.WriteLine("== new T() (new() constraint) ==");
            Console.WriteLine(Make<Widget>());   // Widget(X=42)
            Console.WriteLine(Make<Counter>());  // Counter(N=7)
            Console.WriteLine(Make<Point>());    // Point(0,0)
            Console.WriteLine(Make<WithCtor>()); // WithCtor(V=99)

            // Intrinsic-mapped REFERENCE type T: its ctor is emitted inline, never
            // transpiled, so `new T()` must lower to the intrinsic construction.
            // Reached three ways — direct, the new() idiom, and through a policy.
            Console.WriteLine("== intrinsic reference T ==");
            StringBuilder sb = Activator.CreateInstance<StringBuilder>();
            sb.Append("act");
            Console.WriteLine(sb.ToString());                              // act
            Console.WriteLine(Make<StringBuilder>().Append("mk").ToString());   // mk
            StringBuilder ps = new Policy<StringBuilder>().Create();
            ps.Append("pool");
            Console.WriteLine(ps.ToString());                             // pool
            Console.WriteLine(ps.GetType().Name);                         // StringBuilder

            // Intrinsic-mapped VALUE type T (decimal) — the zero value, never a
            // ctor-symbol call.
            Console.WriteLine("== intrinsic value T ==");
            Console.WriteLine(Activator.CreateInstance<decimal>());       // 0
            Console.WriteLine(Make<decimal>());                           // 0
        }

        internal static void RunObjectConstruction()
        {
            object first = Make<object>();
            object second = Make<object>();
            Console.WriteLine($"new T() type={first?.GetType().FullName ?? "<null>"} same={ReferenceEquals(first, second)}");
        }

        // The runtime makes the objects of these classes, so their constructors have no body.
        internal static void RunRuntimeOwnedConstruction()
        {
            Exception made = Make<Exception>();
            Console.WriteLine($"new T() exception={made.GetType().Name}/{made.Message}/{made.InnerException is null}");
            AggregateException aggregate = Activator.CreateInstance<AggregateException>();
            Console.WriteLine($"new T() aggregate={aggregate.InnerExceptions.Count}/{aggregate.Message}");
            CancellationTokenSource source = Make<CancellationTokenSource>();
            source.Cancel();
            Console.WriteLine($"new T() source={source.IsCancellationRequested}/{Make<Lock>().TryEnter()}"
                + $"/{Make<NumberFormatInfo>().NumberDecimalSeparator}");
            Console.WriteLine($"new T() pooled={new Policy<Exception>().Create().GetType().Name}"
                + $"/{new Policy<TaskCompletionSource>().Create().Task.Status}");
        }

        internal static void RunObjectConstructor()
        {
            ConstructorInfo constructor = typeof(object).GetConstructor(Type.EmptyTypes)!;
            Console.WriteLine($"object constructor {constructor} makes {constructor.Invoke(null)}"
                + $" of {typeof(object).GetConstructors().Length}");
        }

        private static int s_initializerRuns;

        private class Initialized
        {
            static Initialized() => s_initializerRuns++;
            public Initialized() { }
        }

        private sealed class InheritsInitializer : Initialized { }

        private sealed class Initialized<T>
        {
            static Initialized() => s_initializerRuns += 10;
        }

        private sealed class LookupOnlyInitializer
        {
            static LookupOnlyInitializer() => s_initializerRuns = -1;
        }

        private interface IInitialized
        {
            static IInitialized() { }
        }

        private static int CountInitializers(MemberInfo[] members)
        {
            int count = 0;
            foreach (MemberInfo member in members)
                if (member is ConstructorInfo && member.Name == ".cctor")
                    count++;
            return count;
        }

        internal static void RunTypeInitializers()
        {
            Console.WriteLine("== declared static constructors ==");
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type[] owners = { typeof(Initialized), typeof(Initialized<>), typeof(Initialized<int>), typeof(InheritsInitializer) };
            string[] labels = { "ordinary", "open", "closed", "derived" };
            string[] calls = { "allocating", "target", "repeat" };
            for (int i = 0; i < owners.Length; i++)
            {
                Type owner = owners[i];
                string label = labels[i];
                ConstructorInfo? initializer = owner.TypeInitializer;
                ConstructorInfo? single = owner.GetConstructor(flags, null, Type.EmptyTypes, null);
                Console.WriteLine($"{label} initializer={initializer?.Name ?? "-"}/{single?.Name ?? "-"} rows="
                    + $"{CountInitializers(owner.GetConstructors(flags))}/{CountInitializers(owner.GetMember(".cctor", flags))}"
                    + $"/{CountInitializers(owner.GetMembers(flags))}");
                if (initializer is null)
                    continue;
                Console.WriteLine($"{label} flags={initializer.MemberType}/{initializer.IsConstructor}/{initializer.IsStatic}/{initializer.IsPrivate}");
                for (int call = 0; call < calls.Length; call++)
                {
                    string outcome;
                    try
                    {
                        object? result = call == 0 ? initializer.Invoke(null) : initializer.Invoke(null, null);
                        outcome = result is null ? "null" : "instance";
                    }
                    catch (MemberAccessException e)
                    {
                        outcome = e.GetType().Name;
                    }
                    Console.WriteLine($"{label} {calls[call]}={outcome}/{s_initializerRuns}");
                }
            }
            Console.WriteLine($"metadata-only initializer={typeof(LookupOnlyInitializer).TypeInitializer?.Name}/{s_initializerRuns}");
            // Keep the public instance constructor independently of the static-only selection.
            _ = new Initialized();
            Console.WriteLine("static initializer activation=" + (Activator.CreateInstance(typeof(Initialized), flags,
                null, null, null) is Initialized));
            try { typeof(IInitialized).TypeInitializer!.Invoke(null); }
            catch (MemberAccessException e) { Console.WriteLine("interface allocating=" + e.GetType().Name + "/" + e.Message); }
        }

        private sealed class OptionalArguments
        {
            private readonly string value;
            static OptionalArguments() { }
            public OptionalArguments(int first = 17, int last = 19) => value = first + "/" + last;
            public override string ToString() => value;
        }

        private sealed class ArrayArguments
        {
            public readonly int[] Values;
            public ArrayArguments(params int[] values) => Values = values;
            public override string ToString() => Values.Length + ":" + string.Join(",", Values);
        }

        private sealed class NamedArrayArguments
        {
            private readonly string value;
            public NamedArrayArguments(params string[] words) => value = string.Join("/", words);
            public override string ToString() => value;
        }

        private sealed class VarargConstructor
        {
            public VarargConstructor(__arglist) { }
        }

        private static void ShowActivation(string label, Func<object> create)
        {
            try { Console.WriteLine(label + "=" + create()); }
            catch (Exception e) { Console.WriteLine(label + "=" + e.GetType().Name); }
        }

        internal static void RunConstructorArguments()
        {
            Console.WriteLine("== constructor argument binding ==");
            const BindingFlags create = BindingFlags.CreateInstance | BindingFlags.Instance | BindingFlags.Public;
            const BindingFlags optional = create | BindingFlags.OptionalParamBinding;
            ShowActivation("optional with initializer", () => Activator.CreateInstance(typeof(OptionalArguments),
                optional | BindingFlags.Static | BindingFlags.NonPublic, null, Array.Empty<object>(), null));
            ShowActivation("optional without flag", () => Activator.CreateInstance(typeof(OptionalArguments),
                create, null, Array.Empty<object>(), null));
            ShowActivation("InvokeMember optional", () => typeof(OptionalArguments).InvokeMember(null,
                optional, null, null, new object[] { 5 }));
            ShowActivation("empty params", () => Activator.CreateInstance(typeof(ArrayArguments), Array.Empty<object>()));
            ShowActivation("params without CreateInstance", () => Activator.CreateInstance(typeof(ArrayArguments),
                BindingFlags.Public | BindingFlags.Instance, null, Array.Empty<object>(), null));
            ShowActivation("expanded params", () => Activator.CreateInstance(typeof(ArrayArguments),
                new object[] { 4, 6 }, Array.Empty<object>()));
            int[] packed = { 2, 3, 4 };
            ShowActivation("prepacked params identity", () => ReferenceEquals(packed,
                ((ArrayArguments)Activator.CreateInstance(typeof(ArrayArguments), new object[] { packed })).Values));
            ShowActivation("assembly params", () => typeof(Program).Assembly.CreateInstance(
                "ActivatorSubset.Program+NamedArrayArguments", false, create, null, new object[] { "left", "right" }, null, null));
            ShowActivation("zero-formal vararg", () => Activator.CreateInstance(typeof(VarargConstructor), new object[] { 1 }));
            ShowActivation("generic vararg", () => Activator.CreateInstance<VarargConstructor>());
        }
    }
}
