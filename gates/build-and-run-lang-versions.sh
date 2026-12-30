#!/usr/bin/env bash
# The gate that answers "does dn2cpp support C# <N>?". One section per C# major
# version (Cs01..Cs15), each exercising the features that version introduced, in
# a single deterministic program transpiled once against the tree-shaken real
# CoreLib and diffed byte-for-byte — stdout and exit status — against real .NET.
#
# The driver (samples/dotnet/LangVersions/Program.cs) is written as C# 9 top-level
# statements on purpose: a compilation may hold at most one such file and it
# becomes the entry point, so the driver is the only place in the bucket where the
# feature can be exercised, and it doubles as the assertion that the transpiler
# finds the synthesized `<Program>$::<Main>$`.
#
# Feature sections are driven from the TAIL of that driver rather than from inside
# the Cs0N section they belong to: IteratorSubset (C# 2), NullableValueSubset
# (C# 2), TupleSubset (C# 7), DefaultInterfaceMethodSubset (C# 8), RecordSubset
# (C# 9), and InterfaceSealedMemberSubset (C# 8), whose sealed and private
# interface members run their own bodies through an interface, a delegate and a
# constrained call on a class or struct. Appending is what keeps the output-order
# change at the end of the diff; the version each covers is named beside its call.
# Cs15 is appended after them for the same reason. A run stopped before the
# sealed interface section (DN2CPP_BEFORE_ORDINARY_SEALED_INTERFACE=1) or before
# Cs15 (DN2CPP_BEFORE_CS15=1) must print exactly the full run's output ahead of
# that section's header, which must occur once, and each of Cs15's feature
# groups must print its last line. The last section is C# 8 again: which method a
# class below an abstract base gives a default interface member, with the same
# prefix check (DN2CPP_BEFORE_ABSTRACT_BASE_DEFAULTS=1).
#
# A project has ONE LangVersion, so every section is compiled by the newest
# compiler. What this asserts is that the FEATURE's IL shape transpiles — not that
# a historical compiler's IL shape does. The former is what a transpiler owes; the
# latter is unreachable without shipping every historical compiler.
#
# Cs15's `union` and `closed` declarations compile against CoreLib 11's own
# IUnion, UnionAttribute and IsClosedTypeAttribute. The bucket cannot carry its own
# copies: dn2cpp refuses an input type named like a public CoreLib type unless it
# is an attribute the compiler embeds.
#
# Two language features are NOT here because they diverge from real .NET on
# purpose, and a diff gate cannot hold a deliberate divergence:
#   - C# 4 `dynamic` (the DLR CallSite) and
#   - C# 3 `Expression.Compile()`
# are statically cut and raise a catchable PlatformNotSupportedException, the
# NativeAOT posture. That the cut is loud is asserted by the freeze gate over
# samples/dotnet/ReflectTypes/DynamicCodegenSubset.cs. Cs03 covers expression-tree
# *building*, which does transpile; Cs04 covers the rest of C# 4.
source "$(dirname "$0")/_common.sh"

DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|ordinary-sealed-prefix:${DN2CPP_BEFORE_ORDINARY_SEALED_INTERFACE:-}|cs15-prefix:${DN2CPP_BEFORE_CS15:-}|abstract-base-prefix:${DN2CPP_BEFORE_ABSTRACT_BASE_DEFAULTS:-}"

gate_extra_asserts() {
    local out="$1" output before prefix label
    output="$out/program-witnesses.lf"
    gate_output view "$out/native.stdout" "$output" --policy crlf
    DN2CPP_BEFORE_ORDINARY_SEALED_INTERFACE=1 gate_capture_ok "$out/before" run_bounded dotnet "$_CG_APP"
    before="$out/before.stdout"
    gate_output select "$out/native.stdout" "$out/prefix.stdout" --before '== sealed interface members ==' --policy crlf \
        --compare-exact "$before"
    for label in '== sealed interface members ==' 'class: shout:' 'generic: twice:' \
        'boxed struct: shout:' 'null: NullReferenceException / NullReferenceException' \
        'delegate: shout:' 'constrained class: shout:' 'constrained struct: shout:' \
        'constrained default: shout:' 'generic interface: show:' 'sealed interface members end'; do
        grep -Fq "$label" "$output" \
            || { echo "FAIL: sealed interface own-body witness missing: $label" >&2; exit 1; }
    done
    DN2CPP_BEFORE_CS15=1 gate_capture_ok "$out/before-cs15" run_bounded dotnet "$_CG_APP"
    gate_output select "$out/native.stdout" "$out/prefix-cs15.stdout" --before '== C# 15.0 ==' --policy crlf \
        --compare-exact "$out/before-cs15.stdout"
    for label in 'with(capacity) IList<int>: Count=2 [1,2]' 'union reference case: message fail' \
        'closed class switch: 12 25' 'extension indexer (IEnumerable<int>): 3' \
        'labeled break out of switch in loop: steps=3' 'static interface field: 100'; do
        grep -Fq "$label" "$output" \
            || { echo "FAIL: C# 15 feature witness missing: $label" >&2; exit 1; }
    done
    DN2CPP_BEFORE_ABSTRACT_BASE_DEFAULTS=1 gate_capture_ok "$out/before-abstract-base" run_bounded dotnet "$_CG_APP"
    gate_output select "$out/native.stdout" "$out/prefix-abstract-base.stdout" \
        --before '== default members below an abstract base ==' --policy crlf \
        --compare-exact "$out/before-abstract-base.stdout"
    for label in 'Loud: loud, loud Int32' 'Louder: louder, louder Int32' 'Hidden: loud, loud Int32' \
        'BelowSettled: default, default Int32' 'GenericHello: default, default Int32' 'T value -1' 'default value -1'; do
        grep -Fxq "$label" "$output" \
            || { echo "FAIL: abstract base default member witness missing: $label" >&2; exit 1; }
    done
}

corelib_diff_gate LangVersions System.Linq System.Linq.Expressions \
    System.Collections System.Runtime System.Threading
