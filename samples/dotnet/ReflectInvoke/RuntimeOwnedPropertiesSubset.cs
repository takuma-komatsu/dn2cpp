#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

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

    private sealed class Reworded : Exception { public override string Message => "reworded"; }

    private sealed class Echo : IFormatProvider { public object? GetFormat(Type? type) => type; }

    public static void Pick(object value) { }
    public static void Pick(Exception value) { }

    private interface IPick<T> { void Pick(object value); void Pick(Exception value); }

    // Each lookup names one member of a type whose type-info the runtime owns.
    internal static void RunNamedMembers()
    {
        PropertyInfo message = typeof(Exception).GetProperty("Message")!;
        Console.WriteLine($"runtime Exception.Message: {message.GetValue(new Exception("set"))}/{message.GetValue(new Reworded())}");
        ConstructorInfo wrap = typeof(Exception).GetConstructor(new[] { typeof(string), typeof(Exception) })!;
        var wrapped = (Exception)wrap.Invoke(new object[] { "outer", new Reworded() });
        Console.WriteLine($"runtime {wrap}: {wrapped.Message}/{wrapped.InnerException!.Message}");
        // No candidate names these argument types: the default binder picks the most specific one that admits them.
        var bound = typeof(Exception).GetConstructor(new[] { typeof(string), typeof(Reworded) });
        var compare = typeof(string).GetMethod("CompareTo", new[] { typeof(Reworded) });
        Console.WriteLine($"runtime bound: {ReferenceEquals(bound, wrap)}/{compare}/{typeof(RuntimeOwnedPropertiesSubset).GetMethod(nameof(Pick), new[] { typeof(Reworded) })}"
            + $"/{typeof(IPick<>).GetMethod("Pick", new[] { typeof(Reworded) })}");
        ConstructorInfo empty = typeof(StringBuilder).GetConstructor(Type.EmptyTypes)!;
        Console.WriteLine($"runtime {empty}: {((StringBuilder)empty.Invoke(null)).Append("built")}");
        ConstructorInfo repeat = typeof(string).GetConstructor(new[] { typeof(char), typeof(int) })!;
        Console.WriteLine($"runtime {repeat}: {repeat.Invoke(new object[] { 'x', 3 })}/{typeof(string).GetMethod(".ctor") is null}");
        ConstructorInfo source = typeof(TaskCompletionSource<short>).GetConstructor(Type.EmptyTypes)!;
        Console.WriteLine($"runtime source {source}: {source.Invoke(null).GetType()}/{Activator.CreateInstance(typeof(TaskCompletionSource<byte>))!.GetType()}");
        Console.WriteLine($"runtime closed: {Made<ThreadLocal<byte>>().Value}/{((ThreadLocal<byte>)Activator.CreateInstance(typeof(ThreadLocal<byte>), true)!).Value}"
            + $"/{Made<TaskCompletionSource<char>>().Task.IsCompleted}");
        const BindingFlags folded = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
        Console.WriteLine($"runtime source members: {typeof(TaskCompletionSource<short>).GetMethod("ToString", Type.EmptyTypes)!.DeclaringType}"
            + $"/{typeof(TaskCompletionSource<short>).GetMethod("trysetcanceled", folded, Type.EmptyTypes)}");
        // The members that hide none of Object's have no rows here.
        Console.WriteLine($"runtime inherited: {typeof(Tuple<short, int>).GetMethod("GetType")}");
        FieldInfo none = typeof(Type).GetField("EmptyTypes")!;
        Console.WriteLine($"runtime {none}: {ReferenceEquals(none.GetValue(null), Type.EmptyTypes)}");
        MethodInfo format = typeof(IFormatProvider).GetMethod("GetFormat")!;
        Console.WriteLine($"runtime {format}: {format.Invoke(new Echo(), new object[] { typeof(int) })}/"
            + ReferenceEquals(format.Invoke(NumberFormatInfo.InvariantInfo, new object[] { typeof(NumberFormatInfo) }), NumberFormatInfo.InvariantInfo));
        MethodInfo clone = typeof(Array).GetMethod("Clone")!;
        Console.WriteLine($"runtime {clone}: {((int[])clone.Invoke(new[] { 4, 5 }, null)!)[1]}");
    }

    private static T Made<T>() where T : new() => new();

    // An owner that lists only selected members lists them for each kind of type-info: an
    // opaque class, a runtime-owned one and a closed intrinsic one.
    internal static void RunSelectedMembers()
    {
        PropertyInfo length = typeof(Array).GetProperty("Length")!;
        Console.WriteLine($"selected {length}: {length.GetValue(new long[3])}");
        MethodInfo empty = typeof(Array).GetMethod("Empty")!;
        Console.WriteLine($"selected {empty}: {empty.MakeGenericMethod(typeof(Guid)).Invoke(null, null)}");
        MethodInfo fromResult = typeof(ValueTask).GetMethod("FromResult")!;
        Console.WriteLine($"selected {fromResult}: {((ValueTask<Guid>)fromResult.MakeGenericMethod(typeof(Guid)).Invoke(null, new object[] { Guid.Empty })!).Result}");
        MethodInfo saturate = typeof(byte).GetMethod("CreateSaturating")!;
        Console.WriteLine($"selected {saturate}: {saturate.MakeGenericMethod(typeof(int)).Invoke(null, new object[] { 300 })}");
        object? missing = typeof(Type).GetField("Missing")!.GetValue(null);
        Console.WriteLine($"selected Type fields: {typeof(Type).GetField("Delimiter")!.GetValue(null)}/{ReferenceEquals(missing, Type.Missing)}");
        // No row reads the runtime's own layout: the lookup refuses, where null would deny the field.
        bool denied;
        try { denied = typeof(Exception).GetField("_message", BindingFlags.Instance | BindingFlags.NonPublic) is null; }
        catch (PlatformNotSupportedException) { denied = false; }
        Console.WriteLine($"selected Exception._message denied: {denied}");
    }

    // Only object.GetType leads to these receivers: a constant name finds the member each of
    // them has, and null still answers for a name it lacks.
    internal static void RunUnknownReceivers()
    {
        foreach (object target in new List<object> { Task.FromResult((short)7).GetAwaiter(), new StringBuilder("text"), new[] { 1, 2 }, TimeSpan.FromSeconds(3) })
        {
            Type type = target.GetType();
            Console.WriteLine($"unknown receiver {type}: {type.GetMethod("GetResult")?.Invoke(target, null)}/{type.GetProperty("IsCompleted")?.GetValue(target)}"
                + $"/{type.GetProperty("Length")?.GetValue(target)}/{type.GetMethod("Negate")?.Invoke(target, null)}/{type.GetMethod("ShouldSerializeText") is null}");
        }

        // A name finds what a level below such a type inherits: from Object, from the base
        // an intrinsic shape omits and from System.Array.
        Console.WriteLine($"members: {typeof(Exception).GetMember("ToString").Length}/{typeof(Type).GetMember("Delimiter").Length}/{typeof(Echo).GetMember("GetHashCode").Length}/{typeof(Unsafe).GetMember("SizeOf").Length}");
        MethodInfo hash = typeof(Task).GetMethod("GetHashCode")!;
        Console.WriteLine($"inherited {hash}: {hash.DeclaringType}/{typeof(Task<short>).GetProperty("IsFaulted")!.GetValue(Task.FromResult((short)1))}"
            + $"/{typeof(int[]).GetProperty("Rank")!.GetValue(new int[1])}/{typeof(StringBuilder).GetMember("Remove").Length}");
    }

    private static sbyte Take(TaskAwaiter<sbyte> awaiter) => awaiter.GetResult();
    private static CancellationTokenRegistration Same(CancellationTokenRegistration registration) => registration;
    private static YieldAwaitable.YieldAwaiter Yielding() => Task.Yield().GetAwaiter();

    // Only the signatures below name these structs: a typeof or a cast would retain
    // the type-info by itself.
    internal static void RunStructs()
    {
        var getAwaiter = typeof(Task<sbyte>).GetMethod("GetAwaiter")!;
        object awaiter = getAwaiter.Invoke(Task.FromResult((sbyte)5), null)!;
        var take = typeof(RuntimeOwnedPropertiesSubset).GetMethod(nameof(Take), BindingFlags.NonPublic | BindingFlags.Static)!;
        Console.WriteLine($"runtime struct result: {awaiter.GetType()}/{awaiter.GetType() == getAwaiter.ReturnType}/{take.Invoke(null, new[] { awaiter })}");

        string refusal = "accepted";
        try { take.Invoke(null, new object[] { 5 }); }
        catch (ArgumentException e) { refusal = e.Message; }
        Console.WriteLine($"runtime struct argument: {refusal}");

        using var source = new CancellationTokenSource();
        var register = typeof(CancellationToken).GetMethod("Register", new[] { typeof(Action) })!;
        object registration = register.Invoke(source.Token, new object[] { (Action)(static () => { }) })!;
        MethodInfo same = typeof(RuntimeOwnedPropertiesSubset).GetMethod(nameof(Same), BindingFlags.NonPublic | BindingFlags.Static)!;
        Console.WriteLine($"runtime handle result: {registration.GetType()}/{registration.GetType() == register.ReturnType}/{registration.Equals(same.Invoke(null, new[] { registration }))}");
        MethodInfo yielding = typeof(RuntimeOwnedPropertiesSubset).GetMethod(nameof(Yielding), BindingFlags.NonPublic | BindingFlags.Static)!;
        Console.WriteLine($"runtime nested result: {yielding.Invoke(null, null)!.GetType()}/{yielding.ReturnType.DeclaringType}");
    }

    public static KeyValuePair<short, byte> Pair => new(3, 4);

    // Only these reads box this pair, so nothing else keeps its overrides.
    internal static void RunLibraryStruct()
    {
        PropertyInfo pair = typeof(RuntimeOwnedPropertiesSubset).GetProperty(nameof(Pair))!;
        object read = pair.GetValue(null)!;
        Console.WriteLine($"library struct result: {read}/{read.Equals(pair.GetValue(null))}/{read.GetHashCode() == pair.GetValue(null)!.GetHashCode()}");
    }

    private static Type Held(object value) => value.GetType();

    // The runtime states what these types report by hand; CoreLib's metadata decides.
    internal static void RunTypeAttributes()
    {
        foreach (Type type in new[]
        {
            typeof(object), typeof(string), typeof(void), typeof(bool), typeof(char), typeof(int), typeof(nint), typeof(double),
            typeof(decimal), typeof(TimeSpan), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly),
            typeof(Type), typeof(int).GetType(), typeof(TypeInfo), typeof(MemberInfo), typeof(MethodBase), typeof(MethodInfo),
            typeof(ConstructorInfo), typeof(FieldInfo), typeof(PropertyInfo), typeof(EventInfo), typeof(ParameterInfo),
            typeof(CustomAttributeData), typeof(Assembly), typeof(Module), Held(typeof(int).Assembly), Held(typeof(int).Module),
            typeof(StackTrace), typeof(StackFrame), typeof(CultureInfo), typeof(NumberFormatInfo), typeof(TextInfo), typeof(ResourceManager),
            typeof(UnmanagedMemoryAccessor), typeof(StringBuilder), typeof(SafeHandle), typeof(SafeHandleZeroOrMinusOneIsInvalid), typeof(Thread), typeof(CountdownEvent),
            typeof(SemaphoreSlim), typeof(Lock), typeof(ReaderWriterLockSlim), typeof(CancellationTokenSource), typeof(Task),
            typeof(TaskFactory), typeof(TaskScheduler), typeof(ParallelLoopState), typeof(ParallelOptions), typeof(ParallelLoopResult),
            typeof(EventWaitHandle), typeof(ManualResetEvent), typeof(AutoResetEvent), typeof(ManualResetEventSlim),
            typeof(Exception), typeof(ApplicationException), typeof(ArithmeticException), typeof(DivideByZeroException), typeof(OverflowException),
            typeof(ArgumentException), typeof(ArgumentNullException), typeof(ArgumentOutOfRangeException), typeof(CultureNotFoundException),
            typeof(DuplicateWaitObjectException), typeof(ArrayTypeMismatchException), typeof(BadImageFormatException), typeof(COMException),
            typeof(FormatException), typeof(IndexOutOfRangeException), typeof(InvalidCastException), typeof(InvalidOperationException),
            typeof(ObjectDisposedException), typeof(InvalidProgramException), typeof(IOException), typeof(DirectoryNotFoundException),
            typeof(FileLoadException), typeof(FileNotFoundException), typeof(PathTooLongException), typeof(KeyNotFoundException),
            typeof(LockRecursionException), typeof(MemberAccessException), typeof(FieldAccessException), typeof(MissingFieldException),
            typeof(MissingMethodException), typeof(NotSupportedException), typeof(PlatformNotSupportedException), typeof(NullReferenceException),
            typeof(OutOfMemoryException), typeof(RankException), typeof(AmbiguousMatchException), typeof(TargetException),
            typeof(TargetInvocationException), typeof(TargetParameterCountException), typeof(ThreadStateException), typeof(TimeoutException),
            typeof(TypeInitializationException), typeof(TypeLoadException), typeof(DllNotFoundException), typeof(EntryPointNotFoundException),
            typeof(UnauthorizedAccessException), typeof(AggregateException), typeof(AmbiguousImplementationException),
            typeof(MissingManifestResourceException), typeof(OperationCanceledException), typeof(SynchronizationLockException),
            typeof(int[]), typeof(string[,]), typeof(Enum), typeof(DayOfWeek), typeof(IDisposable),
        })
            Console.WriteLine($"runtime type {type}: {(int)type.Attributes:x}/{type.IsSealed}/{type.IsAbstract}/{type.BaseType}"
                + $"/{type.IsSubclassOf(typeof(object))}/{type.IsSubclassOf(typeof(ValueType))}");
        // These two miss a base type only where the image does not define it.
        foreach (Type type in new[] { typeof(Timer), typeof(WaitHandle) })
            Console.WriteLine($"runtime type {type}: {(int)type.Attributes:x}/{type.IsSealed}/{type.IsAbstract}");
    }
}
