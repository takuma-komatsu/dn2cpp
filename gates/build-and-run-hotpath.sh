#!/usr/bin/env bash
# [ForceInlining], native constant hints, MethodImpl inlining hints and [HotPath] TU placement.
# [ConstExpr] and [ConstEval] fold literal hashes. A branch join keeps the runtime call.
# A reflection sweep and a link.xml type rule keep only a [ConstEval] declaration.
# Default and Speed kernels diff against real .NET, including unchecked array
# and span indexing inside forced header bodies. All accesses stay in range.
# Covariant reference stores retain their type check with bounds checks disabled.
# Writable SZ addresses retain exact element checks with bounds checks disabled.
# NoAlloc readonly readers retain ordinary cells and interned raw MD identities.
#
# Placement is then asserted structurally on the transpile output, from inside the
# wrapper's cached region (the gate_extra_asserts hook, `gates/_common.sh`) — so a
# warm hit replays a green that includes these asserts rather than re-running them
# against a build it did not make. Runtime prefix controls and auxiliary CLI
# inputs are included in the gate-cache context:
#   - Speed owns generated_hot.cpp; default methods use regular body TUs or the header;
#   - the hot TU carries no rgctx machinery: the marked generic method's
#     reference-type instantiations compiled monomorphic instead of binding a
#     shared canonical body ("hotpath" taint);
#   - the header declarations agree with definitions for capped AggressiveInlining,
#     uncapped ForceInlining, automatic tiny-body and leaf promotion, stackalloc,
#     recursion through a known function pointer and Speed placement;
#   - every SkipBoundsChecks body names no checked element helper (raw indexing
#     replaced the dn2cpp_bounds_check/wrapper family), the span-indexer bodies
#     carry raw f__reference arithmetic instead of a get_Item call, and a
#     plain-[HotPath] body still names its checked helper — so the absence
#     asserts prove elision, not a vanished mechanism;
#   - each FastMath level owns a distinct TU and each IEEE-exact twin stays
#     in a regular TU. The managed and native runs compare each pair within
#     an epsilon because relaxed floating point can vary by compiler and ISA;
#   - the NoAlias subset carries __restrict on exactly its array and byref
#     parameters (never the class-typed one, never a plain-[HotPath] body's
#     arrays), and its span parameters are hoisted into __restrict prologue
#     locals — except the one the body reseats, which opts out while keeping the
#     raw indexer.
#   - a NoAlloc Type-metadata reader retains its rank and assignability helpers
#     inside the marked body and passes verification. This check applies to
#     these two metadata reads; invocation remains a rejection case.
#   - [InlineCpp] bodies run natively where CoreCLR runs the C# bodies: a
#     witness run of the same binary prints what only the C++ bodies return
#     through a direct call, a delegate, a function pointer and reflection, and
#     their definitions and shared preamble live only in generated_inlinecpp.cpp.
source "$(dirname "$0")/_common.sh"
DN2CPP_EXTRA_CMAKE_ARGS="${DN2CPP_EXTRA_CMAKE_ARGS:-} -DCMAKE_EXPORT_COMPILE_COMMANDS=ON"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/assert-fp-mode.py"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/HotPathNoAllocMixedBad/ReflectionNoAllocHelpersOnly.csproj samples/dotnet/HotPathNoAllocMixedBad/ReflectionNoAllocHelpersOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|reflection-noalloc-helpers-v1|covariant-store-prefix:${DN2CPP_BEFORE_COVARIANT_STORES:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|writable-vector-address|vector-address-prefix:${DN2CPP_BEFORE_VECTOR_ADDRESS:-}"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|readonly-byref-identity-interning|readonly-prefix:${DN2CPP_BEFORE_READONLY_BYREF:-}"

# Generic instantiations share the emitter-stamped managed name.
method_bodies() {
    local marker="// $1"
    shift
    awk -v marker="$marker" '
        { sub(/\r$/, "") }
        $0 == marker { infn = 1; next }
        infn && /^}/ { infn = 0; next }
        infn { print }
    ' "$@"
}

ordinary_bodies() { method_bodies "$1" "${ordinary_sources[@]}"; }

