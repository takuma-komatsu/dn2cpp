using System;

namespace Dn2Cpp.Runtime;

/// <summary>
/// Asks dn2cpp to evaluate a static method on literal strings and integers
/// during transpilation. Calls that cannot be folded run normally.
/// The CLR ignores this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ConstExprAttribute : Attribute
{
}

/// <summary>
/// Requires dn2cpp to evaluate a static method during transpilation.
/// Runtime arguments and taking the method's address are errors.
/// Use <see cref="ConstExprAttribute"/> to allow a runtime fallback.
/// The CLR ignores this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ConstEvalAttribute : Attribute
{
}
