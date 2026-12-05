using System;

namespace Dn2Cpp.Runtime;

/// <summary>Selects the native optimization level for a hot-path method.</summary>
public enum HotPathOptimizationLevel
{
    /// <summary>Use the build's normal optimization flags.</summary>
    Default = 0,

    /// <summary>Compile the method with the hot translation unit's speed and architecture flags.</summary>
    Speed = 1,
}

/// <summary>
/// Selects code generation options for a method or constructor. Each generic
/// instantiation compiles its own body. The default options use the build's
/// normal flags and header-inlining policy.
/// Matched by full name (<c>Dn2Cpp.Runtime.HotPathAttribute</c>), so an
/// assembly that must not reference Dn2Cpp.Runtime may declare its own internal
/// copy. Under a normal .NET runtime the attribute is inert.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = false, Inherited = false)]
public sealed class HotPathAttribute : Attribute
{
    /// <summary>Selects the native optimization level. Defaults to
    /// <see cref="HotPathOptimizationLevel.Default"/>.</summary>
    public HotPathOptimizationLevel OptimizationLevel { get; set; }

    /// <summary>Requests forced native inlining of an eligible body at any IL size,
    /// like <see cref="ForceInliningAttribute"/>. Incompatible with
    /// <see cref="HotPathOptimizationLevel.Speed"/>, <see cref="FastMath"/> and
    /// <see cref="System.Runtime.CompilerServices.MethodImplOptions.NoInlining"/>.</summary>
    public bool ForceInlining { get; set; }

    /// <summary>Opt-in: elide bounds checks in the marked body. Array element
    /// loads, stores and address-taking compile to raw indexing (no index check,
    /// and no null check either — a null array faults like a field access), and a
    /// <c>Span&lt;T&gt;</c>/<c>ReadOnlySpan&lt;T&gt;</c> indexer read compiles to
    /// raw <c>reference + index</c> pointer arithmetic. An out-of-range index is
    /// undefined behavior: this knob declares that every index is in range, it is
    /// not a request for a faster exception. Inert under a normal .NET runtime.
    /// Default false.</summary>
    public bool SkipBoundsChecks { get; set; }

    /// <summary>Opt-in verifying knob: the marked method's direct-call closure
    /// must contain no allocation and no dynamic dispatch. Violations fail the
    /// transpile, naming the offending method and the call chain reaching it.
    /// Dynamic dispatch (virtual, interface, generic-virtual, delegate
    /// <c>Invoke</c>, function-pointer <c>calli</c>) counts because its target is
    /// not statically provable. Allocation on a throwing edge is allowed — a throw
    /// ends the hot path — so checked array access and the checked <c>Span</c>
    /// indexer verify clean and <see cref="SkipBoundsChecks"/> is a speed choice
    /// rather than a NoAlloc requirement. Inert under a normal .NET runtime.
    /// Default false.</summary>
    public bool NoAlloc { get; set; }

    /// <summary>Compile the marked body with relaxed floating-point semantics
    /// (<c>-ffast-math</c> or <c>/fp:fast</c>). Results may differ from IEEE-exact
    /// .NET. The translation unit uses the selected <see cref="OptimizationLevel"/>.
    /// Defaults to false.</summary>
    public bool FastMath { get; set; }

    /// <summary>Opt-in: declare that the marked body's pointer-like parameters do
    /// not alias one another. Array, multidimensional-array, byref and
    /// unmanaged-pointer parameters are emitted <c>__restrict</c>, and a
    /// <c>Span&lt;T&gt;</c>/<c>ReadOnlySpan&lt;T&gt;</c> parameter's element
    /// pointer is hoisted into a <c>__restrict</c> prologue local — effective only
    /// together with <see cref="SkipBoundsChecks"/>, since the checked indexer
    /// reads the span struct's address rather than that pointer. The receiver and
    /// class-typed parameters are never qualified: two object references may
    /// legitimately alias, so qualifying one would be a correctness claim rather
    /// than a hint. Unqualified is not exempt, though — <c>restrict</c> forbids
    /// memory written through a qualified parameter from being reached by any
    /// other lvalue in the body, a <c>this</c> field or a static included.
    ///
    /// Nothing is verified: passing overlapping buffers is undefined behavior, as
    /// is reseating a span parameter through a <c>ref Span&lt;T&gt;</c> callee (a
    /// plain <c>s = s.Slice(…)</c> assignment is detected and opts that parameter
    /// out of the hoist). Inert under a normal .NET runtime. Default false.</summary>
    public bool NoAlias { get; set; }
}