gate_extra_asserts() {
# $1 is the OUT corelib_diff_gate actually transpiled into, not a path re-derived
# from the project name: the wrapper appends -hwy/-scalar/$DN2CPP_OUT_SUFFIX, so a
# re-derivation would point every assert below at the DEFAULT build's artifacts
# whenever this gate runs on a non-default axis — and pass against a program this
# run never produced. Reading it as the hook's argument makes that
# re-derivation impossible rather than merely discouraged.
# `local`, not bare assignment: bash scoping is dynamic, so an unqualified `out=`
# here would rebind the caller's output directory. Bash's dynamic scope also
# makes the ordinary source list available to ordinary_bodies.
local hp_out hot cpp
hp_out="$1"
hot="$hp_out/generated_hot.cpp"
local ordinary_sources=("$hp_out/generated.h" "$hp_out/generated.cpp")
for cpp in "$hp_out"/generated_b*.cpp; do
    if [ -f "$cpp" ]; then ordinary_sources+=("$cpp"); fi
done
gate_python gates/assert-fp-mode.py "$(_cmake_app_builddir "$hp_out")" strict --require-fast
local covariant_body line
local native_file="$hp_out/hotpath-check.stdout"
gate_capture_ok "$hp_out/hotpath-check" run_bounded "$hp_out/HotPath$EXE_EXT"
gate_output witness "$native_file" --policy crlf 'constant hint matches compiler: True' \
    'runtime hint: False, reads: 1' 'indirect hint: False' 'hint argument threw' || return 1
gate_output match-record "$native_file" 'literal hashes [0-9]+ [0-9]+ runtime [0-9]+ [0-9]+' --policy crlf || return 1
gate_output witness "$native_file" --policy crlf 'swept 5 23' || return 1
local hash_method hash_body
for hash_method in LiteralHash LiteralWideHash; do
    hash_body=$(ordinary_bodies "HotPathConstSubset.Program::$hash_method")
    if ! grep -Eq ' = (-?[0-9]+|INT64_C\(-?[0-9]+\));' <<<"$hash_body" \
        || grep -Eq 'dn2cpp_string_literals|_(Required)?Hash_m' <<<"$hash_body"; then
        echo "FAIL: $hash_method must emit an integer constant without a string load or hash call" >&2
        return 1
    fi
done
hash_body=$(ordinary_bodies 'HotPathConstSubset.Program::RuntimeHash')
grep -Fq 'dn2cpp_string_literals' <<<"$hash_body" && grep -Fq '_Hash_m' <<<"$hash_body" \
    || { echo 'FAIL: a runtime choice between literals lost its string load or hash call' >&2; return 1; }
for hash_method in RequiredHash Mix; do
    [ -z "$(ordinary_bodies "HotPathConstSubset.Program::$hash_method")" ] \
        || { echo "FAIL: $hash_method retained a runtime body after folding" >&2; return 1; }
done
[ -n "$(ordinary_bodies 'HotPathConstSubset.Program::DependencyWitness')" ] \
    || { echo 'FAIL: folding the nested hash helper dropped its DynamicDependency' >&2; return 1; }

DN2CPP_BEFORE_COVARIANT_STORES=1 gate_capture_ok "$hp_out/covariant-before.dotnet" run_bounded dotnet "$_CG_APP"
gate_output select "$native_file" "$hp_out/covariant-prefix.stdout" --before '== unchecked covariant reference stores ==' --policy crlf \
    --compare-exact "$hp_out/covariant-before.dotnet.stdout"
gate_output witness "$native_file" --count any --policy crlf '== unchecked covariant reference stores ==' \
    'unchecked rejected=ArrayTypeMismatchException/80131503' 'unchecked retained=True' \
    'unchecked compatible=True' 'unchecked null=True' 'unchecked covariant reference stores end' || return 1
covariant_body="$(ordinary_bodies 'HotPathBoundsSubset.Program::StoreCovariantUnchecked')"
grep -Fq 'dn2cpp_stelem_ref_unchecked(' <<< "$covariant_body" \
    || { echo 'FAIL: unchecked reference store lost its runtime type check' >&2; return 1; }
if grep -Eq 'dn2cpp_bounds_check\(|dn2cpp_stelem_ref\(' <<< "$covariant_body"; then
    echo 'FAIL: unchecked reference store still checks null/bounds' >&2
    return 1
fi

echo "== [HotPath] TU placement asserts =="
local address_body
DN2CPP_BEFORE_VECTOR_ADDRESS=1 gate_capture_ok "$hp_out/address-before.dotnet" run_bounded dotnet "$_CG_APP"
DN2CPP_BEFORE_VECTOR_ADDRESS=1 gate_capture_ok "$hp_out/address-before.native" run_bounded "$hp_out/HotPath$EXE_EXT"
gate_output select "$native_file" "$hp_out/address-prefix.stdout" --before '== unchecked writable vector addresses ==' --policy crlf \
    --compare-exact "$hp_out/address-before.dotnet.stdout"
gate_output compare "$hp_out/address-prefix.stdout" "$hp_out/address-before.native.stdout"
gate_output witness "$native_file" --policy crlf '== unchecked writable vector addresses ==' \
    'unchecked address rejected=ArrayTypeMismatchException/80131503' 'unchecked address retained=True' \
    'unchecked address exact=True' 'unchecked writable vector addresses end' || return 1
address_body=$(ordinary_bodies 'HotPathBoundsSubset.Program::AddressCovariantUnchecked')
grep -Fq 'dn2cpp_sz_require_address_element(' <<< "$address_body" \
    || { echo 'FAIL: unchecked address lost its element check' >&2; return 1; }
if grep -Eq 'dn2cpp_bounds_check\(|dn2cpp_elem_addr<' <<< "$address_body"; then
    echo 'FAIL: unchecked address retained its bounds check' >&2
    return 1
fi
[ -f "$hot" ] || { echo "FAIL: $hot was not emitted" >&2; exit 1; }

for method in HotPathBasicSubset.Program::DotProduct HotPathGenericSubset.Program::PickLast HotPathInlineSubset.Program::HotTinyAdd; do
    [ -n "$(method_bodies "$method" "$hot")" ] || { echo "FAIL: $method missing from the Speed TU" >&2; return 1; }
done

for method in HotPathBasicSubset.Program::SumInts HotPathBasicSubset.Program::AxpyVecs HotPathMixedSubset.Program::BuildAndCount; do
    [ -n "$(ordinary_bodies "$method")" ] || { echo "FAIL: $method missing from ordinary sources" >&2; return 1; }
done

for sym in SumOfSquares SumSpan InspectTypes; do
    [ -n "$(ordinary_bodies "HotPathNoAllocSubset.Program::$sym")" ] \
        || { echo "FAIL: NoAlloc kernel $sym missing from ordinary sources" >&2; return 1; }
done
readonly_bodies="$(ordinary_bodies 'HotPathNoAllocSubset.Program::ReadReference')"
[ "$(grep -Fc 'dn2cpp_byref_load_ref(' <<<"$readonly_bodies")" = 2 ] \
    || { echo 'FAIL: NoAlloc reference and generic readers lost their managed load helper' >&2; return 1; }
gate_output witness "$native_file" --policy crlf '== NoAlloc readonly reference reads ==' \
    'NoAlloc readonly reference reads end' || return 1
gate_output select "$native_file" "$hp_out/readonly-prefix.stdout" --before '== NoAlloc readonly reference reads ==' --policy crlf
DN2CPP_BEFORE_READONLY_BYREF=1 gate_capture_ok "$hp_out/readonly-before.native" run_bounded "./$hp_out/HotPath$EXE_EXT"
DN2CPP_BEFORE_READONLY_BYREF=1 gate_capture_ok "$hp_out/readonly-before.dotnet" run_bounded dotnet "$_CG_APP"
gate_output compare "$hp_out/readonly-prefix.stdout" "$hp_out/readonly-before.native.stdout"
gate_output compare "$hp_out/readonly-prefix.stdout" "$hp_out/readonly-before.dotnet.stdout"

metadata_body="$(ordinary_bodies "HotPathNoAllocSubset.Program::InspectTypes")"
for helper in 'dn2cpp_type_is_assignable_from(' 'dn2cpp_type_get_array_rank('; do
    grep -Fq "$helper" <<<"$metadata_body" \
        || { echo "FAIL: NoAlloc metadata reader lost $helper" >&2; exit 1; }
done

gate_output witness "$native_file" '== NoAlloc reflection reads ==' --count any --policy crlf \
    || { echo "FAIL: NoAlloc metadata section did not run" >&2; exit 1; }
gate_output witness "$native_file" 'NoAlloc reflection reads end' --count any --policy crlf \
    || { echo "FAIL: NoAlloc metadata section did not finish" >&2; exit 1; }
DN2CPP_BEFORE_REFLECTION_NOALLOC=1 gate_capture_ok "$hp_out/reflection-noalloc-before.native" run_bounded "./$hp_out/HotPath$EXE_EXT"
gate_output select "$native_file" "$hp_out/reflection-noalloc-prefix.stdout" --before '== NoAlloc reflection reads ==' --policy crlf \
    --compare-exact "$hp_out/reflection-noalloc-before.native.stdout"

if grep -q "rgctx" "$hot"; then
    echo "FAIL: rgctx machinery in generated_hot.cpp — a marked generic body was shared instead of monomorphized" >&2
    exit 1
fi

gate_python - "$hp_out" <<'PY' || return 1
from pathlib import Path
import re
import sys

out = Path(sys.argv[1])
header = (out / "generated.h").read_text(encoding="utf-8")
ordinary = "\n".join(p.read_text(encoding="utf-8") for p in [out / "generated.cpp", *out.glob("generated_b*.cpp")])
hot = (out / "generated_hot.cpp").read_text(encoding="utf-8")
fast = (out / "generated_fast.cpp").read_text(encoding="utf-8")
hot_fast = (out / "generated_hot_fast.cpp").read_text(encoding="utf-8")

def check(source, method, prefix):
    definition = re.compile(r"^// " + re.escape(method) + r"\n([^\n]+)\n\{", re.M)
    signatures = definition.findall(source)
    assert not any(definition.search(other) for other in (header, ordinary, hot, fast, hot_fast) if other is not source), method
    assert len(signatures) == 1, f"{method}: expected one definition in its designated TU or header"
    signature, = signatures
    assert signature.startswith(prefix), f"{method}: expected {prefix!r} in {signature!r}"
    assert "\n" + signature + ";\n" in header, f"{method}: prototype differs from definition"

# Both entry points exceed the AggressiveInlining IL limit and have no exception handlers.
check(header, "HotPathGenericSubset.Program::__GateEntry", "DN2CPP_FORCE_INLINE void ")
check(ordinary, "HotPathBasicSubset.Program::__GateEntry", "void ")
check(header, "HotPathInlineSubset.Program::ColdTinyAdd", "DN2CPP_FORCE_INLINE int32_t ")
check(header, "HotPathMixedSubset.Triangle::Sides", "inline int32_t ")
check(header, "List_Enumerator_$CnRef::MoveNext", "inline int32_t ")
check(header, "HotPathInlineSubset.Program::LastStackValue", "inline int32_t ")
check(header, "HotPathInlineSubset.Program::Fibonacci", "inline int32_t ")
check(header, "HotPathInlineSubset.Program::SumPrevious", "inline int32_t ")
check(hot, "HotPathInlineSubset.Program::HotTinyAdd", "int32_t ")
check(header, "HotPathBoundsSubset.Program::SumIntsUnchecked", "DN2CPP_FORCE_INLINE int64_t ")
check(header, "HotPathBoundsSubset.Program::SumSpanUnchecked", "DN2CPP_FORCE_INLINE int32_t ")
check(hot_fast, "HotPathFastMathSubset.Program::DotFast", "float ")
check(fast, "HotPathFastMathSubset.Program::SumReciprocalsFast", "double ")
check(ordinary, "HotPathFastMathSubset.Program::DotExact", "float ")
check(ordinary, "HotPathFastMathSubset.Program::SumReciprocalsExact", "double ")
PY

echo "== [HotPath] SkipBoundsChecks asserts =="

# Every diagnostic match below reads a here-string, never `printf … | grep -q`.
# That pipeline is unsound under this suite's `set -o pipefail`: grep -q exits at the
# first match, and if it wins the race against printf's write the pipe has no reader,
# printf dies of SIGPIPE and the PIPELINE reports 141 — so a message that IS present
# reads as absent. It is not a big-output hazard: measured here at 3,083 bytes, well
# under the pipe buffer, because the race is against grep's EXIT and not against the
# buffer filling. A here-string is fully materialized before grep starts.
for sym in SumIntsUnchecked ReverseIntsUnchecked MaxByRefUnchecked SwapEndsUnchecked \
           ScaleFloatsUnchecked FillBytesUnchecked SumBytesUnchecked SumLongsUnchecked \
           AxpyVecsUnchecked CopyVecsUnchecked LastUnchecked SetFirstUnchecked \
           SumSpanUnchecked UpperAsciiSpanUnchecked; do
    body="$(ordinary_bodies "HotPathBoundsSubset.Program::$sym")"
    [ -n "$body" ] || { echo "FAIL: no $sym body in ordinary sources" >&2; exit 1; }
    if grep -Eq 'dn2cpp_(bounds_check|ldelem_|stelem_|elem_addr)[<(]' <<<"$body"; then
        echo "FAIL: $sym still names a checked element helper despite SkipBoundsChecks" >&2
        exit 1
    fi
done

for sym in SumSpanUnchecked UpperAsciiSpanUnchecked; do
    body="$(ordinary_bodies "HotPathBoundsSubset.Program::$sym")"
    grep -q 'f__reference) +' <<<"$body" \
        || { echo "FAIL: $sym does not read the span through raw f__reference arithmetic" >&2; exit 1; }
    if grep -q 'get_Item' <<<"$body"; then
        echo "FAIL: $sym still calls the checked span get_Item" >&2
        exit 1
    fi
done

# Positive control: a plain-[HotPath] body keeps its checked access, so the
# absence asserts above prove elision, not a vanished mechanism.
grep -q 'dn2cpp_ldelem_i4' <<<"$(ordinary_bodies "HotPathBasicSubset.Program::SumInts")" \
    || { echo "FAIL: plain [HotPath] SumInts lost its checked element access — the SkipBoundsChecks asserts above prove nothing" >&2; exit 1; }

echo "OK: hot TU placement, monomorphization, inline placement, FastMath partition and bounds-check elision"

echo "== [HotPath(NoAlias)] __restrict asserts =="

# The emitter stamps `// Ns.Cls::Name` immediately above the signature, so the
# signature is the first line ordinary_bodies() yields. awk (not `head`) reads the
# whole stream, so no SIGPIPE under `set -o pipefail`.
ordinary_sig() { ordinary_bodies "$1" | awk 'NR == 1'; }
restrict_count() { printf '%s' "$1" | awk '{ n += gsub(/__restrict/, "") } END { print n+0 }'; }

# Each expected count is the number of parameters whose C++ type is a pointer
# INTO data: Axpy's two arrays; MinMax's array plus two byrefs; CountOver's one
# array — its Threshold parameter is a class reference, which must stay
# unqualified because two object references may legitimately alias. DotSpans
# takes its spans by value (a struct, not a pointer), so its signature carries
# none at all — the span half of the knob lives in the body, asserted below.
assert_restrict_count() {
    local sym="$1" want="$2" sig got
    sig="$(ordinary_sig "HotPathNoAliasSubset.Program::$sym")"
    [ -n "$sig" ] || { echo "FAIL: no $sym body in ordinary sources" >&2; exit 1; }
    got="$(restrict_count "$sig")"
    if [ "$got" != "$want" ]; then
        echo "FAIL: $sym signature carries $got __restrict, expected $want:" >&2
        echo "  $sig" >&2
        exit 1
    fi
}
assert_restrict_count Axpy 2
assert_restrict_count MinMax 3
assert_restrict_count CountOver 1
assert_restrict_count DotSpans 0

# The class-typed parameter, named explicitly: the count above would also pass if
# the qualifier had landed on Threshold and fallen off the array.
countover_sig="$(ordinary_sig "HotPathNoAliasSubset.Program::CountOver")"
if grep -q "Threshold\* __restrict" <<<"$countover_sig"; then
    echo "FAIL: CountOver's class-typed parameter was qualified __restrict — two object references may alias:" >&2
    echo "  $countover_sig" >&2
    exit 1
fi
grep -q "Dn2CppArrayI4\* __restrict" <<<"$countover_sig" \
    || { echo "FAIL: CountOver's array parameter was NOT qualified __restrict: $countover_sig" >&2; exit 1; }

# Positive control: an unmarked-knob [HotPath] body with two array parameters
# keeps a bare signature, so the asserts above test the knob rather than a
# blanket change to every emitted parameter.
axpyvecs_sig="$(ordinary_sig "HotPathBasicSubset.Program::AxpyVecs")"
[ -n "$axpyvecs_sig" ] || { echo "FAIL: no AxpyVecs body in ordinary sources" >&2; exit 1; }
if [ "$(restrict_count "$axpyvecs_sig")" != "0" ]; then
    echo "FAIL: plain [HotPath] AxpyVecs carries __restrict — the qualifier is not NoAlias-gated, so the asserts above prove nothing:" >&2
    echo "  $axpyvecs_sig" >&2
    exit 1
fi

# The span half: each span parameter's element pointer hoisted once into a
# __restrict prologue local, which the raw indexer then addresses instead of
# re-reading f__reference through the span struct at every access.
dotspans_body="$(ordinary_bodies "HotPathNoAliasSubset.Program::DotSpans")"
for na in "__restrict __na0 = " "__restrict __na1 = " "__na0 + " "__na1 + "; do
    grep -qF -- "$na" <<<"$dotspans_body" \
        || { echo "FAIL: DotSpans is missing the NoAlias span hoist '$na'" >&2; exit 1; }
done
# `->f__reference`, not a bare one: the PROLOGUE reads `a0.f__reference` to
# initialize the hoist, and it is the per-access read THROUGH the span pointer
# that the hoist replaces.
if grep -q -- '->f__reference' <<<"$dotspans_body"; then
    echo "FAIL: DotSpans still reads f__reference per access despite the NoAlias hoist" >&2
    exit 1
fi

# The complement: a body that RESEATS its span parameter (s = s.Slice(...)) opts
# out of the hoist — the hoisted pointer would go stale — while keeping the raw
# SkipBoundsChecks indexer. Both halves are asserted, so neither can regress into
# the other.
sumtail_body="$(ordinary_bodies "HotPathNoAliasSubset.Program::SumTail")"
[ -n "$sumtail_body" ] || { echo "FAIL: no SumTail body in ordinary sources" >&2; exit 1; }
if grep -q '__na' <<<"$sumtail_body"; then
    echo "FAIL: SumTail hoisted a span parameter it reseats — the hoisted pointer would be stale" >&2
    exit 1
fi
grep -q 'f__reference) +' <<<"$sumtail_body" \
    || { echo "FAIL: SumTail lost the raw span indexer — the hoist opt-out must not disable SkipBoundsChecks" >&2; exit 1; }
if grep -q 'get_Item' <<<"$sumtail_body"; then
    echo "FAIL: SumTail fell back to the checked span get_Item" >&2
    exit 1
fi

echo "OK: __restrict on the qualifying parameters only, and the span hoist with its reseat opt-out"

echo "== [InlineCpp] body and translation-unit asserts =="
local inline_cpp="$hp_out/generated_inlinecpp.cpp" sym
gate_output witness "$native_file" --policy crlf '== inline C++ bodies ==' 'inline C++ bodies end' || return 1
# The C# bodies return 0 and false; reaching them, or folding the constant one, prints those.
DN2CPP_INLINE_CPP_WITNESS=1 gate_capture_ok "$hp_out/inline-cpp-witness" run_bounded "$hp_out/HotPath$EXE_EXT" || return 1
gate_assert_text "$hp_out/inline-cpp-witness.stdout" $'direct 7\ndelegate 7\npointer 7\nreflection 7\nbool byte 1\n' || return 1
for sym in Norm Widths Split Swap Half Seven Truthy; do
    [ -n "$(method_bodies "HotPathInlineCppSubset.Program::$sym" "$inline_cpp")" ] \
        || { echo "FAIL: $sym has no definition in generated_inlinecpp.cpp" >&2; return 1; }
    [ -z "$(ordinary_bodies "HotPathInlineCppSubset.Program::$sym")" ] \
        || { echo "FAIL: $sym is also defined in generated.h or a body chunk" >&2; return 1; }
done
[ "$(grep -c 'static float inline_cpp_square' "$inline_cpp")" = 1 ] \
    || { echo "FAIL: the shared preamble is not in generated_inlinecpp.cpp exactly once" >&2; return 1; }
if grep -q 'inline_cpp_square' "$hp_out/generated.h"; then
    echo "FAIL: the preamble leaked into generated.h" >&2
    return 1
fi
echo "OK: [InlineCpp] bodies run natively from their own translation unit, once per shared preamble"
}

