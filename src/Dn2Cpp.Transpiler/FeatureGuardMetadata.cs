using System.Reflection;
using System.Reflection.Metadata;

namespace Dn2Cpp;

internal static class FeatureGuardMetadata
{
    private const string Diagnostics = "System.Diagnostics.CodeAnalysis.";
    internal const string AttributeName = Diagnostics + "FeatureGuardAttribute";
    private const string RequiresDynamicCode = Diagnostics + "RequiresDynamicCodeAttribute";

    internal static IEnumerable<MethodDefinitionHandle> DynamicCodeGetters(MetadataReader reader)
    {
        foreach (var handle in reader.PropertyDefinitions)
        {
            var property = reader.GetPropertyDefinition(handle);
            if (!IsStaticBooleanSignature(reader, property.Signature, SignatureKind.Property))
                continue;
            var accessors = property.GetAccessors();
            if (accessors.Getter.IsNil || !accessors.Setter.IsNil)
                continue;
            var getter = reader.GetMethodDefinition(accessors.Getter);
            // A constrained static-virtual call selects its implementation at dispatch.
            const MethodAttributes getterFlags = MethodAttributes.Static | MethodAttributes.SpecialName;
            if ((getter.Attributes & (getterFlags | MethodAttributes.Virtual)) == getterFlags
                && IsStaticBooleanSignature(reader, getter.Signature)
                && GuardsDynamicCode(reader, property.GetCustomAttributes()))
                yield return accessors.Getter;
        }
    }

    internal static bool IsStaticBooleanSignature(MetadataReader reader, BlobHandle signature,
        SignatureKind kind = SignatureKind.Method)
    {
        var blob = reader.GetBlobReader(signature);
        return blob.Length == 3 && blob.ReadByte() == (byte)kind
            && blob.ReadByte() == 0 && blob.ReadByte() == (byte)SignatureTypeCode.Boolean;
    }

    private static bool GuardsDynamicCode(MetadataReader reader, CustomAttributeHandleCollection attributes)
    {
        bool guarded = false;
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            switch (PreservationReader.AttributeTypeName(reader, attribute))
            {
                case Diagnostics + "FeatureSwitchDefinitionAttribute":
                    // An explicit switch owns the value even when it has no configured setting.
                    if (FixedArgument(reader, attribute, "System.String") is not null)
                        return false;
                    break;
                case AttributeName:
                    if (FixedArgument(reader, attribute, "System.Type") is { } type
                        && (type == RequiresDynamicCode || type.StartsWith(RequiresDynamicCode + ",", StringComparison.Ordinal)))
                        guarded = true;
                    break;
            }
        }
        return guarded;
    }

    private static string? FixedArgument(MetadataReader reader, CustomAttribute attribute, string parameterType)
    {
        var constructor = attribute.Constructor;
        try
        {
            var signature = constructor.Kind == HandleKind.MethodDefinition
                ? reader.GetMethodDefinition((MethodDefinitionHandle)constructor).DecodeSignature(RawSignatureProvider.Instance, null)
                : reader.GetMemberReference((MemberReferenceHandle)constructor).DecodeMethodSignature(RawSignatureProvider.Instance, null);
            if (signature.Header.RawValue != 0x20 || signature.ReturnType != "System.Void"
                || signature.ParameterTypes is not [var parameter] || parameter != parameterType)
                return null;
            var value = reader.GetBlobReader(attribute.Value);
            if (value.ReadUInt16() != 1) return null;
            string? argument = value.ReadSerializedString();
            return value.RemainingBytes >= sizeof(ushort) ? argument : null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
}
