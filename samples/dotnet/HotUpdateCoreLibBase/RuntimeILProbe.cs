using System;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Dn2Cpp.Runtime;

namespace HotUpdateCoreLibBase;

public interface IRuntimeValue
{
    int Read();
}

public class RuntimeBase
{
    public virtual int Number() => 0;
}

public sealed class RuntimeBox<T> : RuntimeBase, IRuntimeValue
{
    public T? Item;
    public static T? Saved;
    public static int Serial;

    static RuntimeBox()
    {
        Serial = RuntimeILProbe.Start();
        Serial = Again();
    }

    private static int Again() => Serial;
    public void Put(T value) { Item = value; Saved = Item; }
    public static T Get() => Saved!;
    private static T Snapshot() => Saved!;
    public override int Number() => Serial + 10;
    public int Read() => Serial + 20;
    public static int Fail()
    {
        try { throw new InvalidOperationException(); }
        finally { RuntimeILProbe.Finished(); }
    }
}

public sealed class MissingBox<T>
{
    public T? Item;
    static MissingBox() { }
}

// The PE is the only user of this definition.
public sealed class ExternalBox<T>
{
    private T _item;
    public ExternalBox(T item) => _item = item;
    public T Get() => _item;
    public ExternalBox<T>? Next;
    public ExternalBox<T> Link(ExternalBox<T> next)
    {
        Next = next;
        return this;
    }
}

// Only the external IL enters these precise-init types.
public static class Ready
{
    static Ready() => Console.WriteLine("ready");
    public static T Relay<T>(T value) => new RuntimeBox<T> { Item = value }.Item;
}

public static class Faulted
{
    static Faulted()
    {
        Console.WriteLine("initializing");
        throw new InvalidOperationException();
    }

    public static T Relay<T>(T value) => value;
}

public static class RuntimeILProbe
{
    private static int _started;
    public static int Start()
    {
        if (++_started == 3)
            throw new InvalidOperationException();
        return _started;
    }

    public static void Finished() => Console.WriteLine("finally");
    public static T Echo<T>(T value) where T : class => value;
    public static T Relay<T>(T value) where T : class
    {
        if (Echo("relay") is null)
            throw new InvalidOperationException();
        return Echo(value);
    }

