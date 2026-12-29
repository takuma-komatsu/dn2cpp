using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    internal const string RuntimeEmitGlue = "Dn2Cpp.RuntimeEmit";

    /// <summary>The replacement of a Reflection.Emit member's body, asked by reachability and
    /// by emission.</summary>
    internal CoreIntrinsics.RuntimeEmitBody? RuntimeEmitBodyOf(MethodInfo method) =>
        RuntimeIL && CoreIntrinsics.BrRuntimeEmit.Matches(method) ? CoreIntrinsics.FindRuntimeEmitBody(method) : null;

    /// <summary>The glue method a replaced body calls: the receiver, the declared parameters
    /// and the result of the virtual that runs first.</summary>
    internal MethodInfo? RuntimeEmitTarget(MethodInfo method, CoreIntrinsics.RuntimeEmitBody body) =>
        body.Target is null ? null : ReflectionMember(RuntimeEmitGlue, body.Target,
            body.Parameters + (method.IsStatic ? 0 : 1) + (body.First is null ? 0 : 1));

    internal MethodInfo? RuntimeEmitFirst(MethodInfo method, CoreIntrinsics.RuntimeEmitBody body) =>
        body.First is null ? null : ReflectionMember(method.DeclaringClass.FullName, body.First, 0);

    /// <summary>The glue method the interpreter calls for an import that is still a builder.</summary>
    internal MethodInfo RuntimeEmitResolver => ReflectionMember(RuntimeEmitGlue, "Resolve", 1);

    /// <summary>Whether the program can create types at run time.</summary>
    internal bool RuntimeEmitUsed { get; private set; }

    /// <summary>Whether a module generates IL at run time. What it looks up by reflection is what
    /// that IL calls, and no analysis follows a member into the generated code, so each member a
    /// lookup there selects stays callable. The framework's own generators run only where
    /// RuntimeFeature.IsDynamicCodeSupported holds, except DispatchProxy.</summary>
    internal static bool GeneratesIL(string assemblyName, MetadataReader reader)
    {
        if (PreservationReader.IsFrameworkAssemblyName(assemblyName) && assemblyName != "System.Reflection.DispatchProxy")
            return false;
        foreach (var handle in reader.TypeReferences)
        {
            var type = reader.GetTypeReference(handle);
            if (reader.StringComparer.Equals(type.Namespace, "System.Reflection.Emit")
                && (reader.StringComparer.Equals(type.Name, "ILGenerator")
                    || reader.StringComparer.Equals(type.Name, "DynamicMethod")
                    || reader.StringComparer.Equals(type.Name, "TypeBuilder")))
                return true;
        }
        return false;
    }

    private bool GeneratesIL(Module module) =>
        RuntimeIL && (module.GeneratesIL ??= GeneratesIL(module.AssemblyName, module.Reader));

    private void ReachRuntimeEmitEdges(MethodInfo method, CoreIntrinsics.RuntimeEmitBody body)
    {
        RuntimeEmitUsed = true;
        ReachEntered(RuntimeEmitResolver);
        if (RuntimeEmitFirst(method, body) is { } first)
            ReachUsedVirtual(first);
        if (RuntimeEmitTarget(method, body) is { } target)
            ReachEntered(target);
    }
}
