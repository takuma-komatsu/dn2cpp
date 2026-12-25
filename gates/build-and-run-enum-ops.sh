#!/usr/bin/env bash
# Consolidated enum gate: [Flags] enums, enums in string interpolation,
# Enum.ToString, value->name ToString, external-assembly enums, and the real
# System.Enum..cctor (its (RuntimeType)typeof(bool) castclass must verify
# against the shared Type header — EnumCctorRuntimeTypeSubset runs the real cctor
# via RunClassConstructor and pins the underlying-type surface). RunClassConstructor
# on a runtime type handle runs a beforefieldinit initializer; no reflective
# invocation here keeps that entry otherwise. It does nothing for a type whose
# statics the runtime owns. Diffed exactly vs real .NET.
# EnumWide64Subset is not a theme but a WIDTH: every lowering that reads an enum's
# declared member table, driven with a long/ulong-underlying enum whose constants do
# not survive the int32 model — the interpolation hole, the generic Enum.*<T>
# statics, the packed E[] materialization, the boxed ToString slot, the non-generic
# Type-driven statics, Convert.ChangeType's own boxed-enum reader, and Enum.Format.
# Its members include long.MinValue and 1UL<<63, which is also the only assert that
# the emitted enummembers_ table renders a C++ literal that COMPILES.
# Its last two blocks are a WIDTH subject the heading does not say: Enum.Parse's numeric
# token is range-checked at the UNDERLYING type, not at the int32/int64 model, so they
# span all eight underlyings — including the OverflowException-vs-Argument-
# Exception split a name-path fall-through erases — and then read a boxed enum's payload
# width back off a run-time type handle (Activator / GetUninitializedObject / ToObject),
# which is what sizes the allocation.
# Generic Enum.Parse/TryParse cover all four ReadOnlySpan<char> overloads; each
# must honor the active slice bounds before consulting the enum member table.
# EnumJoinSubset: string.Join<T>, StringBuilder.AppendJoin<T> and string.Concat<T>
# over enum elements from an array and a List<T> — each element by name, at every
# underlying width — and the ArgumentNullException a null sequence raises; then
# over an IEnumerable<T> (an array, a List<T> or an iterator behind it) and other
# collections, disposing the enumerator when the join ends or an element read throws.
# Undefined unsigned values keep their sign through array and enumeration joins,
# including flags and enums with no declared members.
# A cursor-only enum retains its metadata, and AppendJoin keeps the partial
# builder when Current or Dispose throws, including Dispose replacing Current's fault.
# Type.GetEnumName and IsEnumDefined cover direct and bound delegates at every
# integral width; Enum.Format covers flags, aliases, numeric and hex formatting.
# Type.GetEnumValues preserves aliases, packed values and runtime-only array identity.
# Enum.HasFlag covers 64-bit, generic and boxed operands, a receiver the flag expression
# reassigns, and the exceptions for a null operand or a flag of another enum.
# A 64-bit enum hashes both halves, directly and through the default comparer.
# Former gates: enum-flags, enum-interp, enum-tostring, enum-value-tostring,
# external-enum.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_narrow-enum-storage-probe.sh"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_narrow-enum-storage-probe.sh gates/fixtures/narrow-enum-storage"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|enum-aliases-prefix:before-enum-aliases"

comparison_prior_extra_asserts() {
    local out="$1" native before prefix line
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/EnumOps"
    native="$out/assert-native-1.stdout"

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-enum-join
    before="$out/assert-before-2.stdout"

    prefix="$out/assert-prefix-5.stdout"

    gate_output select "$native" "$prefix" --before '== enum Join ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== enum Join ==' '== enum Concat ==' \
        '== enum Join over enumerables ==' 'throwing cursor: cursor 2 3' 'ushort: B,A,40000' \
        'ulong: BA18446744073709551615' 'uint undefined: 4000000000 4000000000' \
        'unsigned flags: 4294967295 18446744073709551615' 'empty enums: 4294967295 18446744073709551615' \
        '== enum cursor AppendJoin ==' 'cursor identity: Low,High LowHigh' 'current: current prefix:Low, 1' \
        'current and dispose: dispose prefix:Low, 2' 'dispose: dispose prefix:Low,High 3' \
        'first current: current prefix: 4' 'null enum receiver: NullReferenceException' || exit 1
}

