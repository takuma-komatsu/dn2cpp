using System.Reflection.Metadata;

namespace Dn2Cpp;

internal sealed partial class PreservationReader
{
    private const string DescriptorResource = "ILLink.Descriptors.xml";

    private readonly Dictionary<int, ManifestResourceHandle> _embeddedResources = new();
    internal sealed class EmbeddedDiagnostics
    {
        internal readonly List<string> Warnings = new();
        internal string? Error;
    }

    private readonly Dictionary<int, (LinkNode Policies, EmbeddedDiagnostics Diagnostics)> _effectiveEmbedded = new();
    private bool _readFallbackResources;

    // ILDiet exports each owner's resolved targets separately. An owner kept only by
    // conservative IL analysis must not admit those targets into native reachability.
    private void ReadEffectiveEmbeddedGroups(LinkNode root, string path)
    {
        for (int i = root.Children.Count - 1; i >= 0; i--)
        {
            var group = root.Children[i];
            if (group.Name != "embedded")
                continue;
            root.Children.RemoveAt(i);
            if (group.Attr("fallback") == "true")
            {
                RequireOnly(group, path, new[] { "fallback" });
                if (_readFallbackResources || group.Children.Count != 0)
                    throw LinkError(path, "invalid embedded descriptor fallback");
                _readFallbackResources = true;
                continue;
            }
            RequireOnly(group, path, new[] { "owner", "error" });
            string owner = Required(group, path, "owner");
            var module = Modules.FirstOrDefault(m => m.AssemblyName == owner);
            if (module is null || _effectiveEmbedded.ContainsKey(module.Index))
                throw LinkError(path, $"invalid embedded descriptor owner '{owner}'");
            var linker = new LinkNode { Name = "linker" };
            var diagnostics = new EmbeddedDiagnostics { Error = group.Attr("error") };
            foreach (var child in group.Children)
            {
                if (child.Name != "warning")
                    linker.Children.Add(child);
                else
                {
                    RequireOnly(child, path, new[] { "message" });
                    if (child.Children.Count != 0) throw LinkError(path, "invalid embedded descriptor warning");
                    diagnostics.Warnings.Add(Required(child, path, "message"));
                }
            }
            ValidateLinkSchema(linker, path, effective: true);
            _effectiveEmbedded.Add(module.Index, (linker, diagnostics));
        }
    }

    internal HashSet<int> EmbeddedOwners()
    {
        var owners = new HashSet<int>(_effectiveEmbedded.Keys);
        if (EffectiveLinkXmlPath is not null && !_readFallbackResources)
            return owners;
        HashSet<int>? catalogue = null;
        foreach (var module in Modules)
        {
            if (module.IsTargetFramework || module.AssemblyName == "System.Private.CoreLib" || owners.Contains(module.Index))
                continue;
            foreach (var handle in module.Reader.ManifestResources)
            {
                var resource = module.Reader.GetManifestResource(handle);
                if (!resource.Implementation.IsNil || !module.Reader.StringComparer.Equals(resource.Name, DescriptorResource))
                    continue;
                var identity = module.Reader.GetAssemblyDefinition();
                if (!identity.PublicKey.IsNil)
                {
                    if (TargetFrameworkAssets.IsRuntimeDescriptorAssembly(module.AssemblyName, module.Reader, identity))
                        break;
                    catalogue ??= TargetFrameworkAssets.Classify(Modules.Select(m => m.OriginalPath).ToArray());
                    if (catalogue.Contains(module.Index)) break;
                }
                _embeddedResources.Add(module.Index, handle);
                owners.Add(module.Index);
                break;
            }
        }
        return owners;
    }

