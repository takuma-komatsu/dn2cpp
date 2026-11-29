using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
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
}
