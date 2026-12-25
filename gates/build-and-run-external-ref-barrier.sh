#!/usr/bin/env bash
# GC barriers for external ParallelOptions references in fields, struct stores,
# Array.Fill and rank-2 Set. Run the same image in both GC modes against .NET.
source "$(dirname "$0")/_common.sh"

project=ExternalRefBarrier
OUT=artifacts/externalrefbarrier

echo "== 1/4 Building app assembly =="
build_proj "samples/dotnet/$project/$project.csproj"
app="samples/dotnet/$project/bin/$CONFIG/$TFM/$project.dll"

echo "== 2/4 Transpiling IL -> C++ (CoreLib without the ParallelOptions assembly) =="
corelib=$(locate_corelib)
invoke_cli "$app" -r "$corelib" -o "$OUT"

registry=$(grep -hF 'const Dn2CppAssemblyRegEntry dn2cpp_assembly_registry[] =' "$OUT"/generated*.cpp)
if ! grep -qwF '"System.Private.CoreLib"' <<< "$registry" ||
    grep -qwF '"System.Threading.Tasks.Parallel"' <<< "$registry" ||
    ! grep -Eq '^[[:space:]]*Dn2CppObject\* f_ExField;' "$OUT/generated.h"; then
    echo "FAIL: expected CoreLib with ParallelOptions stored as an unloaded external reference" >&2
    printf '%s\n' "$registry" >&2
    exit 1
fi

echo "== 3/4 Asserting a barrier at each external-typed store =="
# A barrier in a CoreLib method cannot witness a store in this fixture.
store_body="$OUT/external-store.txt"
LC_ALL=C awk '
    FNR == 1 { active = 0 }
    { sub(/\r$/, "") }
    $0 == "// ExternalWriteBarrierSubset.Program::Store" { active = 1 }
    active { print }
    /^}/ { active = 0 }
' "$OUT/generated.h" "$OUT"/generated*.cpp > "$store_body"

