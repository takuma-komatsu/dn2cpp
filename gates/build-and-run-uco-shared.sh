#!/usr/bin/env bash
# [UnmanagedCallersOnly] shared-library gate: transpile samples/dotnet/UcoShared
# into a plain shared library (DN2CPP_SHARED — no Godot runtime), then drive it
# from a C++ dlopen host (samples/dotnet/UcoShared/driver.cpp) that
#   - runs the generated `main` once to initialize the runtime,
#   - enables foreign-thread GC registration via the dlsym'd runtime setter,
#   - publishes a delegate thunk, disables the host opt-in, and proves the thunk's
#     one-way registration latch still protects later foreign-thread calls,
#   - calls the exported entry points from the main thread AND from a foreign
#     std::thread (allocation loop big enough to trigger collections),
#   - checks that an export and a retained delegate thunk can supply a worker's
#     task result after a timed join, and that an indefinite join diagnoses the
#     unsatisfiable wait,
#   - exercises by-value blittable structs, private-method rooting, and a
#     non-exported callback's address handed out through an exported one,
#   - starts the Task.Run worker pool and the threads kept for Parallel loops,
#     quiesces them (dn2cpp_runtime_quiesce must join every one), and dlcloses the
#     library — the one lane that exercises a real unload after background threads ran,
#   - separately returns from a hosted process while a managed WaitAny worker
#     remains live, exercising process static teardown without a runtime quiesce.
#     The destroyed-mutex abort this guards against needs a non-trivial ~mutex
#     (Apple libc++); where ~mutex is a no-op the run only proves the exit stays
#     clean and bounded with the worker live,
#   - separately enters a precise-init type's export first from a foreign thread:
#     its allocating initializer runs at that entry, not at startup, on the thread
#     the export registered, and once. A managed static in the loaded library
#     then keeps its target alive across collections.
source "$(dirname "$0")/_common.sh"

OUT=artifacts/ucoshared
SAMPLE=samples/dotnet/UcoShared

echo "== 1/5 Building sample C# assembly =="
build_proj "$SAMPLE/UcoShared.csproj"

echo "== 2/5 Transpiling IL -> C++ (with the tree-shaken real CoreLib) =="
# The real CoreLib rides along for the Task.Run section (Func<T> + Result);
# everything reachable still hangs off the [UnmanagedCallersOnly] roots.
corelib=$(locate_corelib)
app="$SAMPLE/bin/$CONFIG/$TFM/UcoShared.dll"
invoke_cli "$app" -r "$corelib" -o "$OUT"
# driver.cpp is a key input beyond the transpile surface: the run drives the
# library through it, so its content must miss the cache when it changes.
if gate_cache_check "$OUT" "uco-shared|$corelib|lazy:DN2CPP_GC_STATS=1|windows:DN2CPP_GC_SELF_ROOTS=default+0" \
        "$app" "${app%.dll}.runtimeconfig.json" "${app%.dll}.deps.json" \
        "$SAMPLE/driver.cpp"; then
    gate_cache_hit_msg
    exit 0
fi

echo "== 3/5 Compiling shared library =="
DYLIB="$OUT/$(lib_name ucoshared)"
compile_shared "$OUT" "$DYLIB"

echo "== 4/5 Compiling dlopen driver =="
if is_msvc_compiler; then
    # `-`-prefixed switches (cl.exe treats '-' and '/' as equivalent switch
    # characters) sidestep Git Bash's argv path-mangling, which conflates a
    # leading '/' with a POSIX absolute path.
    cl.exe -nologo -std:c++17 -O2 -EHsc -Fo:"$OUT/driver.obj" -Fe:"$OUT/driver" "$SAMPLE/driver.cpp" >/dev/null
else
    clang++ -std=c++17 -O2 -Wall "$SAMPLE/driver.cpp" -o "$OUT/driver"
fi

echo "== 5/5 Running driver against the shared library =="
EXPECTED='init=0
add=42
swap.x=4
swap.y=3
secret=12345
alloc_main=299995
mul=42
alloc_thread=1199997
mul_thread=2991
task_run=42
timed_worker_pending=0
timed_worker_completed=2
quiesce OK
deadline_after_restart=0
deadline_pending=0
deadline_post_pending=0
deadline_joined=1
deadline_post_completed=1
deadline_idempotent=0
dlclose OK
driver OK
delegate_latch=1
callback_result=7
blocked_callback_result=-1
thunk_result=7
deadline_reuse=1
parallel_sum=4950
parallel_joined=1
parallel_after_quiesce=4950
parallel_left=0'
# Teardown aborts after the complete output must not pass the fixture comparison.
gate_capture_ok "$OUT/driver-run" run_bounded "$OUT/driver$EXE_EXT" "$DYLIB"
gate_assert_text "$OUT/driver-run.stdout" "$EXPECTED"

EXIT_EXPECTED='init=0
waitany_worker=1
exit_worker_live OK'
# Bounded: a teardown that deadlocks instead of aborting must fail, not hang.
gate_capture_ok "$OUT/driver-exit" run_bounded "$OUT/driver$EXE_EXT" "$DYLIB" --exit-with-waitany
gate_assert_text "$OUT/driver-exit.stdout" "$EXIT_EXPECTED"

LAZY_EXPECTED='init=0
lazy_runs_before=0
lazy_answer_thread=77
lazy_runs_after=1
lazy_sum=1199997
lazy_answer_again=77
lazy_runs_again=1
static_root=1'
DN2CPP_GC_STATS=1 gate_capture_ok "$OUT/driver-lazy" run_bounded "$OUT/driver$EXE_EXT" "$DYLIB" --lazy-initializer
gate_assert_text "$OUT/driver-lazy.stdout" "$LAZY_EXPECTED"
if [ "$DN2CPP_OS" = windows ] && [ "${DN2CPP_GC_SELF_ROOTS:-1}" = 1 ] && [ -z "${DN2CPP_NO_GC:-}" ]; then
    gate_output byte-witness "$OUT/driver-lazy.stderr" '[dn2cpp] GC static roots: own image' --count 1 --policy crlf
    DN2CPP_GC_STATS=1 DN2CPP_GC_SELF_ROOTS=0 gate_capture_ok "$OUT/driver-full-scan" \
        run_bounded "$OUT/driver$EXE_EXT" "$DYLIB" --lazy-initializer
    gate_output compare "$OUT/driver-full-scan.stdout" "$OUT/driver-lazy.stdout"
    gate_output byte-witness "$OUT/driver-full-scan.stderr" '[dn2cpp] GC static roots: all images' --count 1 --policy crlf
fi
gate_cache_commit
