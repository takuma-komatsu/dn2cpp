using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace StaticRootSubset;

internal static class Probe
{
    private static object s_root = null!;

    // Leave the allocating frame before collecting. Only the static holds a strong reference.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakGCHandle<object> Store()
    {
        var value = new object();
        s_root = value;
        return new WeakGCHandle<object>(value);
    }

    internal static bool SurvivesCollection()
    {
        using var witness = Store();
        GC.Collect();
        GC.Collect();
        return witness.TryGetTarget(out var target) && ReferenceEquals(target, s_root);
    }
}
