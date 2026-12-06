using System;

namespace Dn2Cpp.Runtime;

/// <summary>
/// Supplies the C++ body dn2cpp emits for a static, non-generic method outside generic
/// types; CoreCLR runs the C# body. Parameters, the return and byref targets are
/// primitives, enums, pointers, function pointers or structs made only of those.
/// <c>$name</c> denotes a parameter at its C# type, <c>$$</c> is a literal
/// <c>$</c>. The body must not let a C++ exception escape. Matched by full name, so an
/// assembly may declare its own internal copy.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class InlineCppAttribute : Attribute
{
    public InlineCppAttribute(string body) => Body = body;

    public string Body { get; }
}

/// <summary>
/// C++ placed before the <see cref="InlineCppAttribute"/> bodies that need it: the
/// assembly's, each enclosing type's and the method's own, each text once. It reaches
/// only the translation unit holding those bodies. Matched by full name.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct
    | AttributeTargets.Interface | AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class InlineCppPreambleAttribute : Attribute
{
    public InlineCppPreambleAttribute(string code) => Code = code;

    public string Code { get; }
}
