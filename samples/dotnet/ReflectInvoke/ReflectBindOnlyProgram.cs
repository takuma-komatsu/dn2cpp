using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

// SUBJECT: CreateDelegate as a program's only reflection call. Nothing here calls
// MethodInfo.Invoke, PropertyInfo.GetValue/SetValue or a ConstructorInfo, and
// nothing calls the methods it binds, so the binding alone must reach their
// bodies: a static method (bound by Delegate.CreateDelegate, and by the generic
// MethodInfo.CreateDelegate over a delegate type nothing else names), an instance
// method, an override through its base row, and an interface's static member. A
// bound delegate's invoker must compile whatever its Invoke names: a
// System.Version nothing else names, bound contravariantly, a System.Type
// returned through the generic form closed over an instance, and a
// System.OperatingSystem only a variance view of a bound delegate names. A bound
// TaskFactory<int>.StartNew scheduler overload, the program's only use of a
// custom scheduler, must keep the queue that scheduler receives its task through.
namespace ReflectBindOnly;

class Shape
{
    public virtual string Name() => "shape";
}

sealed class Circle : Shape
{
    public override string Name() => "circle";
}

sealed class Greeter
{
    public string Greet(string name) => "hello " + name;
}

interface IUnit
{
    static string Unit() => "unit";
}

static class Program
{
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private static int Twice(int value) => value * 2;

    private static long Thrice(long value) => value * 3;

    private static string Describe(object? value) => value is null ? "null" : "value";

    private static void Main()
    {
        // Pin both cultures first: gate output must not depend on the host locale (see AGENTS.md).
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;

        MethodInfo twice = typeof(Program).GetMethod(nameof(Twice), AnyStatic)!;
        Bind("static", () => ((Func<int, int>)Delegate.CreateDelegate(typeof(Func<int, int>), twice))(21).ToString());
        // Nothing else names Func<long, long>: the generic form alone must emit it.
        Bind("generic", () => typeof(Program).GetMethod(nameof(Thrice), AnyStatic)!
            .CreateDelegate<Func<long, long>>()(4).ToString());
        Bind("instance", () => ((Func<string, string>)Delegate.CreateDelegate(typeof(Func<string, string>),
            new Greeter(), typeof(Greeter).GetMethod(nameof(Greeter.Greet))!))("bind"));
        Bind("override", () => ((Func<string>)Delegate.CreateDelegate(typeof(Func<string>), new Circle(),
            typeof(Shape).GetMethod(nameof(Shape.Name))!))());
        Bind("interface static", () => ((Func<string>)Delegate.CreateDelegate(typeof(Func<string>),
            typeof(IUnit).GetMethod(nameof(IUnit.Unit))!))());
        Console.WriteLine("bind-only end");
        // Only this delegate type names System.Version; the object parameter takes it.
        Bind("contravariant", () => ((Func<Version, string>)Delegate.CreateDelegate(typeof(Func<Version, string>),
            typeof(Program).GetMethod(nameof(Describe), AnyStatic)!))(null!));
        Bind("type return", () => typeof(object).GetMethod(nameof(object.GetType))!
            .CreateDelegate<Func<Type>>(new Circle())().Name);
        // Only this variance view names System.OperatingSystem; nothing constructs its type.
        Bind("variance view", () =>
        {
            Func<OperatingSystem, string> view = (Func<object, string>)Delegate.CreateDelegate(
                typeof(Func<object, string>), typeof(Program).GetMethod(nameof(Describe), AnyStatic)!);
            return view(null!);
        });
        Console.WriteLine("signature types end");
        Bind("scheduler", () => typeof(TaskFactory<int>).GetMethod(nameof(TaskFactory<int>.StartNew),
                new[] { typeof(Func<int>), typeof(CancellationToken), typeof(TaskCreationOptions), typeof(TaskScheduler) })!
            .CreateDelegate<Func<Func<int>, CancellationToken, TaskCreationOptions, TaskScheduler, Task<int>>>(Task<int>.Factory)(
                () => 7, CancellationToken.None, TaskCreationOptions.None, new InlineScheduler()).Result.ToString());
    }

    private static void Bind(string label, Func<string> bind)
    {
        string text;
        try
        {
            text = bind();
        }
        catch (Exception ex)
        {
            text = ex.GetType().Name;
        }
        Console.WriteLine(label + ": " + text);
    }
}

// Runs each task on the thread that queues it.
sealed class InlineScheduler : TaskScheduler
{
    protected override void QueueTask(Task task) => TryExecuteTask(task);

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
}
