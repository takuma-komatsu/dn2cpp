#!/usr/bin/env bash
# The whole LinqCore program (~149 LINQ ops across 13 subsets) transpiled against
# the real System.Linq.dll (passed with -r) — the only LINQ the transpiler
# consumes. The deferred operators were already gap-free; generic-math lowering,
# ldftn/ldvirtftn of external methods, the StringComparer.CurrentCulture ->
# ordinal intercept, and the residual SequenceEqual/Unsafe/GC/AppContext/OOM
# intrinsics brought the real-System.Linq gap from 132 to 0. Output diffs exact
# vs real .NET.
#
# The default transpile runs System.Linq's size-optimized variant
# (Enumerable.IsSizeOptimized folded to true), with Select over a Where or OfType
# iterator through Select's own iterator; the speed-optimized variant is
# build-and-run-real-linq-core-scalar.sh's.
source "$(dirname "$0")/_common.sh"

# A Select iterator dedicated to an array source exists only in the
# speed-optimized variant, and a fused Where-then-Select iterator only where a
# Select override the default skips allocates one.
# build-and-run-real-linq-core-scalar.sh requires the same structs, so these
# patterns cannot go stale unnoticed.
gate_extra_asserts() {
    local out="$1"
    if grep -q '^struct t_Enumerable_ArraySelectIterator_' "$out/generated.h"; then
        echo "FAIL: the default transpile emitted Enumerable.ArraySelectIterator, which only System.Linq's speed-optimized variant instantiates" >&2
        return 1
    fi
    if grep -q '^struct t_Enumerable_[A-Za-z]*WhereSelectIterator_' "$out/generated.h"; then
        echo "FAIL: the default transpile emitted an Enumerable.*WhereSelectIterator, which only Select overrides the default skips allocate" >&2
        return 1
    fi
    echo "size-optimized LINQ variant, no ArraySelectIterator: OK"
    echo "Select over Where through its own iterator, no WhereSelectIterator: OK"
}

corelib_diff_gate LinqCore \
    System.Linq System.Collections.Immutable System.Collections System.Runtime
