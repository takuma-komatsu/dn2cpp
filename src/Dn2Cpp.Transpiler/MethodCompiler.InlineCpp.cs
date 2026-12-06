using System.Reflection.Metadata;
using System.Text;

namespace Dn2Cpp;

internal sealed partial class MethodCompiler
{
    // Bodies may not declare dn2cpp_ names, so no body local can capture a placeholder.
    private const string InlineCppParameterName = "dn2cpp_arg";
    private const string InlineCppLocalName = "dn2cpp_param";

    /// <summary>The method's <c>[InlineCpp]</c> body under its own symbol, after the entry
    /// prologue. The user text runs in a lambda returning the C#-natural C++ type, so the
    /// returned value converts to the emitted return type as C# would (a nonzero bool
    /// becomes 1) and user locals cannot collide with the prologue's. Each placeholder
    /// is an lvalue of its parameter's C#-natural type and exact width.</summary>
    internal string CompileInlineCppBody()
    {
        var signature = _method.Signature;
        var parameters = signature.ParameterTypes;
        var referenced = new bool[parameters.Length];
        string body = Compilation.SubstituteInlineCppPlaceholders(_method, _method.InlineCppBody!, i =>
        {
            referenced[i] = true;
            return (IsInlineCppNatural(parameters[i]) ? InlineCppParameterName : InlineCppLocalName) + i;
        });
        string? entryGuard = InitializerEntryGuard(_method);
        var sb = new StringBuilder();
        sb.AppendLine($"// {SingleLineComment(_method.DeclaringClass.FullName)}::{SingleLineComment(_method.Name)}");
        sb.AppendLine(Signature(_method, parameterName: InlineCppParameterName));
        sb.AppendLine("{");
        if (entryGuard is not null)
            sb.AppendLine($"    {entryGuard}();");
        if (_c.ShadowStackEnabled)
            sb.AppendLine($"    Dn2CppShadowFrame __shadowFrame(\"{ShadowFrameName()}\");");
        // A parameter emitted at another type becomes a natural-typed local, an lvalue that
        // behaves like the C# parameter: pointer and byref copies address the same storage.
        // Only a referenced one is declared, since an unused local warns under -Wall.
        for (int i = 0; i < parameters.Length; i++)
        {
            if (!referenced[i] || IsInlineCppNatural(parameters[i]))
                continue;
            string natural = InlineCppNaturalType(parameters[i]);
            // A byref's storage and natural targets are same-size types (uint8_t and bool,
            // intptr_t and uintptr_t, void* and T*) that only reinterpret_cast converts between.
            string cast = parameters[i].Kind == TypeKind.ByRef ? "reinterpret_cast" : "static_cast";
            sb.AppendLine($"    {natural} {InlineCppLocalName}{i} = {cast}<{natural}>({InlineCppParameterName}{i});");
        }
        // Preprocessor directives in the user text must start a line.
        sb.AppendLine($"    return [&]() -> {InlineCppNaturalType(signature.ReturnType)} {{");
        sb.AppendLine(body.Replace("\r\n", "\n"));
        sb.AppendLine("    }();");
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>The C++ type C# means by <paramref name="t"/>, with pointers and byrefs
    /// pointing to the natural type of their target. A function pointer stays <c>void*</c>:
    /// typing it would need a native signature with its calling convention.</summary>
    private static string InlineCppNaturalType(TypeDesc t) => t.Kind switch
    {
        TypeKind.Primitive => t.Primitive switch
        {
            PrimitiveTypeCode.Boolean => "bool",
            PrimitiveTypeCode.UIntPtr => "uintptr_t",
            _ => CppTypes.StorageOf(t),
        },
        TypeKind.Class when t.Class!.IsEnum => CppTypes.EnumStorage(t.Class.EnumUnderlying),
        TypeKind.Pointer when t.IsFunctionPointer => "void*",
        TypeKind.Pointer or TypeKind.ByRef => InlineCppNaturalType(t.Element!) + "*",
        _ => CppTypes.Of(t),
    };

    private static bool IsInlineCppNatural(TypeDesc t) => InlineCppNaturalType(t) == CppTypes.Of(t);
}