unset DN2CPP_BEFORE_REFLECTION_NOALLOC DN2CPP_INLINE_CPP_WITNESS
corelib_diff_gate HotPath --link-xml samples/dotnet/HotPath/keep-swept-ids.xml

# ── [HotPath(NoAlloc)] verifier: the negative side ────────────────────────────
# The positive kernels above proved a clean closure transpiles; these
# mini-projects prove a dirty one is REJECTED — loudly (error:/exit 2), naming
# the method, the offending construct, and (for the depth-2 case) the
# intermediate helper in the call chain. They are transpile-only (never built to
# native), so this is the only section that exercises the failure path. The
# verifier runs only after the body pass has streamed its chunks, so each
# refusal must also prove it swept them: the out dir holds no generated sources.
#
# Cached like transpiler-limits' bad-project section: the asserts key on the CLI
# (via _gate_cli_hash) and the resolved CoreLib, so a warm rerun with an
# unchanged transpiler skips the CoreLib transpiles (seconds each). The out dir
# is EMPTIED — cleared and recreated — before the check, so the key's surface
# term is the stable `no-generated` marker. It has to exist: an absent dir is
# unreadable rather than empty, and gate_cache_check answers that with a warning
# and no key, leaving this section permanently uncached since it clears the dir
# on every run.
#
# The build_proj calls stay OUTSIDE this region, and that is not an oversight:
# they produce the very dlls the check hashes as key inputs, so they have to run
# before it — the same order _corelib_gate_core uses for its own app build. What a
# warm hit skips is the real-CoreLib transpiles, which is the cost that matters.
echo "== [HotPath(NoAlloc)] negative asserts =="
build_proj samples/dotnet/HotPathNoAllocArrayBad/HotPathNoAllocArrayBad.csproj
build_proj samples/dotnet/HotPathNoAllocDeepBad/HotPathNoAllocDeepBad.csproj
build_proj samples/dotnet/HotPathNoAllocVirtBad/HotPathNoAllocVirtBad.csproj
build_proj samples/dotnet/HotPathNoAllocMixedBad/HotPathNoAllocMixedBad.csproj
nb_corelib=$(locate_corelib)
hotpath_app="samples/dotnet/HotPath/bin/$CONFIG/$TFM/HotPath.dll"
arr_app="samples/dotnet/HotPathNoAllocArrayBad/bin/$CONFIG/$TFM/HotPathNoAllocArrayBad.dll"
deep_app="samples/dotnet/HotPathNoAllocDeepBad/bin/$CONFIG/$TFM/HotPathNoAllocDeepBad.dll"
virt_app="samples/dotnet/HotPathNoAllocVirtBad/bin/$CONFIG/$TFM/HotPathNoAllocVirtBad.dll"
mixed_app="samples/dotnet/HotPathNoAllocMixedBad/bin/$CONFIG/$TFM/HotPathNoAllocMixedBad.dll"
build_proj samples/dotnet/HotPathNoAllocMixedBad/ReflectionNoAllocHelpersOnly.csproj
reflection_noalloc_app="samples/dotnet/HotPathNoAllocMixedBad/bin/$CONFIG/$TFM/ReflectionNoAllocHelpersOnly.dll"
nb_out="artifacts/hotpath-noalloc-bad"
rm -rf "$nb_out"; mkdir -p "$nb_out"
if gate_cache_check "$nb_out" "hotpath-noalloc-bad|cli:$(_gate_cli_hash)|$nb_corelib$(_gate_ctx_extras)" \
        "$hotpath_app" "$arr_app" "$deep_app" "$virt_app" "$mixed_app" "$reflection_noalloc_app" \
        samples/dotnet/HotPathNoAllocMixedBad/ReflectionNoAllocHelpersOnly.csproj \
        samples/dotnet/HotPathNoAllocMixedBad/ReflectionNoAllocHelpersOnlyProgram.cs; then
    gate_cache_hit_msg
    exit 0
