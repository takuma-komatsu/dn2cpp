using Mono.Cecil;
using MetadataTokens = System.Reflection.Metadata.Ecma335.MetadataTokens;
using MetadataReaderExtensions = System.Reflection.Metadata.PEReaderExtensions;

namespace Dn2Cpp;

internal sealed partial class AssemblyDiet
{
    private bool IsCopiedDecimal128Significand(MethodDefinition method, string owner)
    {
        if (owner != Decimal128SignificandContract.Owner || method.Name != Decimal128SignificandContract.Name
            || method.Module.Assembly?.Name.Name != "System.Private.CoreLib" || method.DeclaringType.FullName != owner
            || method.MetadataToken.TokenType != TokenType.Method || method.MetadataToken.RID == 0
            || !_byModule.TryGetValue(method.Module, out var assembly)) return false;
        return Decimal128SignificandContract.IsDefinition(MetadataReaderExtensions.GetMetadataReader(assembly.PE),
            MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID));
    }
}
