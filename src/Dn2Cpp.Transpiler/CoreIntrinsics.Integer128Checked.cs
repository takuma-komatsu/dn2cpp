using System.Reflection;
using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    internal static string? Integer128CheckedName(string fullName) => fullName switch
    {
        "System.Int128" => "Int128",
        "System.UInt128" => "UInt128",
        _ => null,
    };

    internal static bool IsInteger128CheckedType(ClassInfo cls)
    {
        if (cls.Module.AssemblyName != "System.Private.CoreLib" || cls.Handle.IsNil
            || !cls.IsValueType || cls.IsEnum || cls.IsInterface || cls.GenericArity != 0
            || cls.Context.TypeArgs.Length != 0 || Integer128CheckedName(cls.FullName) is not { } name)
            return false;
        var reader = cls.Module.Reader;
        var definition = reader.GetTypeDefinition(cls.Handle);
        return definition.GetDeclaringType().IsNil && definition.GetGenericParameters().Count == 0
            && (definition.Attributes & TypeAttributes.LayoutMask) == TypeAttributes.SequentialLayout
            && reader.StringComparer.Equals(definition.Namespace, "System")
            && reader.StringComparer.Equals(definition.Name, name);
    }

    internal static bool IsInteger128CheckedSource(TypeDesc source, ClassInfo target) =>
        !source.IsCanonPlaceholder && (source.Kind == TypeKind.Primitive && source.Primitive is
            PrimitiveTypeCode.SByte or PrimitiveTypeCode.Byte or PrimitiveTypeCode.Int16 or PrimitiveTypeCode.UInt16
            or PrimitiveTypeCode.Int32 or PrimitiveTypeCode.UInt32 or PrimitiveTypeCode.Int64 or PrimitiveTypeCode.UInt64
            or PrimitiveTypeCode.IntPtr or PrimitiveTypeCode.UIntPtr or PrimitiveTypeCode.Char
        || source is { Kind: TypeKind.Class, Class: { } cls } && cls == target);

    internal static bool IsInteger128CheckedInterfaceDefinition(ClassInfo cls) =>
        cls.Module.AssemblyName == "System.Private.CoreLib" && !cls.Handle.IsNil
        && IsNumberBaseDefinition(cls.Module.Reader, cls.Module.Reader.GetTypeDefinition(cls.Handle));

    private static bool IsNumberBaseDefinition(MetadataReader reader, TypeDefinition definition) =>
        definition.GetDeclaringType().IsNil
        && reader.StringComparer.Equals(definition.Namespace, "System.Numerics")
        && reader.StringComparer.Equals(definition.Name, "INumberBase`1");

    internal static bool IsInteger128Checked(MethodInfo method) =>
        IsInteger128CheckedType(method.DeclaringClass)
        && IsInteger128CheckedFactory(method, method.DeclaringClass, interfaceForm: false);

    internal static ClassInfo? Integer128CheckedInterfaceTarget(MethodInfo method, string? requiredType = null)
    {
        var cls = method.DeclaringClass;
        if (cls.Module.AssemblyName != "System.Private.CoreLib" || cls.Handle.IsNil || !cls.IsInterface
            || cls.GenericArity != 1 || cls.Context.TypeArgs is not [{ Kind: TypeKind.Class, Class: { } target }]
            || (requiredType is not null && target.FullName != requiredType)
            || !IsInteger128CheckedType(target) || target.Module != cls.Module
            || !IsNumberBaseDefinition(cls.Module.Reader, cls.Module.Reader.GetTypeDefinition(cls.Handle)))
            return null;
        return IsInteger128CheckedFactory(method, target, interfaceForm: true) ? target : null;
    }

    private static bool IsInteger128CheckedFactory(MethodInfo method, ClassInfo target, bool interfaceForm) =>
        IsInteger128CheckedDefinition(method, interfaceForm)
        && method.Context.MethodArgs is [var source] && IsInteger128CheckedSource(source, target)
        && IsInteger128CheckedDecodedSignature(method.Signature, target, source)
        // Both emitters require the layout. Only UInt128 requires it for admission.
        && (target.FullName != "System.UInt128" || HasInteger128CheckedFields(target));

    private static bool IsInteger128CheckedDefinition(MethodInfo method, bool interfaceForm)
    {
        if (method.Name != "CreateChecked" || method.Handle.IsNil || method.Module != method.DeclaringClass.Module
            || method.Rva == 0 || method.PInvoke is not null
            || method.Attributes != (MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig
                | (interfaceForm ? MethodAttributes.Virtual : 0))
            || method.ImplAttributes != MethodImplAttributes.AggressiveInlining) return false;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        if (definition.GetDeclaringType() != method.DeclaringClass.Handle) return false;
        var parameters = definition.GetGenericParameters();
        if (parameters.Count != 1 || !IsInteger128CheckedSignature(reader, reader.GetBlobReader(definition.Signature),
                interfaceForm, method.DeclaringClass.Handle))
            return false;
        return HasInteger128CheckedConstraint(reader, reader.GetGenericParameter(parameters.First()));
    }

    private static bool HasInteger128CheckedConstraint(MetadataReader reader, GenericParameter parameter)
    {
        if (parameter.Index != 0 || parameter.Attributes != GenericParameterAttributes.None
            || parameter.GetConstraints().Count != 1) return false;
        var constraint = reader.GetGenericParameterConstraint(parameter.GetConstraints().First()).Type;
        if (constraint.Kind != HandleKind.TypeSpecification) return false;
        var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)constraint).Signature);
        if (!Int128CheckedByte(ref blob, 0x15) || !Int128CheckedByte(ref blob, 0x12)
            || !blob.TryReadCompressedInteger(out int token) || (token & 3) != 0 || (token >> 2) == 0
            || (token >> 2) > reader.TypeDefinitions.Count
            || !Int128CheckedByte(ref blob, 1) || !Int128CheckedByte(ref blob, 0x1e)
            || !Int128CheckedByte(ref blob, 0) || blob.RemainingBytes != 0) return false;
        var numberBase = reader.GetTypeDefinition(SRME.TypeDefinitionHandle(token >> 2));
        return numberBase.GetGenericParameters().Count == 1 && (numberBase.Attributes & TypeAttributes.Interface) != 0
            && IsNumberBaseDefinition(reader, numberBase);
    }

    internal static bool IsInteger128CheckedDecodedSignature(MethodSignature<TypeDesc> signature, ClassInfo target, TypeDesc source) =>
        signature.Header.RawValue == 0x10 && signature.GenericParameterCount == 1
        && signature.ReturnType is { Kind: TypeKind.Class, Class: { } result } && result == target
        && signature.ParameterTypes is [var parameter] && SameInteger128CheckedSource(parameter, source);

    private static bool SameInteger128CheckedSource(TypeDesc left, TypeDesc right) =>
        !left.IsCanonPlaceholder && !right.IsCanonPlaceholder && left.Kind == right.Kind
        && (left.Kind == TypeKind.Primitive ? left.Primitive == right.Primitive
            : left.Kind == TypeKind.Class && left.Class == right.Class);

    internal static bool HasInteger128CheckedFields(ClassInfo cls)
    {
        if (!IsInteger128CheckedType(cls)) return false;
        var reader = cls.Module.Reader;
        int lower = 0, upper = 0;
        foreach (var handle in reader.GetTypeDefinition(cls.Handle).GetFields())
        {
            var field = reader.GetFieldDefinition(handle);
            if ((field.Attributes & FieldAttributes.Static) != 0) continue;
            if (field.Attributes != (FieldAttributes.Private | FieldAttributes.InitOnly)) return false;
            var blob = reader.GetBlobReader(field.Signature);
            if (!Int128CheckedByte(ref blob, 0x06) || !Int128CheckedByte(ref blob, 0x0b) || blob.RemainingBytes != 0) return false;
            if (reader.StringComparer.Equals(field.Name, "_lower")) lower++;
            else if (reader.StringComparer.Equals(field.Name, "_upper")) upper++;
            else return false;
        }
        return lower == 1 && upper == 1;
    }

    private static bool Int128CheckedByte(ref BlobReader blob, byte value) =>
        blob.RemainingBytes != 0 && blob.ReadByte() == value;

    internal static bool IsInteger128CheckedSignature(MetadataReader reader, BlobReader blob,
        bool interfaceForm, TypeDefinitionHandle declaringType = default)
    {
        if (!Int128CheckedByte(ref blob, 0x10) || !Int128CheckedByte(ref blob, 1)
            || !Int128CheckedByte(ref blob, 1)) return false;
        if (interfaceForm)
        {
            if (!Int128CheckedByte(ref blob, 0x13) || !Int128CheckedByte(ref blob, 0)) return false;
        }
        else if (!Int128CheckedByte(ref blob, 0x11) || !Integer128CheckedTypeToken(reader, ref blob, declaringType))
            return false;
        return Int128CheckedByte(ref blob, 0x1e) && Int128CheckedByte(ref blob, 0) && blob.RemainingBytes == 0;
    }

    internal static bool IsInteger128CheckedInstantiation(MetadataReader reader, BlobHandle signature)
    {
        var blob = reader.GetBlobReader(signature);
        return Int128CheckedByte(ref blob, 0x0a) && Int128CheckedByte(ref blob, 1)
            && Integer128CheckedArgument(reader, ref blob) && blob.RemainingBytes == 0;
    }

    internal static bool IsInteger128CheckedOwnerSignature(MetadataReader reader, BlobHandle signature)
    {
        var blob = reader.GetBlobReader(signature);
        return Int128CheckedByte(ref blob, 0x15) && Int128CheckedByte(ref blob, 0x12)
            && Integer128CheckedTypeToken(reader, ref blob) && Int128CheckedByte(ref blob, 1)
            && Integer128CheckedArgument(reader, ref blob) && blob.RemainingBytes == 0;
    }

    internal static bool IsInteger128CheckedTypeSignature(MetadataReader reader, BlobHandle signature)
    {
        var blob = reader.GetBlobReader(signature);
        return Integer128CheckedArgument(reader, ref blob) && blob.RemainingBytes == 0;
    }

    // Decoding erases modifiers and pinned wrappers. Only the finite source
    // encodings and caller substitutions can authorize these checked adapters.
    private static bool Integer128CheckedArgument(MetadataReader reader, ref BlobReader blob)
    {
        if (blob.RemainingBytes == 0) return false;
        byte kind = blob.ReadByte();
        if (kind is >= 3 and <= 0x0b or 0x18 or 0x19) return true;
        if (kind is 0x13 or 0x1e) return blob.TryReadCompressedInteger(out _);
        return kind == 0x11 && Integer128CheckedTypeToken(reader, ref blob);
    }

    private static bool Integer128CheckedTypeToken(MetadataReader reader, ref BlobReader blob,
        TypeDefinitionHandle declaringType = default)
    {
        if (!blob.TryReadCompressedInteger(out int token) || (token >> 2) == 0) return false;
        // A concrete MethodDef must return its own TypeDef. MemberRefs can name a TypeRef.
        if (!declaringType.IsNil)
            return token == (SRME.GetRowNumber(declaringType) << 2) && (token >> 2) <= reader.TypeDefinitions.Count;
        return (token & 3) == 0 ? (token >> 2) <= reader.TypeDefinitions.Count
            : (token & 3) == 1 && (token >> 2) <= reader.TypeReferences.Count;
    }
}
