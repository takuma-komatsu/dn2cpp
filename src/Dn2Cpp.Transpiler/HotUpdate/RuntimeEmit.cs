using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using ReflectedMethod = System.Reflection.MethodInfo;
using ReflectedModule = System.Reflection.Module;

namespace Dn2Cpp;

/// <summary>Reflection.Emit in an image that carries the runtime converter. The transpiler
/// routes the CoreLib members of <c>CoreIntrinsics.s_runtimeEmitBodies</c> here; every other
/// builder member runs its own CoreLib or System.Reflection.Emit body.</summary>
internal static class RuntimeEmit
{
    /// <summary>Builders name each other across images, so one lock covers all of them.</summary>
    internal static readonly object Gate = new();

    private static readonly ConditionalWeakTable<DynamicMethod, EmitMethod> s_methods = new();
    private static ModuleBuilder? s_dynamicMethods;

    internal static AssemblyBuilder DefineDynamicAssembly(AssemblyName name, AssemblyBuilderAccess access) =>
        DefineDynamicAssembly(name, access, null);

    internal static AssemblyBuilder DefineDynamicAssembly(AssemblyName name, AssemblyBuilderAccess access,
        IEnumerable<CustomAttributeBuilder>? assemblyAttributes)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (access is not (AssemblyBuilderAccess.Run or AssemblyBuilderAccess.RunAndCollect))
            throw new ArgumentException($"Illegal enum value: {(int)access}.", nameof(access));
        var assembly = new EmitAssembly(name);
        if (assemblyAttributes is not null)
            foreach (var attribute in assemblyAttributes)
                assembly.SetCustomAttribute(attribute);
        return assembly;
    }

    /// <summary>Follows the engine's own completion, which returns the builder. A builder the
    /// program persists itself keeps that result.</summary>
    internal static TypeInfo CreateTypeInfo(TypeBuilder builder, TypeInfo created)
    {
        lock (Gate)
        {
            return EmitUnit.Of(builder.Module) is { } unit ? unit.Create(builder, created) : created;
        }
    }

    // The engine asks about its own module only, but an operand can be built in any.
    internal static bool ContainsTypeBuilder(ModuleBuilder module, Type[] genericArguments) =>
        AnyBuilt(genericArguments);

    // The engine writes a member of a closed generic type under its open signature. An image
    // loaded here binds the member itself, so the definition needs no metadata.
    internal static MemberInfo GetOriginalMember(ModuleBuilder module, MemberInfo member)
    {
        var declaring = member.DeclaringType!;
        return EmitUnit.Of(module) is null && declaring.IsConstructedGenericType && !IsBuilt(declaring)
            ? declaring.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs(member) : member;
    }

    private static bool AnyBuilt(Type[] types)
    {
        foreach (var type in types)
            if (IsBuilt(type))
                return true;
        return false;
    }

    private static bool IsBuilt(Type type) =>
        type is TypeBuilder or EnumBuilder or GenericTypeParameterBuilder
        || (type.HasElementType ? IsBuilt(type.GetElementType()!)
            : type.IsConstructedGenericType && (IsBuilt(type.GetGenericTypeDefinition())
                || AnyBuilt(type.GetGenericArguments())));

    internal static ReflectedModule GetDynamicMethodsModule()
    {
        lock (Gate)
        {
            return s_dynamicMethods ??= new EmitAssembly(new AssemblyName(EmitMethod.AssemblyName))
                .DefineDynamicModule(EmitModule.ManifestName);
        }
    }

    internal static ReflectedModule? GetRuntimeModuleFromModule(ReflectedModule? module) => module;

    internal static bool IsInterface(Type type) => type.IsInterface;

    internal static string ToString(DynamicMethod method)
    {
        var text = new StringBuilder(NameOf(method.ReturnType)).Append(' ').Append(method.Name).Append('(');
        var parameters = MethodOf(method).Parameters;
        for (int i = 0; i < parameters.Length; i++)
        {
            var type = parameters[i].ParameterType;
            if (i != 0)
                text.Append(", ");
            text.Append(type.IsByRef ? NameOf(type).TrimEnd('&') + " ByRef" : NameOf(type));
        }
        return text.Append(')').ToString();

        // A member's text names these types without their namespace.
        static string NameOf(Type type)
        {
            var root = type;
            while (root.HasElementType)
                root = root.GetElementType()!;
            return root.IsPrimitive || root.IsNested || root == typeof(void) ? type.Name : type.ToString();
        }
    }

    private static EmitMethod MethodOf(DynamicMethod method) =>
        s_methods.GetValue(method, static owner => new EmitMethod(owner));

    internal static ParameterInfo[] GetParameters(DynamicMethod method) => GetParametersAsSpan(method).ToArray();

    internal static ReadOnlySpan<ParameterInfo> GetParametersAsSpan(DynamicMethod method) => MethodOf(method).Parameters;

    internal static ParameterInfo GetReturnParameter(DynamicMethod method) =>
        new EmitParameter(method, method.ReturnType, -1);

    internal static ParameterBuilder? DefineParameter(DynamicMethod method, int position,
        ParameterAttributes attributes, string? parameterName)
    {
        var parameters = MethodOf(method).Parameters;
        if (position < 0 || position > parameters.Length)
            throw new ArgumentOutOfRangeException("The specified parameter index is not in range.");
        if (position > 0)
            ((EmitParameter)parameters[position - 1]).Define(attributes, parameterName);
        return null;
    }

    /// <summary>The builder that stands for a DynamicMethod in another method's IL.</summary>
    internal static MethodBuilder BodyOf(DynamicMethod method)
    {
        lock (Gate)
        {
            return MethodOf(method).Body;
        }
    }

    internal static ILGenerator GetILGenerator(DynamicMethod method, int streamSize)
    {
        lock (Gate)
        {
            return MethodOf(method).GetILGenerator(streamSize);
        }
    }

    internal static DynamicILInfo GetDynamicILInfo(DynamicMethod method) =>
        throw new NotSupportedException("DynamicMethod.GetDynamicILInfo is not supported; emit the body with GetILGenerator");

    internal static Delegate CreateDelegate(DynamicMethod method, Type delegateType, object? target) =>
        Bake(method).CreateDelegate(delegateType, target);

    internal static object? Invoke(DynamicMethod method, object? obj, BindingFlags invokeAttr, Binder? binder,
        object?[]? parameters, CultureInfo? culture) =>
        Bake(method).Invoke(null, invokeAttr, binder, parameters, culture);

    private static ReflectedMethod Bake(DynamicMethod method)
    {
        lock (Gate)
        {
            return MethodOf(method).Bake();
        }
    }

    /// <summary>Whether a type is not part of the base image: emitted, or still a builder.</summary>
    internal static bool IsEmitted(Type type) => IsBuilt(type) || EmitUnit.IsLive(type);

    internal static string? AncestorOf(Type type) => EmitUnit.AncestorOf(type);

    /// <summary>The live counterpart of a builder, or the operand itself while it has none.</summary>
    internal static object Live(object operand) => operand switch
    {
        TypeBuilder type => EmitUnit.Of(type.Module)?.TypeOf(type) ?? operand,
        MethodBuilder method => EmitUnit.Of(method.Module)?.MethodOf(method) ?? operand,
        ConstructorBuilder constructor => EmitUnit.Of(constructor.Module)?.ConstructorOf(constructor) ?? operand,
        FieldBuilder field => EmitUnit.Of(field.Module)?.FieldOf(field) ?? operand,
        _ => operand,
    };

    /// <summary>What an image holds for an operand: the live member, the handle of a type that
    /// is only declared, or the builder of a member that has no live one yet.</summary>
    internal static object OperandOf(object operand)
    {
        var live = Live(operand);
        return live is TypeBuilder type && EmitUnit.Of(type.Module) is { } unit ? unit.Declare(type) : live;
    }

    internal static TypeLoadException NotCreated(object pending)
    {
        var type = pending as Type ?? ((MemberInfo)pending).DeclaringType!;
        return new TypeLoadException($"Could not load type '{type.FullName}' from assembly '{type.Assembly.FullName}'.");
    }

    /// <summary>Called by the interpreter when it first executes an import that was still a
    /// builder when its image was loaded, or the handle of a type that is only declared.</summary>
    internal static object Resolve(object pending)
    {
        lock (Gate)
        {
            if (pending is MethodBuilder body && EmitUnit.Of(body.Module)?.Method is { } method)
                return method.Bake();
            if (pending is Type type)
                pending = EmitUnit.BuilderOf(type) ?? throw new InvalidOperationException($"Emit: {type} is not usable yet");
            var live = Live(pending);
            if (!ReferenceEquals(live, pending))
                return live;
        }
        // TypeBuilder.GetMethod and MakeGenericMethod make stand-ins, which nothing completes.
        if (pending is MemberInfo member and not (Type or MethodBuilder or ConstructorBuilder or FieldBuilder))
            throw new NotSupportedException(
                $"Emitted code: {member.DeclaringType}.{member.Name} is generic over a type builder, which is not supported yet");
        throw NotCreated(pending);
    }
}