fi

# assert_hotpath_reject APP DESC PATTERN... — transpiling APP must exit 2, print
# an `error:` line, and its diagnostic must contain every PATTERN (fixed strings).
# A one-byte split budget makes every body after the first seal a chunk to disk
# before the verifier runs; the refusal must still leave no generated sources.
assert_hotpath_reject() {
    local app="$1" desc="$2"; shift 2
    local rc=0 err pat
    local cli_args=("$app" -r "$nb_corelib" -o "$nb_out")
    if [ "$1" = --link-xml ]; then cli_args+=("$1" "$2"); shift 2; fi
    err=$(DN2CPP_SPLIT_BYTES=1 invoke_cli "${cli_args[@]}" 2>&1 >/dev/null) || rc=$?
    if [ "$rc" -ne 2 ]; then
        echo "FAIL: transpiling $desc exited $rc (expected 2)" >&2
        echo "$err" >&2
        exit 1
    fi
    if ! grep -q "^error:" <<<"$err"; then
        echo "FAIL: $desc rejection printed no error: line" >&2
        echo "$err" >&2
        exit 1
    fi
    for pat in "$@"; do
        if ! grep -qF -- "$pat" <<<"$err"; then
            echo "FAIL: $desc rejection does not mention '$pat':" >&2
            echo "$err" >&2
            exit 1
        fi
    done
    if compgen -G "$nb_out/generated*" >/dev/null; then
        echo "FAIL: refused $desc left C++: $(ls -1 "$nb_out" | tr '\n' ' ')" >&2
        exit 1
    fi
    echo "OK ($desc rejected: $*)"
}

