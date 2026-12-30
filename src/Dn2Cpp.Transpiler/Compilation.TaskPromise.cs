using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

// Even when the getter is reached only by a reflection binding, a missing concrete
// Task type is an invalid input contract, not an unsupported optional callable.
internal sealed class CompletedTaskContractException(string message) : NotSupportedException(message) { }

internal sealed partial class Compilation
{
    internal const string CompletedTaskAccessor = "dn2cpp_cached_completed_task";
    internal ClassInfo? CompletedTaskRuntimeType { get; private set; }

    private Module? CompletedTaskCoreLib(Module caller, EntityHandle handle)
    {
        if (handle.IsNil) return null;
        var reader = caller.Reader;
        var name = handle.Kind switch
        {
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)handle).Name,
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Name,
            _ => default,
        };
        if (name.IsNil || !reader.StringComparer.Equals(name, "get_CompletedTask")
            || DeclaringDefinitionOf(caller, handle) is not ({ AssemblyName: "System.Private.CoreLib" } corelib, var owner))
            return null;
        var definition = corelib.Reader.GetTypeDefinition(owner);
        var names = corelib.Reader.StringComparer;
        if (!names.Equals(definition.Namespace, "System.Threading.Tasks")
            || !(names.Equals(definition.Name, "Task") || names.Equals(definition.Name, "Task`1")))
            return null;
        var sig = handle.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(RawSignatureProvider.Instance, null)
            : reader.GetMemberReference((MemberReferenceHandle)handle).DecodeMethodSignature(RawSignatureProvider.Instance, null);
        if (sig.Header.RawValue != 0 || sig.GenericParameterCount != 0 || sig.ParameterTypes.Length != 0
            || sig.ReturnType != "System.Threading.Tasks.Task")
            throw new CompletedTaskContractException("CoreLib Task.CompletedTask requires its static parameterless Task getter.");
        return corelib;
    }

    private void NoteCompletedTaskRuntimeType(Module caller, EntityHandle handle)
    {
        if (CompletedTaskRuntimeType is not null || CompletedTaskCoreLib(caller, handle) is not { } corelib)
            return;

        TypeDefinitionHandle Definition(string name)
        {
            if (TypeIndex().TryGetValue(("System.Threading.Tasks", name), out var candidates))
                foreach (var (module, definition) in candidates)
                    if (module == corelib) return definition;
            throw new CompletedTaskContractException("CoreLib Task.CompletedTask requires Task<VoidTaskResult> in the loaded CoreLib.");
        }

        var result = GetClass(corelib, Definition("VoidTaskResult"));
        var task = Instantiate(corelib, Definition("Task`1"), [TypeDesc.MakeClass(result)]);
        CompletedTaskRuntimeType = task;
        NoteTypeIdentityClosure(TypeDesc.MakeClass(task));
        NoteIntrinsicInterfaces("System.Threading.Tasks.Task");
    }

    internal bool IsAdoptedCompletedTask(Module caller, EntityHandle handle, TypeDesc result) =>
        result.Class is { } owner && AdoptedAsyncKey(owner) == "System.Threading.Tasks.Task"
        && DeclaringDefinitionOf(caller, handle) is { } definition
        && definition.Module == owner.Module && definition.Handle == owner.Handle;

    internal void RequireCompletedTaskAccessor(Module caller, EntityHandle handle)
    {
        if (CompletedTaskCoreLib(caller, handle) is null || CompletedTaskRuntimeType is null)
            throw new CompletedTaskContractException("CoreLib Task.CompletedTask requires the resolved getter and Task<VoidTaskResult>.");
    }

    internal bool IsTaskExceptionDelegateArgument(TypeDesc argument) => IsReferenceArg(argument);

    internal bool IsTaskSchedulerDelegateArgument(TypeDesc argument, ClassInfo parameter)
    {
        if (argument is not { Kind: TypeKind.Class, IsCanonPlaceholder: false,
            Class: { IsValueType: false, IsInterface: false } actual }) return false;
        var visited = new HashSet<ClassInfo>();
        for (var current = actual; current is not null && visited.Add(current);)
        {
            if (current == parameter) return true;
            var next = EnsureShape(current).BaseClass;
            // Runtime-owned generic shells omit BaseClass, not their metadata ancestry.
            if (next is null && current.IntrinsicCppName is not null && !current.Handle.IsNil)
            {
                var baseType = current.Module.Reader.GetTypeDefinition(current.Handle).BaseType;
                if (!baseType.IsNil)
                    next = ResolveTypeTokenForScan(current.Module, baseType, current.Context)?.Class;
            }
            current = next;
        }
        return false;
    }

    // Task<T> keeps its runtime-owned layout. Lifecycle method shells decode no TPL
    // fields or unrelated signatures and bodies.
    private void CompleteTaskLifecycleMembers(ClassInfo owner)
    {
        var reader = owner.Module.Reader;
        if (owner.IntrinsicCppName == "Dn2CppTaskFactory*")
        {
            foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetFields())
            {
                var field = reader.GetFieldDefinition(handle);
                if (reader.StringComparer.Equals(field.Name, "m_defaultCreationOptions"))
                    owner.Fields.Add(new FieldInfo { DeclaringClass = owner, Name = "m_defaultCreationOptions",
                        Handle = handle, Attributes = field.Attributes });
            }
        }
        foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetMethods())
        {
            var definition = reader.GetMethodDefinition(handle);
            string name = reader.GetString(definition.Name);
            if (owner.IntrinsicCppName == "Dn2CppTaskFactory*"
                ? !(CoreIntrinsicTypeMaps.IsTaskFactoryApmName(name) && CoreIntrinsics.IsTaskFactoryApmSignature(name,
                    definition.DecodeSignature(RawSignatureProvider.Instance, null)))
                : CoreIntrinsics.IsTaskCompletionSourceOwner(owner)
                ? name is not ("SetFromTask" or "TrySetFromTask")
                    && !(CoreIntrinsics.IsTaskExceptionSetterName(name)
                        && CoreIntrinsics.IsTaskExceptionSetterDeclaration(name,
                            definition.DecodeSignature(RawSignatureProvider.Instance, null)))
                : owner.FullName == "System.Threading.Tasks.TaskScheduler"
                ? !(CoreIntrinsics.IsTaskSchedulerMemberName(owner.FullName, name) || CoreIntrinsics.IsManagedTaskEventName(name))
                : !CoreIntrinsics.IsTaskLifecycleCandidate(name, reader.GetBlobReader(definition.Signature))) continue;
            AddShellMethod(owner, handle, definition, name);
        }
    }

    // A runtime-owned generic shell completes only the members its lowering consumes;
    // a member a token names is decoded from its definition when first asked for.
    private static bool IsMethodShell(ClassInfo owner) =>
        owner.IntrinsicCppName is not null && owner.GenericArity > 0 && !owner.Handle.IsNil;

    private bool MaterializeShellMethods(ClassInfo owner, string name, bool ignoreCase = false)
    {
        if (!IsMethodShell(owner))
            return false;
        var reader = owner.Module.Reader;
        bool added = false;
        foreach (var handle in reader.GetTypeDefinition(owner.Handle).GetMethods())
        {
            var definition = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(definition.Name, name, ignoreCase) || owner.MethodByTemplate.ContainsKey(handle)
                || definition.GetGenericParameters().Count != 0)
                continue;
            AddShellMethod(owner, handle, definition, ignoreCase ? reader.GetString(definition.Name) : name);
            added = true;
        }
        return added;
    }

    private void AddShellMethod(ClassInfo owner, MethodDefinitionHandle handle, MethodDefinition definition, string name) =>
        AddShellMethod(CreateShellMethod(owner, handle, definition, name));

    private MethodInfo CreateShellMethod(ClassInfo owner, MethodDefinitionHandle handle, MethodDefinition definition, string name) =>
        new()
        {
            DeclaringClass = owner, Name = name, Handle = handle, Module = owner.Module,
            Context = owner.Context, Attributes = definition.Attributes,
            ImplAttributes = definition.ImplAttributes, Rva = definition.RelativeVirtualAddress,
            PInvoke = ReadPInvoke(owner.Module, definition),
        };

    private static void AddShellMethod(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        owner.Methods.Add(method);
        owner.MethodByTemplate.Add(method.Handle, method);
    }

    internal MethodInfo? TryResolveTaskFactoryApm(Module module, EntityHandle token, GenericContext context)
    {
        var reader = module.Reader;
        var member = token.Kind == HandleKind.MethodSpecification
            ? reader.GetMethodSpecification((MethodSpecificationHandle)token).Method : token;
        if (member.Kind != HandleKind.MemberReference && member.Kind != HandleKind.MethodDefinition) return null;
        var name = CallTargetMethodName(module, member);
        if (name is null || !CoreIntrinsicTypeMaps.IsTaskFactoryApmName(name)
            || DeclaringDefinitionOf(module, member) is not { } owner || owner.Module.AssemblyName != "System.Private.CoreLib") return null;
        var definition = owner.Module.Reader.GetTypeDefinition(owner.Handle);
        var names = owner.Module.Reader.StringComparer;
        if (!names.Equals(definition.Namespace, "System.Threading.Tasks")
            || !(names.Equals(definition.Name, "TaskFactory") || names.Equals(definition.Name, "TaskFactory`1"))) return null;
        var signature = member.Kind == HandleKind.MethodDefinition
            ? reader.GetMethodDefinition((MethodDefinitionHandle)member).DecodeSignature(RawSignatureProvider.Instance, null)
            : reader.GetMemberReference((MemberReferenceHandle)member).DecodeMethodSignature(RawSignatureProvider.Instance, null);
        if (!CoreIntrinsics.IsTaskFactoryApmSignature(name, signature)) return null;
        var target = ResolveMethodHandle(module, token, context);
        return target is not null && CoreIntrinsics.IsTaskFactoryApmBody(target) ? target : null;
    }

    private void NoteUnobservedTaskEventStorage(MethodInfo method)
    {
        var field = method.DeclaringClass.Fields.SingleOrDefault(f =>
            f.Name == "UnobservedTaskException" && f.Attributes == (FieldAttributes.Private | FieldAttributes.Static)
            && CoreIntrinsics.IsUnobservedTaskEventHandler(f.Type))
            ?? throw new NotSupportedException("No exact CoreLib UnobservedTaskException backing field");
        if (IntrinsicManagedStaticFields.Add(field))
            NoteReferencedType(field.Type.Class!);
    }

    internal MethodInfo? TryResolveTaskLifecycleReference(Module module, MemberReferenceHandle handle, GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        string name = reader.GetString(reference.Name);
        if (CoreIntrinsics.IsManagedTaskEventName(name))
        {
            if (reference.Parent.Kind == HandleKind.TypeSpecification
                && reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent)
                    .DecodeSignature(SigProvider, context).Class?.FullName == "System.Threading.Tasks.TaskScheduler")
                throw new NotSupportedException("UnobservedTaskException requires an unmodified CoreLib owner");
            if (MemberRefParentTypeName(module, handle) == "System.Threading.Tasks.TaskScheduler")
            {
                if (reference.Parent.Kind is not (HandleKind.TypeReference or HandleKind.TypeDefinition))
                    throw new NotSupportedException("UnobservedTaskException requires its exact CoreLib owner");
                var target = ResolveMemberRefMethod(module, handle, context);
                var signature = reference.DecodeMethodSignature(SigProvider, context);
                var raw = reader.GetBlobReader(reference.Signature);
                if (!CoreIntrinsics.IsManagedTaskEvent(target)
                    || raw.RemainingBytes < 5 || raw.ReadByte() != 0
                    || !raw.TryReadCompressedInteger(out int count) || count != 2
                    || raw.ReadByte() != (byte)SignatureTypeCode.Void
                    || raw.ReadByte() != (byte)SignatureTypeCode.Object
                    || raw.ReadByte() != 0x12
                    || !raw.TryReadCompressedInteger(out _) || raw.RemainingBytes != 0
                    || signature.Header.RawValue != 0 || signature.GenericParameterCount != 0
                    || signature.RequiredParameterCount != 2
                    || signature.ReturnType != target.Signature.ReturnType
                    || !signature.ParameterTypes.SequenceEqual(target.Signature.ParameterTypes))
                    throw new NotSupportedException("UnobservedTaskException requires its exact CoreLib reference and declaration");
                return target;
            }
        }
        if (name is ("TryRunInline" or "InternalQueueTask" or "get_Id" or "TryDequeue" or "TryExecuteTask") && reference.Parent.Kind == HandleKind.TypeSpecification)
        {
            var schedulerOwner = reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent)
                .DecodeSignature(SigProvider, context).Class;
            if (CoreIntrinsics.IsTaskSchedulerMemberName(schedulerOwner?.FullName, name))
                throw new NotSupportedException("TaskScheduler operation requires an unmodified CoreLib owner");
        }
        if (CoreIntrinsics.IsTaskSchedulerMemberName(MemberRefParentTypeName(module, handle), name))
        {
            var target = ResolveMemberRefMethod(module, handle, context);
            if (!CoreIntrinsics.IsTaskSchedulerMember(target)
                || !CoreIntrinsics.IsTaskSchedulerOperationSignature(name, reader.GetBlobReader(reference.Signature))
                || !CoreIntrinsics.IsTaskSchedulerOperationDecodedSignature(target,
                    reference.DecodeMethodSignature(SigProvider, target.DeclaringClass.Context)))
                throw new NotSupportedException("TaskScheduler operation requires its exact CoreLib reference and declaration");
            return target;
        }
        if (!CoreIntrinsics.IsTaskLifecycleCandidate(name, reader.GetBlobReader(reference.Signature))) return null;
        ClassInfo? owner;
        if (reference.Parent.Kind == HandleKind.TypeSpecification)
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).Signature);
            var type = reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent).DecodeSignature(SigProvider, context);
            owner = type.Class;
            if (owner is null || !CoreIntrinsics.IsTaskLifecycleOwner(owner)) return null;
            if (blob.RemainingBytes < 2 || blob.ReadByte() != 0x15 || blob.ReadByte() != 0x12)
                throw new NotSupportedException("Task lifecycle member requires an unmodified CoreLib owner");
        }
        else
        {
            string? full = MemberRefParentTypeName(module, handle);
            if (full is not ("System.Threading.Tasks.Task" or "System.Threading.Tasks.Task`1")) return null;
            owner = reference.Parent.Kind == HandleKind.TypeReference
                ? ResolveTypeRef(module, (TypeReferenceHandle)reference.Parent)?.Class
                : reference.Parent.Kind == HandleKind.TypeDefinition
                    ? ResolveTypeDefMemberRefClass(module, (TypeDefinitionHandle)reference.Parent) : null;
        }
        if (owner is null) throw new NotSupportedException("Task lifecycle member requires its loaded CoreLib declaration");
        var method = ResolveMemberRefMethod(module, handle, context);
        var lifecycle = CoreIntrinsics.ClassifyTaskLifecycle(method);
        if (lifecycle.Kind == TaskLifecycleKind.None
            || CoreIntrinsics.ClassifyTaskLifecycleSignature(name, owner.GenericArity == 1,
                reader.GetBlobReader(reference.Signature)).Kind != lifecycle.Kind
            || !CoreIntrinsics.IsTaskLifecycleDecodedSignature(method, lifecycle.Kind,
                reference.DecodeMethodSignature(SigProvider, owner.Context)))
            throw new NotSupportedException("Task lifecycle member requires its exact CoreLib reference and declaration");
        return method;
    }
}