# A store system passes when EVERY line matching its pattern carries a barrier on
# that line or the next; counting matches instead would pass on one barriered
# site among several. Element-address patterns distinguish stores from loads.
barrier_follows() {
    local what="$1" pattern="$2"
    local bare
    # ENVIRON, not -v: awk expands escape sequences in a -v value, so the
    # backslashes these patterns need would reach the regex already eaten.
    bare=$(PAT="$pattern" awk '
        BEGIN { pat = ENVIRON["PAT"] }
        pending { if ($0 !~ /dn2cpp_gc_write_barrier/) print FILENAME ":" pendingline; pending = 0 }
        $0 ~ pat { if ($0 ~ /dn2cpp_gc_write_barrier/) next; pending = 1; pendingline = FNR }
        END { if (pending) print FILENAME ":" pendingline }
    ' "$store_body")
    local hits
    hits=$(PAT="$pattern" awk 'BEGIN { pat = ENVIRON["PAT"] }
        $0 ~ pat { n++ }
        END { print n + 0 }' "$store_body")
    if [ "$hits" -eq 0 ]; then
        echo "FAIL: the $what store is gone from the generated output (pattern: $pattern)" >&2
        exit 1
    fi
    if [ -n "$bare" ]; then
        echo "FAIL: the $what store is emitted without a write barrier:" >&2
        printf '%s\n' "$bare" >&2
        exit 1
    fi
    echo "OK: $what ($hits site(s))"
}

barrier_follows 'external-typed field'          '->f_ExField = '
barrier_follows 'external-typed struct field'   '->f_Value = '
barrier_follows 'whole-struct field'            '->f_Pair = '
# A whole struct store must evaluate its destination once and dirty that slot.
LC_ALL=C awk '
    function fail(reason, line) {
        print "FAIL: reference-bearing struct elem " reason " at " FILENAME ":" line
        failed = 1
    }
    pending {
        if ($0 !~ ("^ *dn2cpp_gc_write_barrier\\(" slot "\\);$"))
            fail("does not barrier its written slot next", NR - 1)
        pending = 0
    }
    /^ *\*\(t_ExternalWriteBarrierSubset_Program_ExPair\*\)/ || /dn2cpp_elem_addr\(/ {
        hits++
        expr = $0
        count = gsub(/dn2cpp_elem_addr\(/, "", expr)
        expr = $0
        if (count != 1 || !sub(/^ *\*\(t_ExternalWriteBarrierSubset_Program_ExPair\*\)\(/, "", expr) ||
            expr !~ /^t[0-9]+ = dn2cpp_elem_addr\(/) {
            fail("does not capture one destination in the store", NR)
            next
        }
        slot = expr
        sub(/ .*/, "", slot)
        pending = 1
    }
    END {
        if (pending) fail("ends before the barrier", NR)
        if (!hits) fail("store is gone from the generated output", NR)
        if (failed) exit 1
        print "OK: reference-bearing struct elem shares one slot (" hits " site(s))"
    }
' "$store_body"
barrier_follows 'Array.Fill of a reference'     'for .*->data\[[^]]+\] = '
md_store_barrier_asserts() {
    local store_source="$1" runtime_source="$2"
    LC_ALL=C awk '
        { sub(/\r$/, "") }
        pending {
            line = $0; gsub(/[[:space:]]/, "", line)
            call = "^dn2cpp_array_store_ref\\([^,]+," slot ",[A-Za-z_][A-Za-z0-9_]*,true\\);$"
            if (FILENAME != source || line !~ call) {
                print "FAIL: MD store lacks its reference-store helper at " source ":" source_line
                failed = 1
            }
            pending = 0
        }
        /^ *[A-Za-z_][A-Za-z0-9_]* = dn2cpp_md_elem_addr2<[^>]*>\(/ {
            hits++; slot = $1; source = FILENAME; source_line = FNR; pending = 1
        }
        END {
            if (pending) { print "FAIL: MD store ends before its reference-store helper at " source ":" source_line; failed = 1 }
            if (hits == 0) { print "FAIL: the rank-2 accessor Set store is gone from the generated output"; failed = 1 }
            if (failed) exit 1
            print "OK: rank-2 accessor Set (" hits " site(s))"
        }
    ' "$store_source" || return 1

    # Generated stores must reach the barrier on every successful helper path.
    # The heap-only barrier also accepts reflection/byref slots outside the heap.
    LC_ALL=C awk '
        function fail(reason) { print "FAIL: reference-store helper " reason; failed = 1 }
        /^void dn2cpp_array_store_ref\(/ { found++; active = 1; depth = 0; stage = 0; stores = 0; barriers = 0; next }
        active {
            line = $0; sub(/\/\/.*$/, "", line)
            if (line ~ /(^|[^A-Za-z0-9_])(return|goto)([^A-Za-z0-9_]|$)/)
                fail("exits before its barrier")
            gsub(/[[:space:]]/, "", line)
            if (line == "") next
            if (stage == 1) {
                if (depth != 1 || line != "dn2cpp_gc_write_barrier_if_heap(slot);")
                    fail("does not barrier the written slot immediately after its store")
                stage = 2
            } else if (stage == 2) {
                if (depth != 1 || line != "}") fail("does not end after its unconditional barrier")
                stage = 3
            } else if (line == "std::memcpy(slot,&value,sizeof(value));") {
                if (depth != 1) fail("conditionally stores the reference")
                stores++; stage = 1
            }
            if (line == "dn2cpp_gc_write_barrier_if_heap(slot);") barriers++
            depth += gsub(/\{/, "{", line) - gsub(/\}/, "}", line)
            if (depth == 0 && line == "}") {
                if (stage != 3 || stores != 1 || barriers != 1) fail("has no unique store/barrier epilogue")
                active = 0
            }
        }
        END {
            if (found != 1 || active) fail("definition is missing, repeated or incomplete")
            if (failed) exit 1
            print "OK: reference-store helper publishes then barriers the same slot"
        }
    ' "$runtime_source"
}
md_store_barrier_asserts "$store_body" runtime/core/intrinsics/dn2cpp_system_reflection.cpp

ctx="external_ref_barrier|runs:DN2CPP_GC_INCREMENTAL=0+1|DN2CPP_GC_STATS=1"
ctx="$ctx|assert:corelib+external-parallel-options+generated-barriers+struct-slot-reuse+md-reference-helper+mode+diff+exit+allocation-collection-floor"
ctx="$ctx$(_gate_ctx_extras)"
if gate_cache_check "$OUT" "$ctx" \
        "$app" "${app%.dll}.runtimeconfig.json" "${app%.dll}.deps.json" "$corelib"; then
    gate_cache_hit_msg
    exit 0
fi

echo "== 4/4 Compiling C++ and running (STW + incremental; exact diff vs real .NET) =="
compile_console "$OUT" "$project"

gate_run_logs_init extrefbarrier "$project"
log_dir="$_GATE_RUN_LOG_DIR"
stw=
stw_code=
incremental=
incremental_code=

gate_run_diagnostics() {
    gate_run_diag_files "$project STW" "$stw_code" "$log_dir/stw.stdout" "$log_dir/stw.log"
    gate_run_diag_files "$project incremental" "$incremental_code" "$log_dir/incremental.stdout" \
        "$log_dir/incremental.log"
}

gate_capture "$log_dir/expected" run_bounded dotnet "$app"
expected="$log_dir/expected.stdout"
expected_code=$(cat "$log_dir/expected.status")
DN2CPP_GC_INCREMENTAL=0 DN2CPP_GC_STATS=1 gate_capture "$log_dir/stw" run_bounded "./$OUT/$project"
stw="$log_dir/stw.stdout"
stw_code=$(cat "$log_dir/stw.status")
cp "$log_dir/stw.stderr" "$log_dir/stw.log"
DN2CPP_GC_INCREMENTAL=1 DN2CPP_GC_STATS=1 gate_capture "$log_dir/incremental" run_bounded "./$OUT/$project"
incremental="$log_dir/incremental.stdout"
incremental_code=$(cat "$log_dir/incremental.status")
cp "$log_dir/incremental.stderr" "$log_dir/incremental.log"
_gate_scratch_cleanup

assertions_failed=0
gate_output compare "$stw" "$expected" || assertions_failed=1
gate_output status "$stw_code" "$expected_code" || assertions_failed=1
gate_output compare "$incremental" "$expected" || assertions_failed=1
gate_output status "$incremental_code" "$expected_code" || assertions_failed=1
if [ "$assertions_failed" -ne 0 ]; then
    gate_run_diag_once
    exit 1
fi

if [ "$(grep -cF 'external reference stores:' "$incremental")" -ne 1 ]; then
    echo "FAIL: the external-reference section did not run exactly once" >&2
    exit 1
fi
if ! grep -qF '[dn2cpp] GC mode: stop-the-world' "$log_dir/stw.log"; then
    echo "FAIL: $project STW arm did not report stop-the-world mode" >&2
    sed -n '1,40p' "$log_dir/stw.log" >&2
    exit 1
fi
if ! grep -qF '[dn2cpp] GC mode: incremental' "$log_dir/incremental.log"; then
    echo "FAIL: $project incremental arm did not report incremental mode" >&2
    sed -n '1,40p' "$log_dir/incremental.log" >&2
    exit 1
fi

# The allocation stress must actually collect. Deterministic mutation-window
# coverage belongs to gc-write-barrier; this bucket also checks every emitted store.
collections=$(sed -n 's/^collections (GC_no): *//p' "$log_dir/incremental.log")
if [ -z "$collections" ] || [ "$collections" -lt 100 ]; then
    echo "FAIL: incremental allocation stress collected ${collections:-no} times; expected at least 100" >&2
    exit 1
fi
echo "OK: $collections collections during the incremental arm"

gate_cache_commit
