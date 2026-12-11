using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(PreserveControlLib.EmbeddedDescriptorTarget))]

namespace PreserveControl;

internal static class Program
{
    private static readonly Type StrippedCtorType = typeof(PreserveControlLib.BodilessExternStrippedCtor);

    [DynamicDependency("DependencyOnlyMethod()", "PreserveControlLib.DependencyOnly", "PreserveControlLib")]
    [DynamicDependency("DependencyGeneric`1")]
    [DynamicDependency("MissingDependencyAssembly()", "Missing.DependencyType", "MissingDependencyAssembly")]
    [DynamicDependency("MissingDependencyType()", "Missing.DependencyType", "PreserveControlLib")]
    [DynamicDependency("MissingDependencyMember()")]
    [DynamicDependency((string)null)]
    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        if (args.Length == 1)
        {
            ProbeEmbeddedDescriptor(typeof(global::EmbeddedDescriptorTarget).GetMethod(args[0]));
            var lookup = typeof(PreserveControlLib.EmbeddedDescriptorTarget).GetMethod("DescriptorOnly");
            Console.WriteLine("embedded-lookup=" + lookup?.Name);
            Console.WriteLine("embedded-indexers=" + typeof(PreserveControlLib.DescriptorIndexers).GetProperties().Length);
            return;
        }
        Console.WriteLine(PreserveControlLib.Live.Value());
        Console.WriteLine(typeof(PreserveControlLib.Outer.Nested<int>).Name);
        Console.WriteLine(typeof(PreserveControlLib.ConditionalUsed).Name);
        PreservedReflection();
        ReferencedAssemblyReflection();
        LateBoundConstruction();
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_PRESERVED_BOXES") == "1")
            return;
        Console.WriteLine("== preserved reflection boxes ==");
        PreservedValueBoxes();
        PreservedWrittenBack();
        Console.WriteLine("preserved reflection boxes end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_CONDITIONAL_FIELDS") == "1")
            return;
        Console.WriteLine("== conditional field chains ==");
        // Preserving these fields activates conditional owners on both sides of
        // their metadata row and a generic owner first named by a field signature.
        Console.WriteLine(typeof(PreserveControlLib.ConditionalFieldRoot).Name);
        Console.WriteLine("conditional field chains end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_ACTIVATOR_CTORS") == "1")
            return;
        Console.WriteLine("== Activator constructor retention ==");
        var created = (PreserveControlLib.StaticLookupTarget)Activator.CreateInstance(
            typeof(PreserveControlLib.StaticLookupTarget), BindingFlags.Static | BindingFlags.NonPublic, null, null, null);
        Console.WriteLine("static-only constructor value=" + created.Value);
        var named = (PreserveControlLib.NamedParamsCtor)Activator.CreateInstance(
            "PreserveControlLib", "PreserveControlLib.NamedParamsCtor").Unwrap();
        Console.WriteLine("named constructor params length=" + named.Values.Length);
        CheckBodiless("stripped", () => Activator.CreateInstance(StrippedCtorType));
        CheckBodiless("row", () => Activator.CreateInstance(typeof(PreserveControlLib.BodilessExternCtor)));
        CheckBodiless("generic", () => Activator.CreateInstance<PreserveControlLib.BodilessExternCtor>());
        Console.WriteLine("Activator constructor retention end");
    }

    private static void ProbeEmbeddedDescriptor(MethodInfo method)
    {
        // The lookup keeps candidate metadata on one known type; this separate
        // invocation tests the body retained by the descriptor, not the lookup.
        Console.WriteLine("embedded-descriptor=" + method?.Invoke(null, null));
    }

    private static void DependencyGeneric<T>() { }

    private static void CheckBodiless(string label, Func<object> action)
    {
        try
        {
            _ = action();
            Console.WriteLine($"bodiless-{label}=ok");
        }
        catch (Exception ex)
        {
            bool noBody = ex.Message.Contains("constructor has no IL body", StringComparison.Ordinal);
            bool preserveHint = ex.Message.Contains("[Preserve]", StringComparison.Ordinal);
            Console.WriteLine($"bodiless-{label}={ex.GetType().Name}:noBody={noBody}:preserveHint={preserveHint}");
        }
    }

    private static void PreservedWrittenBack()
    {
        // A struct a preserved method writes back through an out argument or returns by
        // reference dispatches its interface member through the box reflection makes.
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        Type type = typeof(PreserveControlLib.PreservedWrites);
        object[] args = { null };
        type.GetMethod("Fill", Flags).Invoke(null, args);
        Console.WriteLine("preserved-written-back=" + Show(args[0]) + ","
            + Show(type.GetMethod("Lend", Flags).Invoke(null, null)));
    }

    private static void PreservedValueBoxes()
    {
        // A struct that only reflection boxes, read through preserved members or
        // created from a preserved type, dispatches its interface member.
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        Type type = typeof(PreserveControlLib.PreservedBoxes);
        Console.WriteLine("preserved-boxes="
            + Show(type.GetField("Field", Flags).GetValue(null)) + ","
            + Show(type.GetProperty("Point", Flags).GetValue(null)) + ","
            + Show(type.GetMethod("Make", Flags).Invoke(null, null)) + ","
            + Show(Activator.CreateInstance(typeof(PreserveControlLib.PreservedMade))));
    }

    private static string Show(object boxed) => ((PreserveControlLib.IPreservedShow)boxed).Show();

    private static void LateBoundConstruction()
    {
        // The [Preserve]'d library class is constructed ONLY late-bound: a
        // preserved instance ctor implies allocation, so interface dispatch on
        // the minted instance resolves the base's explicit implementation
        // (and its virtual hook) instead of landing on a slot-miss trap.
        object instance = Activator.CreateInstance(typeof(PreserveControlLib.LateInitService));
        Console.WriteLine("late-bound=" + ((PreserveControlLib.ILateInit)instance).InitializeAll());
    }

    private static void PreservedReflection()
    {
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        Type type = typeof(PreserveControlLib.AttributeMembers);
        type.GetMethod("BuiltInMethod", Flags).Invoke(null, null);
        type.GetMethod("AssemblyAwareDerivedMethod", Flags).Invoke(null, null);

        FieldInfo field = type.GetField("PreservedField", Flags);
        field.SetValue(null, 17);
        Console.WriteLine("preserved-field=" + field.GetValue(null));

        PropertyInfo property = type.GetProperty("PreservedProperty", Flags);
        property.SetValue(null, 23);
        Console.WriteLine("preserved-property=" + property.GetValue(null));

        Console.WriteLine("dropped-method=" + (type.GetMethod("DroppedMethod", Flags) is null));
        Console.WriteLine("delegate-invoke="
            + (typeof(PreserveControlLib.PreservedDelegate).GetMethod("Invoke") is not null));
    }

    private static void ReferencedAssemblyReflection()
    {
        const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Static;
        Assembly assembly = Assembly.Load("PreserveAssemblyLib");
        Type fieldType = assembly.GetType("PreserveAssemblyLib.AssemblyFieldTarget", true);
        Console.WriteLine("initialized-field="
            + fieldType.GetField("InitializedField", Flags).GetValue(null));

        Type collisionType = assembly.GetType("PreserveAssemblyLib.CollidingAttributeTarget", true);
        Console.WriteLine("non-derived-dropped="
            + (collisionType.GetMethod("NonDerivedMethod", Flags) is null));
    }
}

public static class UnusedAppType
{
    public static void UnusedAppMethod() => Console.WriteLine("unused-app");
}

public static class EmbeddedAppTarget
{
    public static int DescriptorCrossAssembly() => 50;
}
