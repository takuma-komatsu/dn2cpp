#!/usr/bin/env bash
# WeakReference/WeakReference<T> now hold a
# real Boehm weak link (GC_general_register_disappearing_link for the default
# short reference, GC_register_long_link for trackResurrection: true) instead
# of the earlier GC-scanned-cell approximation that never actually let the
# referent go. Basic/Long only check the deterministic pre-collection path
# (construct + TryGetTarget/Target while still reachable); Memory is the
# actual "does the collector reclaim weakly-referenced garbage" check, done
# in aggregate (many objects, bounded heap growth) rather than per-object —
# verified empirically that a single object's post-collection state is not
# reliably observable from a managed test program (the conservative
# collector, and real .NET's JIT-driven liveness, can both retain any one
# specific referent indefinitely via incidental register/stack copies).
# IncrementalWriteBarrier mutates old holders through field, array, byref,
# reference-containing struct, bulk-copy, Interlocked, Volatile and Array.Resize
# stores while allocation advances collection cycles; both GC modes run from one
# native image.
# It also drives Array.Fill of a reference element and the only proven-same-element
# Array.Copy of a reference-bearing struct array in the corpus — the two inline
# fast paths that bypass the barriered runtime helpers. InternBarrier covers
# string.Intern / IsInterned over a run-time-built string, whose only root is the
# intern cell. PendingCallArgument keeps a Dictionary/string graph on the IL
# evaluation stack while the next nested-call argument forces collection.
# LocalCallArgument retains an IL local across collection, also in a fresh
# process so earlier stress sections cannot leave incidental conservative roots.
# ConditionalWeakTable holds each pair through a DependentHandle embedded in its
# Entry[]; the runtime's dependent cell is ordinary collectible memory whose only
# edge is that array, so the Entry[] must come from the scanned allocator even
# though the handle is one pointer-sized word in IL. The generated allocation is
# asserted directly, and the section looks its keys up again after a collection.
# WeakHandleStore keeps weak handles, integers in IL, only in the elements of an
# array and in the fields of objects that a collection has already marked.
# StaticRoot checks that a managed static in the executable keeps a weak target
# alive across collections. The uco-shared gate runs the same check in a DLL.
# Image-resident Type objects retain weak identity without entering Boehm's
# heap-only disappearing-link table. Literal string headers live on the GC
# heap even though their character data is in the image; target replacement
# exercises both paths.
# The Array.Resize run is a stress signal, not a deterministic proof of the GC's
# held window. Check that Resize publishes the reference before it barriers the
# same slot. build-and-run-gc-write-barrier.sh tests the runtime helper.
# Former gates: none (new area).
source "$(dirname "$0")/_common.sh"

project=WeakReferences
out="$(_corelib_gate_out "$project")"
[ -n "${HIGHWAY:-}" ] && out="$out-hwy"
[ -n "${SCALAR:-}" ] && out="$out-scalar"
[ -n "${DN2CPP_OUT_SUFFIX:-}" ] && out="$out$DN2CPP_OUT_SUFFIX"

_corelib_gate_core "$project" "$out"
for barrier in \
    'dn2cpp_gc_write_barrier((void*' \
    'dn2cpp_gc_write_barrier_if_heap((void*' \
    'dn2cpp_gc_memmove_refs('
do
    if ! grep -qF "$barrier" "$out"/generated*.cpp; then
        echo "FAIL: generated WeakReferences output is missing barrier call: $barrier" >&2
        exit 1
    fi
done

resize_shape=$(awk '
    FNR == 1 { in_method = 0 }
    $0 == "// IncrementalWriteBarrierSubset.Program::Resize" {
        in_method = 1
        methods++
        barrier = ""
        next
    }
    in_method && /^\/\/ / { in_method = 0 }
    in_method && /^[[:space:]]*(dn2cpp_store_release\(|\(\*\(Dn2CppArrayRef\*\*\)\([^)]*\)\) =)/ {
        stores++
        if (/^[[:space:]]*dn2cpp_store_release\(\(Dn2CppArrayRef\*\*\)\(t[0-9]+\), t[0-9]+\);$/) {
            slot = $0
            sub(/^.*\*\*\)\(/, "", slot)
            sub(/\).*/, "", slot)
            barrier = "dn2cpp_gc_write_barrier_if_heap((void*)(" slot "));"
            store_line = FNR
        }
        next
    }
    in_method && /dn2cpp_gc_write_barrier_if_heap/ {
        barriers++
        if (FNR == store_line + 1 && $1 == barrier)
            ordered++
    }
    END { print methods + 0 ":" stores + 0 ":" barriers + 0 ":" ordered + 0 }
