using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

internal enum TaskLifecycleKind
{
    None,
    PromiseCtor,
    PromiseCtorWithState,
    MarkStarted,
    TrySetResult,
    TrySetResultWithValue,
    AddException,
    AddExceptionWithCancellation,
    Finish,
}

internal readonly struct TaskLifecycle
{
    internal readonly TaskLifecycleKind Kind;
    internal readonly bool IsManagedForwarder;

    internal TaskLifecycle(TaskLifecycleKind kind, bool managedForwarder = false)
    {
        Kind = kind;
        IsManagedForwarder = managedForwarder;
    }

    internal bool IsNative => Kind != TaskLifecycleKind.None && !IsManagedForwarder;
    internal bool IsAddException => Kind is TaskLifecycleKind.AddException or TaskLifecycleKind.AddExceptionWithCancellation;
    internal bool NeedsExceptionHolder => IsNative && IsAddException;
}

internal static partial class CoreIntrinsics
{
    internal static bool IsTaskFactoryOwner(ClassInfo owner) =>
        owner.IntrinsicCppName == "Dn2CppTaskFactory*" && owner.Module.AssemblyName == "System.Private.CoreLib";

    internal static bool IsTaskFactoryApmBody(MethodInfo method) =>
        CoreIntrinsicTypeMaps.IsTaskFactoryApmName(method.Name)
        && IsTaskFactoryOwner(method.DeclaringClass)
        && !method.Handle.IsNil && IsTaskFactoryApmSignature(method.Name, method.Module.Reader.GetMethodDefinition(method.Handle)
            .DecodeSignature(RawSignatureProvider.Instance, null));

    internal static bool IsTaskFactoryApmSignature(string name, MethodSignature<string> signature) =>
        CoreIntrinsicTypeMaps.IsTaskFactoryApmBody(name, signature.ParameterTypes.Length,
            signature.ParameterTypes.Length == 0 ? null : signature.ParameterTypes[0]);

    internal static bool IsTaskCompletionSourceOwner(ClassInfo owner) =>
        owner.Module.AssemblyName == "System.Private.CoreLib"
        && (owner.FullName == "System.Threading.Tasks.TaskCompletionSource"
            || owner.IntrinsicCppName == "Dn2CppTaskCompletionSource*");

    internal static bool IsTaskCompletionTransfer(MethodInfo method) =>
        method.Name is ("SetFromTask" or "TrySetFromTask") && IsTaskCompletionSourceOwner(method.DeclaringClass);

    internal static bool IsTaskCompletionSourceDefinition(Module module, TypeDefinitionHandle handle)
    {
        if (module.AssemblyName != "System.Private.CoreLib" || handle.IsNil)
            return false;
        var reader = module.Reader;
        var definition = reader.GetTypeDefinition(handle);
        var names = reader.StringComparer;
        return names.Equals(definition.Namespace, "System.Threading.Tasks")
            && (names.Equals(definition.Name, "TaskCompletionSource") || names.Equals(definition.Name, "TaskCompletionSource`1"));
    }

    internal static bool IsTaskExceptionSetterName(string name) => name is "SetException" or "TrySetException";

    private static bool IsTaskExceptionSetterReturn(string name, bool returnsVoid, bool returnsBoolean) => name switch
    {
        "SetException" => returnsVoid,
        "TrySetException" => returnsBoolean,
        _ => false,
    };

    internal static bool IsTaskExceptionSetterDeclaration(string name, MethodSignature<string> sig) =>
        sig.Header.RawValue == 0x20
        && IsTaskExceptionSetterReturn(name, sig.ReturnType == "System.Void", sig.ReturnType == "System.Boolean")
        && sig.ParameterTypes is ["System.Exception" or "System.Collections.Generic.IEnumerable`1<System.Exception>"];

