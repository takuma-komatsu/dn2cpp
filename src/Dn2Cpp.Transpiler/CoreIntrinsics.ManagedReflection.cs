namespace Dn2Cpp;

/// <summary>What a native reflection handle answers for an instance member the runtime does
/// not lower.</summary>
internal enum NativeReflectionAnswer
{
    /// <summary>A PlatformNotSupportedException naming the member.</summary>
    Unsupported,

    /// <summary>The member's own IL: CoreCLR's runtime class inherits it, and every member it
    /// reads has an answer.</summary>
    OwnIl,

    /// <summary>The lowering of the member the row names.</summary>
    Forward,

    /// <summary>The runtime's Object member of the same name, which knows every handle.</summary>
    ObjectMember,

    /// <summary>An empty array: the runtime keeps no custom modifiers of a type, field or
    /// property.</summary>
    EmptyArray,
}

internal static partial class CoreIntrinsics
{
    /// <summary>The runtime-owned reflection classes a managed class can derive from. Their
    /// native handles carry no vtable, which tells the two kinds of receiver apart.</summary>
    public static bool IsReflectionClass(string? fullName) => fullName is
        "System.Type" or "System.Reflection.TypeInfo" or "System.Reflection.MemberInfo"
        or "System.Reflection.MethodBase" or "System.Reflection.MethodInfo" or "System.Reflection.ConstructorInfo"
        or "System.Reflection.FieldInfo" or "System.Reflection.PropertyInfo" or "System.Reflection.EventInfo"
        or "System.Reflection.ParameterInfo" or "System.Reflection.Assembly" or "System.Reflection.Module";

    /// <summary>The reviewed answers of a native handle. A member with neither a lowering nor
    /// a row is <see cref="NativeReflectionAnswer.Unsupported"/>: its own IL may be a stub that
    /// CoreCLR's runtime class overrides.</summary>
    public static NativeReflectionAnswer NativeReflectionAnswerOf(string owner, string name,
        out (string Owner, string Name) forward)
    {
        forward = (owner, name) switch
        {
            ("System.Reflection.ParameterInfo", "GetModifiedParameterType") => (owner, "get_ParameterType"),
            ("System.Reflection.FieldInfo", "GetModifiedFieldType") => (owner, "get_FieldType"),
            ("System.Reflection.PropertyInfo", "GetModifiedPropertyType") => (owner, "get_PropertyType"),
            ("System.Type", "get_DeclaringType" or "get_ReflectedType") => ("System.Reflection.MemberInfo", name),
            ("System.Type", "GetType") => ("System.Object", name),
            ("System.Type", "HasElementTypeImpl") => (owner, "get_HasElementType"),
            ("System.Type", "IsArrayImpl") => (owner, "get_IsArray"),
            ("System.Type", "IsByRefImpl") => (owner, "get_IsByRef"),
            ("System.Type", "IsPointerImpl") => (owner, "get_IsPointer"),
            ("System.Type", "IsPrimitiveImpl") => (owner, "get_IsPrimitive"),
            ("System.Type", "IsValueTypeImpl") => (owner, "get_IsValueType"),
            _ => default,
        };
        if (forward.Owner is not null)
            return NativeReflectionAnswer.Forward;
        return (owner, name) switch
        {
            ("System.Reflection.MethodBase", "get_IsConstructedGenericMethod")
                or ("System.Reflection.MethodInfo", "CreateDelegate")
                or ("System.Reflection.ParameterInfo", "get_IsIn" or "get_IsLcid" or "get_IsRetval")
                or ("System.Reflection.TypeInfo", "System.Reflection.IReflectableType.GetTypeInfo")
                or ("System.Type", "get_IsSignatureType" or "get_IsVariableBoundArray" or "get_IsImport"
                    or "get_IsSpecialName" or "get_IsAnsiClass" or "get_IsAutoClass" or "get_IsUnicodeClass")
                => NativeReflectionAnswer.OwnIl,
            (_, "Equals" or "GetHashCode" or "ToString") => NativeReflectionAnswer.ObjectMember,
            (_, "GetRequiredCustomModifiers" or "GetOptionalCustomModifiers") => NativeReflectionAnswer.EmptyArray,
            _ => NativeReflectionAnswer.Unsupported,
        };
    }
}