# Depth-1 allocation: new int[n] in the marked body itself.
assert_hotpath_reject "$arr_app" "a direct array allocation" \
    "HotPath(NoAlloc)" "MakeBuffer" "dn2cpp_newarr_"
# An allocation can sit behind a helper or an RGCTX forwarder.
assert_hotpath_reject "$deep_app" "deep allocation, shared Unwrap and opaque C++" \
    "HotPathNoAllocDeepBad.Program::Compute allocates: HotPathNoAllocDeepBad.Program::Build emits dn2cpp_alloc(" \
    "HotPathNoAllocDeepBad.Program::ComputeNative cannot verify [InlineCpp] body: HotPathNoAllocDeepBad.Program::NativeLeaf" \
    "HotPathNoAllocDeepBad.Program.ComputeNative -> HotPathNoAllocDeepBad.Program.CallNative -> HotPathNoAllocDeepBad.Program.NativeLeaf" \
    "HotPathNoAllocDeepBad.Program::Flatten allocates: System.Threading.Tasks.TaskExtensions::Unwrap emits dn2cpp_task_unwrap("
# Dynamic dispatch: a virtual/abstract call or a runtime handle's initializer the
# verifier cannot prove.
assert_hotpath_reject "$virt_app" "a dynamic dispatch" \
    "HotPath(NoAlloc)" "CountSides" "dispatches dynamically" \
    "EqualTyped" "dn2cpp_object_equals_" \
    "EqualErased" "dn2cpp_resolve_interface(" \
    "SearchFirst" "SearchLast" "dn2cpp_array_search_equals(" \
    "EqualAssemblies dispatches dynamically: HotPathNoAllocVirtBad.Program::EqualAssemblies emits dn2cpp_object_equals(" \
    "RunInitializer dispatches dynamically: HotPathNoAllocVirtBad.Program::RunInitializer emits dn2cpp_run_class_constructor("
