#nullable enable
using System;
using System.Reflection;

namespace ReflectInvoke;

internal static class ExactParameterIdentitySubset
{
    private static class Overloads
    {
        public static string M(WeakReference _) => "weak";
        public static string M(object _) => "object";
    }

    internal static void Run()
    {
        var method = typeof(Overloads).GetMethod(nameof(Overloads.M), new[] { typeof(object) })!;
        Console.WriteLine("exact ordinary overload: " + method.Invoke(null, new object[] { "x" }));
        var gc = typeof(GC).GetMethod(nameof(GC.GetGeneration), BindingFlags.Public | BindingFlags.Static,
            null, new[] { typeof(object) }, null)!;
        Console.WriteLine("exact GC parameter: " + gc.GetParameters()[0].ParameterType.Name);
    }
}
