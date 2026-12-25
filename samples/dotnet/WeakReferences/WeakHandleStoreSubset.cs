using System;
using System.Runtime.InteropServices;

namespace WeakHandleStoreSubset;

// A WeakGCHandle is an integer in IL, so the collector sees neither the handle in an array
// nor its store into an object. The slot it names has to stay until Dispose all the same.
internal static class Program
{
    private sealed class Holder
    {
        public WeakGCHandle<object> Handle;
    }

    private const int Count = 1024;

    private static readonly object s_target = new int[1];
    private static readonly WeakGCHandle<object>[] s_elements = new WeakGCHandle<object>[Count];
    private static readonly Holder[] s_holders = new Holder[Count];
    private static object s_garbage;

    private static void Collect()
    {
        for (int i = 0; i < 20_000; i++)
            s_garbage = new byte[4096];
        // Strings of this length share the size class of a collectible slot and overwrite a lost one.
        for (int i = 0; i < 100_000; i++)
            s_garbage = new string('x', 1 + (i & 1));
    }

    private static int Lost(WeakGCHandle<object> handle) =>
        handle.TryGetTarget(out object target) && ReferenceEquals(target, s_target) ? 0 : 1;

    internal static void __GateEntry()
    {
        for (int i = 0; i < Count; i++)
            s_holders[i] = new Holder();
        Collect();
        for (int i = 0; i < Count; i++)
        {
            s_elements[i] = new WeakGCHandle<object>(s_target);
            s_holders[i].Handle = new WeakGCHandle<object>(s_target);
        }
        Collect();

        int elements = 0, fields = 0;
        for (int i = 0; i < Count; i++)
        {
            elements += Lost(s_elements[i]);
            fields += Lost(s_holders[i].Handle);
        }
        Console.WriteLine($"weak handles kept as integers: lost elements={elements} fields={fields}");
    }
}