# Directly-emitted allocation helpers, one marked method per token family —
# ToString on object, string concat, Substring, multi-dimensional array,
# invocation-list enumeration. None lowers to dn2cpp_alloc/dn2cpp_newarr_, so
# each line is a positive control for its own token; the verifier reports them
# all in one deterministic message.
# The diagnostic prints the matched table TOKEN (a family prefix, e.g.
# dn2cpp_string_concat for the concat2 the body spells), so that is what is
# asserted.
assert_hotpath_reject "$mixed_app" "directly-emitted allocation helpers" \
    "HotPath(NoAlloc)" \
    "StringifyBox" "dn2cpp_object_tostring" \
    "JoinPair" "dn2cpp_string_concat" \
    "ChopFirst" "dn2cpp_str_substring" \
    "CornerSum" "dn2cpp_newmdarr" \
    "AdvanceInvocation" "dn2cpp_delegate_try_get_at(" \
    "DayName" "dn2cpp_dtfi_invariant_" \
    "EnumValueArray" "dn2cpp_type_get_enum_values(" \
    "EnumMemberName" "dn2cpp_type_get_enum_name("

assert_hotpath_reject "$reflection_noalloc_app" "ordinary reflection allocation and dispatch helpers" \
    "HotPath(NoAlloc)" \
    "Make" "dn2cpp_activator_create_instance" \
    "Construct" "dn2cpp_ctorref_invoke(" \
    "ReadField" "dn2cpp_fieldref_get_value(" \
    "WriteField" "dn2cpp_fieldref_set_value(" \
    "WriteProperty" "dn2cpp_propref_set_value" \
    "InvokeMethod" "dn2cpp_methodref_invoke(" \
    "CreateNamed" "dn2cpp_assembly_create_instance(" \
    "SameDefinition" "dn2cpp_memberinfo_has_same_metadata("

