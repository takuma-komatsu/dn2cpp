using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    /// <summary>Whether the program allocates a reflection class of its own, so a reflection
    /// member's receiver can be one.</summary>
    internal bool ManagedReflection { get; private set; }

    private readonly HashSet<(MethodInfo Method, bool Slot)> _reflectionUses = new();
    private readonly Queue<(MethodInfo Method, bool Slot)> _pendingReflectionUses = new();
    private bool _managedReflectionPending;

    /// <summary>Whether <paramref name="cls"/> is a managed class below a reflection class.</summary>
    private static bool DerivesFromReflectionClass(ClassInfo cls)
    {
        if (cls.IsValueType || cls.IsInterface || CoreIntrinsics.IsReflectionClass(cls.FullName)
            || cls.FullName == "System.RuntimeType" || CoreIntrinsics.RuntimeOwnsTypeInfo(cls))
            return false;
        for (var b = cls.BaseClass; b is not null; b = b.BaseClass)
            if (CoreIntrinsics.IsReflectionClass(b.FullName))
                return true;
        return false;
    }

    private void NoteManagedReflectionClass(ClassInfo cls)
    {
        // TypeDelegator alone keeps the behavior it has without Runtime IL.
        if (ManagedReflection || !RuntimeIL || cls.FullName == "System.Reflection.TypeDelegator"
            || !DerivesFromReflectionClass(cls))
            return;
        ManagedReflection = true;
        _managedReflectionPending = true;
    }

    /// <summary>Whether a reflection member compiles its own IL under its symbol, for managed
    /// receivers. A native handle that enters it leaves through the member's native answer
    /// (<see cref="MethodCompiler"/>).</summary>
    internal bool IsManagedReflectionBody(MethodInfo method) =>
        ManagedReflection && method.Rva != 0 && method.Name != ".ctor"
        && CoreIntrinsics.IsReflectionClass(method.DeclaringClass.FullName)
        && (!method.IsStatic || IsReflectionHelper(method)) && !CoreIntrinsics.CompilesOwnIl(method);

    /// <summary>A static helper that only the IL of its reflection class calls. Assembly's
    /// enter the VM.</summary>
    internal static bool IsReflectionHelper(MethodInfo method) =>
        method.IsStatic && (method.Attributes & System.Reflection.MethodAttributes.MemberAccessMask)
            is System.Reflection.MethodAttributes.Private or System.Reflection.MethodAttributes.Assembly
        && method.Name != ".cctor" && method.DeclaringClass.FullName != "System.Reflection.Assembly";

    internal bool CompilesOwnIl(MethodInfo method) =>
        CoreIntrinsics.CompilesOwnIl(method) || IsManagedReflectionBody(method);

    /// <summary>A static reflection member that dispatches on its Type argument.</summary>
    internal static bool IsManagedTypeQuery(MethodInfo method) =>
        method is { IsStatic: true, Name: "GetTypeCode" } && method.DeclaringClass.FullName == "System.Type";

    /// <summary>The members CoreCLR's runtime class consults when a Type argument is the
    /// program's own, in the order <see cref="MethodCompiler"/> calls them.</summary>
    internal MethodInfo[] ManagedTypeArgumentHelpers(MethodInfo method) =>
        (method.DeclaringClass.FullName, method.Name) switch
        {
            ("System.Type", "Equals") => new[] { ReflectionMember("System.Type", "get_UnderlyingSystemType", 0) },
            ("System.Type", "IsAssignableTo") => new[] { ReflectionMember("System.Type", "IsAssignableFrom", 1) },
            ("System.Type", "IsAssignableFrom") => new[]
            {
                ReflectionMember("System.Type", "get_UnderlyingSystemType", 0),
                ReflectionMember("System.Type", "IsSubclassOf", 1),
                ReflectionMember("System.Type", "ImplementInterface", 1),
            },
            ("System.Type", "GetTypeCode") => new[] { ReflectionMember("System.Type", "GetTypeCodeImpl", 0) },
            ("System.Type", "MakeGenericType") => new[]
                { ReflectionMember("System.Reflection.Emit.TypeBuilderInstantiation", "MakeGenericType", 2) },
            ("System.Reflection.MethodInfo", "MakeGenericMethod") => new[]
                { ReflectionMember("System.Reflection.Emit.MethodBuilderInstantiation", "MakeGenericMethod", 2) },
            _ => Array.Empty<MethodInfo>(),
        };

    private MethodInfo ReflectionMember(string type, string name, int parameters)
    {
        var cls = FindClassByFullName(type) ?? throw new NotSupportedException($"{type} is not loaded");
        EnsureCompleted(cls);
        foreach (var method in cls.Methods)
            if (method.Name == name && method.EnsureSignature().Signature.ParameterTypes.Length == parameters)
                return method;
        throw new NotSupportedException($"{type}.{name} is not available");
    }

    /// <summary>A reflection class's own Object override, which an instance of a managed
    /// subclass inherits.</summary>
    private static bool InheritsReflectionOverride(ClassInfo cls, MethodInfo method) =>
        method.Module.Owner.ManagedReflection && CoreIntrinsics.IsReflectionClass(method.DeclaringClass.FullName)
        && DerivesFromReflectionClass(cls);

    /// <summary>ParameterInfo is the one reflection class whose instance fields its own bodies
    /// share with a subclass. No native handle reaches them.</summary>
    internal bool LaysOutManagedReflectionBase(ClassInfo cls) =>
        ManagedReflection && cls.FullName == "System.Reflection.ParameterInfo";

    /// <summary>The reflection member a call or address token names, or null.</summary>
    internal MethodInfo? ReflectionCallee(Module module, EntityHandle handle, GenericContext ctx)
    {
        switch (handle.Kind)
        {
            case HandleKind.MethodDefinition:
                return module.MethodMap.TryGetValue((MethodDefinitionHandle)handle, out var own)
                    && CoreIntrinsics.IsReflectionClass(own.DeclaringClass.FullName) ? own : null;
            case HandleKind.MemberReference:
                return CoreIntrinsics.IsReflectionClass(MemberRefParentTypeName(module, (MemberReferenceHandle)handle))
                    ? TryResolveReflectionCallee(module, handle, ctx) : null;
            case HandleKind.MethodSpecification:
                return CoreIntrinsics.IsReflectionClass(MethodSpecParentTypeName(module,
                        module.Reader.GetMethodSpecification((MethodSpecificationHandle)handle)))
                    ? TryResolveReflectionCallee(module, handle, ctx) : null;
            default:
                return null;
        }
    }

    private MethodInfo? TryResolveReflectionCallee(Module module, EntityHandle handle, GenericContext ctx)
    {
        try
        {
            return handle.Kind == HandleKind.MethodSpecification
                ? ResolveMethodSpec(module, (MethodSpecificationHandle)handle, ctx)
                : ResolveMemberRefMethod(module, (MemberReferenceHandle)handle, ctx);
        }
        catch (NotSupportedException e) when (!IsMustEscape(e))
        {
            return null;
        }
    }

    private void NoteReflectionCall(Module module, EntityHandle handle, GenericContext ctx, ILOpCode op)
    {
        if (!RuntimeIL || ReflectionCallee(module, handle, ctx) is not { } callee
            || callee.IsStatic && !IsManagedTypeQuery(callee) && !IsReflectionHelper(callee)
            || callee.Name == ".ctor" || IsCanonicalMethod(callee))
            return;
        NoteReflectionUse(callee.EnsureSignature(), callee.IsVirtual && op is ILOpCode.Callvirt or ILOpCode.Ldvirtftn);
    }

    private void NoteReflectionUse(MethodInfo method, bool slot)
    {
        if (_reflectionUses.Add((method, slot)))
            _pendingReflectionUses.Enqueue((method, slot));
    }

    /// <summary>The drain step: once a managed reflection class is allocated, every noted
    /// member, whenever it was scanned, reaches what the dispatch of its call names.</summary>
    private bool ReachPendingManagedReflection()
    {
        if (!ManagedReflection || !_managedReflectionPending && _pendingReflectionUses.Count == 0)
            return false;
        if (_managedReflectionPending)
        {
            _managedReflectionPending = false;
            // The slots used before activation left out the bodies the class inherits from a
            // reflection class.
            foreach (var cls in _allocatedTypeOrder.ToList())
                if (DerivesFromReflectionClass(cls))
                    foreach (var decl in _usedVirtualDecls.ToList())
                        ReachVirtualImpl(cls, decl);
            // A reflected invocation can enter the member's own body even when every
            // allocated subclass overrides it.
            foreach (var method in IntrinsicFtnTargets)
                if (IsManagedReflectionBody(method))
                    NoteReflectionUse(method, slot: false);
        }
        while (_pendingReflectionUses.Count > 0)
        {
            var (method, slot) = _pendingReflectionUses.Dequeue();
            if (slot)
                ReachUsedVirtual(method);
            if (IsManagedReflectionBody(method)
                && (!slot || CoreIntrinsics.NativeReflectionAnswerOf(method.DeclaringClass.FullName, method.Name, out _)
                    == NativeReflectionAnswer.OwnIl))
                ReachIntrinsicTypeMethod(method);
            foreach (var helper in ManagedTypeArgumentHelpers(method))
                if (helper.IsVirtual)
                    ReachUsedVirtual(helper);
                else
                    ReachIntrinsicTypeMethod(helper);
        }
        return true;
    }
}
