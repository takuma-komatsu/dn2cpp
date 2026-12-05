#nullable enable
using System;
using System.Reflection;
using Holder = RuntimeHandleRelationSubset.Holder;

namespace ReflectInvoke;

internal static class TypeInfoDispatchSubset
{
    // A real TypeDelegator override must win over the native TypeInfo route.
    private sealed class DeclaredMethodView : TypeDelegator
    {
        internal DeclaredMethodView() : base(typeof(Holder)) { }
        public override Type AsType() => typeof(Holder);
        public override MethodInfo? GetDeclaredMethod(string name) => typeof(Holder).GetMethod(nameof(Holder.Method));
    }

    internal static void Run()
    {
        var info = typeof(Holder).GetTypeInfo();
        Test("TypeInfo.AsType identity", ReferenceEquals(info.AsType(), typeof(Holder)));
        Test("TypeInfo declared method", info.GetDeclaredMethod(nameof(Holder.Method))?.Name == nameof(Holder.Method));
        Test("TypeInfo excludes inherited method", info.GetDeclaredMethod(nameof(ToString)) is null);
        foreach (var property in info.DeclaredProperties)
            Console.WriteLine("TypeInfo declared property: " + property.Name);

        var method = typeof(TypeInfo).GetMethod(nameof(TypeInfo.GetDeclaredMethod))!;
        foreach (TypeInfo receiver in new TypeInfo[] { info, new DeclaredMethodView() })
        {
            Func<string, MethodInfo?> find = receiver.GetDeclaredMethod;
            Console.WriteLine("TypeInfo declared dispatch: " + find(nameof(ToString))?.Name + "/"
                + ((MethodInfo?)method.Invoke(receiver, new object[] { nameof(ToString) }))?.Name);
        }

        // RuntimeType's override consults the argument's virtual AsType.
        Func<TypeInfo?, bool> accepts = info.IsAssignableFrom;
        Test("TypeInfo assignability override", accepts(new DeclaredMethodView()) && !accepts(null));
    }

    private static void Test(string label, bool value) => Console.WriteLine(label + ": " + value);
}
