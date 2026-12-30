using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static class ReflectionManagedBodyContract
{
    internal static bool IsName(string? owner, string name) =>
        owner == "System.Reflection.MemberInfo" && name == ".ctor"
        || owner == "System.RuntimeType" && name == "IsAssignableFrom"
        || owner == "System.Reflection.TypeInfo" && name is
            "AsType" or "GetDeclaredMethod" or "GetDeclaredProperty" or "GetDeclaredField"
            or "GetDeclaredEvent" or "GetDeclaredNestedType" or "get_DeclaredMethods"
            or "get_DeclaredProperties" or "get_DeclaredMembers" or "get_DeclaredEvents"
            or "get_DeclaredNestedTypes" or "get_ImplementedInterfaces" or "get_GenericTypeParameters"
            or "IsAssignableFrom"
        || owner == "System.Exception" && name is "get_HelpLink" or "set_HelpLink" or "set_Source"
            or "get_Data" or "CreateDataContainer" or "GetBaseException"
        || owner == "System.AggregateException" && name == "GetBaseException"
        || owner == "System.Reflection.MethodBase" && name == "GetMethodBody"
        || owner == "System.Reflection.Assembly" && name is ".ctor" or "GetAssembly" or "get_IsCollectible" or "GetReferencedAssemblies"
        || owner == "System.Reflection.RuntimeAssembly" && name is "get_IsCollectible" or "GetReferencedAssemblies"
        || owner == "System.Type" && name is "get_IsGenericTypeParameter" or "get_IsGenericMethodParameter"
            or "get_Attributes" or "get_IsAutoLayout" or "get_IsLayoutSequential" or "get_IsExplicitLayout"
        || owner == "System.Reflection.Module" && name is ".ctor" or "GetCustomAttributesData" or "get_CustomAttributes"
        || owner == "System.Reflection.RuntimeModule" && name == "GetCustomAttributesData"
        || owner == "System.Reflection.CustomAttributeData" && name is ".ctor" or "GetCustomAttributes" or "get_ConstructorArguments"
        || owner == "System.Reflection.RuntimeCustomAttributeData" && name == "get_ConstructorArguments";

    internal static bool IsRuntimeDataReaderName(string? owner, string name) =>
        owner == "System.Reflection.RuntimeCustomAttributeData" && name is "GetCustomAttributesInternal" or "get_ConstructorArguments"
        || owner == "System.Reflection.RuntimeAssembly" && name is "get_IsCollectible" or "GetReferencedAssemblies";

    // A native reflection handle has no vtable and reaches these base bodies through
    // the no-vtable fallback; the body rejects one with this message.
    internal static string? NativeReceiverUnsupported(string? owner, string name) =>
        owner == "System.Reflection.MethodBase" && name == "GetMethodBody"
            ? "Method IL is unavailable in this ahead-of-time image." : null;

    private static bool ReadClass(MetadataReader reader, ref BlobReader signature, string ns, string name, byte typeCode = 0x12)
    {
        if (signature.RemainingBytes < 2 || signature.ReadByte() != typeCode
            || !signature.TryReadCompressedInteger(out int token) || (token & 3) != 0
            || token >> 2 == 0 || token >> 2 > reader.TypeDefinitions.Count)
            return false;
        var type = reader.GetTypeDefinition(System.Reflection.Metadata.Ecma335.MetadataTokens.TypeDefinitionHandle(token >> 2));
        return type.GetDeclaringType().IsNil && reader.StringComparer.Equals(type.Namespace, ns)
            && reader.StringComparer.Equals(type.Name, name);
    }

    internal static bool IsDefinition(MetadataReader reader, MethodDefinitionHandle handle, string owner, string name)
    {
        if ((!IsName(owner, name) && !IsRuntimeDataReaderName(owner, name)) || handle.IsNil || !reader.IsAssembly
            || !reader.StringComparer.Equals(reader.GetAssemblyDefinition().Name, "System.Private.CoreLib"))
            return false;
        var method = reader.GetMethodDefinition(handle);
        var type = reader.GetTypeDefinition(method.GetDeclaringType());
        bool typePredicate = owner == "System.Type";
        string typeName = owner switch
        {
            "System.Type" => "Type",
            "System.Exception" => "Exception",
            "System.AggregateException" => "AggregateException",
            "System.RuntimeType" => "RuntimeType",
            "System.Reflection.TypeInfo" => "TypeInfo",
            "System.Reflection.MemberInfo" => "MemberInfo",
            "System.Reflection.MethodBase" => "MethodBase",
            "System.Reflection.Assembly" => "Assembly",
            "System.Reflection.RuntimeAssembly" => "RuntimeAssembly",
            "System.Reflection.Module" => "Module",
            "System.Reflection.RuntimeModule" => "RuntimeModule",
            "System.Reflection.CustomAttributeData" => "CustomAttributeData",
            _ => "RuntimeCustomAttributeData",
        };
        if (!type.GetDeclaringType().IsNil || type.GetGenericParameters().Count != 0
            || !reader.StringComparer.Equals(type.Namespace, owner is "System.Type" or "System.RuntimeType" or "System.Exception"
                or "System.AggregateException" ? "System" : "System.Reflection")
            || !reader.StringComparer.Equals(type.Name, typeName) || !reader.StringComparer.Equals(method.Name, name)
            || method.GetGenericParameters().Count != 0 || method.RelativeVirtualAddress == 0
            || method.ImplAttributes != MethodImplAttributes.IL)
            return false;
        var signature = reader.GetBlobReader(method.Signature);
        const MethodAttributes newVirtual = MethodAttributes.Public | MethodAttributes.Virtual
            | MethodAttributes.NewSlot | MethodAttributes.HideBySig;
        if (name == "GetBaseException")
            return method.Attributes == (owner == "System.Exception" ? newVirtual : newVirtual & ~MethodAttributes.NewSlot)
                && signature.RemainingBytes >= 4 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && ReadClass(reader, ref signature, "System", "Exception") && signature.RemainingBytes == 0;
        if (name is "get_Data" or "CreateDataContainer")
            return method.Attributes == (name == "get_Data" ? newVirtual | MethodAttributes.SpecialName
                    : MethodAttributes.Private | MethodAttributes.HideBySig)
                && signature.RemainingBytes >= 4 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && ReadClass(reader, ref signature, "System.Collections", "IDictionary") && signature.RemainingBytes == 0;
        if (owner == "System.Exception")
        {
            bool setter = name != "get_HelpLink";
            return method.Attributes == (newVirtual | MethodAttributes.SpecialName)
                && signature.RemainingBytes == (setter ? 4 : 3)
                && signature.ReadByte() == 0x20 && signature.ReadByte() == (setter ? 1 : 0)
                && (!setter || signature.ReadByte() == (byte)SignatureTypeCode.Void)
                && signature.ReadByte() == (byte)SignatureTypeCode.String;
        }
        // TypeInfo declares concrete virtual APIs forwarding to Type. Runtime Type
        // objects have no managed vtable: dispatch to the CoreLib body on those
        // receivers, but retain normal override dispatch for managed subclasses.
        if (owner is "System.Reflection.TypeInfo" or "System.RuntimeType")
        {
            if (name == "IsAssignableFrom")
                return method.Attributes == (owner == "System.RuntimeType" ? newVirtual & ~MethodAttributes.NewSlot : newVirtual)
                    && signature.RemainingBytes >= 5 && signature.ReadByte() == 0x20 && signature.ReadByte() == 1
                    && signature.ReadByte() == (byte)SignatureTypeCode.Boolean
                    && ReadClass(reader, ref signature, "System.Reflection", "TypeInfo") && signature.RemainingBytes == 0;
            return method.Attributes == (newVirtual | (name.StartsWith("get_", StringComparison.Ordinal) ? MethodAttributes.SpecialName : 0));
        }
        if (name == "GetMethodBody")
            return method.Attributes == newVirtual && signature.RemainingBytes >= 4
                && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && ReadClass(reader, ref signature, "System.Reflection", "MethodBody")
                && signature.RemainingBytes == 0;
        if (name == "GetAssembly")
            return method.Attributes == (MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig)
                && signature.RemainingBytes >= 6 && signature.ReadByte() == 0 && signature.ReadByte() == 1
                && ReadClass(reader, ref signature, "System.Reflection", "Assembly")
                && ReadClass(reader, ref signature, "System", "Type") && signature.RemainingBytes == 0;
        if (name == "GetReferencedAssemblies")
            return method.Attributes == (owner == "System.Reflection.Assembly" ? newVirtual : newVirtual & ~MethodAttributes.NewSlot)
                && signature.RemainingBytes >= 5 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && signature.ReadByte() == (byte)SignatureTypeCode.SZArray
                && ReadClass(reader, ref signature, "System.Reflection", "AssemblyName") && signature.RemainingBytes == 0;
        if (name == "get_IsCollectible")
            return method.Attributes == ((owner == "System.Reflection.Assembly" ? newVirtual : newVirtual & ~MethodAttributes.NewSlot)
                    | MethodAttributes.SpecialName)
                && signature.RemainingBytes == 3 && signature.ReadByte() == 0x20
                && signature.ReadByte() == 0 && signature.ReadByte() == (byte)SignatureTypeCode.Boolean;
        if (name == ".ctor")
            return method.Attributes == (MethodAttributes.Family | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName)
                && signature.RemainingBytes == 3 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && signature.ReadByte() == 0x01;
        if (typePredicate)
        {
            if (name is "get_IsGenericTypeParameter" or "get_IsGenericMethodParameter")
                return method.Attributes == (newVirtual | MethodAttributes.SpecialName)
                    && signature.RemainingBytes == 3 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                    && signature.ReadByte() == (byte)SignatureTypeCode.Boolean;
            if (name == "get_Attributes")
                return method.Attributes == (MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName)
                    && signature.RemainingBytes >= 4 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                    && ReadClass(reader, ref signature, "System.Reflection", "TypeAttributes", 0x11)
                    && signature.RemainingBytes == 0;
            return method.Attributes == (MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName)
                && signature.RemainingBytes == 3 && signature.ReadByte() == 0x20 && signature.ReadByte() == 0
                && signature.ReadByte() == (byte)SignatureTypeCode.Boolean;
        }
        if (name == "get_ConstructorArguments")
        {
            var expected = owner == "System.Reflection.CustomAttributeData" ? newVirtual : newVirtual & ~MethodAttributes.NewSlot;
            return method.Attributes == (expected | MethodAttributes.SpecialName) && signature.RemainingBytes >= 8
                && signature.ReadByte() == 0x20 && signature.ReadByte() == 0 && signature.ReadByte() == 0x15
                && ReadClass(reader, ref signature, "System.Collections.Generic", "IList`1")
                && signature.RemainingBytes >= 3 && signature.ReadByte() == 1
                && ReadClass(reader, ref signature, "System.Reflection", "CustomAttributeTypedArgument", 0x11)
                && signature.RemainingBytes == 0;
        }
        bool readerLeaf = IsRuntimeDataReaderName(owner, name);
        bool forwarding = owner == "System.Reflection.CustomAttributeData";
        bool property = name == "get_CustomAttributes";
        var attributes = readerLeaf || forwarding
            ? MethodAttributes.Static | MethodAttributes.HideBySig | (readerLeaf ? MethodAttributes.Assembly : MethodAttributes.Public)
            : (owner == "System.Reflection.RuntimeModule" ? newVirtual & ~MethodAttributes.NewSlot : newVirtual)
                | (property ? MethodAttributes.SpecialName : 0);
        return method.Attributes == attributes && signature.RemainingBytes >= 7
            && signature.ReadByte() == (readerLeaf || forwarding ? 0 : 0x20)
            && signature.ReadByte() == (readerLeaf || forwarding ? 1 : 0) && signature.ReadByte() == 0x15
            && ReadClass(reader, ref signature, "System.Collections.Generic", property ? "IEnumerable`1" : "IList`1")
            && signature.RemainingBytes >= 3 && signature.ReadByte() == 1
            && ReadClass(reader, ref signature, "System.Reflection", "CustomAttributeData")
            && (!readerLeaf && !forwarding || ReadClass(reader, ref signature, "System.Reflection", readerLeaf ? "RuntimeModule" : "Module"))
            && signature.RemainingBytes == 0;
    }
}
