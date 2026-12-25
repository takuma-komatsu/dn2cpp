#nullable enable
using System;

namespace ReflectInvoke;

// Closed nowhere in source and not nested, so one runtime-template body answers for value
// and reference arguments alike.
internal class RuntimeArgumentPredicate<T>
{
    public static bool IsValue() => typeof(T).IsValueType;
}

internal static class RuntimeArgumentPredicateSubset
{
    internal static void Run()
        => Console.WriteLine("value-type predicate of a runtime argument: int="
            + typeof(RuntimeArgumentPredicate<>).MakeGenericType(typeof(int)).GetMethod("IsValue")!.Invoke(null, null) + " string="
            + typeof(RuntimeArgumentPredicate<>).MakeGenericType(typeof(string)).GetMethod("IsValue")!.Invoke(null, null));
}
