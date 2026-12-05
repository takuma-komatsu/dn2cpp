using System;

namespace Dn2Cpp.Runtime;

/// <summary>Requests forced native inlining of an eligible method or constructor at any IL size.
/// Equivalent to <see cref="HotPathAttribute.ForceInlining"/> for inlining and conflicts with
/// <see cref="HotPathOptimizationLevel.Speed"/>, <see cref="HotPathAttribute.FastMath"/>
/// and <see cref="System.Runtime.CompilerServices.MethodImplOptions.NoInlining"/>.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
public sealed class ForceInliningAttribute : Attribute
{
}
