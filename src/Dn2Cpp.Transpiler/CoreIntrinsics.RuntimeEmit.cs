namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    /// <summary>One Reflection.Emit member whose body becomes a call to <c>Dn2Cpp.RuntimeEmit</c>
    /// with the receiver first. The parameter count excludes the receiver; a null target is an
    /// empty body. <c>First</c> names the receiver's virtual that runs before the target and
    /// whose result is its last argument.</summary>
    internal sealed class RuntimeEmitBody(string type, string name, int parameters, string? target, string? first = null)
    {
        internal readonly string Type = type;
        internal readonly string Name = name;
        internal readonly int Parameters = parameters;
        internal readonly string? Target = target;
        internal readonly string? First = first;
    }

    private const string EmitNamespace = "System.Reflection.Emit.";

    private static readonly RuntimeEmitBody[] s_runtimeEmitBodies =
    [
        new(EmitNamespace + "AssemblyBuilder", "DefineDynamicAssembly", 2, "DefineDynamicAssembly"),
        new(EmitNamespace + "AssemblyBuilder", "DefineDynamicAssembly", 3, "DefineDynamicAssembly"),
        new(EmitNamespace + "AssemblyBuilder", "EnsureDynamicCodeSupported", 0, null),
        new(EmitNamespace + "TypeBuilder", "CreateTypeInfo", 0, "CreateTypeInfo", "CreateTypeInfoCore"),
        // Builders of another hidden module are builders too.
        new(EmitNamespace + "ModuleBuilderImpl", "ContainsTypeBuilder", 1, "ContainsTypeBuilder"),
        new(EmitNamespace + "ModuleBuilderImpl", "GetOriginalMemberIfConstructedType", 1, "GetOriginalMember"),
        new(EmitNamespace + "DynamicMethod", "GetDynamicMethodsModule", 0, "GetDynamicMethodsModule"),
        // CoreCLR's parameter objects read native metadata.
        new(EmitNamespace + "DynamicMethod", "GetParameters", 0, "GetParameters"),
        new(EmitNamespace + "DynamicMethod", "GetParametersAsSpan", 0, "GetParametersAsSpan"),
        new(EmitNamespace + "DynamicMethod", "get_ReturnParameter", 0, "GetReturnParameter"),
        new(EmitNamespace + "DynamicMethod", "DefineParameter", 3, "DefineParameter"),
        new(EmitNamespace + "DynamicMethod", "ToString", 0, "ToString"),
        new(EmitNamespace + "DynamicMethod", "GetILGenerator", 1, "GetILGenerator"),
        new(EmitNamespace + "DynamicMethod", "GetDynamicILInfo", 0, "GetDynamicILInfo"),
        new(EmitNamespace + "DynamicMethod", "CreateDelegate", 2, "CreateDelegate"),
        new(EmitNamespace + "DynamicMethod", "Invoke", 5, "Invoke"),
        // The DynamicMethod constructors validate their owner and module with these.
        new(EmitNamespace + "RuntimeModuleBuilder", "GetRuntimeModuleFromModule", 1, "GetRuntimeModuleFromModule"),
        new("System.RuntimeType", "get_IsActualInterface", 0, "IsInterface"),
    ];

    /// <summary>CoreCLR's own builders and generators: the runtime-IL glue replaces them, so
    /// they stay cut in every image.</summary>
    private static readonly HashSet<string> s_coreClrEmitTypes = new()
    {
        EmitNamespace + "RuntimeAssemblyBuilder",
        EmitNamespace + "RuntimeConstructorBuilder",
        EmitNamespace + "RuntimeEnumBuilder",
        EmitNamespace + "RuntimeEventBuilder",
        EmitNamespace + "RuntimeFieldBuilder",
        EmitNamespace + "RuntimeGenericTypeParameterBuilder",
        EmitNamespace + "RuntimeILGenerator",
        EmitNamespace + "RuntimeLocalBuilder",
        EmitNamespace + "RuntimeMethodBuilder",
        EmitNamespace + "RuntimeModuleBuilder",
        EmitNamespace + "RuntimeParameterBuilder",
        EmitNamespace + "RuntimePropertyBuilder",
        EmitNamespace + "RuntimeTypeBuilder",
        EmitNamespace + "DynamicILGenerator",
        EmitNamespace + "DynamicILInfo",
        EmitNamespace + "DynamicResolver",
        EmitNamespace + "DynamicScope",
    };

    /// <summary>Whether an image with the runtime converter runs a Reflection.Emit type that
    /// every other image cuts.</summary>
    internal static bool IsRuntimeEmitType(string defFullName) =>
        defFullName.StartsWith(EmitNamespace, StringComparison.Ordinal) && !s_coreClrEmitTypes.Contains(defFullName);

    /// <summary>Whether such an image runs this member: its type runs, or its body is replaced.</summary>
    internal static bool RunsRuntimeEmit(string defFullName, string name)
    {
        if (IsRuntimeEmitType(defFullName))
            return true;
        foreach (var body in s_runtimeEmitBodies)
            if (body.Name == name && body.Type == defFullName)
                return true;
        return false;
    }

    private static bool IsRuntimeEmitBody(MethodInfo method) => FindRuntimeEmitBody(method) is not null;

    internal static RuntimeEmitBody? FindRuntimeEmitBody(MethodInfo method)
    {
        if (method.DeclaringClass.Namespace is not ("System.Reflection.Emit" or "System"))
            return null;
        foreach (var body in s_runtimeEmitBodies)
        {
            if (body.Name != method.Name || body.Type != method.DeclaringClass.FullName)
                continue;
            method.EnsureSignature();
            if (method.Signature.ParameterTypes.Length == body.Parameters)
                return body;
        }
        return null;
    }

    /// <summary>The Reflection.Emit members <c>Dn2Cpp.RuntimeEmit</c> implements. Active only
    /// with the runtime converter, which the row cannot see: every asker goes through
    /// <see cref="Compilation.RuntimeEmitBodyOf"/>.</summary>
    public static readonly MethodDefIntercept BrRuntimeEmit = new(
        InterceptCutKind.BodyReplace, InterceptEmitArm.RuntimeEmitBody,
        extra: static m => IsRuntimeEmitBody(m));
}
