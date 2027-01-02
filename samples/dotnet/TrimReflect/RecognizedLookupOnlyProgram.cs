using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using TrimReflectLib;

namespace TrimReflectLookup;

internal static class Program
{
    private static string feed = "Feeds", property = "Value", field = "Number", method = "Read", hidden = "Hidden";
    private static string comparison = "CompareTo", taskResult = "get_Result", trySetResult = "TrySetResult";
    private static object day = DayOfWeek.Friday, guard = new ReaderWriterLockSlim();

    private static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        if (args.Length != 0)
        {
            ProbeReflectionProfile(args[0]);
            return;
        }
        Console.WriteLine("recognized lookup prefix");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_RECOGNIZED_LOOKUP") == "1")
            return;
        Console.WriteLine("== recognized lookup owners under trim ==");
        // No type token names LibGadget; a field signature is the lookup's only owner.
        MethodInfo half = typeof(GadgetHolder).GetField("Gadget")!.FieldType.GetMethod("Half")!;
        Console.WriteLine("field-type owner=" + half.Name + ":" + half.ReturnType.Name);
        // Only constant names reach LibKept and LibBare: the resolved types keep their
        // identity and member metadata, not their bodies.
        Type named = Type.GetType("TrimReflectLib.LibKept, TrimReflectLib", true)!;
        Console.WriteLine("named type=" + named.FullName + "/" + named.GetMethod("Echo")!.ReturnType.Name
            + "/" + named.GetField("Keeper")!.FieldType.Name);
        Type? inAssembly = typeof(Factory).Assembly.GetType("TrimReflectLib.LibBare");
        Console.WriteLine("assembly-named type=" + inAssembly!.FullName + "/" + inAssembly.BaseType!.Name);
        // The owner is the runtime type of a factory result, which no summary resolves.
        object widget = Factory.Make();
        try
        {
            Console.WriteLine("runtime owner=" + widget.GetType().GetField("Amount")!.Name);
        }
        catch (PlatformNotSupportedException e)
        {
            Console.WriteLine("runtime owner refused: " + e.Message);
        }
        Console.WriteLine("recognized lookup owners under trim end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_UNKNOWN_METHOD_LOOKUP") == "1")
            return;
        Console.WriteLine("== unknown method lookup ==");
        Console.WriteLine("known missing method=" + (typeof(GadgetHolder).GetMethod("Missing") is null));
        try
        {
            Console.WriteLine("runtime method=" + (widget.GetType().GetMethod("Twice") is not null));
        }
        catch (PlatformNotSupportedException e)
        {
            Console.WriteLine("runtime method refused: " + e.Message);
        }
        Console.WriteLine("unknown method lookup end");
        if (Environment.GetEnvironmentVariable("DN2CPP_BEFORE_RUNTIME_LOOKUP_NAME") == "1")
            return;
        Console.WriteLine("== known owner with runtime member names ==");
        Console.WriteLine("runtime property found=" + (typeof(LibRuntimeNameFeedHolder).GetProperty(feed) is not null));
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly;
        Type operations = typeof(LibLookupOperations);
        Console.WriteLine("runtime reads=" + operations.GetProperty(property, flags)!.GetValue(null)
            + "/" + operations.GetField(field, flags)!.GetValue(null)
            + "/" + operations.GetMethod(method, flags, new[] { typeof(string) })!.Invoke(null, new object[] { "arg" }));
        var compare = typeof(short).GetMethod(comparison, BindingFlags.Public | BindingFlags.Instance, new[] { typeof(short) });
        Console.WriteLine("runtime primitive=" + ((int)compare!.Invoke((short)11, new object[] { (short)7 })! > 0));
        Console.WriteLine("runtime private excluded=" + (operations.GetMethod(hidden, flags) is null));
        // No exact-name lookup or direct call loads these two runtime-backed methods.
        const BindingFlags shellFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var resultGetter = typeof(Task<int>).GetMethod(taskResult, shellFlags, new Type[0]);
        var resultSetter = typeof(TaskCompletionSource<int>).GetMethod(trySetResult, shellFlags, new[] { typeof(int) });
        Console.WriteLine("runtime shell methods=" + (resultGetter is not null) + "/" + (resultSetter is not null));
        Console.WriteLine("enum receiver=" + EnumTypeCode());
        Console.WriteLine("constructed receiver=" + (Construct(guard) is ReaderWriterLockSlim));
        // Only this field names the instantiation, whose Create<TKey> names further generic definitions.
        Console.WriteLine("signature receiver=" + typeof(GadgetHolder).GetField("Comparer")!.FieldType.GetMember("Create").Length);
        Console.WriteLine("method handle=" + HasHandle(half));
    }

    // No other lookup selects a member of System.Enum.
    private static object EnumTypeCode() => day.GetType().GetMethod("GetTypeCode")?.Invoke(day, null);

    // No other lookup selects a constructor that the runtime implements.
    private static object Construct(object like) => like.GetType().GetConstructor(Type.EmptyTypes)?.Invoke(null);

    // No other code names RuntimeMethodHandle, whose values need a JIT.
    private static bool HasHandle(MethodBase method)
    {
        try
        {
            _ = method.MethodHandle;
            return RuntimeFeature.IsDynamicCodeCompiled;
        }
        catch (PlatformNotSupportedException)
        {
            return !RuntimeFeature.IsDynamicCodeCompiled;
        }
    }

    private static void ProbeReflectionProfile(string name)
    {
        // Naming a type and calling one of its methods need no reflection member table.
        Console.WriteLine("profile typeof=" + typeof(IdentityOnly).FullName);
        Console.WriteLine("profile direct=" + new IdentityOnly().Marker());
        Type target = Type.GetType(name, throwOnError: true)!;
        Console.WriteLine("profile type=" + target.FullName);
        try
        {
            Console.WriteLine("profile ctor=" + (target.GetConstructor(Type.EmptyTypes) is not null));
        }
        catch (PlatformNotSupportedException e)
        {
            Console.WriteLine("profile ctor refused: " + e.Message);
        }
        try
        {
            Console.WriteLine("profile method=" + target.GetMethod("Marker")?.Name);
        }
        catch (PlatformNotSupportedException e)
        {
            Console.WriteLine("profile refused: " + e.Message);
        }

        // A known MakeGenericType needs the open constraints. The metadata
        // lookup names a different definition, so it cannot root Box.
        Console.WriteLine("profile box=" + new LibBox<int>(42).Get());
        Type box = typeof(LibBox<int>).GetGenericTypeDefinition();
        Console.WriteLine("profile reclose=" + (box.MakeGenericType(typeof(int)) == typeof(LibBox<int>)));
        try
        {
            _ = box.MakeGenericType(typeof(int), typeof(int));
            Console.WriteLine("profile invalid arity accepted");
        }
        catch (ArgumentException)
        {
            Console.WriteLine("profile invalid arity rejected");
        }
        var derived = new LibProfileDerived<int>();
        Console.WriteLine("profile inherited direct=" + derived.Echo(42) + "/" + derived.FixedName());
        Type openDerived = typeof(LibProfileDerived<int>).GetGenericTypeDefinition();
        Console.WriteLine("profile inherited generic=" + openDerived.GetMethod("Echo")?.Name);
        Console.WriteLine("profile inherited fixed=" + openDerived.GetMethod("FixedName")?.Name);
    }
}

internal sealed class IdentityOnly
{
    public IdentityOnly() { }

    public int Marker() => 42;
}

internal sealed class GadgetHolder
{
    public LibGadget Gadget;
    public EqualityComparer<byte> Comparer;
}
