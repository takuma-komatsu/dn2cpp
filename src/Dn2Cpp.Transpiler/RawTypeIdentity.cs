using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal static class RawTypeIdentity
{
    internal static (string Assembly, string Name) FromType(
        MetadataReader reader, EntityHandle handle, string assembly)
    {
        if (handle.IsNil)
            return ("", "");
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var type = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
            string name = reader.GetString(type.Name);
            var parent = type.GetDeclaringType();
            if (!parent.IsNil)
                return (assembly, FromType(reader, parent, assembly).Name + "+" + name);
            string ns = reader.GetString(type.Namespace);
            return (assembly, ns.Length == 0 ? name : ns + "." + name);
        }
        if (handle.Kind == HandleKind.TypeReference)
        {
            var type = reader.GetTypeReference((TypeReferenceHandle)handle);
            string name = reader.GetString(type.Name);
            if (type.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var parent = FromType(reader, type.ResolutionScope, assembly);
                return (parent.Assembly, parent.Name + "+" + name);
            }
            if (type.ResolutionScope.Kind == HandleKind.AssemblyReference)
                assembly = reader.GetString(reader.GetAssemblyReference(
                    (AssemblyReferenceHandle)type.ResolutionScope).Name);
            string ns = reader.GetString(type.Namespace);
            return (assembly, ns.Length == 0 ? name : ns + "." + name);
        }
        if (handle.Kind == HandleKind.TypeSpecification)
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
            if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                return ("", "");
            blob.ReadSignatureTypeCode();
            int coded = blob.ReadCompressedInteger();
            EntityHandle definition = (coded & 3) switch
            {
                0 => SRME.TypeDefinitionHandle(coded >> 2),
                1 => SRME.TypeReferenceHandle(coded >> 2),
                _ => default,
            };
            return FromType(reader, definition, assembly);
        }
        return ("", "");
    }

    internal static (string Assembly, string Name) FromExport(
        MetadataReader reader, ExportedTypeHandle handle, string assembly)
    {
        var type = reader.GetExportedType(handle);
        string name = reader.GetString(type.Name);
        if (type.Implementation.Kind == HandleKind.ExportedType)
        {
            var parent = FromExport(reader, (ExportedTypeHandle)type.Implementation, assembly);
            return (parent.Assembly, parent.Name + "+" + name);
        }
        if (type.Implementation.Kind == HandleKind.AssemblyReference)
            assembly = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)type.Implementation).Name);
        string ns = reader.GetString(type.Namespace);
        return (assembly, ns.Length == 0 ? name : ns + "." + name);
    }
}