    internal static TypeDesc? TaskExceptionSequenceElement(string name, MethodSignature<TypeDesc> sig)
    {
        if (sig.Header.RawValue != 0x20
            || !IsTaskExceptionSetterReturn(name, sig.ReturnType.IsVoid,
                sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean })
            || sig.ParameterTypes is not [{ Kind: TypeKind.Class, Class: { IsInterface: true, Handle.IsNil: false,
                Module.AssemblyName: "System.Private.CoreLib" } sequence }]
            || sequence.Context.TypeArgs is not [{ Kind: TypeKind.Class,
                Class: { FullName: "System.Exception", Module.AssemblyName: "System.Private.CoreLib" } } element])
            return null;
        var reader = sequence.Module.Reader;
        var definition = reader.GetTypeDefinition(sequence.Handle);
        return reader.StringComparer.Equals(definition.Namespace, "System.Collections.Generic")
            && reader.StringComparer.Equals(definition.Name, "IEnumerable`1") ? element : null;
    }

    internal static bool IsTaskDefaultResultField(ClassInfo owner, string name)
    {
        if (name != "s_defaultResultTask" || owner.IntrinsicCppName != "Dn2CppTask*"
            || owner.Module.AssemblyName != "System.Private.CoreLib"
            || owner.GenericArity != 1 || owner.Handle.IsNil)
            return false;
        var reader = owner.Module.Reader;
        var definition = reader.GetTypeDefinition(owner.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 1
            && reader.StringComparer.Equals(definition.Namespace, "System.Threading.Tasks")
            && reader.StringComparer.Equals(definition.Name, "Task`1");
    }

    // FIELD CLASS Task<!0>. A MemberRef may refer to the same Task definition
    // through a TypeRef; its resolved field type must also match the closed owner.
    internal static bool IsTaskDefaultResultSignature(BlobReader blob, EntityHandle definition = default)
    {
        if (blob.RemainingBytes < 7 || blob.ReadByte() != 0x06
            || blob.ReadByte() != (byte)SignatureTypeCode.GenericTypeInstance || blob.ReadByte() != 0x12)
            return false;
        var type = blob.ReadTypeHandle();
        return !type.IsNil && (definition.IsNil || type == definition)
            && blob.RemainingBytes == 3 && blob.ReadByte() == 1
            && blob.ReadByte() == (byte)SignatureTypeCode.GenericTypeParameter && blob.ReadByte() == 0;
    }

    internal static bool IsTaskLifecycleOwner(ClassInfo owner)
    {
        if (owner.Handle.IsNil) return false;
        var reader = owner.Module.Reader;
        var definition = reader.GetTypeDefinition(owner.Handle);
        return reader.StringComparer.Equals(definition.Namespace, "System.Threading.Tasks")
            && (reader.StringComparer.Equals(definition.Name, "Task")
                || reader.StringComparer.Equals(definition.Name, "Task`1"));
    }

    // Public delegate constructors are independent of the internal promise family.
    internal static bool IsTaskLifecycleCandidate(string name, BlobReader blob)
    {
        if (name is "TrySetResult" or "MarkStarted" or "AddException" or "Finish") return true;
        if (name != ".ctor" || blob.RemainingBytes < 3) return false;
        var header = blob.ReadSignatureHeader();
        if (header.IsGeneric && !blob.TryReadCompressedInteger(out _)) return false;
        if (!blob.TryReadCompressedInteger(out int count)) return false;
        if (count == 0) return true;
        if (count is not (2 or 3) || blob.RemainingBytes < 2) return false;
        blob.ReadByte(); // return kind is validated by the exact contract
        return blob.ReadByte() == (byte)SignatureTypeCode.Object;
    }

    internal static void ValidateTaskLifecycle(MethodInfo method)
    {
        if (IsTaskSchedulerMemberName(method.DeclaringClass.FullName, method.Name)
            && !IsTaskSchedulerMember(method))
            throw new NotSupportedException("TaskScheduler operation requires its exact CoreLib declaration");
        if (IsTaskLifecycleOwner(method.DeclaringClass) && !method.Handle.IsNil
            && IsTaskLifecycleCandidate(method.Name, method.Module.Reader.GetBlobReader(
                method.Module.Reader.GetMethodDefinition(method.Handle).Signature))
            && !IsTaskLifecycle(method))
            throw new NotSupportedException("Task lifecycle member requires its exact CoreLib declaration");
    }

    internal static bool IsTaskLifecycle(MethodInfo method) =>
        ClassifyTaskLifecycle(method).Kind != TaskLifecycleKind.None;

    internal static TaskLifecycle ClassifyTaskLifecycle(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        if (method.Name is not (".ctor" or "TrySetResult" or "MarkStarted" or "AddException" or "Finish") || !IsTaskLifecycleOwner(owner)
            || method.Module.AssemblyName != "System.Private.CoreLib" || owner.Module != method.Module
            || method.Handle.IsNil || method.IsSynthetic || owner.IsValueType || owner.IsInterface
            || owner.IsEnum || owner.IsByRefLike || owner.Context.MethodArgs.Length != 0
            || method.Context.MethodArgs.Length != 0 || method.Rva == 0 || method.PInvoke is not null
            || method.ImplAttributes != MethodImplAttributes.IL
            || method.Attributes != (MethodAttributes.Assembly | MethodAttributes.HideBySig
                | (method.Name == ".ctor" ? MethodAttributes.SpecialName | MethodAttributes.RTSpecialName : 0)))
            return default;
        var reader = method.Module.Reader;
        var type = reader.GetTypeDefinition(owner.Handle);
        var definition = reader.GetMethodDefinition(method.Handle);
        bool generic = reader.StringComparer.Equals(type.Name, "Task`1");
        int arity = generic ? 1 : 0;
        if (!type.GetDeclaringType().IsNil || type.GetGenericParameters().Count != arity
            || owner.GenericArity != arity || owner.Context.TypeArgs.Length != arity
            || method.Context.TypeArgs.Length != arity
            || definition.GetDeclaringType() != owner.Handle || definition.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(definition.Name, method.Name)
            || definition.Attributes != method.Attributes || definition.ImplAttributes != method.ImplAttributes
            || definition.RelativeVirtualAddress != method.Rva)
            return default;

        var lifecycle = ClassifyTaskLifecycleSignature(method.Name, generic, reader.GetBlobReader(definition.Signature));
        if (lifecycle.Kind != TaskLifecycleKind.None && method.SignatureReady
            && !IsTaskLifecycleDecodedSignature(method, lifecycle.Kind, method.Signature))
            return default;
        return lifecycle;
    }

    internal static bool IsManagedTaskEventName(string name) =>
        name == "PublishUnobservedTaskException";

    private static bool IsUnobservedTaskEventArgs(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class: { FullName: "System.Threading.Tasks.UnobservedTaskExceptionEventArgs" } c }
        && c.Module.AssemblyName == "System.Private.CoreLib";

    internal static bool IsUnobservedTaskEventHandler(TypeDesc t) =>
        t is { Kind: TypeKind.Class, Class: { } c }
        && c.Module.AssemblyName == "System.Private.CoreLib"
        && c.Module.Reader.StringComparer.Equals(c.Module.Reader.GetTypeDefinition(c.Handle).Name, "EventHandler`1")
        && c.Module.Reader.StringComparer.Equals(c.Module.Reader.GetTypeDefinition(c.Handle).Namespace, "System")
        && c.Context.TypeArgs is [{ } a] && IsUnobservedTaskEventArgs(a);

    internal static bool IsManagedTaskEvent(MethodInfo m)
    {
        if (!IsManagedTaskEventName(m.Name) || m.DeclaringClass.FullName != "System.Threading.Tasks.TaskScheduler"
            || m.Module.AssemblyName != "System.Private.CoreLib" || m.Handle.IsNil || m.Rva == 0
            || m.ImplAttributes != MethodImplAttributes.IL) return false;
        if (m.Attributes != (MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.Assembly)) return false;
        var s = m.Signature;
        return s.Header.RawValue == 0
            && s.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void }
            && s.ParameterTypes is [{ } sender, { } args] && sender.IsObject && IsUnobservedTaskEventArgs(args);
    }

    internal static bool IsTaskFinish(MethodInfo method) =>
        method.Name == "Finish" && ClassifyTaskLifecycle(method).Kind == TaskLifecycleKind.Finish;

    internal static bool IsTaskAddException(MethodInfo method) =>
        method.Name == "AddException" && ClassifyTaskLifecycle(method).IsAddException;

    internal static bool IsTaskManagedForwarder(MethodInfo method) =>
        IsTaskFactoryApmBody(method) || IsManagedTaskEvent(method) || IsTaskSchedulerId(method)
        || IsTaskSchedulerDequeue(method) || IsTaskSchedulerExecute(method)
        || ClassifyTaskLifecycle(method).IsManagedForwarder;

    internal static bool IsNativeTaskOperation(MethodInfo method) =>
        IsTaskSchedulerInline(method) || IsTaskSchedulerQueue(method) || ClassifyTaskLifecycle(method).IsNative;

    internal static TaskLifecycle ClassifyTaskLifecycleSignature(string name, bool generic, BlobReader blob)
    {
        if (blob.RemainingBytes < 3 || blob.ReadByte() != 0x20
            || !blob.TryReadCompressedInteger(out int count)) return default;
        if (name == "Finish")
            return !generic && count == 1 && blob.RemainingBytes == 2
                && blob.ReadByte() == (byte)SignatureTypeCode.Void
                && blob.ReadByte() == (byte)SignatureTypeCode.Boolean
                ? new(TaskLifecycleKind.Finish) : default;
        if (name == "AddException")
        {
            if (generic || count is not (1 or 2) || blob.RemainingBytes != count + 1
                || blob.ReadByte() != (byte)SignatureTypeCode.Void
                || blob.ReadByte() != (byte)SignatureTypeCode.Object)
                return default;
            // A wider compressed count is accepted, but only the four-byte declaration forwards.
            if (count == 1)
                return new(TaskLifecycleKind.AddException, managedForwarder: blob.Length == 4);
            return blob.ReadByte() == (byte)SignatureTypeCode.Boolean
                ? new(TaskLifecycleKind.AddExceptionWithCancellation) : default;
        }
        if (name is "TrySetResult" or "MarkStarted")
        {
            if (blob.RemainingBytes == 0 || blob.ReadByte() != (byte)SignatureTypeCode.Boolean)
                return default;
            if (generic)
                return name == "TrySetResult" && count == 1 && blob.RemainingBytes == 2
                    && blob.ReadByte() == (byte)SignatureTypeCode.GenericTypeParameter && blob.ReadByte() == 0
                    ? new(TaskLifecycleKind.TrySetResultWithValue) : default;
            if (count != 0 || blob.RemainingBytes != 0) return default;
            return new(name == "MarkStarted" ? TaskLifecycleKind.MarkStarted : TaskLifecycleKind.TrySetResult);
        }
        if (name != ".ctor" || blob.ReadByte() != (byte)SignatureTypeCode.Void) return default;
        if (count == 0)
            return blob.RemainingBytes == 0 ? new(TaskLifecycleKind.PromiseCtor, managedForwarder: generic) : default;
        return count == (generic ? 2 : 3) && blob.RemainingBytes >= 3
            && blob.ReadByte() == (byte)SignatureTypeCode.Object && blob.ReadByte() == 0x11
            && blob.TryReadCompressedInteger(out int token) && (token >> 2) != 0 && (token & 3) <= 1
            && (generic || blob.RemainingBytes == 1 && blob.ReadByte() == (byte)SignatureTypeCode.Boolean)
            && blob.RemainingBytes == 0
            ? new(TaskLifecycleKind.PromiseCtorWithState, managedForwarder: generic) : default;
    }

    internal static bool IsTaskLifecycleDecodedSignature(MethodInfo method, TaskLifecycleKind kind,
        MethodSignature<TypeDesc> signature)
    {
        bool generic = method.DeclaringClass.GenericArity == 1;
        if (signature.Header.RawValue != 0x20 || signature.GenericParameterCount != 0
            || signature.RequiredParameterCount != signature.ParameterTypes.Length) return false;
        if (kind is TaskLifecycleKind.TrySetResult or TaskLifecycleKind.TrySetResultWithValue or TaskLifecycleKind.MarkStarted)
            return signature.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false }
                && signature.ParameterTypes.Length == (generic ? 1 : 0)
                && (!generic || ReferenceEquals(signature.ParameterTypes[0], method.Context.TypeArgs[0]));
        if (signature.ReturnType is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Void, IsCanonPlaceholder: false })
            return false;
        if (kind == TaskLifecycleKind.Finish)
            return signature.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false }];
        if (kind is TaskLifecycleKind.AddException or TaskLifecycleKind.AddExceptionWithCancellation)
            return signature.ParameterTypes.Length == (kind == TaskLifecycleKind.AddException ? 1 : 2)
                && signature.ParameterTypes[0] is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object, IsCanonPlaceholder: false }
                && (kind == TaskLifecycleKind.AddException || signature.ParameterTypes[1] is {
                    Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false });
        if (kind == TaskLifecycleKind.PromiseCtor) return signature.ParameterTypes.Length == 0;
        if (kind != TaskLifecycleKind.PromiseCtorWithState || signature.ParameterTypes.Length != (generic ? 2 : 3)
            || signature.ParameterTypes[0] is not { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Object, IsCanonPlaceholder: false }
            || signature.ParameterTypes[1] is not { Kind: TypeKind.Class, IsCanonPlaceholder: false, Class: { } options }
            || options.Module != method.Module || options.FullName != "System.Threading.Tasks.TaskCreationOptions"
            || !options.IsEnum || options.EnumUnderlying != PrimitiveTypeCode.Int32 || options.GenericArity != 0
            || options.Context.TypeArgs.Length != 0 || options.Handle.IsNil)
            return false;
        var definition = options.Module.Reader.GetTypeDefinition(options.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 0
            && (generic || signature.ParameterTypes[2] is {
                Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean, IsCanonPlaceholder: false });
    }
}
