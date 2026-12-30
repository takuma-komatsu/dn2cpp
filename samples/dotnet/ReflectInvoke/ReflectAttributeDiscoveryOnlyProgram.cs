using System;
using System.Globalization;
using System.Reflection;

// SUBJECT: a reflected abstract slot can first name a closed generic class after
// the attribute walk, without reaching another body or allocating another owner.
// Its attributes still need their constructors. No reflected activation
// independently admits the constructors of application types here.
namespace ReflectAttributeDiscoveryOnly;

[AttributeUsage(AttributeTargets.Class)]
sealed class StampAttribute : Attribute
{
    public StampAttribute(int value) => Value = value;

    public int Value { get; }
}

[Stamp(17)]
sealed class ReturnRow<T>
{
}

abstract class AbstractRows
{
    public abstract ReturnRow<int> IntReturn();
    public abstract void Read(out int value);
}

static class Program
{
    // Only the data read knows the owner. No reader names the marker type.
    private static void ReadInstances(ParameterInfo parameter)
    {
        foreach (var row in parameter.GetCustomAttributes(typeof(Attribute), false))
            Console.WriteLine("attribute filter=" + row.GetType().Name);
        foreach (var row in parameter.GetCustomAttributes(typeof(object), false))
            Console.WriteLine("object filter=" + row.GetType().Name);
    }

    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        Console.WriteLine("reflection discovery baseline=23");
        if (args.Length > 0 && args[0] == "before-attribute-discovery")
            return;

        Console.WriteLine("== reflection route final-pass attributes ==");
        if (args.Length > 0)
            typeof(AbstractRows).GetMethod(nameof(AbstractRows.IntReturn))!
                .CreateDelegate(typeof(Func<object>));
        Type returned = typeof(AbstractRows).GetMethod(nameof(AbstractRows.IntReturn))!.ReturnType;
        object[] rows = returned.GetCustomAttributes(typeof(StampAttribute), false);
        Console.WriteLine("discovery return rows=" + rows.Length);
        if (rows.Length != 0)
            Console.WriteLine("discovery return value=" + ((StampAttribute)rows[0]).Value);
        Console.WriteLine("reflection route final-pass attributes end");

        var parameter = typeof(AbstractRows).GetMethod(nameof(AbstractRows.Read))!.GetParameters()[0];
        foreach (var row in parameter.GetCustomAttributesData())
            Console.WriteLine("parameter data=" + row.AttributeType.Name);
        ReadInstances(parameter);
    }
}
