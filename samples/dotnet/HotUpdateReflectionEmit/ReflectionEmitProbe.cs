using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using static HotUpdateReflectionEmit.Plant;

namespace HotUpdateReflectionEmit;

// Only the generators below name these members, and only by lookup.
public sealed class Tank
{
    public int Offset = 1;
    private int _level = 3;
    public int Level => _level;
    public int Drain(int amount) => _level -= amount;
    private int Fill(int amount) => _level += amount;
}

public sealed class Token(int value)
{
    public override string ToString() => "token " + value;
}

public sealed class Ruler
{
    public static int Scale() => 3;
}

public sealed class Sheet
{
    public static int Height => 5;
    public static int Width => 4;
}

public sealed class Crate<T>
{
    public enum Size { Small, Large }
    public static string Tag(object text) => typeof(T).Name + " " + text;
}

public delegate bool Splitter(string text, ref int total, out string rest);

public interface IMachine
{
    string Name();
    string Mode();
    int Load(int amount);
}

public static class Plant
{
    // No compiled class derives from it, so every receiver is of an emitted type.
    public abstract class Machine(string maker, int serial) : IMachine
    {
        public string Name() => maker + serial;
        string IMachine.Mode() => "idle";
        public abstract int Load(int amount);
    }

    // Listing the interface again maps Mode to the public method.
    public abstract class Motor(string maker, int serial) : Machine(maker, serial), IMachine
    {
        public virtual string Mode() => "running";
    }

    public static class Shelf<T>
    {
        public class Keeper<U>
        {
            public virtual object Keep(T value, U count) => value!;
        }
    }
}

public interface ILabeled
{
    string Label { get; }
    int Check(int value);
    string ToString();
}

public interface IGauge<T>
{
    T Read();
}

public static class Valve
{
    public sealed class State;
    public struct Mark { public int Depth; }
}

public static class Pump
{
    public sealed class State;
    public struct Mark { public long Depth, Width; }
}

public static class Hose
{
    public sealed class Mark;
}

public interface IPanel
{
    string Unit() => "none";
    string Show(Valve.State state);
    string Show(Pump.State state);
}

// Only the enclosing types, or the type behind a reference, tell the overloads apart.
public class Dial : IGauge<string>
{
    public virtual string Read() => "dial";
    public virtual string Show(Valve.State state) => "valve";
    public virtual string Show(Pump.State state) => "pump";
    public virtual void Count(out int value) => value = 1;
    public virtual void Count(out string value) => value = "one";
    public virtual string Local(CultureInfo culture) => culture.Name;
    public virtual Task<int> Wait(Task<int> reading) => Task.FromResult(0);
}

public abstract class Meter : Dial, IGauge<int>, IGauge<long>, IPanel
{
    int IGauge<int>.Read() => 8;
    long IGauge<long>.Read() => 9;
}

public interface IScale : IGauge<int>, IGauge<short>, IGauge<byte>
{
    short IGauge<short>.Read() => 3;
    byte IGauge<byte>.Read() => 4;
}

public sealed class Counter : IGauge<Token>
{
    public Token Read() => new(5);
}

public interface ICalculator
{
    int Add(int left, int right);
    string Join(string text, object value);
    HashSet<int> Distinct(int[] values);
    void Reset();
}

public class CallLog : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? arguments)
    {
        Console.WriteLine("-> " + method!.Name + "(" + string.Join(",", arguments!) + ")");
        return method.Name switch
        {
            nameof(ICalculator.Add) => (int)arguments![0]! + (int)arguments[1]!,
            nameof(ICalculator.Join) => (string)arguments![0]! + arguments[1],
            nameof(ICalculator.Distinct) => new HashSet<int>((int[])arguments![0]!),
            _ => null,
        };
    }
}

public interface IShift
{
    int Shift(int by);
}

public struct Cell(int row, string name) : IShift
{
    public int Row = row;
    public string Name = name;
    public int Shift(int by) => (Row += by) < 0 ? throw new InvalidOperationException(Name) : Row;
    public override string ToString() => Name + Row;
}

public delegate Cell CellMap(Cell cell, int? by);
public delegate int CellShift(ref Cell cell, int by);

public interface IGrid
{
    Cell Swap(Cell next, DateTime stamp);
}

