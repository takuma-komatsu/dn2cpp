using System.Reflection.Metadata;
using SRME = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace Dn2Cpp;

internal static class RawTypeIdentity
{
    // Attribute policies match only the exact, directly referenced assembly.
    // Forwarders and facade fallback would let a different declaration set policy.
    internal static (TModule Module, TypeDefinitionHandle Handle)? ResolveDirectReference<TModule>(
        TModule source, TypeReferenceHandle handle, IReadOnlyList<TModule> modules,
        Dictionary<(string, string), List<(TModule, TypeDefinitionHandle)>> typeIndex,
        Func<TModule, (string AssemblyName, MetadataReader Reader)> metadata,
        Func<TypeReferenceHandle, (TModule Module, TypeDefinitionHandle Handle)?> resolveDeclaring)
        where TModule : class
    {
        var reader = metadata(source).Reader;
        var reference = reader.GetTypeReference(handle);
        var key = (reader.GetString(reference.Namespace), reader.GetString(reference.Name));
        if (!typeIndex.TryGetValue(key, out var candidates))
            return null;

        var scope = reference.ResolutionScope;
        TModule target;
        TypeDefinitionHandle declaring = default;
        if (scope.Kind == HandleKind.TypeReference)
        {
            // Re-enter the caller's walk so its cycle checks cover enclosing types.
            if (resolveDeclaring((TypeReferenceHandle)scope) is not { } parent)
                return null;
            target = parent.Module;
            declaring = parent.Handle;
        }
        else if (scope.Kind == HandleKind.AssemblyReference)
        {
            string assembly = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)scope).Name);
            if (modules.FirstOrDefault(m => metadata(m).AssemblyName == assembly) is not { } loaded)
                return null;
            target = loaded;
        }
        else if (scope.Kind == HandleKind.ModuleDefinition)
            target = source;
        else
            return null;

        var targetReader = metadata(target).Reader;
        foreach (var (module, candidate) in candidates)
            if (module == target && targetReader.GetTypeDefinition(candidate).GetDeclaringType() == declaring)
                return (module, candidate);
        return null;
    }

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
