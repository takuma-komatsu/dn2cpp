using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Dn2Cpp;

internal static partial class CoreIntrinsics
{
    // Their managed bodies own padding, reduction order, store widths and alignment.
    internal static string? ConcreteVectorWrapperOwner(string name) => name switch
    {
        "ExtractMostSignificantBits" or "Store" or "StoreAligned" or "StoreAlignedNonTemporal" or "StoreUnsafe"
            => "System.Numerics.Vector",
        "Distance" or "DistanceSquared" or "Length" or "LengthSquared" or "Normalize"
            => "System.Runtime.Intrinsics.Vector128",
        _ => IsConcreteVectorReductionName(name) ? "System.Runtime.Intrinsics.Vector128" : null,
    };

    internal static bool IsConcreteVectorWrapperCandidate(string name, MethodSignature<TypeDesc> signature)
    {
        if (IsConcreteVectorReductionName(name)) return IsConcreteVectorReductionCandidate(signature);
        // Only the Numerics facade has generic siblings. The destination of
        // StoreUnsafe<T> may itself be ref Vector2 without selecting the overload.
        return signature.GenericParameterCount == 0 || ConcreteVectorWrapperOwner(name) != "System.Numerics.Vector"
            || signature.ParameterTypes.Length != 0 && IsConcreteVectorElementOperand(signature.ParameterTypes[0]);
    }

    internal static bool IsConcreteVectorWrapperSignature(string name, MethodSignature<TypeDesc> signature, Module module,
        BlobReader blob, bool definition = false)
    {
        int count = signature.ParameterTypes.Length;
        if (signature.Header.RawValue != 0 || signature.GenericParameterCount != 0 || signature.RequiredParameterCount != count
            || count == 0 || signature.ParameterTypes[0] is not { Kind: TypeKind.Class, IsCanonPlaceholder: false, Class: { } vector }
            || vector.Module != module || vector.Handle.IsNil) return false;
        int token = definition ? MetadataTokens.GetRowNumber(vector.Handle) << 2 : 0;
        if (IsConcreteVectorReductionName(name))
            return IsConcreteVectorReductionSignature(name, signature, module)
                && IsConcreteVectorReductionRawSignature(name, blob, token);
        if (blob.RemainingBytes < 3 || blob.ReadByte() != 0 || blob.ReadByte() != count) return false;
        if (ConcreteVectorWrapperOwner(name) == "System.Runtime.Intrinsics.Vector128")
        {
            if (count != (name is "Distance" or "DistanceSquared" ? 2 : 1)
                || !IsVectorValueClass(vector) || vector.IntrinsicCppName != "Dn2CppVector128" || vector.IsByRefLike
                || vector.Context.TypeArgs[0].Primitive != PrimitiveTypeCode.Single) return false;
            if (name != "Normalize" && !ReadWrapperPrimitive(ref blob, signature.ReturnType, PrimitiveTypeCode.Single)) return false;
            for (int i = name == "Normalize" ? -1 : 0; i < count; i++)
            {
                var operand = i < 0 ? signature.ReturnType : signature.ParameterTypes[i];
                if (operand.Kind != TypeKind.Class || operand.IsCanonPlaceholder || operand.Class != vector
                    || !ReadVectorTypePrefix(ref blob, token) || blob.RemainingBytes == 0 || blob.ReadByte() != 0x0c) return false;
            }
            return blob.RemainingBytes == 0;
        }
        bool extract = name == "ExtractMostSignificantBits";
        if (ConcreteVectorWrapperOwner(name) != "System.Numerics.Vector" || ConcreteVectorElementCount(vector, module) == 0
            || !ReadWrapperPrimitive(ref blob, signature.ReturnType, extract ? PrimitiveTypeCode.UInt32 : PrimitiveTypeCode.Void)
            || !ReadConcreteVectorToken(ref blob, out int actual) || definition && actual != token) return false;
        if (extract) return count == 1 && blob.RemainingBytes == 0;
        bool byRef = name == "StoreUnsafe";
        if (count != 2 && !(byRef && count == 3)) return false;
        var destination = signature.ParameterTypes[1];
        return destination.Kind == (byRef ? TypeKind.ByRef : TypeKind.Pointer)
            && !destination.IsFunctionPointer && !destination.IsCanonPlaceholder && destination.Element is { } element
            && blob.RemainingBytes > 0 && blob.ReadByte() == (byRef ? 0x10 : 0x0f)
            && ReadWrapperPrimitive(ref blob, element, PrimitiveTypeCode.Single)
            && (count == 2 || ReadWrapperPrimitive(ref blob, signature.ParameterTypes[2], PrimitiveTypeCode.UIntPtr))
            && blob.RemainingBytes == 0;
    }

    private static bool ReadWrapperPrimitive(ref BlobReader blob, TypeDesc type, PrimitiveTypeCode code) =>
        type.Kind == TypeKind.Primitive && !type.IsCanonPlaceholder && type.Primitive == code
        && blob.RemainingBytes > 0 && blob.ReadByte() == (byte)code;

    internal static bool IsConcreteVectorWrapper(MethodInfo method)
    {
        var owner = method.DeclaringClass;
        if (ConcreteVectorWrapperOwner(method.Name) != owner.FullName || !IsVectorEstimateOwner(owner)
            || method.Module != owner.Module || method.Handle.IsNil || method.IsSynthetic
            || method.Context.TypeArgs.Length != 0 || method.Context.MethodArgs.Length != 0 || method.Rva == 0 || method.PInvoke is not null)
            return false;
        var access = owner.FullName == "System.Numerics.Vector" ? MethodAttributes.Public : MethodAttributes.Assembly;
        var impl = method.Name is "Store" or "StoreAlignedNonTemporal" ? MethodImplAttributes.IL : MethodImplAttributes.AggressiveInlining;
        if (method.Attributes != (access | MethodAttributes.Static | MethodAttributes.HideBySig) || method.ImplAttributes != impl)
            return false;
        var reader = method.Module.Reader;
        var definition = reader.GetMethodDefinition(method.Handle);
        return definition.GetDeclaringType() == owner.Handle && definition.GetGenericParameters().Count == 0
            && definition.Attributes == method.Attributes && definition.ImplAttributes == method.ImplAttributes
            && definition.RelativeVirtualAddress == method.Rva && reader.StringComparer.Equals(definition.Name, method.Name)
            && IsConcreteVectorWrapperSignature(method.Name, method.Signature, owner.Module, reader.GetBlobReader(definition.Signature), definition: true);
    }

    internal static void ValidateConcreteVectorWrapper(MethodInfo method)
    {
        if (ConcreteVectorWrapperOwner(method.Name) == method.DeclaringClass.FullName
            && IsConcreteVectorWrapperCandidate(method.Name, method.Signature) && !IsConcreteVectorWrapper(method))
            throw new NotSupportedException($"Vector {method.Name} requires its exact CoreLib declaration");
    }
}