/// <summary>The runtime's half of Reflection.Emit. The transpiler lowers each call to a
/// runtime function, so these bodies never run.</summary>
internal static class EmitRuntime
{
    /// <summary>The image's ABI manifest, the same string object on every call.</summary>
    internal static string Manifest() => throw new PlatformNotSupportedException();

    internal static ulong AbiHash() => throw new PlatformNotSupportedException();

    /// <summary>Closes a definition as a live type already does. Trimming can have removed the
    /// constraints Type.MakeGenericType checks.</summary>
    internal static Type MakeGenericType(Type definition, Type[] arguments) => throw new PlatformNotSupportedException();

    /// <summary>Makes the handle of a type that is not created yet.</summary>
    internal static Type Declare(string name) => throw new PlatformNotSupportedException();

    /// <summary>Loads a converted image and returns its types in table order. A type with an
    /// entry in <paramref name="declared"/> keeps that handle.</summary>
    internal static Type[] Load(byte[] image, object?[] bindings, int[] fields, int[] types, string[] names,
        Type?[] declared) => throw new PlatformNotSupportedException();

    /// <summary>Makes delegates over <paramref name="live"/> report <paramref name="identity"/>
    /// as their method.</summary>
    internal static void SetIdentity(ReflectedMethod live, ReflectedMethod identity) => throw new PlatformNotSupportedException();
}
