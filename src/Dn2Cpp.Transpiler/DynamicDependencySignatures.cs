using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace Dn2Cpp;

/// <summary>Resolves relative documentation IDs in the target type's own metadata.</summary>
internal static class DynamicDependencySignatures
{
    public static IEnumerable<EntityHandle> Select(MetadataReader reader, TypeDefinitionHandle owner, DynamicDependencyMember member)
    {
        var type = reader.GetTypeDefinition(owner);
        if (member.CanNameGenericType)
        {
            string name = member.Name + "`" + member.GenericArity;
            foreach (var handle in type.GetNestedTypes())
                if (reader.StringComparer.Equals(reader.GetTypeDefinition(handle).Name, name))
                    yield return handle;
        }
        foreach (var handle in type.GetMethods())
        {
            var method = reader.GetMethodDefinition(handle);
            if (!reader.StringComparer.Equals(method.Name, member.Name)
                || method.GetGenericParameters().Count != member.GenericArity)
                continue;
            if (member.Parameters is null && member.ReturnType is null
                || Matches(method.DecodeSignature(DocumentationTypes.Instance, null), member))
                yield return handle;
        }
        if (member.GenericArity != 0 || member.ReturnType is not null)
            yield break;
        foreach (var handle in type.GetProperties())
        {
            var property = reader.GetPropertyDefinition(handle);
            if (reader.StringComparer.Equals(property.Name, member.Name)
                && (member.Parameters is null || Matches(property.DecodeSignature(DocumentationTypes.Instance, null), member)))
                yield return handle;
        }
        if (member.Parameters is not null)
            yield break;
        foreach (var handle in type.GetFields())
            if (reader.StringComparer.Equals(reader.GetFieldDefinition(handle).Name, member.Name))
                yield return handle;
        foreach (var handle in type.GetEvents())
            if (reader.StringComparer.Equals(reader.GetEventDefinition(handle).Name, member.Name))
                yield return handle;
        foreach (var handle in type.GetNestedTypes())
            if (reader.StringComparer.Equals(reader.GetTypeDefinition(handle).Name, member.Name))
                yield return handle;
    }

    private static bool Matches(MethodSignature<string> signature, DynamicDependencyMember member)
    {
        var parameters = member.Parameters ?? Array.Empty<string>();
        if (signature.ParameterTypes.Length != parameters.Length
            || (member.ReturnType is { } required && signature.ReturnType.Replace('+', '.') != required))
            return false;
        for (int i = 0; i < parameters.Length; i++)
            if (signature.ParameterTypes[i].Replace('+', '.') != parameters[i])
                return false;
        return true;
    }

    private sealed class DocumentationTypes : ISignatureTypeProvider<string, object?>
    {
        public static readonly DocumentationTypes Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode code) => "System." + code;
        // Retain '+' internally so the generic argument list can be projected
        // onto each segment of a constructed nested type.
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => RawSignatureProvider.TypeDefinitionName(reader, handle);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => RawSignatureProvider.TypeReferenceName(reader, handle);
        public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, context);
        public string GetSZArrayType(string element) => element + "[]";
        public string GetArrayType(string element, ArrayShape shape)
        {
            string result = element + "[";
            for (int i = 0; i < shape.Rank; i++)
            {
                if (i > 0)
                    result += ",";
                result += (i < shape.LowerBounds.Length ? shape.LowerBounds[i] : 0) + ":";
                if (i < shape.Sizes.Length)
                    result += shape.Sizes[i];
            }
            return result + "]";
        }
        public string GetByReferenceType(string element) => element + "@";
        public string GetPointerType(string element) => element + "*";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "?";
        public string GetGenericMethodParameter(object? context, int index) => "``" + index;
        public string GetGenericTypeParameter(object? context, int index) => "`" + index;
        public string GetModifiedType(string modifier, string type, bool isRequired) => type;
        public string GetPinnedType(string element) => element;
        public string GetGenericInstantiation(string generic, ImmutableArray<string> args)
        {
            var parts = generic.Split('+');
            int index = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                int tick = parts[i].LastIndexOf('`');
                if (tick < 0)
                    continue;
                if (!int.TryParse(parts[i].Substring(tick + 1), out int arity)
                    || arity <= 0 || arity > args.Length - index)
                    return "?";
                string part = parts[i].Substring(0, tick) + "{";
                for (int j = 0; j < arity; j++)
                {
                    if (j > 0)
                        part += ",";
                    part += args[index++];
                }
                parts[i] = part + "}";
            }
            return index == args.Length ? string.Join(".", parts) : "?";
        }
    }
}
