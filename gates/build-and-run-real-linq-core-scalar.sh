#!/usr/bin/env bash
# Scalar-axis, --fast-linq variant of build-and-run-real-linq-core.sh. Builds the
# LinqCore program against the REAL System.Linq.dll with the Highway SIMD backend
# opted out (-DDN2CPP_USE_HIGHWAY=OFF, set here via SCALAR=1). Inside System.Linq
# the HW-accel gate (DN2CPP_SIMD_HW_ACCEL_LINQ) is backend-selected, so this variant
# keeps the Enumerable.Sum/Min/Max/Average software fallbacks green — the checked
# per-element loops the default (Highway) gate no longer executes — plus everything
# else LinqCore reaches (SpanHelpers and the other gated BCL paths) running against
# the scalar-emulation dn2cpp_vec_* ops instead of the Highway implementation.
#
# --fast-linq makes this the gate for System.Linq's speed-optimized variant
# (Enumerable.IsSizeOptimized folded to false): the iterators dedicated to an
# array, List or IList source, the Iterator shortcuts and the fused
# Where-then-Select iterators, which the default gate's transpile prunes.
#
# Diffed EXACT vs real .NET: the reductions exercised here are over integer lanes
# (bit-exact regardless of vectorization) and float lanes whose magnitudes stay in
# the exact-representable range — the same oracle as the default (Highway) gate.
# The SCALAR axis uses separate runtime/app build dirs and a -scalar output dir
# (gates/_common.sh), so it runs alongside the default gate without clobbering it.
source "$(dirname "$0")/_common.sh"

# A Select iterator dedicated to an array source exists only in the
# speed-optimized variant, and a fused Where-then-Select iterator only where the
# Where or OfType iterators' Select overrides are reached, so their structs prove
# the flag reached the fold.
gate_extra_asserts() {
    local out="$1"
    if ! grep -q '^struct t_Enumerable_ArraySelectIterator_' "$out/generated.h"; then
        echo "FAIL: the --fast-linq transpile emitted no Enumerable.ArraySelectIterator, which System.Linq's speed-optimized variant instantiates" >&2
        return 1
    fi
    if ! grep -q '^struct t_Enumerable_[A-Za-z]*WhereSelectIterator_' "$out/generated.h"; then
        echo "FAIL: the --fast-linq transpile emitted no Enumerable.*WhereSelectIterator, which System.Linq's Select overrides allocate" >&2
        return 1
    fi
    echo "speed-optimized LINQ variant, ArraySelectIterator emitted: OK"
    echo "Select overrides kept, WhereSelectIterator emitted: OK"
}

export SCALAR=1
corelib_diff_gate LinqCore --fast-linq \
    System.Linq System.Collections.Immutable System.Collections System.Runtime
