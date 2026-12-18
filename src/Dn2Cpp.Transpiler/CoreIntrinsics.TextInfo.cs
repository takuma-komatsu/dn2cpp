using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    private static bool IsCoreLibTextInfoMember(MethodInfo method) =>
        method.DeclaringClass.FullName == TextInfoCasingContract.Owner
        && method.Module.AssemblyName == "System.Private.CoreLib"
        && method.DeclaringClass.Module == method.Module && !method.IsSynthetic && !method.Handle.IsNil;

    internal static bool IsTextInfoTitleCaseBody(MethodInfo method) =>
        TextInfoCasingContract.IsBodyName(method.DeclaringClass.FullName, method.Name)
        && IsCoreLibTextInfoMember(method)
        && TextInfoCasingContract.IsBody(method.Module.Reader, method.Handle, method.Name);

    internal static bool IsTextInfoTitleCaseEntry(MethodInfo method) =>
        method.Name == "ToTitleCase" && IsTextInfoTitleCaseBody(method);

    internal static bool IsTextInfoCasing(MethodInfo method) =>
        method.Name is "ToLower" or "ToUpper" && IsCoreLibTextInfoMember(method)
        && TextInfoCasingContract.IsCasingEntry(method.Module.Reader, method.Handle, method.Name, out _);

    internal static bool IsTextInfoNativeMember(MethodInfo method)
    {
        if (!IsCoreLibTextInfoMember(method))
            return false;
        if (method.Name is not ("Clone" or "ReadOnly" or "get_IsReadOnly" or "get_ListSeparator"
            or "set_ListSeparator" or "get_CultureName" or "get_LCID" or "get_IsRightToLeft"
            or "get_ANSICodePage" or "get_OEMCodePage" or "get_MacCodePage" or "get_EBCDICCodePage"
            or "Equals" or "GetHashCode" or "ToString" or "ToUpper" or "ToLower"
            or "System.Runtime.Serialization.IDeserializationCallback.OnDeserialization"))
            return false;
        var sig = method.Signature;
        if (sig.GenericParameterCount != 0)
            return false;
        if (method.Name == "ReadOnly")
            return !sig.Header.IsInstance && method.IsPublic && sig.ReturnType.Class == method.DeclaringClass
                && sig.ParameterTypes is [{ Class: { } input }] && input == method.DeclaringClass;
        if (method.Name == "System.Runtime.Serialization.IDeserializationCallback.OnDeserialization")
            return sig.Header.IsInstance && sig.ReturnType.IsVoid && sig.ParameterTypes is [{ IsObject: true }];
        if (!sig.Header.IsInstance || !method.IsPublic)
            return false;
        return method.Name switch
        {
            "Clone" => sig.ReturnType.IsObject && sig.ParameterTypes.Length == 0,
            "Equals" => IsTextInfoBoolean(sig.ReturnType) && sig.ParameterTypes is [{ IsObject: true }],
            "ToUpper" or "ToLower" => sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }
                && sig.ParameterTypes is [{ Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Char }],
            "set_ListSeparator" => sig.ReturnType.IsVoid && sig.ParameterTypes is [{ IsString: true }],
            "get_CultureName" or "get_ListSeparator" or "ToString" => sig.ReturnType.IsString && sig.ParameterTypes.Length == 0,
            "get_IsReadOnly" or "get_IsRightToLeft" => IsTextInfoBoolean(sig.ReturnType) && sig.ParameterTypes.Length == 0,
            _ => sig.ReturnType is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Int32 }
                && sig.ParameterTypes.Length == 0,
        };
    }

    private static bool IsTextInfoBoolean(TypeDesc type) =>
        type is { Kind: TypeKind.Primitive, Primitive: PrimitiveTypeCode.Boolean };

    internal static bool IsTextInfoMappedBody(MethodInfo method) =>
        IsTextInfoTitleCaseBody(method) || IsTextInfoCasing(method) || IsTextInfoNativeMember(method);
}

internal sealed partial class Compilation
{
    private Dictionary<MethodInfo, MethodInfo>? _textInfoInvariantCasing;

    internal MethodInfo? TryResolveTextInfoCasingReference(Module module, MemberReferenceHandle handle,
        GenericContext context)
    {
        var reader = module.Reader;
        var reference = reader.GetMemberReference(handle);
        if (!reader.StringComparer.Equals(reference.Name, "ToTitleCase")
            && !reader.StringComparer.Equals(reference.Name, "ToLower")
            && !reader.StringComparer.Equals(reference.Name, "ToUpper"))
            return null;
        if (!TextInfoCasingContract.MayBeEntryReference(reader.GetBlobReader(reference.Signature))
            || MemberRefParentTypeName(module, handle) != TextInfoCasingContract.Owner
            || (reference.Parent.Kind == HandleKind.TypeReference
                && ResolveTypeRef(module, (TypeReferenceHandle)reference.Parent)?.Class is null))
            return null;
        var body = ResolveMemberRefMethod(module, handle, context);
        return CoreIntrinsics.IsTextInfoTitleCaseEntry(body) || CoreIntrinsics.IsTextInfoCasing(body) ? body : null;
    }

    internal MethodInfo ResolveTextInfoInvariantCasing(MethodInfo entry)
    {
        if (_textInfoInvariantCasing is null || !_textInfoInvariantCasing.TryGetValue(entry, out var target))
        {
            var module = entry.Module;
            var handle = TextInfoCasingContract.FindInvariantCasing(module.Reader, entry.Handle, entry.Name);
            if (handle.IsNil || !module.MethodMap.TryGetValue(handle, out target) || target.Module != module)
                throw new NotSupportedException($"TextInfo.{entry.Name} requires the CoreLib invariant casing body");
            (_textInfoInvariantCasing ??= new()).Add(entry, target);
        }
        if (Phase == EmitPhase.Emission && !Reachable.Contains(target))
            throw new InvalidOperationException($"The TextInfo.{entry.Name} invariant body was not reached");
        return target;
    }
}