    internal Dictionary<(int Module, TypeDefinitionHandle Type), PreservePolicy> ReadEmbeddedDescriptor(
        int owner, out HashSet<int> preservedAssemblies, EmbeddedDiagnostics? diagnostics = null)
    {
        var reader = new PreservationReader(Modules, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>())
        {
            EffectiveLinkXmlPath = EffectiveLinkXmlPath,
            _embeddedWarnings = diagnostics?.Warnings,
            _warnings = _warnings,
        };
        if (_effectiveEmbedded.TryGetValue(owner, out var effective))
        {
            foreach (string warning in effective.Diagnostics.Warnings) reader.EmitWarning(warning);
            if (effective.Diagnostics.Error is { } error) throw new NotSupportedException(error);
            reader.ApplyLinkDocument(EffectiveLinkXmlPath!, effective.Policies, embeddedGroup: true);
        }
        else
        {
            var module = Modules[owner];
            string origin = module.AssemblyName + ":" + DescriptorResource;
            try
            {
                var resource = module.Reader.GetManifestResource(_embeddedResources[owner]);
                using var stream = new MemoryStream(EmbeddedDescriptorBytes(module, resource, origin));
                using var input = new StreamReader(stream);
                var root = LinkXml.Parse(origin, input, maxDepth: 32);
                if (root.Name == "linker" && EmbeddedFeatureEnabled(root, origin))
                    reader.ApplyEmbeddedDescriptor(module, root, origin);
            }
            catch (NotSupportedException error) when (diagnostics is not null)
            {
                // ILDiet may trace dormant methods to preserve copied bytes. Their
                // descriptor cannot fail the program until the native graph needs it.
                diagnostics.Error = error.Message;
                reader._preservePolicies.Clear();
                reader.PreservedAssemblies.Clear();
            }
        }
        preservedAssemblies = reader.PreservedAssemblies;
        return reader._preservePolicies;
    }

    private static byte[] EmbeddedDescriptorBytes(PreservationModule module, ManifestResource resource, string origin)
    {
        var directory = module.PE.PEHeaders.CorHeader?.ResourcesDirectory ?? default;
        if (directory.RelativeVirtualAddress == 0 || directory.Size < sizeof(uint) || resource.Offset < 0)
            throw LinkError(origin, "invalid resource directory");
        var block = module.PE.GetSectionData(directory.RelativeVirtualAddress);
        int end = Math.Min(block.Length, directory.Size);
        if (resource.Offset > end - sizeof(uint))
            throw LinkError(origin, "invalid resource offset");
        int offset = (int)resource.Offset;
        uint size = block.GetReader(offset, sizeof(uint)).ReadUInt32();
        offset += sizeof(uint);
        if (size > end - offset)
            throw LinkError(origin, "invalid resource length");
        return block.GetReader(offset, (int)size).ReadBytes((int)size);
    }

    private void ApplyEmbeddedDescriptor(PreservationModule owner, LinkNode root, string origin)
    {
        // ILLink permits type and namespace selectors directly under the root for the owner.
        ApplyEmbeddedAssembly(owner, root, origin);

        foreach (var assembly in root.Children)
        {
            if (assembly.Name != "assembly" || !EmbeddedFeatureEnabled(assembly, origin))
                continue;
            string name = Required(assembly, origin, "fullname");
            int comma = name.IndexOf(',');
            name = (comma < 0 ? name : name.Substring(0, comma)).Trim();
            if (name.Contains('*'))
            {
                Warn(origin, $"assembly wildcard '{name}' is not supported in an embedded descriptor");
                continue;
            }
            var target = Modules.FirstOrDefault(m => m.AssemblyName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                Warn(origin, $"assembly '{name}' was not loaded");
                continue;
            }
            ApplyEmbeddedAssembly(target, assembly, origin);
        }
    }