' "$out/generated.h" "$out"/generated*.cpp)
if [ "$resize_shape" != "1:1:1:1" ]; then
    echo "FAIL: Array.Resize method/store/barrier/ordered counts were $resize_shape, expected 1:1:1:1" >&2
    exit 1
fi

pending_barriers=$(awk '
    FNR == 1 { in_method = 0 }
    $0 == "// PendingCallArgumentSubset.Program::__GateEntry" { in_method = 1; next }
    in_method && /^\/\/ / { in_method = 0 }
    in_method && /DN2CPP_WEB_GC_LIVENESS\(/ { count++ }
    END { print count + 0 }
' "$out/generated.h" "$out"/generated*.cpp)
if [ "$pending_barriers" -ne 1 ]; then
    echo "FAIL: pending nested-call regression emitted $pending_barriers Web liveness barriers, expected 1" >&2
    exit 1
fi

# Both the initial Entry[] (the Container constructor) and the resized one.
cwt_scanned=$(grep -hF 'dn2cpp_newarr_n_t(' "$out"/generated*.cpp \
    | grep -cF 'sizeof(t_ConditionalWeakTable_Entry' || true)
cwt_atomic=$(grep -hF 'dn2cpp_newarr_n_atomic_t(' "$out"/generated*.cpp \
    | grep -cF 'sizeof(t_ConditionalWeakTable_Entry' || true)
if [ "$cwt_scanned" -lt 2 ] || [ "$cwt_atomic" -ne 0 ]; then
    echo "FAIL: ConditionalWeakTable Entry[] allocations were $cwt_scanned scanned / $cwt_atomic unscanned, expected >=2 / 0" >&2
    exit 1
fi

ctx="weak_references|$_CG_CORELIB|runs:DN2CPP_GC_INCREMENTAL=0+1|DN2CPP_GC_STATS=1|assert:mode+diff+exit+generated-barriers+resize-release+memmove-refs+pending-web-liveness+cwt-entry-scanned+cwt-section+immortal-weak-prefix+immortal-section+local-call-prefix+local-call-isolated"
ctx="$ctx$(_gate_ctx_extras)"
if _corelib_gate_check "$out" "$ctx"; then
    gate_cache_hit_msg
    exit 0
fi

echo "== 4/4 Compiling C++ and running (STW + incremental; exact diff vs real .NET) =="
compile_console "$out" "$project"

gate_run_logs_init weakrefs WeakReferences
log_dir="$_GATE_RUN_LOG_DIR"
stw=
stw_code=
incremental=
incremental_code=

gate_run_diagnostics() {
    gate_run_diag_files "WeakReferences STW" "$stw_code" "$log_dir/stw.stdout" "$log_dir/stw.log"
    gate_run_diag_files "WeakReferences incremental" "$incremental_code" "$log_dir/incremental.stdout" \
        "$log_dir/incremental.log"
}

_gate_run_argv
gate_capture "$log_dir/expected" run_bounded dotnet "$_CG_APP" \
    ${_GATE_RUN_ARGV[@]+"${_GATE_RUN_ARGV[@]}"}
expected="$log_dir/expected.stdout"
expected_code=$(cat "$log_dir/expected.status")
DN2CPP_BEFORE_IMMORTAL_WEAK=1 gate_capture "$log_dir/before" run_bounded dotnet "$_CG_APP" \
    ${_GATE_RUN_ARGV[@]+"${_GATE_RUN_ARGV[@]}"}
before="$log_dir/before.stdout"
before_code=$(cat "$log_dir/before.status")
cp "$log_dir/before.stderr" "$log_dir/before.log"
DN2CPP_BEFORE_LOCAL_CALL=1 gate_capture "$log_dir/before-local" run_bounded dotnet "$_CG_APP" \
    ${_GATE_RUN_ARGV[@]+"${_GATE_RUN_ARGV[@]}"}
before_local="$log_dir/before-local.stdout"
before_local_code=$(cat "$log_dir/before-local.status")
_gate_run_argv
DN2CPP_GC_INCREMENTAL=0 DN2CPP_GC_STATS=1 gate_capture "$log_dir/stw" run_bounded "./$out/$project" \
    ${_GATE_RUN_ARGV[@]+"${_GATE_RUN_ARGV[@]}"}
stw="$log_dir/stw.stdout"
stw_code=$(cat "$log_dir/stw.status")
cp "$log_dir/stw.stderr" "$log_dir/stw.log"
_gate_run_argv
DN2CPP_GC_INCREMENTAL=1 DN2CPP_GC_STATS=1 gate_capture "$log_dir/incremental" run_bounded "./$out/$project" \
    ${_GATE_RUN_ARGV[@]+"${_GATE_RUN_ARGV[@]}"}
incremental="$log_dir/incremental.stdout"
incremental_code=$(cat "$log_dir/incremental.status")
cp "$log_dir/incremental.stderr" "$log_dir/incremental.log"
_gate_scratch_cleanup

gate_capture_ok "$log_dir/local-oracle" run_bounded dotnet "$_CG_APP" local-call
DN2CPP_GC_INCREMENTAL=0 gate_capture_ok "$log_dir/local-stw" run_bounded "./$out/$project$EXE_EXT" local-call
DN2CPP_GC_INCREMENTAL=1 gate_capture_ok "$log_dir/local-incremental" run_bounded "./$out/$project$EXE_EXT" local-call

assertions_failed=0
gate_output status "$before_code" "$expected_code" || assertions_failed=1
gate_output status "$before_local_code" "$expected_code" || assertions_failed=1
printf '%s\n' 'immortal weak targets: True' > "$log_dir/immortal-final.expected"
gate_output suffix "$before_local" "$log_dir/immortal-final.expected" --policy crlf || assertions_failed=1
gate_output select "$before_local" "$log_dir/prefix.stdout" --before 'immortal weak targets: True' --policy crlf || assertions_failed=1
gate_output compare "$log_dir/prefix.stdout" "$before" || assertions_failed=1
gate_output compare "$stw" "$expected" || assertions_failed=1
gate_output status "$stw_code" "$expected_code" || assertions_failed=1
gate_output compare "$incremental" "$expected" || assertions_failed=1
gate_output status "$incremental_code" "$expected_code" || assertions_failed=1
gate_output compare "$log_dir/local-stw.stdout" "$log_dir/local-oracle.stdout" || assertions_failed=1
gate_output compare "$log_dir/local-incremental.stdout" "$log_dir/local-oracle.stdout" || assertions_failed=1
local_witness='local pending call: first=1 second=2 same=False'
for run in "$expected" "$stw" "$incremental"; do
    gate_output prefix "$run" "$before_local" --before "$local_witness" --policy crlf || assertions_failed=1
    gate_output byte-witness "$run" "$local_witness" 'static root after collection: True' \
        --count 1 --policy crlf || assertions_failed=1
done
gate_output byte-witness "$log_dir/local-oracle.stdout" "$local_witness" --count 1 --policy crlf || assertions_failed=1
if [ "$DN2CPP_OS" = windows ] && [ "${DN2CPP_GC_SELF_ROOTS:-1}" = 1 ]; then
    for mode in stw incremental; do
        gate_output byte-witness "$log_dir/$mode.log" '[dn2cpp] GC static roots: own image' \
            --count 1 --policy crlf || assertions_failed=1
    done
fi
if [ "$assertions_failed" -ne 0 ]; then
    gate_run_diag_once
    exit 1
fi

if ! grep -qF '[dn2cpp] GC mode: stop-the-world' "$log_dir/stw.log"; then
    echo "FAIL: WeakReferences STW arm did not report stop-the-world mode" >&2
    sed -n '1,40p' "$log_dir/stw.log" >&2
    exit 1
fi
if ! grep -qF '[dn2cpp] GC mode: incremental' "$log_dir/incremental.log"; then
    echo "FAIL: WeakReferences incremental arm did not report incremental mode" >&2
    sed -n '1,40p' "$log_dir/incremental.log" >&2
    exit 1
fi
if [ "$(grep -cF 'incremental write barriers:' "$incremental")" -ne 1 ]; then
    echo "FAIL: incremental write-barrier section did not run exactly once" >&2
    exit 1
fi
if [ "$(grep -cF 'Array.Resize field stress:' "$incremental")" -ne 1 ]; then
    echo "FAIL: Array.Resize field-stress section did not run exactly once" >&2
    exit 1
fi
for run in "$stw" "$incremental"; do
    if ! gate_output byte-witness "$run" 'immortal weak targets: True' --count 1 --policy crlf; then
        echo "FAIL: immortal weak-target section did not run exactly once" >&2
        exit 1
    fi
    if [ "$(grep -cF 'conditional weak table after collection:' "$run")" -ne 1 ]; then
        echo "FAIL: ConditionalWeakTable section did not run exactly once" >&2
        exit 1
    fi
done

gate_cache_commit
