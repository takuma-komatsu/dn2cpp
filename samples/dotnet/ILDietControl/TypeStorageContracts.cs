using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading.Tasks;
using MemberTypes = System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes;

namespace ILDietControl;

internal static class TypeStorageContracts
{
    private sealed class ReturnTarget { public static int Code() => 11; }
    private sealed class StaticTarget { public static int Code() => 13; }
    private sealed class InstanceTarget { public static int Code() => 17; }
    private sealed class GetterTarget { public static int Code() => 19; }
    private sealed class SetterTarget { public static int Code() => 23; }
    private sealed class AutoTarget { public static int Code() => 29; }
    private sealed class ExplicitGetterTarget { public static int Code() => 31; }
    private sealed class ExplicitSetterTarget { public static int Code() => 37; }
    private sealed class ExplicitFieldTarget { public static int Code() => 41; }
    private sealed class InfoReturnTarget { public static int Code() => 43; }
    private sealed class InfoParameterTarget { public static int Code() => 47; }
    private sealed class InfoFieldTarget { public static int Code() => 53; }
    private sealed class InfoPropertyTarget { public static int Code() => 59; }
    private sealed class YieldTarget { public static int Code() => 61; }
    private sealed class YieldElementTarget { public static int Code() => 67; }
    private sealed class AwaitNamedTarget { public override string ToString() => "71"; }
    private class AwaitNoted { [AwaitNote(typeof(AwaitNoteTarget))] public virtual void Read() { } }
    private sealed class AwaitNotedTarget : AwaitNoted { public override void Read() { } }
    private sealed class AwaitNoteTarget { public static int Code() => 73; }
    private sealed class AwaitNoteAttribute([DynamicallyAccessedMembers(MemberTypes.PublicMethods)] Type target) : Attribute
    {
        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type Target { get; } = target;
    }
    private class SharedBase<T> { }
    private sealed class SharedDerived<T> : SharedBase<ILDietControlLib.WantedNoteAttribute> { }
    private static class SharedTarget
    {
        public static int Code(ILDietControlLib.WantedNoteAttribute? note) => 79;
        public static int Code(ILDietControlLib.WantedNoteAttribute? note, int count) => 0;
    }
    private enum Choice { None, One }

    [return: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
    private static Type ReturnType() => typeof(ReturnTarget);

    private sealed class Slots
    {
        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type Instance = null!;

        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type Getter => typeof(GetterTarget);

        private Type saved = null!;

        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type Setter { get => saved; set => saved = value; }

        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type Auto { get; } = typeof(AutoTarget);

        [DynamicallyAccessedMembers(MemberTypes.PublicConstructors)]
        public Type ExplicitGetter
        {
            [return: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
            get => typeof(ExplicitGetterTarget);
        }

        [DynamicallyAccessedMembers(MemberTypes.PublicConstructors)]
        public Type ExplicitSetter
        {
            [param: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
            set => saved = value;
        }

        public Type ReadSaved() => saved;

        [DynamicallyAccessedMembers(MemberTypes.PublicConstructors)]
        [field: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public Type ExplicitField
        {
            [return: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
            get;
        } = typeof(ExplicitFieldTarget);
    }

    private static object? Call(Type type) =>
        type.InvokeMember("Code", BindingFlags.Public | BindingFlags.Static | BindingFlags.InvokeMethod, null, null, null);

    internal static string Run()
    {
        ILDietControlLib.TypeContractStorage.Static = typeof(StaticTarget);
        var slots = new Slots { Instance = typeof(InstanceTarget), Setter = typeof(SetterTarget) };
        string ordinary = $"{Call(ReturnType())}/{Call(ILDietControlLib.TypeContractStorage.Static)}/{Call(slots.Instance)}/{Call(slots.Getter)}/{Call(slots.Setter)}/{Call(slots.Auto)}";
        slots.ExplicitSetter = typeof(ExplicitSetterTarget);
        return $"{ordinary}/{Call(slots.ExplicitGetter)}/{Call(slots.ReadSaved())}/{Call(slots.ExplicitField)}";
    }

    [return: DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
    private static TypeInfo ReturnInfo() => typeof(InfoReturnTarget).GetTypeInfo();

    private static object? CallInfo([DynamicallyAccessedMembers(MemberTypes.PublicMethods)] TypeInfo type) => Call(type);

    private static class InfoSlots
    {
        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public static volatile TypeInfo Field = null!;

        [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
        public static TypeInfo Property { get; set; } = null!;
    }

    internal static IEnumerable<object?> RunInfo()
    {
        bool first = InfoSlots.Field is null;
        InfoSlots.Field = typeof(InfoFieldTarget).GetTypeInfo();
        InfoSlots.Property = typeof(InfoPropertyTarget).GetTypeInfo();
        yield return Call(ReturnInfo());
        yield return CallInfo(typeof(InfoParameterTarget).GetTypeInfo());
        Type type = typeof(YieldTarget);
        Type?[] types = { null, typeof(YieldElementTarget) };
        Type array = typeof(int[]).BaseType!, choice = typeof(Choice).BaseType!;
        yield return Call(InfoSlots.Field);
        yield return Call(InfoSlots.Property);
        yield return type.GetMethod("Code")!.Invoke(null, null);
        yield return types[first ? 1 : 0]!.GetMethod("Code")!.Invoke(null, null);
        yield return CreateAndRead(first).GetAwaiter().GetResult();
        yield return SelectShared<string>().GetAwaiter().GetResult();
        yield return NameRank(first).GetAwaiter().GetResult();
        yield return array.GetProperty("Length")!.GetValue(new int[83]);
        yield return choice.GetMethod("HasFlag")!.Invoke(Choice.One, new object[] { Choice.One });
    }

    private static async Task<object?> CreateAndRead(bool first)
    {
        // More types than a union follows hide neither the type that is named beside them
        // nor what the other variables hold.
        Type?[] types = { null, typeof(bool), typeof(byte), typeof(sbyte), typeof(char), typeof(short), typeof(ushort),
            typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal),
            typeof(string), typeof(object), typeof(Type) };
        MethodInfo noted = typeof(AwaitNotedTarget).GetMethod("Read",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
        object inherit = true;
        await Task.Yield();
        object made = Activator.CreateInstance(types[first ? 0 : 1] ?? typeof(AwaitNamedTarget))!;
        return made + "/" + Call(((AwaitNoteAttribute)noted.GetCustomAttributes((bool)inherit)[0]).Target);
    }

    private static async Task<object?> SelectShared<T>()
    {
        // The body that instantiations share knows nothing of a type with a T, its closed base included.
        Type[] parameters = typeof(SharedDerived<T>).BaseType!.GetGenericArguments();
        Type filter = parameters[0];
        await Task.Yield();
        ParameterInfo noted = typeof(ILDietControlLib.NotedParameter).GetMethod("Read")!.GetParameters()[0];
        return noted.GetCustomAttributes(filter, false).Length + "/"
            + typeof(SharedTarget).GetMethod("Code", parameters)!.Invoke(null, new object?[] { null });
    }

    private static async Task<int> NameRank(bool first)
    {
        // More numbers than a union follows do not hide the rank that is named beside them.
        int bits = (first ? 2 : 0) | (first ? 4 : 0) | (first ? 8 : 0) | (first ? 16 : 0) | (first ? 32 : 0);
        await Task.Yield();
        return typeof(SharedTarget).MakeArrayType(first ? 2 : bits).GetArrayRank();
    }
}