    private void ApplyEmbeddedAssembly(PreservationModule module, LinkNode scope, string origin)
    {
        string? preserve = scope.Attr("preserve");
        if (string.Equals(preserve, "all", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(preserve) && !scope.HasChildNodes)
        {
            PreservedAssemblies.Add(module.Index);
            foreach (var handle in module.Reader.TypeDefinitions)
                if (!module.Reader.StringComparer.Equals(module.Reader.GetTypeDefinition(handle).Name, "<Module>"))
                    Policy(module, handle).Kind |= PreserveKind.All;
            return;
        }
        foreach (var selector in scope.Children)
        {
            if (selector.Name == "type" && EmbeddedFeatureEnabled(selector, origin))
                ApplyLinkType(origin, module, EmbeddedType(selector, origin), embedded: true);
            else if (selector.Name == "namespace" && EmbeddedFeatureEnabled(selector, origin))
                ApplyEmbeddedNamespace(module, Required(selector, origin, "fullname"), origin);
        }
    }

    private void ApplyEmbeddedNamespace(PreservationModule module, string name, string origin)
    {
        bool found = false;
        foreach (var handle in module.Reader.TypeDefinitions)
        {
            var top = module.Reader.GetTypeDefinition(handle);
            if (module.Reader.StringComparer.Equals(top.Name, "<Module>"))
                continue;
            for (var declaring = top.GetDeclaringType(); !declaring.IsNil; declaring = top.GetDeclaringType())
                top = module.Reader.GetTypeDefinition(declaring);
            if (!module.Reader.StringComparer.Equals(top.Namespace, name))
                continue;
            Policy(module, handle).Kind |= PreserveKind.All;
            found = true;
        }
        if (!found)
            Warn(origin, $"namespace '{name}' was not found in assembly '{module.AssemblyName}'");
    }

    private RawAssemblyTypeResolver<PreservationModule>? _descriptorTypes;

    private void AddForwardedDescriptorTypes(PreservationModule module, Func<string, bool> matchesName,
        List<(PreservationModule Module, TypeDefinitionHandle Type)> matches)
    {
        foreach (var export in module.Reader.ExportedTypes)
        {
            var (_, name) = RawTypeIdentity.FromExport(module.Reader, export, module.AssemblyName);
            if (!matchesName(name))
                continue;
            _descriptorTypes ??= new RawAssemblyTypeResolver<PreservationModule>(
                Modules.Select(m => (m, m.AssemblyName, m.Reader)));
            if (_descriptorTypes.ResolveNamed(module, module.AssemblyName, name, DescriptorTypeCandidates) is { } target)
                matches.Add(target);
        }
    }

    private IEnumerable<(PreservationModule, TypeDefinitionHandle)> DescriptorTypeCandidates(string ns, string name) =>
        TypeIndex().TryGetValue((ns, name), out var candidates) ? candidates : [];

    private static LinkNode EmbeddedType(LinkNode type, string origin)
    {
        var normalized = new LinkNode { Name = "type" };
        normalized.Attributes.Add("fullname", Required(type, origin, "fullname"));
        // Filtering children must not turn a selective rule into an implicit preserve-all.
        string? preserve = type.Attr("preserve")?.ToLowerInvariant();
        normalized.Attributes.Add("preserve", preserve switch
        {
            null or "" => type.HasChildNodes ? "nothing" : "all",
            "all" or "fields" or "methods" => preserve,
            _ => "nothing",
        });
        if (type.Attr("required") is { Length: > 0 } required
            && (!bool.TryParse(required, out bool value) || !value))
            normalized.Attributes.Add("required", "false");

        foreach (var member in type.Children)
        {
            if (member.Name is not ("field" or "method" or "property" or "event")
                || !EmbeddedFeatureEnabled(member, origin))
                continue;
            if (member.Attr("signature") is { Length: > 0 } signature)
                AddEmbeddedMember(normalized, member, "signature", signature);
            if (member.Attr("name") is { Length: > 0 } name)
                AddEmbeddedMember(normalized, member, "name", name);
        }
        return normalized;
    }

    private static void AddEmbeddedMember(LinkNode type, LinkNode member, string selector, string value)
    {
        var normalized = new LinkNode { Name = member.Name };
        normalized.Attributes.Add(selector, value);
        if (selector == "signature" && member.Name == "property" && member.Attr("accessors") is { } accessors)
        {
            var selected = accessors.ToLowerInvariant().Split(';', StringSplitOptions.RemoveEmptyEntries);
            if (selected.Length > 0 && !selected.Contains("all"))
            {
                bool getter = selected.Contains("get"), setter = selected.Contains("set");
                if (!getter && !setter) return;
                if (getter != setter) normalized.Attributes.Add("accessors", getter ? "get" : "set");
            }
        }
        type.Children.Add(normalized);
    }

    // The published ILLink signature can omit index parameters, generic arity or assembly scopes.
    // Encode the selected row's complete signature before tokens are reassigned by ILDiet.
    internal static string EffectiveMemberDefinition(MetadataReader reader, EntityHandle handle, string name)
    {
        var provider = RawSignatureProvider.Definition;
        string signature = handle.Kind switch
        {
            HandleKind.MethodDefinition => RawSignatureProvider.DefinitionSignature(
                reader.GetMethodDefinition((MethodDefinitionHandle)handle).DecodeSignature(provider, null)),
            HandleKind.PropertyDefinition => RawSignatureProvider.DefinitionSignature(
                reader.GetPropertyDefinition((PropertyDefinitionHandle)handle).DecodeSignature(provider, null)),
            HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)handle)
                .DecodeSignature(provider, null),
            HandleKind.EventDefinition => RawEventType(reader,
                reader.GetEventDefinition((EventDefinitionHandle)handle).Type, provider),
            _ => throw new InvalidOperationException("Unexpected preserved member"),
        };
        return name + " " + signature;
    }

    private static bool EmbeddedSignatureMatches(MetadataReader reader, TypeDefinitionHandle declaring,
        EntityHandle handle, string name, string selector)
    {
        var provider = RawSignatureProvider.ILLink;
        string signature;
        MethodDefinitionHandle? method = null;
        try
        {
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                if (!selector.Contains(" " + name + "(", StringComparison.Ordinal)) return false;
                method = (MethodDefinitionHandle)handle;
                var decoded = reader.GetMethodDefinition(method.Value).DecodeSignature(provider, null);
                signature = decoded.ReturnType + " " + name + "(" + string.Join(",", decoded.ParameterTypes) + ")";
            }
            else
            {
                if (!selector.EndsWith(" " + name, StringComparison.Ordinal)) return false;
                string type = handle.Kind switch
                {
                    HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)handle)
                        .DecodeSignature(provider, null),
                    HandleKind.PropertyDefinition => reader.GetPropertyDefinition((PropertyDefinitionHandle)handle)
                        .DecodeSignature(provider, null).ReturnType,
                    HandleKind.EventDefinition => RawEventType(reader,
                        reader.GetEventDefinition((EventDefinitionHandle)handle).Type, provider),
                    _ => throw new InvalidOperationException("Unexpected descriptor member"),
                };
                signature = type + " " + name;
            }
        }
        catch (BadImageFormatException) { return false; }
        return NamedGenericParameters(reader, declaring, method, signature) == selector;
    }

    // No ILLink feature settings are supplied; --link-feature belongs to external link.xml.
    private static bool EmbeddedFeatureEnabled(LinkNode node, string origin)
    {
        if (node.Attr("feature") is not { Length: > 0 } feature)
            return true;
        if (!bool.TryParse(node.Attr("featurevalue"), out _))
            throw LinkError(origin, $"feature '{feature}' requires a boolean featurevalue");
        if (node.Attr("featuredefault") is not { Length: > 0 } fallback)
            return false;
        if (!bool.TryParse(fallback, out bool enabled) || !enabled)
            throw LinkError(origin, $"feature '{feature}' has an invalid featuredefault (expected true)");
        return true;
    }
}