    public static T[] Vector<T>(T[] values) => values;
    public static RuntimeBox<T> Pass<T>(RuntimeBox<T> box) => box;
    public static void Report(Exception error) => Console.WriteLine(error.Message);
    public static void Check(RuntimeBase value, string text)
    {
        Console.WriteLine(value.Number());
        Console.WriteLine(((IRuntimeValue)value).Read());
        Console.WriteLine(text);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Type Close(Type argument) => typeof(RuntimeBox<>).MakeGenericType(argument);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MethodInfo EchoFor(Type argument) =>
        typeof(RuntimeILProbe).GetMethod(nameof(Echo))!.MakeGenericMethod(argument);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MethodInfo RelayFor(Type argument) =>
        typeof(RuntimeILProbe).GetMethod(nameof(Relay))!.MakeGenericMethod(argument);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MethodInfo PassFor(Type argument) =>
        typeof(RuntimeILProbe).GetMethod(nameof(Pass))!.MakeGenericMethod(argument);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Type Missing(Type argument) => typeof(MissingBox<>).MakeGenericType(argument);

    private static void Refusal(string reason, Action test)
    {
        try { test(); }
        catch (NotSupportedException e) when (e.Message.Contains(reason))
        {
            Console.WriteLine(reason);
            return;
        }
        throw new Exception("expected refusal: " + reason);
    }

    public static void Race(Type argument)
    {
        Type? other = null;
        MethodInfo? method = null;
        var worker = new System.Threading.Thread(() =>
        {
            other = Close(argument);
            method = RelayFor(argument);
        });
        worker.Start();
        var type = Close(argument);
        var relay = RelayFor(argument);
        worker.Join();
        Console.WriteLine(type == other && ReferenceEquals(relay, method));
    }

    public static void Errors(byte[] patch)
    {
        Refusal("base ABI mismatch", () => HotUpdate.RunIL(patch,
            baseAbi: """{ "contractVersion": 2, "hash": "0x0000000000000000" }"""));
        Refusal("missing entry", () => HotUpdate.RunIL(patch, "Missing::Entry"));
        Refusal("unsupported generic argument ABI", () => Close(typeof(DateTime)));
        Refusal("no compiled code", () => Missing(typeof(string)));
        Type[] arguments = {
            typeof(string), typeof(int), typeof(long), typeof(bool), typeof(char), typeof(float), typeof(Exception),
            typeof(object), typeof(RuntimeBase), typeof(IRuntimeValue), typeof(RuntimeILProbe),
            typeof(Plaque), typeof(Slate), typeof(Registry), typeof(PatchReceivers), typeof(CultureMenu)
        };
        foreach (var argument in arguments)
            Close(argument);
        for (int i = 0; i < 2; i++)
            Refusal("slots exhausted", () => Close(typeof(AggregateCollectionProbe)));
        Console.WriteLine(Close(arguments[0]) == Close(typeof(string)));
        const string missing = "HotUpdateCoreLibBadPatch::HotUpdateCoreLibBase.RuntimeBase";
        Refusal(missing, () => HotUpdate.RunIL(patch, "HotUpdateCoreLibPatch.Program::WrongAotArgument"));
        Refusal(missing, () => HotUpdate.RunIL(patch, "HotUpdateCoreLibPatch.Program::MixedArguments"));
        Refusal(missing, () => HotUpdate.RunIL(patch, "HotUpdateCoreLibPatch.Program::WrongAotType"));
    }

    public static void Run(string input)
    {
        var argument = input.Length == 0 ? typeof(object) : typeof(string);
        var box = Close(argument);
        var first = (RuntimeBase)Activator.CreateInstance(box)!;
        box.GetMethod("Put")!.Invoke(first, new object[] { new string('q', 3) });
        var other = Close(typeof(int));
        var second = Activator.CreateInstance(other);
        other.GetMethod("Put")!.Invoke(second, new object[] { 42 });
        GC.Collect();
        Console.WriteLine(box == Close(argument) && first.GetType() == box);
        Console.WriteLine(box.GetField("Item")!.GetValue(first));
        box.GetField("Item")!.SetValue(first, null);
        GC.Collect();
        Console.WriteLine(box.GetMethod("Get")!.Invoke(null, null));
        Console.WriteLine(other.GetField("Saved")!.GetValue(null));
        Check(first, "dispatch");
        // The first canonical body has a headerless invoker.
        Echo<NumberFormatInfo>(null!);
        object provider = CultureInfo.InvariantCulture;
        if (!ReferenceEquals(provider, EchoFor(typeof(IFormatProvider)).Invoke(null, new[] { provider })))
            throw new Exception("provider identity");
        var echo = EchoFor(argument);
        Console.WriteLine(ReferenceEquals(echo, EchoFor(argument))
            && echo.GetGenericMethodDefinition() == typeof(RuntimeILProbe).GetMethod(nameof(Echo))
            && echo.GetGenericArguments()[0] == argument);
        Console.WriteLine(echo.Invoke(null, new object[] { "invoke" }));
        Console.WriteLine(echo.CreateDelegate<Func<string, string>>()("delegate"));
        Console.WriteLine(EchoFor(typeof(object)).Invoke(null, new object[] { Echo<object>("aot") }));
        Console.WriteLine(ReferenceEquals(first, EchoFor(typeof(RuntimeBase)).Invoke(null,
            new object[] { Echo<RuntimeBase>(first) })));
        try { EchoFor(typeof(int)); }
        catch (ArgumentException) { Console.WriteLine("constraint"); }
        try { box.GetMethod("Fail")!.Invoke(null, null); }
        catch (TargetInvocationException e) { Console.WriteLine(e.InnerException is InvalidOperationException); }
        for (int i = 0; i < 2; ++i)
        {
            try { Close(typeof(long)).GetMethod("Get")!.Invoke(null, null); }
            catch (TargetInvocationException e) { Console.WriteLine(e.InnerException is TypeInitializationException); }
        }
        // AOT owns this closed type and its storage. Its private method
        // has no call edge from the base.
        RuntimeBox<double>.Saved = 12.5;
        var live = Close(typeof(double));
        Console.WriteLine(live == typeof(RuntimeBox<double>));
        Console.WriteLine(live.GetMethod("Snapshot", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, null));
        Console.WriteLine(_started);
        Console.WriteLine(Type.GetType(box.AssemblyQualifiedName!) == box);
        Console.WriteLine(echo.ReturnType == argument && echo.GetParameters()[0].ParameterType == argument
            && echo != EchoFor(typeof(object)));
        var relay = RelayFor(argument);
        Console.WriteLine(ReferenceEquals(relay, RelayFor(argument)) && relay != echo);
        Console.WriteLine(relay.CreateDelegate<Func<string, string>>()("interpreted"));
        Vector<string>(null!);
        Vector<object>(null!);
        // The shared body exists, but RuntimeBox<string> is an interpreted type.
        Pass<ArgumentException>(null!);
        Pass<InvalidOperationException>(null!);
        var pass = PassFor(argument);
        if (pass.ReturnType != box || pass.GetParameters()[0].ParameterType != box
            || !ReferenceEquals(first, pass.Invoke(null, new object[] { first })))
            throw new Exception("closed signature");
        // Select both members only by reflection, before the scan reaches the DynamicMethod allocation.
        var optional = typeof(ParameterInfo).GetProperty(nameof(ParameterInfo.IsOptional))!;
        var modifiers = typeof(FieldInfo).GetMethod(nameof(FieldInfo.GetRequiredCustomModifiers));
        var cast = CreateCast();
        cast.DefineParameter(1, ParameterAttributes.Optional, "value");
        if (optional.GetValue(cast.GetParameters()[0]) is not true)
            throw new Exception("optional parameter");
        if (modifiers?.Invoke(typeof(RuntimeBox<double>).GetField("Saved"), null) is not Type[] { Length: 0 })
            throw new Exception("field modifiers");
        // No image publishes the closed type that this code names.
        ILGenerator il = cast.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, box);
        il.Emit(OpCodes.Ret);
        Console.WriteLine(ReferenceEquals(first, cast.CreateDelegate<Func<object, object>>()(first)));
        if (input != "clr")
            HotUpdate.RunIL(Convert.FromBase64String(input), "HotUpdateCoreLibPatch.Program::Library");

        static DynamicMethod CreateCast() => new("Cast", typeof(object), new[] { typeof(object) });
    }
}
