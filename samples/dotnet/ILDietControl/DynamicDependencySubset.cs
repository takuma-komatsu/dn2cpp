using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using MemberTypes = System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes;

namespace ILDietControl;

internal static class DynamicDependencySubset
{
    private const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    [DynamicDependency("Read(System.Int32)")]
    [DynamicDependency("Read()", typeof(ByType))]
    [DynamicDependency("Read()", "ILDietControl.DynamicDependencySubset.ByName", "ILDietControl")]
    [DynamicDependency(MemberTypes.PublicMethods, typeof(MaskByType))]
    [DynamicDependency(MemberTypes.PublicMethods, "ILDietControl.DynamicDependencySubset.MaskByName", "ILDietControl")]
    [DynamicDependency("SelectedNested")]
    [DynamicDependency("Read()", typeof(Closed<ClosedArg>))]
    [DynamicDependency(MemberTypes.PublicMethods, typeof(Closed<MaskGenericArg>))]
    [DynamicDependency(MemberTypes.PublicMethods, typeof(MaskArrayElement[]))]
    [DynamicDependency(MemberTypes.Interfaces, typeof(MaskInterfaceTarget))]
    private static int Activate() => 1;

    [DynamicDependency("Read()", typeof(ByField))]
    private static int source = 2;

    [DynamicDependency("Unused()")]
    private static void Inactive() { }

    private static int Unused() => -1;
    private static int Read(int n) => n + 7;
    private static int Read(string n) => n.Length;

    private static class ByType { private static int Read() => 11; }
    private static class ByName { private static int Read() => 13; }
    private static class ByField { private static int Read() => 17; }
    private static class MaskByType
    {
        public static int Read() => 19;
        private static int Unused() => -2;
    }
    private static class MaskByName
    {
        public static int Read() => 23;
        private static int Unused() => -3;
    }

    private class NestedBase { protected static int Read() => 29; }
    private sealed class SelectedNested : NestedBase
    {
        [DynamicDependency("Read()", typeof(FromNestedField))]
        public static int Source = 1;
    }
    private static class FromNestedField { private static int Read() => 31; }

    private sealed class ClosedArg { }
    private static class Closed<T> { public static int Read() => 37; }

    [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
    private sealed class MaskGenericArg { public static int GenericArgumentWitness() => 41; }

    [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
    private sealed class MaskArrayElement { public static int ArrayElementWitness() => 43; }

    private interface IMaskTarget { }

    [DynamicallyAccessedMembers(MemberTypes.PublicMethods)]
    private sealed class MaskInterfaceTarget : IMaskTarget { public static int InterfaceOwnerWitness() => 47; }

    public static void Run()
    {
        string? name = Environment.GetEnvironmentVariable("DN2CPP_DYNAMIC_DEPENDENCY_METHOD");
        if (name is null)
            return;
        int input = Activate() + source;
        var owner = typeof(DynamicDependencySubset).GetMethod(name, Flags, null, [typeof(int)], null)!;
        Console.WriteLine("dynamic dependency=" + InvokePreserved(owner, [input]) + "/"
            + InvokePreserved(typeof(ByType).GetMethod(name, Flags)!) + "/" + InvokePreserved(typeof(ByName).GetMethod(name, Flags)!) + "/"
            + InvokePreserved(typeof(ByField).GetMethod(name, Flags)!) + "/" + InvokePreserved(typeof(MaskByType).GetMethod(name, Flags)!) + "/"
            + InvokePreserved(typeof(MaskByName).GetMethod(name, Flags)!));
        Console.WriteLine("dynamic dependency nested/closed="
            + InvokePreserved(typeof(SelectedNested).GetMethod(name, Flags | BindingFlags.FlattenHierarchy)!) + "/"
            + InvokePreserved(typeof(FromNestedField).GetMethod(name, Flags)!) + "/"
            + InvokePreserved(typeof(Closed<ClosedArg>).GetMethod(name, Flags)!));
    }

    // Keep lookup owners known without making the invoker itself preserve the bodies.
    // DynamicDependency, not a lookup flowing into Invoke, must retain these bodies.
    private static object? InvokePreserved(MethodInfo method, object?[]? args = null) =>
        method.Invoke(null, args);
}
