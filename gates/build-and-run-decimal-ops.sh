#!/usr/bin/env bash
# System.Decimal modeled as an intrinsic value type backed by the runtime's 96-bit
# Dn2CppDecimal. Consolidated bucket — one sample project, one .cs per section,
# driven in order by samples/dotnet/DecimalOps/Program.cs.
# OLE currency conversion preserves ToEven rounding, signed bounds and decimal scale.
# Scale reads the stored exponent, including signed zero and equal-value representations.
# Decimal binary I/O preserves coefficient, flags, span bounds and evaluation order.
# Coefficient division preserves sign and scale; malformed DecDivMod1E9 references are refused.
# Integer casts and Decimal.To* truncate before range checks and report target-specific overflow.
# Decimal.ToSingle, Sign, Equals and GetTypeCode cover precision, signed zero and scale.
# A dividend smaller in magnitude than the divisor keeps its scale in the remainder.
#
#   * DecimalSubset — the STATICALLY TYPED surface. The real corelib
#     Decimal.ToString reaches Number.FormatDecimal -> ArrayPool -> EventSource ->
#     calli (untranspilable), so the ctors / operators / conversions / ToString /
#     rounding statics / Parse are lowered at the CALL SITE to dn2cpp_decimal_*
#     helpers. Also the overflow faults (typed catch, finally on the unwind path,
#     a running total that survives a bad row) and the LINQ decimal Sum/Average
#     overloads bound to the *real* System.Linq.dll via -r, whose generic-math
#     path lowers onto the intrinsic Decimal.
#   * BoxedDecimalSubset — the same value once BOXED, where there is no call site
#     to lower: `object o = someDecimal;` names the shared runtime handle
#     dn2cpp_decimal_type (Decimal has no emitted ti_*) and
#     dn2cpp_object_tostring/_equals/_gethashcode recover the payload. ToString
#     preserves scale, Equals is scale-insensitive value equality, GetHashCode
#     honours equal-value->equal-hash (a boxed-decimal Dictionary key), and the
#     string.Format holes (no spec, :F2, :N2) work. Its tail also asserts the
#     STATICALLY TYPED GetHashCode — a different lowering, the same contract, and it
#     must agree with the boxed one value for value; it sits there rather than in
#     DecimalSubset only because appending is what keeps the earlier output a prefix.
#   * NegativeZeroSubset — constructor, parse, Negate, mul/div/rem and add/sub
#     cancellation all preserve zero's sign flag; the arithmetic runs on PARSED
#     operands because Roslyn folds constant decimal expressions (to +0 for
#     -1m + 1m, unlike the runtime's DecCalc), which would bypass the operators.
#
# Diffed exact vs real .NET. Both sections used to assert a hard-coded string
# instead, because both print grouped/percent-formatted decimals; the project's
# InvariantGlobalization pins the oracle's culture, which is what makes the diff
# host-independent. See the csproj.
source "$(dirname "$0")/_common.sh"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/fixtures/ldftn-local/DecimalDivModFixture.cs gates/fixtures/ldftn-local/Program.cs gates/fixtures/ldftn-local/LdftnLocalFixture.csproj"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|cli:$(_gate_cli_hash)"

