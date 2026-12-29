#nullable enable
using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;

namespace ReflectInvoke;

internal static class RuntimeOwnedPropertiesSubset
{
    internal static void Run()
    {
        var year = typeof(DateTime).GetProperty("Year")!;
        bool listed = false;
        foreach (var property in typeof(DateTime).GetProperties())
            listed |= ReferenceEquals(property, year);
        Console.WriteLine($"runtime DateTime.Year: {year.GetValue(new DateTime(2024, 5, 6))}/{listed}");

        var result = typeof(Task<int>).GetProperty("Result")!;
        Console.WriteLine($"runtime Task<int>.Result: {result.GetValue(Task.FromResult(6))}/{result.DeclaringType == typeof(Task<int>)}");

        var text = new StringBuilder("abc");
        var length = typeof(StringBuilder).GetProperty("Length")!;
        var setter = typeof(StringBuilder).GetMethod("set_Length", new[] { typeof(int) });
        Console.WriteLine($"runtime StringBuilder.Length: {length.GetValue(text)}/{length.CanWrite}/{ReferenceEquals(length.GetSetMethod(), setter)}");
        length.SetValue(text, 1);
        Console.WriteLine($"runtime StringBuilder.Length after SetValue: {text}");
    }

    [SpecialName]
    public static int Marked => 1;

    internal static void RunAttributes()
    {
        PropertyInfo marked = typeof(RuntimeOwnedPropertiesSubset).GetProperty(nameof(Marked))!;
        Console.WriteLine($"property attributes: {marked.Attributes}/{marked.IsSpecialName}");
    }
}
