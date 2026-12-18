using Mono.Cecil;
using MetadataTokens = System.Reflection.Metadata.Ecma335.MetadataTokens;
using MetadataReaderExtensions = System.Reflection.Metadata.PEReaderExtensions;

namespace Dn2Cpp;

internal sealed partial class AssemblyDiet
{
    private readonly HashSet<MethodDefinition> _textInfoCasingEdges = new();

    private bool IsCopiedTextInfoTitleCaseBody(MethodDefinition method, string owner) =>
        TextInfoCasingContract.IsBodyName(owner, method.Name) && method.DeclaringType.FullName == owner
        && method.MetadataToken is { TokenType: TokenType.Method, RID: > 0 }
        && _byModule.TryGetValue(method.Module, out var assembly)
        && TextInfoCasingContract.IsBody(MetadataReaderExtensions.GetMetadataReader(assembly.PE),
            MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID), method.Name);

    private void ReachTextInfoCasing(MethodDefinition method)
    {
        if (method.Name is not ("ToUpper" or "ToLower")
            || method.DeclaringType.FullName != TextInfoCasingContract.Owner
            || method.MetadataToken is not { TokenType: TokenType.Method, RID: > 0 }
            || !_byModule.TryGetValue(method.Module, out var assembly))
            return;
        var reader = MetadataReaderExtensions.GetMetadataReader(assembly.PE);
        var entry = MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID);
        if (!TextInfoCasingContract.IsCasingEntry(reader, entry, method.Name, out _)
            || !_textInfoCasingEdges.Add(method))
            return;
        var handle = TextInfoCasingContract.FindInvariantCasing(reader, entry, method.Name);
        if (handle.IsNil)
            throw new NotSupportedException($"TextInfo.{method.Name} requires the CoreLib invariant casing body");
        MarkMethod((MethodDefinition)method.Module.LookupToken(MetadataTokens.GetToken(handle)));
    }
}