gate_extra_asserts() {
    local out="$1" native before prefix line
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/DecimalOps$EXE_EXT"
    native="$out/assert-native-1.stdout"

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-decimal-bits
    before="$out/assert-before-2.stdout"
    prefix="$out/assert-prefix-3.stdout"
    gate_output select "$native" "$prefix" --before '== decimal bit conversions ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== decimal bit conversions ==' \
        'try bits:0:3=False:0:77,77,77' 'try bits:0:4=True:4:0,0,0,0' 'parts:28=-1,-1,-1,-2145648640' \
        'decimal bit conversions end' || exit 1
    gate_capture_ok "$out/assert-before-oa-currency" run_bounded dotnet "$_CG_APP" before-oa-currency || return 1
    before="$out/assert-before-oa-currency.stdout"
    prefix="$out/assert-prefix-oa-currency.stdout"
    gate_output select "$native" "$prefix" --before '== decimal OLE currency ==' --policy crlf || return 1
    gate_output compare "$prefix" "$before" || return 1
    gate_output byte-witness "$native" 'decimal OLE currency end' --count 1 --policy crlf \
        || { echo 'FAIL: OLE currency section did not run' >&2; return 1; }
    gate_capture_ok "$out/assert-before-scale" run_bounded dotnet "$_CG_APP" before-decimal-scale || return 1
    before="$out/assert-before-scale.stdout"
    prefix="$out/assert-prefix-scale.stdout"
    gate_output select "$native" "$prefix" --before '== decimal scale ==' --policy crlf || return 1
    gate_output compare "$prefix" "$before" || return 1
    gate_output byte-witness "$native" 'decimal scale end' --count 1 --policy crlf \
        || { echo 'FAIL: decimal scale section did not run' >&2; return 1; }
    gate_capture_ok "$out/assert-before-binary" run_bounded dotnet "$_CG_APP" before-decimal-binary
    gate_output select "$native" "$out/assert-prefix-binary.stdout" --before '[DecimalBinarySubset]' --policy crlf \
        --compare-exact "$out/assert-before-binary.stdout"
    gate_output byte-witness "$native" 'decimal-binary.done' --count 1 --policy crlf
    gate_capture_ok "$out/assert-before-divmod" run_bounded dotnet "$_CG_APP" before-decimal-divmod || return 1
    gate_output select "$native" "$out/assert-prefix-divmod.stdout" --before '== decimal coefficient divmod ==' --policy crlf || return 1
    gate_output compare "$out/assert-prefix-divmod.stdout" "$out/assert-before-divmod.stdout" || return 1
    gate_output byte-witness "$native" 'decimal coefficient divmod end' --count 1 --policy crlf \
        || { echo 'FAIL: decimal divmod section did not run' >&2; return 1; }
    gate_capture_ok "$out/assert-before-float" run_bounded dotnet "$_CG_APP" before-decimal-float || return 1
    gate_output select "$native" "$out/assert-prefix-float.stdout" --before '== decimal exact float conversions ==' --policy crlf || return 1
    gate_output compare "$out/assert-prefix-float.stdout" "$out/assert-before-float.stdout" || return 1
    gate_output byte-witness "$native" 'decimal exact float conversions end' --count 1 --policy crlf \
        || { echo 'FAIL: decimal float conversion section did not run' >&2; return 1; }
    gate_output byte-witness "$native" 'Math.Round delegate=2.12' --count 1 --policy crlf \
        || { echo 'FAIL: Math.Round delegate row did not run' >&2; return 1; }
    gate_output witness "$native" --count 1 --policy crlf 'decimal to uint(-0.5)=0' \
        'decimal remainder 5%19643.7=5 scale=0' 'decimal remainder 0.00%0.0003=0.00 scale=2' \
        'decimal to Int32(2147483647.5)=2147483647' 'decimal to Int64(9223372036854775807.5)=9223372036854775807' \
        'decimal sign=-1/0/1' 'decimal type code=Decimal' || return 1

    # A DecDivMod1E9 MemberRef whose return type differs from CoreLib's is refused.
    local fixture="gates/fixtures/ldftn-local/bin/$CONFIG/$TFM/LdftnLocalFixture.dll" root
    build_proj gates/fixtures/ldftn-local/LdftnLocalFixture.csproj || return $?
    root=$(mktemp -d "$out/refusal-divmod.XXXXXX") || return 1
    mkdir -p "$root/input" || return 1
    cp "$_CG_APP" "${_CG_APP%.dll}.runtimeconfig.json" "${_CG_APP%.dll}.deps.json" "$root/input/" || return $?
    dotnet "$fixture" --decimal-divmod "$root/input/DecimalOps.dll" "$_CG_CORELIB" return || return $?
    gate_capture "$root/cli" invoke_cli "$root/input/DecimalOps.dll" --auto-ref --no-ildiet -o "$root/out" || return $?
    [ "$(cat "$root/cli.status")" = 2 ] && grep -Fq 'Decimal.DecDivMod1E9 requires its exact' "$root/cli.stderr" \
        || { echo 'FAIL: malformed DecDivMod1E9 reference was not refused' >&2; return 1; }
}

corelib_diff_gate DecimalOps System.Linq System.Collections System.Runtime