// The oracle runs Run on CoreCLR. Refusals lists what the converter does not take.
public static class ReflectionEmitProbe
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public
        | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    private const MethodAttributes Static = MethodAttributes.Public | MethodAttributes.Static;
    private const MethodAttributes Accessor = MethodAttributes.Public | MethodAttributes.SpecialName;
    private const MethodAttributes Override = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
    private const MethodAttributes NewVirtual = Override | MethodAttributes.NewSlot;

    public static void Run()
    {
        Console.WriteLine("== DynamicMethod ==");
        DynamicMethods();
        Console.WriteLine("== TypeBuilder ==");
        EmittedTypes();
        Console.WriteLine("== dispatch ==");
        Dispatch();
        Console.WriteLine("== DispatchProxy ==");
        Proxies();
        Console.WriteLine("== values ==");
        Values();
        Console.WriteLine("reflection emit end");
        RuntimeOwned();
        ConsoleWriter();
    }

    private static void ConsoleWriter()
    {
        Console.WriteLine("== console writer ==");
        var write = Dynamic("Write", typeof(void), new[] { typeof(string) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Call, typeof(Console).GetMethod("WriteLine", new[] { typeof(string) })!, OpCodes.Ret)
            .CreateDelegate<Action<string>>();
        TextWriter original = Console.Out;
        var text = new StringWriter { NewLine = "|" };
        Console.SetOut(text);
        write("generated");
        Console.WriteLine("compiled");
        Console.SetOut(original);
        Console.WriteLine("captured " + text);
        Console.WriteLine("console writer end");
    }

    // One element per opcode, followed by its operand where it has one.
    private static void Emit(ILGenerator il, params object[] code)
    {
        for (int i = 0; i < code.Length; i++)
        {
            var op = (OpCode)code[i];
            if (op.OperandType == OperandType.InlineNone)
            {
                il.Emit(op);
                continue;
            }
            switch (code[++i])
            {
                case int value: il.Emit(op, value); break;
                case short index: il.Emit(op, index); break;
                case string text: il.Emit(op, text); break;
                case Label target: il.Emit(op, target); break;
                case LocalBuilder local: il.Emit(op, local); break;
                case FieldInfo field: il.Emit(op, field); break;
                case ConstructorInfo constructor: il.Emit(op, constructor); break;
                case MethodInfo method: il.Emit(op, method); break;
                case Type type: il.Emit(op, type); break;
                default: throw new ArgumentException("operand " + i);
            }
        }
    }

    private static DynamicMethod Dynamic(string name, Type result, Type[] parameters, Type owner, params object[] code)
    {
        var method = new DynamicMethod(name, result, parameters, owner);
        Emit(method.GetILGenerator(), code);
        return method;
    }

    private static MethodBuilder Define(TypeBuilder type, string name, MethodAttributes attributes, Type result,
        Type[] parameters, params object[] code)
    {
        MethodBuilder method = type.DefineMethod(name, attributes, result, parameters);
        Emit(method.GetILGenerator(), code);
        return method;
    }

    private static ConstructorBuilder Constructor(TypeBuilder type, Type[] parameters, params object[] code)
    {
        ConstructorBuilder constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, parameters);
        Emit(constructor.GetILGenerator(), code);
        return constructor;
    }

    private static ModuleBuilder Module(string name) =>
        AssemblyBuilder.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run).DefineDynamicModule(name);

    private static MethodInfo Helper(string name) => typeof(ReflectionEmitProbe).GetMethod(name)!;

    public static int Fail(int value) => value > 0 ? throw new InvalidOperationException("failed " + value) : value;
    public static string Describe(Exception error) => error.GetType().Name + ": " + error.Message;
    public static void Note(string text) => Console.WriteLine(text);

    public static bool Split(string text, ref int total, out string rest)
    {
        int comma = text.IndexOf(',');
        total += comma;
        rest = text.Substring(comma + 1);
        return rest.Length > 0;
    }

    private static void DynamicMethods()
    {
        Type[] number = { typeof(int) };
        var sum = new DynamicMethod("Sum", typeof(int), number);
        ILGenerator il = sum.GetILGenerator();
        LocalBuilder total = il.DeclareLocal(typeof(int));
        Label test = il.DefineLabel(), body = il.DefineLabel();
        Emit(il, OpCodes.Br, test);
        il.MarkLabel(body);
        Emit(il, OpCodes.Ldloc, total, OpCodes.Ldarg_0, OpCodes.Add, OpCodes.Stloc, total,
            OpCodes.Ldarg_0, OpCodes.Ldc_I4_1, OpCodes.Sub, OpCodes.Starg, (short)0);
        il.MarkLabel(test);
        Emit(il, OpCodes.Ldarg_0, OpCodes.Brtrue, body, OpCodes.Ldloc, total, OpCodes.Ret);
        Console.WriteLine("loop " + sum.CreateDelegate<Func<int, int>>()(100) + " " + sum.Invoke(null, new object[] { 4 }));

        var factorial = new DynamicMethod("Factorial", typeof(int), number);
        il = factorial.GetILGenerator();
        Label more = il.DefineLabel();
        Emit(il, OpCodes.Ldarg_0, OpCodes.Brtrue, more, OpCodes.Ldc_I4_1, OpCodes.Ret);
        il.MarkLabel(more);
        Emit(il, OpCodes.Ldarg_0, OpCodes.Ldarg_0, OpCodes.Ldc_I4_1, OpCodes.Sub, OpCodes.Call, factorial, OpCodes.Mul, OpCodes.Ret);
        Console.WriteLine("recursion " + factorial.CreateDelegate<Func<int, int>>()(6));

        // The owner type grants access to the private members.
        var tank = new Tank();
        var fill = (Func<int, int>)Dynamic("Fill", typeof(int), new[] { typeof(Tank), typeof(int) }, typeof(Tank),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Call, typeof(Tank).GetMethod("Fill", Hidden)!,
            OpCodes.Ldarg_0, OpCodes.Ldfld, typeof(Tank).GetField("_level", Hidden)!, OpCodes.Add, OpCodes.Ret)
            .CreateDelegate(typeof(Func<int, int>), tank);
        Console.WriteLine("owner " + fill(4) + " " + ReferenceEquals(fill.Target, tank));

        var slice = Dynamic("Slice", typeof(List<int>), new[] { typeof(Tank), typeof(List<int>) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldc_I4_5, OpCodes.Callvirt, typeof(Tank).GetMethod("Drain")!, OpCodes.Pop,
            OpCodes.Ldarg_1, OpCodes.Ldarg_0, OpCodes.Ldfld, typeof(Tank).GetField("Offset")!,
            OpCodes.Ldarg_0, OpCodes.Callvirt, typeof(Tank).GetProperty("Level")!.GetMethod!,
            OpCodes.Callvirt, typeof(List<int>).GetMethod("Slice")!, OpCodes.Ret)
            .CreateDelegate<Func<Tank, List<int>, List<int>>>();
        Console.WriteLine("lookup " + string.Join(",", slice(tank, new List<int> { 5, 6, 7, 8 })));

        var guard = new DynamicMethod("Guard", typeof(string), number, typeof(ReflectionEmitProbe));
        il = guard.GetILGenerator();
        LocalBuilder text = il.DeclareLocal(typeof(string));
        Emit(il, OpCodes.Ldstr, "passed", OpCodes.Stloc, text);
        il.BeginExceptionBlock();
        Emit(il, OpCodes.Ldarg_0, OpCodes.Call, Helper("Fail"), OpCodes.Pop);
        il.BeginCatchBlock(typeof(InvalidOperationException));
        Emit(il, OpCodes.Call, Helper("Describe"), OpCodes.Stloc, text);
        il.BeginFinallyBlock();
        Emit(il, OpCodes.Ldstr, "finally", OpCodes.Call, Helper("Note"));
        il.EndExceptionBlock();
        Emit(il, OpCodes.Ldloc, text, OpCodes.Ret);
        var guarded = guard.CreateDelegate<Func<int, string>>();
        Console.WriteLine("guard " + guarded(0) + ", " + guarded(2));

        // Split runs twice, first into a local, then into the caller's variables.
        var split = new DynamicMethod("SplitTwice", typeof(bool),
            new[] { typeof(string), typeof(int).MakeByRefType(), typeof(string).MakeByRefType() }, typeof(ReflectionEmitProbe));
        il = split.GetILGenerator();
        LocalBuilder first = il.DeclareLocal(typeof(string));
        Emit(il, OpCodes.Ldarg_1, OpCodes.Ldarg_1, OpCodes.Ldind_I4, OpCodes.Ldc_I4, 10, OpCodes.Mul, OpCodes.Stind_I4,
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldloca, first, OpCodes.Call, Helper("Split"), OpCodes.Pop,
            OpCodes.Ldloc, first, OpCodes.Ldarg_1, OpCodes.Ldarg_2, OpCodes.Call, Helper("Split"), OpCodes.Ret);
        int length = 4;
        bool found = split.CreateDelegate<Splitter>()("a,bc,d", ref length, out string rest);
        Console.WriteLine("by-ref " + found + " " + length + " " + rest);

        var bind = Dynamic("Bind", typeof(Func<int, int>), new[] { typeof(Tank) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldftn, typeof(Tank).GetMethod("Drain")!,
            OpCodes.Newobj, typeof(Func<int, int>).GetConstructor(new[] { typeof(object), typeof(IntPtr) })!, OpCodes.Ret)
            .CreateDelegate<Func<Tank, Func<int, int>>>();
        Func<int, int> drain = bind(tank);
        var token = Dynamic("Token", typeof(MethodBase), Type.EmptyTypes, typeof(ReflectionEmitProbe),
            OpCodes.Ldtoken, typeof(Tank).GetMethod("Drain")!,
            OpCodes.Call, typeof(MethodBase).GetMethod("GetMethodFromHandle", new[] { typeof(RuntimeMethodHandle) })!, OpCodes.Ret)
            .CreateDelegate<Func<MethodBase>>();
        Console.WriteLine("ldftn " + drain(1) + " " + drain.Method.Name + " " + ReferenceEquals(drain.Target, tank)
            + " " + drain.Method.Equals(token()));

        var reach = Dynamic("Reach", typeof(nuint), new[] { typeof(nuint), typeof(uint) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Add_Ovf_Un, OpCodes.Ret).CreateDelegate<Func<nuint, uint, nuint>>();
        var ratio = Dynamic("Ratio", typeof(float), new[] { typeof(float), typeof(double) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Div, OpCodes.Ret).CreateDelegate<Func<float, double, float>>();
        var choose = new DynamicMethod("Choose", typeof(double), new[] { typeof(bool), typeof(float), typeof(double) });
        il = choose.GetILGenerator();
        Label wide = il.DefineLabel(), done = il.DefineLabel();
        Emit(il, OpCodes.Ldarg_0, OpCodes.Brfalse, wide, OpCodes.Ldarg_1, OpCodes.Br, done);
        il.MarkLabel(wide);
        Emit(il, OpCodes.Ldarg_2);
        il.MarkLabel(done);
        Emit(il, OpCodes.Ret);
        var chosen = choose.CreateDelegate<Func<bool, float, double, double>>();
        Console.WriteLine("mixed " + reach(1, 0x80000000) + " " + ratio(1, 3) + " " + chosen(true, 0.5f, 0.1) + " " + chosen(false, 0.5f, 0.1));

        var width = Dynamic("Width", typeof(int), Type.EmptyTypes, typeof(ReflectionEmitProbe),
            OpCodes.Call, typeof(Unsafe).GetMethod("SizeOf")!.MakeGenericMethod(typeof(long)), OpCodes.Ret).CreateDelegate<Func<int>>();
        Console.WriteLine("argument " + Scale<Ruler>() + " " + Area<Sheet>() + " " + width());
    }

    // Only the type argument says what the generated code calls.
    private static int Scale<T>() => Dynamic("Scale", typeof(int), Type.EmptyTypes, typeof(ReflectionEmitProbe),
        OpCodes.Call, typeof(T).GetMethod("Scale")!, OpCodes.Ret).CreateDelegate<Func<int>>()();

    private static int Area<T>()
    {
        PropertyInfo[] sides = typeof(T).GetProperties();
        Array.Sort(sides, static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        return Dynamic("Area", typeof(int), Type.EmptyTypes, typeof(ReflectionEmitProbe),
            OpCodes.Call, sides[0].GetMethod!, OpCodes.Call, sides[1].GetMethod!, OpCodes.Mul, OpCodes.Ret).CreateDelegate<Func<int>>()();
    }

    private static string Drive(IMachine machine) => machine.Name() + "/" + machine.Mode() + "/" + machine.Load(4);
    private static string Text(object value) => "<" + value + ">";

    // Crate is closed over an emitted type, which no analysis sees.
    [DynamicDependency("Tag", typeof(Crate<>))]
    private static void EmittedTypes()
    {
        Type[] number = { typeof(int) };
        ModuleBuilder module = Module("Machines");
        TypeBuilder press = module.DefineType("Emitted.Press", TypeAttributes.Public, typeof(Motor), new[] { typeof(ILabeled) });
        TypeBuilder heavy = module.DefineType("Emitted.Heavy", TypeAttributes.Public, press);
        FieldBuilder size = press.DefineField("_size", typeof(int), FieldAttributes.Private);
        FieldBuilder made = press.DefineField("Made", typeof(int), FieldAttributes.Public | FieldAttributes.Static);
        Emit(press.DefineTypeInitializer().GetILGenerator(), OpCodes.Ldc_I4, 100, OpCodes.Stsfld, made, OpCodes.Ret);
        ConstructorBuilder sized = Constructor(press, number, OpCodes.Ldarg_0, OpCodes.Ldstr, "press", OpCodes.Ldarg_1, OpCodes.Call,
            typeof(Motor).GetConstructor(Hidden, null, new[] { typeof(string), typeof(int) }, null)!,
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Stfld, size,
            OpCodes.Ldsfld, made, OpCodes.Ldc_I4_1, OpCodes.Add, OpCodes.Stsfld, made, OpCodes.Ret);
        Constructor(press, Type.EmptyTypes, OpCodes.Ldarg_0, OpCodes.Ldc_I4_7, OpCodes.Call, sized, OpCodes.Ret);
        MethodBuilder getSize = Define(press, "get_Size", Accessor, typeof(int), Type.EmptyTypes,
            OpCodes.Ldarg_0, OpCodes.Ldfld, size, OpCodes.Ret);
        MethodBuilder setSize = Define(press, "set_Size", Accessor, typeof(void), number,
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Stfld, size, OpCodes.Ret);
        PropertyBuilder property = press.DefineProperty("Size", PropertyAttributes.SpecialName, typeof(int), null);
        property.SetGetMethod(getSize);
        property.SetSetMethod(setSize);

        MethodBuilder twist = Define(press, "Twist", NewVirtual, typeof(int), number,
            OpCodes.Ldarg_1, OpCodes.Ldc_I4_1, OpCodes.Add, OpCodes.Ret);
        Define(press, "Load", Override, typeof(int), number,
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Callvirt, twist, OpCodes.Ldarg_0, OpCodes.Call, getSize, OpCodes.Mul, OpCodes.Ret);
        Define(press, "get_Label", NewVirtual | MethodAttributes.SpecialName, typeof(string), Type.EmptyTypes,
            OpCodes.Ldstr, "label", OpCodes.Ret);
        Define(press, "Check", NewVirtual, typeof(int), number, OpCodes.Ldarg_1, OpCodes.Call, Helper("Fail"), OpCodes.Ret);
        Define(press, "Issue", Static, typeof(object), number,
            OpCodes.Ldarg_0, OpCodes.Newobj, typeof(Token).GetConstructor(number)!, OpCodes.Ret);

        // Press allocates Heavy, which derives from it; neither exists yet.
        ConstructorBuilder heavySized = Constructor(heavy, number, OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Call, sized, OpCodes.Ret);
        Define(press, "Upgrade", MethodAttributes.Public, typeof(Machine), Type.EmptyTypes,
            OpCodes.Ldc_I4_1, OpCodes.Newarr, heavy, OpCodes.Dup, OpCodes.Ldc_I4_0, OpCodes.Ldelema, heavy,
            OpCodes.Ldarg_0, OpCodes.Ldfld, size, OpCodes.Ldc_I4_2, OpCodes.Mul, OpCodes.Newobj, heavySized, OpCodes.Stind_Ref,
            OpCodes.Ldc_I4_0, OpCodes.Ldelem_Ref, OpCodes.Ret);
        Define(heavy, "Twist", Override, typeof(int), number,
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Call, twist, OpCodes.Ldc_I4, 10, OpCodes.Mul, OpCodes.Ret);
        Define(heavy, "ToString", Override, typeof(string), Type.EmptyTypes,
            OpCodes.Ldstr, "heavy ", OpCodes.Ldarg_0, OpCodes.Callvirt, typeof(Machine).GetMethod("Name")!,
            OpCodes.Call, typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) })!, OpCodes.Ret);
        Type livePress = press.CreateType(), liveHeavy = heavy.CreateType();

        var machine = (Machine)Activator.CreateInstance(livePress, 3)!;
        object upgraded = livePress.GetMethod("Upgrade")!.Invoke(machine, null)!;
        Console.WriteLine("interface " + Drive(machine) + " " + Drive((IMachine)Activator.CreateInstance(livePress)!)
            + " " + Drive((IMachine)upgraded));
        PropertyInfo live = livePress.GetProperty("Size")!;
        live.SetValue(machine, 5);
        Console.WriteLine("members " + live.GetValue(machine) + " " + machine.Load(1) + " " + livePress.GetField("Made")!.GetValue(null));
        live.SetValue(machine, null);
        livePress.TypeInitializer!.Invoke(null, null); // ran already
        Console.WriteLine("default " + live.GetValue(machine) + " " + live.Attributes + " " + livePress.GetField("Made")!.GetValue(null)
            + " " + live.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Length);
        Console.WriteLine("ToString " + Text(upgraded) + " " + Text(livePress.GetMethod("Issue")!.Invoke(null, new object[] { 9 })!)
            + " " + ((ILabeled)machine).ToString() + " " + ((ILabeled)upgraded).ToString());

        var tag = Dynamic("Tag", typeof(string), new[] { typeof(object) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Call, typeof(Crate<>).MakeGenericType(livePress).GetMethod("Tag")!, OpCodes.Ret)
            .CreateDelegate<Func<object, string>>();
        Console.WriteLine("generic " + tag("crate"));
        Array machines = Array.CreateInstance(livePress, 2);
        machines.SetValue(machine, 1);
        Console.WriteLine("array " + machines.GetType().Name + " " + Array.IndexOf(machines, machine));

        string[] names = Array.ConvertAll(livePress.GetMethods(Declared), static method => method.Name);
        Array.Sort(names, StringComparer.Ordinal);
        Console.WriteLine("methods " + string.Join(",", names));
        Console.WriteLine("types " + liveHeavy.BaseType + " " + (livePress.BaseType == typeof(Motor)) + " "
            + typeof(IMachine).IsAssignableFrom(liveHeavy) + " " + typeof(ILabeled).IsAssignableFrom(liveHeavy) + " "
            + liveHeavy.IsAssignableFrom(livePress));
        var labeled = (ILabeled)upgraded;
        try
        {
            labeled.Check(3);
        }
        catch (InvalidOperationException error)
        {
            Console.WriteLine("crossed " + labeled.Label + " " + Describe(error));
        }
    }

    private static T Measure<T>(IGauge<T> gauge) => gauge.Read();
    public static string Kind(object value) => value.GetType().Name;

    // Emitted.Digital and the class nested in it are types of one image.
    private static void Dispatch()
    {
        TypeBuilder digital = Module("Gauges").DefineType("Emitted.Digital", TypeAttributes.Public, typeof(Meter), new[] { typeof(IScale) });
        TypeBuilder part = digital.DefineNestedType("Part", TypeAttributes.NestedPublic, digital);
        TypeBuilder spare = part.DefineNestedType("Part", TypeAttributes.NestedPublic);
        digital.DefineField("Level", typeof(int), FieldAttributes.Public);
        digital.DefineDefaultConstructor(MethodAttributes.Public);
        Define(digital, "Read", Override, typeof(string), Type.EmptyTypes, OpCodes.Ldstr, "digital", OpCodes.Ret);
        // Not the IGauge<int> of Meter, which IScale only implies.
        Define(digital, "Read", NewVirtual, typeof(int), Type.EmptyTypes, OpCodes.Ldc_I4_5, OpCodes.Ret);
        // Meter is abstract and left this one to its default.
        Define(digital, "Unit", NewVirtual, typeof(string), Type.EmptyTypes, OpCodes.Ldstr, "digital unit", OpCodes.Ret);
        Define(digital, "Show", Override, typeof(string), new[] { typeof(Pump.State) }, OpCodes.Ldstr, "digital pump", OpCodes.Ret);
        Define(digital, "Count", Override, typeof(void), new[] { typeof(string).MakeByRefType() },
            OpCodes.Ldarg_1, OpCodes.Ldstr, "two", OpCodes.Stind_Ref, OpCodes.Ret);
        digital.DefineMethodOverride(Define(digital, "Local", Override | MethodAttributes.Final, typeof(string),
            new[] { typeof(CultureInfo) }, OpCodes.Ldarg_1, OpCodes.Call, Helper("Kind"), OpCodes.Ret), typeof(Dial).GetMethod("Local")!);
        Define(digital, "ToString", Override, typeof(string), Type.EmptyTypes, OpCodes.Ldstr, "digital text", OpCodes.Ret);
        Define(digital, "Wait", Override, typeof(Task<int>), new[] { typeof(Task<int>) }, OpCodes.Ldarg_1, OpCodes.Ret);
        Define(digital, "Parts", Static, typeof(object), Type.EmptyTypes, OpCodes.Ldc_I4_0, OpCodes.Newarr, part, OpCodes.Ret);
        Define(digital, "Spares", Static, typeof(object), Type.EmptyTypes, OpCodes.Ldc_I4_0, OpCodes.Newarr, spare, OpCodes.Ret);
        part.DefineMethodOverride(Define(part, "Speak", NewVirtual, typeof(string), Type.EmptyTypes, OpCodes.Ldstr, "part", OpCodes.Ret),
            typeof(Dial).GetMethod("Read")!);
        part.DefineMethodOverride(Define(part, "Ten", NewVirtual, typeof(long), Type.EmptyTypes, OpCodes.Ldc_I4, 10, OpCodes.Conv_I8, OpCodes.Ret),
            typeof(IGauge<long>).GetMethod("Read")!);
        Type live = digital.CreateType();
        var whole = (Meter)Activator.CreateInstance(live)!;
        var nested = (Meter)Activator.CreateInstance(part.CreateType())!;
        spare.CreateType();

        nested.Count(out int number);
        nested.Count(out string text);
        Console.WriteLine("slots " + nested.Show(new Valve.State()) + "," + nested.Show(new Pump.State()) + "," + number + "," + text
            + "," + nested + "," + nested.Local(CultureInfo.InvariantCulture) + "," + nested.Wait(Task.FromResult(6)).Result);
        Func<string> read = ((IGauge<string>)nested).Read;
        Func<string> say = nested.ToString!, speak = nested.Read;
        Console.WriteLine("interface " + Measure<string>(whole) + " " + Measure<int>(whole) + " " + Measure<string>(nested) + " "
            + Measure(new Counter()) + " " + read.Method.DeclaringType + " " + live.GetInterfaces().Length + " " + say.Method.DeclaringType);
        Console.WriteLine("mapped " + Measure<long>(whole) + " " + Measure<long>(nested) + " " + Measure<short>((IScale)nested) + " "
            + Measure<byte>((IScale)whole) + " " + ((IPanel)whole).Unit() + " " + speak.Method.Name + " " + (read == speak)
            + " " + (Reflected(typeof(Dial), "Read") == Reflected(nested.GetType(), "Speak")));
        Delegate Reflected(Type type, string name) => Delegate.CreateDelegate(typeof(Func<string>), nested, type.GetMethod(name, Type.EmptyTypes)!);
        Console.WriteLine("panel " + ((IPanel)whole).Show(new Valve.State()) + "," + ((IPanel)whole).Show(new Pump.State()));
        Console.WriteLine("parts " + live.GetMethod("Parts")!.Invoke(null, null) + " " + live.GetMethod("Spares")!.Invoke(null, null));

        var level = Dynamic("SetLevel", typeof(int), new[] { typeof(object) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Castclass, live, OpCodes.Ldflda, live.GetField("Level")!,
            OpCodes.Dup, OpCodes.Ldc_I4_3, OpCodes.Stind_I4, OpCodes.Ldind_I4, OpCodes.Ret).CreateDelegate<Func<object, int>>();
        Console.WriteLine("field " + level(nested) + " " + live.GetField("Level")!.GetValue(nested));
        foreach (TypeInfo info in new[] { digital, live.GetTypeInfo() })
            foreach (FieldInfo field in info.DeclaredFields)
                Console.WriteLine("declared " + info.GetDeclaredField(field.Name)!.Name + " " + live.Assembly.GetTypes().Length
                    + " " + live.Assembly.IsDynamic + " " + typeof(Dial).Assembly.IsDynamic);
    }

    private static void Proxies()
    {
        ICalculator calculator = DispatchProxy.Create<ICalculator, CallLog>();
        Console.WriteLine(calculator.Add(2, 3) + " " + calculator.Join("a", 'b'));
        Console.WriteLine(calculator.Distinct(new[] { 4, 5, 4 }).Count);
        calculator.Reset();
        Console.WriteLine(calculator is CallLog);
        Console.WriteLine(1.5.ToString("N1", DispatchProxy.Create<IFormatProvider, CallLog>()));
    }

    public static Cell Lower(Cell cell, int? by) => new Cell(cell.Row - (by ?? 1), "lower");

    // Struct values as field, local, argument, result and array element.
    private static void Values()
    {
        Type[] parameters = { typeof(Cell), typeof(DateTime) };
        TypeBuilder type = Module("Grids").DefineType("Emitted.Grid", TypeAttributes.Public, typeof(object), new[] { typeof(IGrid) });
        FieldBuilder kept = type.DefineField("_kept", typeof(Cell), FieldAttributes.Private);
        FieldBuilder stamp = type.DefineField("Stamp", typeof(DateTime), FieldAttributes.Public);
        MethodBuilder swap = type.DefineMethod("Swap", NewVirtual, typeof(Cell), parameters);
        ILGenerator il = swap.GetILGenerator();
        LocalBuilder old = il.DeclareLocal(typeof(Cell));
        Emit(il, OpCodes.Ldarg_0, OpCodes.Ldfld, kept, OpCodes.Stloc, old, OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Stfld, kept,
            OpCodes.Ldarg_0, OpCodes.Ldarg_2, OpCodes.Ldc_I4, 90, OpCodes.Conv_R8,
            OpCodes.Call, typeof(TimeSpan).GetMethod("FromMinutes", new[] { typeof(double) })!,
            OpCodes.Call, typeof(DateTime).GetMethod("op_Addition", new[] { typeof(DateTime), typeof(TimeSpan) })!,
            OpCodes.Stfld, stamp, OpCodes.Ldloc, old, OpCodes.Ret);
        Type live = type.CreateType();
        var grid = (IGrid)Activator.CreateInstance(live)!;
        var day = new DateTime(2026, 1, 2);
        Console.WriteLine("interface " + grid.Swap(new Cell(1, "first"), day) + " " + grid.Swap(new Cell(2, "second"), day)
            + " " + ((DateTime)live.GetField("Stamp")!.GetValue(grid)!).ToString("yyyy-MM-dd HH:mm"));

        // The shifted local is a copy, so the array keeps the old value.
        var rotate = new DynamicMethod("Rotate", typeof(Cell), new[] { typeof(Cell[]) }, typeof(ReflectionEmitProbe));
        il = rotate.GetILGenerator();
        LocalBuilder first = il.DeclareLocal(typeof(Cell));
        Emit(il, OpCodes.Ldarg_0, OpCodes.Ldc_I4_0, OpCodes.Ldelem, typeof(Cell), OpCodes.Stloc, first,
            OpCodes.Ldarg_0, OpCodes.Ldc_I4_0, OpCodes.Ldarg_0, OpCodes.Ldc_I4_1, OpCodes.Ldelem, typeof(Cell), OpCodes.Stelem, typeof(Cell),
            OpCodes.Ldarg_0, OpCodes.Ldc_I4_1, OpCodes.Ldloc, first, OpCodes.Stelem, typeof(Cell),
            OpCodes.Ldloca, first, OpCodes.Ldc_I4, 10, OpCodes.Call, typeof(Cell).GetMethod("Shift")!, OpCodes.Pop, OpCodes.Ldloc, first, OpCodes.Ret);
        var cells = new[] { new Cell(3, "left"), new Cell(4, "right") };
        Console.WriteLine("array " + rotate.CreateDelegate<Func<Cell[], Cell>>()(cells) + " " + cells[0] + " " + cells[1]);

        var push = Dynamic("Push", typeof(int), new[] { typeof(Cell).MakeByRefType(), typeof(int) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Constrained, typeof(Cell), OpCodes.Callvirt, typeof(IShift).GetMethod("Shift")!, OpCodes.Ret)
            .CreateDelegate<CellShift>();
        try
        {
            Console.WriteLine("constrained " + push(ref cells[0], 2));
            push(ref cells[0], -9);
        }
        catch (InvalidOperationException error)
        {
            Console.WriteLine("thrown " + error.Message + " " + cells[0]);
        }

        // A compiled target, called with a nullable the IL builds.
        var lower = Dynamic("Lower", typeof(Cell), new[] { typeof(CellMap), typeof(Cell) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldc_I4_2, OpCodes.Newobj, typeof(int?).GetConstructor(new[] { typeof(int) })!,
            OpCodes.Callvirt, typeof(CellMap).GetMethod("Invoke")!, OpCodes.Ret).CreateDelegate<Func<CellMap, Cell, Cell>>();
        var raise = Dynamic("Raise", typeof(Cell), new[] { typeof(Cell), typeof(int?) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldfld, typeof(Cell).GetField("Row")!, OpCodes.Ldarga, (short)1,
            OpCodes.Call, typeof(int?).GetMethod("GetValueOrDefault", Type.EmptyTypes)!, OpCodes.Add, OpCodes.Ldstr, "raised",
            OpCodes.Newobj, typeof(Cell).GetConstructor(new[] { typeof(int), typeof(string) })!, OpCodes.Ret).CreateDelegate<CellMap>();
        Console.WriteLine("delegate " + lower(Lower, cells[0]) + " " + raise(cells[0], 5) + " " + raise(cells[0], null));

        // The overrides take the same slot, and a mark whose simple name is the same.
        ModuleBuilder keepers = Module("Keepers");
        object valve = Keep(keepers, new Valve.Mark { Depth = 3 });
        object pump = Keep(keepers, new Pump.Mark { Width = 6 });
        object hose = Keep(keepers, new Hose.Mark());
        object task = Keep(keepers, Task.FromResult(4));
        Console.WriteLine("nested " + valve + " " + ((Valve.Mark)valve).Depth + " " + pump + " " + ((Pump.Mark)pump).Width + " " + hose
            + " " + ((Task<int>)task).Result);

        var same = Dynamic("Same", typeof(RuntimeTypeHandle), new[] { typeof(RuntimeTypeHandle) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ret).CreateDelegate<Func<RuntimeTypeHandle, RuntimeTypeHandle>>();
        Console.WriteLine("handle " + Type.GetTypeFromHandle(same(typeof(Cell).TypeHandle)));

        var price = Dynamic("Price", typeof(decimal), new[] { typeof(decimal), typeof(decimal) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Call, typeof(decimal).GetMethod("op_Multiply", new[] { typeof(decimal), typeof(decimal) })!, OpCodes.Ret)
            .CreateDelegate<Func<decimal, decimal, decimal>>();
        Console.WriteLine("decimal " + price(1.25m, 3m));

        var equal = Dynamic("Equal", typeof(bool), new[] { typeof(IEqualityComparer<int?>), typeof(int?), typeof(int?) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldarg_1, OpCodes.Ldarg_2, OpCodes.Callvirt, typeof(IEqualityComparer<int?>).GetMethod("Equals")!, OpCodes.Ret)
            .CreateDelegate<Func<IEqualityComparer<int?>, int?, int?, bool>>();
        Console.WriteLine("comparer " + equal(EqualityComparer<int?>.Default, 4, 4) + " " + equal(EqualityComparer<int?>.Default, 4, null));

        var kind = Dynamic("Kind", typeof(Type), new[] { typeof(object) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Unbox, typeof(int?), OpCodes.Constrained, typeof(int?),
            OpCodes.Callvirt, typeof(object).GetMethod("GetType")!, OpCodes.Ret).CreateDelegate<Func<object?, Type>>();
        try
        {
            Console.WriteLine("nullable " + kind(7));
            kind(null);
        }
        catch (NullReferenceException error)
        {
            Console.WriteLine("empty " + error.GetType().Name);
        }

        var larger = Dynamic("Larger", typeof(object), new[] { typeof(Crate<string>.Size) }, typeof(ReflectionEmitProbe),
            OpCodes.Ldarg_0, OpCodes.Ldc_I4_1, OpCodes.Add, OpCodes.Box, typeof(Crate<string>.Size), OpCodes.Ret)
            .CreateDelegate<Func<Crate<string>.Size, object>>();
        object large = larger(Crate<string>.Size.Small);
        Console.WriteLine("enum " + large + " " + large.GetType());
    }

    // The runtime makes these objects itself, so newobj must not hand their constructors one.
    private static void RuntimeOwned()
    {
        var repeat = Dynamic("Repeat", typeof(string), new[] { typeof(char), typeof(int) }, typeof(ReflectionEmitProbe), OpCodes.Ldarg_0, OpCodes.Ldarg_1,
            OpCodes.Newobj, typeof(string).GetConstructor(new[] { typeof(char), typeof(int) })!, OpCodes.Ret).CreateDelegate<Func<char, int, string>>();
        var wrap = Dynamic("Wrap", typeof(Exception), new[] { typeof(string), typeof(Exception) }, typeof(ReflectionEmitProbe), OpCodes.Ldarg_0, OpCodes.Ldarg_1,
            OpCodes.Newobj, typeof(Exception).GetConstructor(new[] { typeof(string), typeof(Exception) })!, OpCodes.Ret).CreateDelegate<Func<string, Exception, Exception>>();
        var copy = Dynamic("Copy", typeof(object), new[] { typeof(Array) }, typeof(ReflectionEmitProbe), OpCodes.Ldarg_0,
            OpCodes.Callvirt, typeof(Array).GetMethod("Clone")!, OpCodes.Ret).CreateDelegate<Func<Array, object>>();
        Exception outer = wrap("outer", new InvalidOperationException("inner"));
        Console.WriteLine("runtime-owned " + repeat('x', 3) + " " + outer.Message + " " + outer.InnerException!.Message + " " + ((int[])copy(new[] { 8 }))[0]);
    }

    private static object Keep<T>(ModuleBuilder module, T value)
    {
        TypeBuilder type = module.DefineType("Emitted." + typeof(T).FullName!.Split('[')[0], TypeAttributes.Public, typeof(Shelf<T>.Keeper<int>));
        type.DefineDefaultConstructor(MethodAttributes.Public);
        Define(type, "Keep", Override, typeof(object), new[] { typeof(T), typeof(int) }, OpCodes.Ldarg_1, OpCodes.Box, typeof(T), OpCodes.Ret);
        return ((Shelf<T>.Keeper<int>)Activator.CreateInstance(type.CreateType())!).Keep(value, 1);
    }

    private static void Refuse(string what, Action generate)
    {
        try
        {
            generate();
            Console.WriteLine(what + ": accepted");
        }
        catch (Exception error)
        {
            Console.WriteLine(what + ": " + Describe(error));
        }
    }

    public static void Refusals()
    {
        ModuleBuilder module = Module("Refused");
        Refuse("generic type", () =>
        {
            TypeBuilder type = module.DefineType("Emitted.Generic", TypeAttributes.Public);
            type.DefineGenericParameters("T");
            type.CreateType();
        });
        Refuse("enum", () => module.DefineEnum("Emitted.Tone", TypeAttributes.Public, typeof(int)));
        Refuse("interface", () => module.DefineType("Emitted.IThing",
            TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract).CreateType());
        // Code shared by the reference types cannot say which Read it calls.
        Refuse("shared code", () =>
        {
            TypeBuilder type = module.DefineType("Emitted.Twin", TypeAttributes.Public, typeof(Meter), new[] { typeof(IGauge<Token>) });
            Define(type, "Read", NewVirtual, typeof(Token), Type.EmptyTypes, OpCodes.Ldnull, OpCodes.Ret);
            Measure((IGauge<Token>)Activator.CreateInstance(type.CreateType())!);
        });
        Refuse("attributes", () =>
        {
            TypeBuilder type = module.DefineType("Emitted.Marked", TypeAttributes.Public);
            Define(type, "Run", Static, typeof(void), Type.EmptyTypes, OpCodes.Ret).SetCustomAttribute(
                new CustomAttributeBuilder(typeof(ObsoleteAttribute).GetConstructor(Type.EmptyTypes)!, Array.Empty<object>()));
            type.CreateType().GetMethod("Run")!.GetCustomAttributes(false);
        });
    }
}