# Default order and equality preserve the earlier bucket and run the appended cases.
gate_extra_asserts() {
    local out="$1" native before prefix line
    comparison_prior_extra_asserts "$out"
    gate_capture_ok "$out/assert-native-3" run_bounded "./$out/EnumOps"
    native="$out/assert-native-3.stdout"

    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-default-comparison
    before="$out/assert-before-4.stdout"

    prefix="$out/assert-prefix-6.stdout"

    gate_output select "$native" "$prefix" --before '== default comparison validation ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== default comparison validation ==' \
        '== enum CompareTo ==' 'byte: 247 -247' 'sbyte: 200 -200' 'short: 60000 -60000' 'ushort: 64999 -64999' \
        'default comparison validation end' || exit 1
    gate_capture_ok "$out/assert-before-lookup" run_bounded dotnet "$_CG_APP" before-enum-lookup || return 1
    gate_output select "$native" "$out/assert-prefix-lookup.stdout" --before '== enum defined lookup ==' --policy crlf || return 1
    gate_output compare "$out/assert-prefix-lookup.stdout" "$out/assert-before-lookup.stdout" || return 1
    gate_output byte-witness "$native" 'enum defined lookup end' --count 1 --policy crlf || return 1

    gate_capture_ok "$out/enum-aliases-before" run_bounded dotnet "$_CG_APP" before-enum-aliases
    gate_output select "$out/native.stdout" "$out/enum-aliases-prefix.stdout" \
        --before '== enum alias metadata ==' --policy crlf
    gate_output compare "$out/enum-aliases-prefix.stdout" "$out/enum-aliases-before.stdout" --policy crlf
    gate_output witness "$out/native.stdout" '== enum alias metadata ==' \
        'narrow names generic=Zero,One,Alias,Negative' \
        'narrow names runtime=Zero,One,Alias,Negative' \
        'narrow values generic=4:0:1:1:-1' \
        'narrow values runtime=4:0:1:1:-1' \
        'wide names generic=One,Alias,Top,TopAlias' \
        'wide names runtime=One,Alias,Top,TopAlias' \
        'wide values runtime=4:1:1:9223372036854775808:9223372036854775808' \
        'boxed name wide source=null' \
        'boxed name unsigned=High:Last' \
        'boxed defined exact=True:False' \
        'enum alias metadata end' \
        --count 1 --policy crlf

    gate_capture_ok "$out/enum-corelib-before" run_bounded dotnet "$_CG_APP" before-enum-corelib
    gate_output select "$native" "$out/enum-corelib-prefix.stdout" --before '== enum name lookup ==' --policy crlf
    gate_output compare "$out/enum-corelib-prefix.stdout" "$out/enum-corelib-before.stdout" --policy crlf
    gate_output witness "$native" 'enum name lookup end' 'enum definition routes end' \
        'enum static integer format end' --count 1 --policy crlf

    gate_capture_ok "$out/enum-values-before" run_bounded dotnet "$_CG_APP" before-enum-values
    gate_output select "$native" "$out/enum-values-prefix.stdout" --before '== enum values lookup ==' --policy crlf
    gate_output compare "$out/enum-values-prefix.stdout" "$out/enum-values-before.stdout" --policy crlf
    gate_output witness "$native" 'enum values lookup end' 'dynamic-enumerated:0,65535,65535,' \
        'field-only:0,0,65535,' 'enum TryFormat delegate=True:03' --count 1 --policy crlf

    gate_capture_ok "$out/enum-hasflag-before" run_bounded dotnet "$_CG_APP" before-enum-hasflag
    gate_output select "$native" "$out/enum-hasflag-prefix.stdout" --before '== enum HasFlag operands ==' --policy crlf
    gate_output compare "$out/enum-hasflag-prefix.stdout" "$out/enum-hasflag-before.stdout" --policy crlf
    gate_output witness "$native" 'enum HasFlag operands end' --count 1 --policy crlf

    narrow_enum_storage_asserts "$out"
}

corelib_diff_gate EnumOps
