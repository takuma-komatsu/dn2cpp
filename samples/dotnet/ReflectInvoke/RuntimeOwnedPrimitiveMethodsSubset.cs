#nullable enable
using System;
using System.Reflection;

namespace ReflectInvoke;

internal static class RuntimeOwnedPrimitiveMethodsSubset
{
    internal static void Run()
    {
        var compare = typeof(short).GetMethod("CompareTo", new[] { typeof(short) });
        if (compare is null || compare.GetParameters()[0].ParameterType != typeof(short))
            throw new InvalidOperationException("Exact Int16.CompareTo(Int16) was not selected.");
        var compared = compare.Invoke((short)11, new object[] { (short)7 });
        Console.WriteLine("runtime Int16.CompareTo(Int16): " + compared);

        var parse = typeof(byte).GetMethod("Parse", new[] { typeof(string) });
        if (parse is null || parse.Invoke(null, new object[] { "42" }) is not byte parsed)
            throw new InvalidOperationException("Exact Byte.Parse(String) did not return a boxed byte.");
        Console.WriteLine("runtime Byte.Parse(String): " + (int)parsed);

        var toInt64 = typeof(IntPtr).GetMethod("ToInt64", Type.EmptyTypes);
        if (toInt64 is null || toInt64.Invoke(new IntPtr(-17), null) is not long converted)
            throw new InvalidOperationException("IntPtr.ToInt64() did not return a boxed long.");
        Console.WriteLine("runtime IntPtr.ToInt64(): " + converted);

        // The CLR sees the complete Parse overload family and throws. The exact
        // typed row alone must not pose as a unique name-only answer in dn2cpp.
        try
        {
            if (typeof(byte).GetMethod("Parse") is not null)
                throw new InvalidOperationException("A typed Parse row leaked into name-only lookup.");
        }
        catch (AmbiguousMatchException)
        {
        }
        Console.WriteLine("runtime Byte.Parse by name: no unique overload");
    }

    internal static void RunTypeCode()
    {
        int value = 11;
        var direct = value.GetTypeCode();
        var method = typeof(int).GetMethod(nameof(int.GetTypeCode), Type.EmptyTypes);
        if (method?.ReturnType != typeof(TypeCode)
            || method.Invoke(value, null) is not TypeCode reflected || reflected != direct)
            throw new InvalidOperationException("Int32.GetTypeCode() did not return the same boxed TypeCode.");

        Console.WriteLine($"runtime Int32.GetTypeCode(): {(int)direct}/{(int)reflected}");
    }
}
