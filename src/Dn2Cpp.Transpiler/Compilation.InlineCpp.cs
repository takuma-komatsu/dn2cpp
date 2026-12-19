using System.Globalization;
using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

internal sealed partial class Compilation
{
    private const string InlineCppAttributeName = "Dn2Cpp.Runtime.InlineCppAttribute";
    private const string InlineCppPreambleAttributeName = "Dn2Cpp.Runtime.InlineCppPreambleAttribute";

    // Include generic definitions that pass 2 never models, so their instantiations
    // cannot silently ignore an attribute on the original definition.
    private void ReadMethodBodyAttributes(Module module)
    {
        var reader = module.Reader;
        if (!NamesMethodBodyAttribute(reader))
            return;
        foreach (var handle in reader.CustomAttributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.MethodDefinition)
                continue;
            var method = (MethodDefinitionHandle)attribute.Parent;
            string? name = AttributeTypeName(reader, attribute);
            if (name == InlineCppAttributeName)
            {
                string body = attribute.DecodeValue(AttrProvider).FixedArguments is [{ Value: string text }] ? text : "";
                (module.InlineCppBodies ??= new())[method] = body;
            }
            else if (name is "Dn2Cpp.Runtime.ConstExprAttribute" or "Dn2Cpp.Runtime.ConstEvalAttribute")
            {
                var mode = name == "Dn2Cpp.Runtime.ConstExprAttribute" ? ConstantMode.ConstExpr : ConstantMode.ConstEval;
                if (!(module.ConstantModes ??= new()).TryAdd(method, mode))
                {
                    var definition = reader.GetMethodDefinition(method);
                    throw new MethodOptimizationException(
                        $"{TypeFullName(reader, definition.GetDeclaringType())}.{reader.GetString(definition.Name)}: "
                        + "specify only one [ConstExpr] or [ConstEval] attribute");
                }
            }
        }
    }

    // Spares the attribute walk in the modules, CoreLib among them, that cannot use it.
    private static bool NamesMethodBodyAttribute(MetadataReader reader)
    {
        bool Matches(StringHandle ns, StringHandle name) =>
            reader.StringComparer.Equals(ns, "Dn2Cpp.Runtime")
            && (reader.StringComparer.Equals(name, "InlineCppAttribute")
                || reader.StringComparer.Equals(name, "ConstExprAttribute")
                || reader.StringComparer.Equals(name, "ConstEvalAttribute"));

        foreach (var handle in reader.TypeReferences)
        {
            var type = reader.GetTypeReference(handle);
            if (Matches(type.Namespace, type.Name))
                return true;
        }
        foreach (var handle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(handle);
            if (Matches(type.Namespace, type.Name))
                return true;
        }
        return false;
    }

    /// <summary>Refuses a reachable <c>[InlineCpp]</c> method whose C++ body cannot stand in
    /// for the C# one. Runs before any translation unit is written.</summary>
    private void ValidateInlineCpp(MethodInfo m)
    {
        string? rule = InlineCppMethodProblem(m);
        if (rule is null)
        {
            var signature = m.EnsureSignature().Signature;
            var names = InlineCppParameterNames(m);
            if (signature.Header.CallingConvention == SignatureCallingConvention.VarArgs)
                rule = "varargs methods are not supported";
            else if (signature.ReturnType.Kind == TypeKind.ByRef)
                rule = "a byref return is not supported";
            else if (!signature.ReturnType.IsVoid && InlineCppTypeProblem(signature.ReturnType) is { } returned)
                rule = $"the return type {signature.ReturnType} is {returned}";
            for (int i = 0; rule is null && i < signature.ParameterTypes.Length; i++)
            {
                var type = signature.ParameterTypes[i];
                if (InlineCppTypeProblem(type.Kind == TypeKind.ByRef ? type.Element! : type) is { } problem)
                    rule = $"parameter '{names[i]}' has type {type}, which is {problem}";
            }
            if (rule is null)
                SubstituteInlineCppPlaceholders(m, m.InlineCppBody!, static _ => "");
        }
        if (rule is not null)
            throw new NotSupportedException($"{ReflectionTypeName(m.DeclaringClass)}.{m.Name}: [InlineCpp] {rule}");
    }

    private static string? InlineCppMethodProblem(MethodInfo m) =>
        m.Context.MethodArgs.Length != 0 || m.DeclaringClass.GenericArity != 0
            ? "generic methods and methods of generic types are not supported"
        : !m.IsStatic ? "the method must be static"
        : m.Name == ".cctor" ? "a static constructor is not supported"
        : m.Rva == 0 ? "the method needs a C# body"
        : m.HasMethodAttribute("Dn2Cpp.Runtime.ForceInliningAttribute") ? "cannot be combined with [ForceInlining]"
        : m.IsHotPath ? "cannot be combined with [HotPath]"
        : m.IsUnmanagedCallersOnly ? "cannot be combined with [UnmanagedCallersOnly]"
        : m.IsSynchronized ? "cannot be combined with MethodImplOptions.Synchronized"
        : m.HasObfuscateAttribute ? "cannot be combined with [Obfuscate]"
        : null;

    /// <summary>Why a value of <paramref name="t"/> cannot cross the C++ boundary, or null
    /// for unmanaged data: a primitive, an enum, a pointer or a struct of those.</summary>
    private string? InlineCppTypeProblem(TypeDesc t)
    {
        switch (t.Kind)
        {
            case TypeKind.Primitive:
                return t.Primitive switch
                {
                    PrimitiveTypeCode.String or PrimitiveTypeCode.Object => "a reference type",
                    PrimitiveTypeCode.TypedReference => "a byref-like type",
                    _ => null,
                };
            case TypeKind.Pointer:
                return null;
            case TypeKind.Class:
                var cls = EnsureShape(t.Class!);
                if (cls.IsEnum)
                    return null;
                if (!cls.IsValueType)
                    return "a reference type";
                if (cls.IsByRefLike)
                    return "a byref-like type";
                foreach (var field in cls.Fields)
                    if (!field.IsStatic && !field.IsLiteral && InlineCppTypeProblem(field.Type) is { } problem)
                        return $"a struct whose field '{field.Name}' is {problem}";
                // An intrinsic value type's IL fields describe the BCL layout, not its runtime struct.
                return t.ContainsGcReferences() ? "a struct that holds a managed reference" : null;
            case TypeKind.SZArray or TypeKind.MDArray:
                return "an array";
            default:
                return "not an unmanaged type";
        }
    }

    /// <summary>Metadata parameter names by position.</summary>
    internal static string?[] InlineCppParameterNames(MethodInfo m)
    {
        var reader = m.Module.Reader;
        var names = new string?[m.Signature.ParameterTypes.Length];
        foreach (var handle in reader.GetMethodDefinition(m.Handle).GetParameters())
        {
            var parameter = reader.GetParameter(handle);
            int index = parameter.SequenceNumber - 1;
            if ((uint)index < (uint)names.Length)
                names[index] = reader.GetString(parameter.Name);
        }
        return names;
    }

    /// <summary>The body with each <c>$name</c> replaced by <paramref name="argument"/> of
    /// that parameter's position and each <c>$$</c> by <c>$</c>. A <c>$</c> followed by
    /// anything else stays. The text is not lexed as C++, so <c>$$</c> is the only escape.</summary>
    internal static string SubstituteInlineCppPlaceholders(MethodInfo m, string body, Func<int, string> argument)
    {
        string?[] names = InlineCppParameterNames(m);
        var sb = new StringBuilder(body.Length);
        for (int i = 0; i < body.Length; i++)
        {
            char next = i + 1 < body.Length ? body[i + 1] : '\0';
            if (body[i] != '$' || next != '$' && !IsIdentifierStart(next))
            {
                sb.Append(body[i]);
                continue;
            }
            if (next == '$')
            {
                sb.Append('$');
                i++;
                continue;
            }
            int end = i + 2;
            bool formatted = false;
            while (end < body.Length && IsIdentifierPart(body[end]))
                formatted |= char.GetUnicodeCategory(body[end++]) == UnicodeCategory.Format;
            string name = body[(i + 1)..end];
            int index = Array.IndexOf(names, formatted ? WithoutFormatting(name) : name);
            if (index < 0)
                throw new NotSupportedException(
                    $"{ReflectionTypeName(m.DeclaringClass)}.{m.Name}: [InlineCpp] ${name} names no parameter");
            sb.Append(argument(index));
            i = end - 1;
        }
        return sb.ToString();

        // C#'s identifier characters, as Roslyn classifies them, so every parameter name resolves.
        static bool IsIdentifierStart(char c) => c == '_' || IsLetter(char.GetUnicodeCategory(c));
        static bool IsIdentifierPart(char c)
        {
            var category = char.GetUnicodeCategory(c);
            return IsLetter(category) || category is UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.Format;
        }
        static bool IsLetter(UnicodeCategory category) => category is UnicodeCategory.UppercaseLetter
            or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber;
        // C# compares identifiers without formatting characters, and Roslyn drops them from metadata names.
        static string WithoutFormatting(string name)
        {
            var key = new StringBuilder(name.Length);
            foreach (char c in name)
                if (char.GetUnicodeCategory(c) != UnicodeCategory.Format)
                    key.Append(c);
            return key.ToString();
        }
    }

    /// <summary>The preambles an <c>[InlineCpp]</c> method needs, in the order they apply:
    /// its assembly's, each enclosing type's from the outermost, then its own.</summary>
    internal List<string> InlineCppPreambles(MethodInfo m)
    {
        var reader = m.Module.Reader;
        var types = new List<TypeDefinitionHandle>();
        for (var type = m.DeclaringClass.Handle; !type.IsNil; type = reader.GetTypeDefinition(type).GetDeclaringType())
            types.Add(type);
        var preambles = new List<string>();
        AddInlineCppPreambles(reader, reader.GetAssemblyDefinition().GetCustomAttributes(), preambles);
        for (int i = types.Count - 1; i >= 0; i--)
            AddInlineCppPreambles(reader, reader.GetTypeDefinition(types[i]).GetCustomAttributes(), preambles);
        AddInlineCppPreambles(reader, reader.GetMethodDefinition(m.Handle).GetCustomAttributes(), preambles);
        return preambles;
    }

    private void AddInlineCppPreambles(MetadataReader reader, CustomAttributeHandleCollection attributes, List<string> into)
    {
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (AttributeTypeName(reader, attribute) == InlineCppPreambleAttributeName
                && attribute.DecodeValue(AttrProvider).FixedArguments is [{ Value: string code }])
                into.Add(code.Replace("\r\n", "\n"));
        }
    }
}