# Select the conflicting method in the existing positive assembly without recompiling it.
force_link="$nb_out/force-fastmath.xml"
printf '%s\n' '<linker><assembly fullname="HotPath"><type fullname="HotPathInlineSubset.Program"><method name="ForceWithFastMath" /></type></assembly></linker>' > "$force_link"
assert_hotpath_reject "$hotpath_app" "FastMath and forced inlining" --link-xml "$force_link" \
    "HotPathInlineSubset.Program.ForceWithFastMath" "[ForceInlining]" "HotPath.FastMath = true"

const_link="$nb_out/const-eval.xml"
printf '%s\n' '<linker><assembly fullname="HotPath"><type fullname="HotPathConstSubset.Program"><method name="RequiredDynamic" /></type></assembly></linker>' > "$const_link"
assert_hotpath_reject "$hotpath_app" "a runtime [ConstEval] argument" --link-xml "$const_link" \
    "[ConstEval]" "RequiredDynamic" "RequiredHash" "constant"

# assert_inline_cpp_reject METHOD DESC PATTERN... — roots one [InlineCpp] misuse.
assert_inline_cpp_reject() {
    local method="$1" desc="$2" link="$nb_out/inline-cpp-$1.xml"
    shift 2
    printf '%s\n' "<linker><assembly fullname=\"HotPath\"><type fullname=\"HotPathInlineCppSubset.Rejected\"><method name=\"$method\" /></type></assembly></linker>" > "$link"
    assert_hotpath_reject "$hotpath_app" "$desc" --link-xml "$link" "HotPathInlineCppSubset.Rejected.$method: [InlineCpp]" "$@"
}
assert_inline_cpp_reject TextLength "an [InlineCpp] string parameter" "parameter 'text'" "a reference type"
assert_inline_cpp_reject UnknownPlaceholder "an unknown [InlineCpp] placeholder" '$missing names no parameter'
assert_inline_cpp_reject WithHotPath "[InlineCpp] with [HotPath]" "cannot be combined with [HotPath]"

gate_cache_commit
echo "OK: NoAlloc verifier rejects direct/deep allocation, dynamic dispatch, opaque C++, and the intrinsic allocation-helper families"
echo "OK: every NoAlloc refusal left no generated sources after streaming body chunks"
echo "OK: [InlineCpp] refuses a reference-type parameter, an unknown placeholder and [HotPath]"
