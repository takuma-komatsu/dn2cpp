using System;

namespace Dn2Cpp.Runtime;

// dn2cpp recognizes this attribute by its full name and reads its constructor argument.
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class NativeImplementationAttribute : Attribute
{
    public NativeImplementationAttribute(string moduleName) { }
}
