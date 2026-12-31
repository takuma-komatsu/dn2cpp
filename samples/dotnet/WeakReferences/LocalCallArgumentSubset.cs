using System;
using System.Runtime.CompilerServices;

namespace LocalCallArgumentSubset;

internal static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int[] Make(int value) => new int[] { value };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int[] CollectThenMake(int value)
    {
        GC.Collect();
        return Make(value);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Check(int unused, int[] first, int[] second)
    {
        Console.WriteLine($"local pending call: first={first[0]} second={second[0]} same={ReferenceEquals(first, second)}");
    }

    // Eight bytes on wasm32, where LLVM carries the whole struct in an i64.
    private readonly struct Slot
    {
        public readonly int[] Value;
        public readonly bool HasValue;

        public Slot(int[] value)
        {
            Value = value;
            HasValue = value is not null;
        }
    }

    private struct Outer
    {
        public Slot Slot;
    }

    private static int[] s_none;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Slot Some(int length) => new Slot(new int[length]);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Slot None() => new Slot(s_none);

    // Enough arrays of that length to reuse whatever the collection freed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CollectThenFill(int length)
    {
        GC.Collect();
        int sum = 0;
        for (int i = 0; i < 4096; i++)
        {
            var array = new int[length];
            array[0] = 2;
            sum += array[0];
        }
        return sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckStack(Slot first, Slot none, int sum)
    {
        Console.WriteLine($"stack pending struct: first={first.Value[0]} none={none.HasValue} sum={sum}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckLocal(int unused, Slot first, Slot none, int sum)
    {
        Console.WriteLine($"local pending struct: first={first.Value[0]} none={none.HasValue} sum={sum}");
    }

    // The second conditional reuses the memory the first struct was returned in.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StackStruct(bool some) =>
        CheckStack(some ? Some(1) : None(), some ? None() : Some(1), CollectThenFill(1));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LocalStruct(bool some)
    {
        // Another length, so that no stale address of the stack case hides a lost array.
        var first = some ? Some(64) : None();
        var none = some ? None() : Some(64);
        int sum = CollectThenFill(64);
        CheckLocal(0, first, none, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AssignedParameter(Outer outer, bool some)
    {
        outer.Slot = some ? Some(256) : None();
        var none = some ? None() : Some(256);
        int sum = CollectThenFill(256);
        CheckAssigned(0, outer.Slot, none, sum);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckAssigned(int unused, Slot first, Slot none, int sum)
    {
        Console.WriteLine($"assigned pending struct: first={first.Value[0]} none={none.HasValue} sum={sum}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void __GateEntry()
    {
        var first = Make(1);
        var second = CollectThenMake(2);
        // The leading argument keeps first in an IL local instead of the evaluation stack.
        Check(0, first, second);
        StackStruct(true);
        LocalStruct(true);
        AssignedParameter(default, true);
    }
}
