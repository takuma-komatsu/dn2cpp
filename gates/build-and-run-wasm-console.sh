#!/usr/bin/env bash
# WASM-axis console gate. Console sections share a tree-shaken CoreLib image;
# finalizers, HTTP and raw-MD owner checks keep independent images. The gate
# builds them with em++ into wasm32 modules (the WASM=1 build axis in
# _common.sh routes the CMake configure through emcmake), runs it under node,
# and diffs the output exactly against real .NET (`dotnet $app`) — proving the
# C# -> IL -> C++ -> em++/wasm32 pipeline end to end. The wasm build is
# single-threaded but now runs the REAL Boehm GC: single-threaded bdwgc, its
# conservative stack scan made sound by Binaryen's SpillPointers pass at link,
# static roots registered via the dn2cpp_roots section. Emscripten's MEMFS
# backs the filesystem.
#
# StringCore covers the string/formatting core and is diffed against real .NET.
# NestedFinallySubset proves the -fwasm-exceptions EH pipeline — a throw
# (dn2cpp_throw -> C++ `throw Dn2CppException`) unwinding through nested
# finally regions into a typed catch, plus the non-exceptional leave/goto
# finally dispatch.
#
# Finalizers is the COLLECTION ORACLE: it cannot pass on the calloc fallback.
# Its sections loop GC.Collect() + WaitForPendingFinalizers() and never observe
# `finalized 1`, `activator finalized count=2`, or the intentional
# finalizer-thrown abort without a collector actually reclaiming the object — so
# this section going green is proof of real collection on wasm. Verified
# red-on-calloc: under DN2CPP_NO_GC=1 the calloc build prints none of those and
# reaches `UNREACHABLE: process should have aborted`, an exact-diff FAIL vs .NET.
# The diff is stdout-only by design: the Finalizers program's last section
# deliberately aborts in a finalizer, and that abort's exit code under node can
# never match dotnet's SIGABRT. Raw stdout uses explicit CRLF equivalence;
# exit statuses must agree on success or failure and reject infrastructure faults.
#
# WeakReferences rides along as weak-ref-machinery coverage under the real GC
# (WeakReference<T>/TryGetTarget, GC.GetTotalMemory(true), the sweep + heap
# sections), NOT as a collection oracle: its diffable output is collection-
# invariant by construction. The sample deliberately avoids per-object
# null-after-collect (its own comments explain a single referent's collection
# is not reliably observable even on real .NET), and its one aggregate check —
# GC.GetTotalMemory(true) staying under a "everything survived" threshold —
# reads bounded on the calloc fallback too (that fallback reports a small heap),
# so it passes on BOTH axes. It still earns its place: it proves the weak-ref
# code path compiles and runs green under the wasm Boehm GC.
#
# MonotonicClock is the wasm PAL's CLOCK, and it is here because this axis links
# an EXECUTABLE: Stopwatch.GetTimestamp and the user assembly's
# Environment.TickCount64 MemberReference reach libSystem.Native through real BCL
# bodies. Lowering a P/Invoke is target-neutral, so a PAL that omits either
# definition still emits the call and wasm-ld names it. The side-module lane
# cannot say that — there an undefined symbol is a silent wasm IMPORT that throws
# `TypeError: resolved is not a function` at the first call, naming a function index.
# So this section is the cheap oracle for platform/wasm/dn2cpp_system_native_wasm.cpp,
# and the export gates' import-closure assert is the backstop for the shipped drop-in.
#
# PalSurface is the rest of that oracle, for the entries a real game reaches through
# paths the intercepts leave alone: Marshal.StringToBSTR/FreeBSTR run the real CoreLib
# bodies down to Interop.Sys.{Malloc,Free}, and a Debug write reaches
# DebugProvider.WriteCore's stderr arm, Interop.Sys.Write, beside the SysLog arm — with
# the errno accessors behind the stderr arm's retry loop. Its third section is the
# MEMFS file-I/O closure (FileStream, File.*, the error trio), which a game reaches
# without asking for it: Trace with a DefaultTraceListener log file goes
# File.AppendAllText -> SafeFileHandle -> all of it.
#
# Machines without the Emscripten toolchain (or node) skip: the suite stays
# usable without emscripten, but the runner reports the gate as SKIPPED rather
# than passed (gate_skip in _common.sh).
# Raw MD readonly aliases keep live interior roots and safe owner lookup on wasm32.
# Runtime argument messages keep earlier generated operands live across later allocations.
# IL locals survive collection after LLVM folds them into pending wasm operands.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_gc-array-settings.sh"

case "${DN2CPP_WASM_CONSOLE_FULL:-0}" in
    0|1) DN2CPP_WASM_CONSOLE_FULL=${DN2CPP_WASM_CONSOLE_FULL:-0} ;;
    *) echo 'DN2CPP_WASM_CONSOLE_FULL must be 0 or 1' >&2; exit 1 ;;
esac
if [ "$DN2CPP_WASM_CONSOLE_FULL" = 1 ]; then
    echo 'wasm-console profile: separate console section images'
else
    echo 'wasm-console profile: shared console image with separate process runs; independent finalizer, HTTP and readonly-MD images'
    echo 'wasm-console separate section reachability roots: skipped (not selected); not counted as passed'
fi

# --no-bundled: an -O-less link needs the -debug archives the frozen bundle lacks.
dn2cpp_emsdk_resolve --no-bundled
for tool in em++ emcmake node; do
    if ! command -v "$tool" >/dev/null 2>&1; then
        gate_skip "$tool not found — no Emscripten toolchain to build wasm with"
    fi
done

export WASM=1
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|readonly-raw-md-live-alias-wasm32|local-call-prefix+isolated|filesystem-pal:direct-pinvoke=__Internal|wasm-console-full:$DN2CPP_WASM_CONSOLE_FULL"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/WasmConsole gates/_md-readonly-byrefs.sh gates/fixtures/md-readonly-byrefs/MdReadonlyByrefs.csproj gates/fixtures/md-readonly-byrefs/Program.cs gates/fixtures/md-readonly-byrefs/runtime-checks.cpp samples/dotnet/ArrayCore/ArrayCovariantStoreSubset.cs"
# The combined image executes each original driver in its own process.
wasm_console_diff_gate() {
    local project="$1"
    if [ "$DN2CPP_WASM_CONSOLE_FULL" = 1 ]; then
        wasm_corelib_diff_gate "$@"
        _WC_NATIVE=(node "$_CG_OUT/$project.js")
        _WC_ORACLE=(dotnet "$_CG_APP")
        _WC_STDOUT="$_CG_OUT/native.stdout"
        return
    fi
    _WC_NATIVE=(node "$_CG_OUT/WasmConsole.js" "$project")
    _WC_ORACLE=(dotnet "$_CG_APP" "$project")
    local capture="$_CG_OUT/sections/$project"
    _WC_STDOUT="$capture/native.stdout"
    gate_capture_ok "$capture/native" run_bounded "${_WC_NATIVE[@]}"
    gate_capture_ok "$capture/oracle" run_bounded "${_WC_ORACLE[@]}"
    gate_output compare "$capture/native.stdout" "$capture/oracle.stdout" --policy crlf
    cat "$capture/native.stdout"
}

wasm_console_section_checks() {
wasm_console_diff_gate StringCore System.Linq
gate_capture_ok "$_CG_OUT/argument-roots" run_bounded "${_WC_NATIVE[@]}"
gate_capture_ok "$_CG_OUT/argument-before" run_bounded "${_WC_ORACLE[@]}" before-argument-roots
gate_output prefix "$_CG_OUT/argument-roots.stdout" "$_CG_OUT/argument-before.stdout" \
    --before '== Collected runtime argument operands ==' --policy crlf
gate_output witness "$_CG_OUT/argument-roots.stdout" '== Collected runtime argument operands ==' \
    'Collected runtime argument operands end' --count 1 --policy crlf
wasm_console_diff_gate NestedFinallySubset
wasm_console_diff_gate WeakReferences
if [ "$DN2CPP_WASM_CONSOLE_FULL" = 1 ]; then
    gc_array_settings_asserts "$_CG_OUT" "$_CG_APP" node "$_CG_OUT/WeakReferences.js" || return 1
else
    gc_array_settings_asserts "$_CG_OUT" "$_CG_APP" node "$_CG_OUT/WasmConsole.js" WeakReferences || return 1
fi
DN2CPP_BEFORE_LOCAL_CALL=1 gate_capture_ok "$_CG_OUT/before-local" run_bounded "${_WC_ORACLE[@]}"
gate_capture_ok "$_CG_OUT/local-oracle" run_bounded "${_WC_ORACLE[@]}" local-call
# Earlier stress sections can leave conservative roots even when spilling is broken.
gate_capture_ok "$_CG_OUT/local-wasm" run_bounded "${_WC_NATIVE[@]}" local-call
gate_output compare "$_CG_OUT/local-wasm.stdout" "$_CG_OUT/local-oracle.stdout" --policy crlf
local_witness='local pending call: first=1 second=2 same=False'
gate_output prefix "$_WC_STDOUT" "$_CG_OUT/before-local.stdout" --before "$local_witness" --policy crlf
gate_output byte-witness "$_WC_STDOUT" "$local_witness" --count 1 --policy crlf
gate_output byte-witness "$_CG_OUT/local-wasm.stdout" "$local_witness" --count 1 --policy crlf
pending_barriers=$(awk '
    /\/\/ PendingCallArgumentSubset\.Program::__GateEntry/ { in_method = 1; next }
    in_method && /^\/\/ / { in_method = 0 }
    in_method && /DN2CPP_WEB_GC_LIVENESS\(/ { count++ }
    END { print count + 0 }
' "$_CG_OUT/generated.h" "$_CG_OUT"/generated*.cpp)
if [ "$pending_barriers" -ne 1 ]; then
    echo "FAIL: wasm WeakReferences emitted $pending_barriers pending-reference liveness barriers, expected 1" >&2
    exit 1
fi

wasm_console_diff_gate MonotonicClock
# A threaded reference may grant the permit before its timeout callback runs.
# Check the no-pump requirement on the actual threadless Node/Wasm image only.
gate_capture_ok "$_CG_OUT/monotonic-threadless" run_bounded "${_WC_NATIVE[@]}" threadless-no-pump
printf '%s\n' 'threadless deadline: elapsed=True acquired=False count=1 next=True final=0' > "$_CG_OUT/monotonic-threadless.expected"
gate_output compare "$_CG_OUT/monotonic-threadless.stdout" "$_CG_OUT/monotonic-threadless.expected" --policy crlf

# The section's booleans prove clocks ran; they do not prove they were THESE two.
# A new intrinsic could leave the section green with a PAL entry no longer linked,
# and the undefined-symbol failure would never come back.
#
# _CG_OUT, never a re-derived path: gates/_common.sh's _corelib_gate_core spells out
# that _corelib_gate_out gives the DEFAULT directory, so on this axis a literal path
# reads the NATIVE build's output and the assert passes on the wrong artifact.
for thunk in \
    dn2cpp_pinvoke_SystemNative_GetTimestamp \
    dn2cpp_pinvoke_SystemNative_GetLowResolutionTimestamp; do
    if ! grep -qF "$thunk" "$_CG_OUT"/generated*; then
        echo "FAIL: MonotonicClock no longer emits $thunk" >&2
        echo "      The section still passes, but it stopped reaching this wasm PAL" >&2
        echo "      entry, so a regression in it would be invisible. If the lowering" >&2
        echo "      moved on purpose, move this assert with it." >&2
        exit 1
    fi
done
echo "PAL reach OK: MonotonicClock still lowers both clocks to libSystem.Native"

wasm_console_diff_gate PalSurface System.Net.Primitives Microsoft.Win32.Primitives --direct-pinvoke __Internal

gate_capture_ok "$_CG_OUT/temp-before" run_bounded "${_WC_ORACLE[@]}" before-temp-file
gate_capture_ok "$_CG_OUT/temp-native" run_bounded "${_WC_NATIVE[@]}"
gate_output prefix "$_CG_OUT/temp-native.stdout" "$_CG_OUT/temp-before.stdout" \
    --before '== temporary file PAL ==' --policy crlf
gate_output witness "$_CG_OUT/temp-native.stdout" 'temporary file PAL end' --count any --policy crlf

gate_capture_ok "$_CG_OUT/fs-before" run_bounded "${_WC_ORACLE[@]}" before-filesystem-pal
gate_output prefix "$_CG_OUT/temp-native.stdout" "$_CG_OUT/fs-before.stdout" \
    --before '== filesystem PAL ==' --policy crlf
gate_output witness "$_CG_OUT/temp-native.stdout" '== filesystem PAL ==' \
    'filesystem PAL end' --count 1 --policy crlf

# Inspect the actual CoreLib passed to the transpiler rather than $DN2CPP_OS so
# DN2CPP_CORELIB_CROSS (e.g., Linux CoreLib on macOS) selects the matching assertions.
if LC_ALL=C grep -aqF "SystemNative_SearchPath" "$_CG_CORELIB"; then
    _pal_corelib_flavor=macos
else
    _pal_corelib_flavor=linux
fi

# Wasm-only MEMFS self-check on the same compiled binary: symlinks (including
# non-ASCII target and symlink-alias self-copy), ReadOnly denial, UserProfile,
# pre-1970 timestamps, handle FUTimens across rename/unlink, renamed open
# directory enumeration, NAME_MAX rejection, FileStream.Lock and watched files.
gate_capture_ok "$_CG_OUT/wasm-selfcheck" run_bounded "${_WC_NATIVE[@]}" wasm-selfcheck
if [ "$_pal_corelib_flavor" = macos ]; then
    _ws_lock=PlatformNotSupportedException
else
    _ws_lock=ok
fi
_ws_expected='== wasm filesystem self-check ==
fileLinkTarget=target.txt
fileResolved=target.txt
fileContent=symlink-payload
symlinkSelfCopy=IOException,preserved:True
nonAsciiSymlink=len:3,targetOk:True,resolvedOk:True,content:meow
dirLinkTarget=target-dir
dirResolved=target-dir
dirContent=dir-symlink-payload
targetsSurvive=True
readOnlyWrite=UnauthorizedAccessException
userProfile=nonEmpty:True,rooted:True,exists:True
logicalDrives=/
pre1970=src:True,copied:True
renameHandleTime=movedUpdated:True,replacementUntouched:True
unlinkedHandleTime=True
renamedOpenDir=original.txt
overlongName=IOException
lock='"$_ws_lock"'
cleaned=True
wasm filesystem self-check end
watchedOpen=created:True,existingRead:False,existingAppend:False
watchedTruncate=changed:True,moved:True,replacement:True'
gate_assert_text "$_CG_OUT/wasm-selfcheck.stdout" "$_ws_expected"

# Same reason as the clock assert above: the section's output is identical whether or
# not it still reaches these, so only the emitted call set can say it does. The
# filesystem half is the whole MEMFS closure — a BCL refactor that routed one operation
# through a different PAL entry would leave the section green with the entry unlinked.
for thunk in \
    dn2cpp_pinvoke_SystemNative_Malloc \
    dn2cpp_pinvoke_SystemNative_Free \
    dn2cpp_pinvoke_SystemNative_Write \
    dn2cpp_pinvoke_SystemNative_InterfaceNameToIndex \
    dn2cpp_pinvoke_SystemNative_GetErrNo \
    dn2cpp_pinvoke_SystemNative_SetErrNo \
    dn2cpp_pinvoke_SystemNative_Open \
    dn2cpp_pinvoke_SystemNative_Close \
    dn2cpp_pinvoke_SystemNative_FcntlGetIsNonBlocking \
    dn2cpp_pinvoke_SystemNative_Read \
    dn2cpp_pinvoke_SystemNative_PRead \
    dn2cpp_pinvoke_SystemNative_PWrite \
    dn2cpp_pinvoke_SystemNative_ReadFromNonblocking \
    dn2cpp_pinvoke_SystemNative_WriteToNonblocking \
    dn2cpp_pinvoke_SystemNative_LSeek \
    dn2cpp_pinvoke_SystemNative_FSync \
    dn2cpp_pinvoke_SystemNative_FStat \
    dn2cpp_pinvoke_SystemNative_Stat \
    dn2cpp_pinvoke_SystemNative_LStat \
    dn2cpp_pinvoke_SystemNative_Unlink \
    dn2cpp_pinvoke_SystemNative_Rename \
    dn2cpp_pinvoke_SystemNative_Link \
    dn2cpp_pinvoke_SystemNative_SymLink \
    dn2cpp_pinvoke_SystemNative_ReadLink \
    dn2cpp_pinvoke_SystemNative_CopyFile \
    dn2cpp_pinvoke_SystemNative_OpenDir \
    dn2cpp_pinvoke_SystemNative_ReadDir \
    dn2cpp_pinvoke_SystemNative_CloseDir \
    dn2cpp_pinvoke_SystemNative_MkDir \
    dn2cpp_pinvoke_SystemNative_RmDir \
    dn2cpp_pinvoke_SystemNative_GetAllMountPoints \
    dn2cpp_pinvoke_SystemNative_MkdTemp \
    dn2cpp_pinvoke_SystemNative_ChMod \
    dn2cpp_pinvoke_SystemNative_FChMod \
    dn2cpp_pinvoke_SystemNative_UTimensat \
    dn2cpp_pinvoke_SystemNative_FUTimens \
    dn2cpp_pinvoke_SystemNative_CanGetHiddenFlag \
    dn2cpp_pinvoke_SystemNative_LChflagsCanSetHiddenFlag \
    dn2cpp_pinvoke_SystemNative_LChflags \
    dn2cpp_pinvoke_SystemNative_FChflags \
    dn2cpp_pinvoke_SystemNative_GetEUid \
    dn2cpp_pinvoke_SystemNative_GetEGid \
    dn2cpp_pinvoke_SystemNative_GetGroups \
    dn2cpp_pinvoke_SystemNative_PReadV \
    dn2cpp_pinvoke_SystemNative_PWriteV \
    dn2cpp_pinvoke_SystemNative_ReadV \
    dn2cpp_pinvoke_SystemNative_WriteV \
    dn2cpp_pinvoke_SystemNative_Access \
    dn2cpp_pinvoke_SystemNative_GetPwUidR \
    dn2cpp_pinvoke_SystemNative_FLock \
    dn2cpp_pinvoke_SystemNative_FileSystemSupportsLocking \
    dn2cpp_pinvoke_SystemNative_FTruncate \
    dn2cpp_pinvoke_SystemNative_FAllocate \
    dn2cpp_pinvoke_SystemNative_PosixFAdvise \
    dn2cpp_pinvoke_SystemNative_GetCwd \
    dn2cpp_pinvoke_SystemNative_ConvertErrorPalToPlatform \
    dn2cpp_pinvoke_SystemNative_ConvertErrorPlatformToPal \
    dn2cpp_pinvoke_SystemNative_StrErrorR \
    dn2cpp_pinvoke_SystemNative_MksTemps; do
    # The emitted symbol appends `_` and an eight-digit shape hash. Match it as
    # one word so `_Read` is not satisfied by `_ReadFromNonblocking`.
    if ! grep -qwE "${thunk}_[0-9a-f]{8}" "$_CG_OUT"/generated*; then
        echo "FAIL: PalSurface no longer emits $thunk" >&2
        echo "      The section still passes, but it stopped reaching this wasm PAL" >&2
        echo "      entry, so a regression in it would be invisible. If the lowering" >&2
        echo "      moved on purpose, move this assert with it." >&2
        exit 1
    fi
done
if [ "$_pal_corelib_flavor" = macos ]; then
    _pal_flavor_thunks=(
        dn2cpp_pinvoke_SystemNative_SearchPath
        dn2cpp_pinvoke_clonefile
        dn2cpp_pinvoke_dn2cpp_setattrlist
        dn2cpp_pinvoke_dn2cpp_fsetattrlist
    )
else
    _pal_flavor_thunks=(
        dn2cpp_pinvoke_SystemNative_LockFileRegion
    )
fi
for thunk in "${_pal_flavor_thunks[@]}"; do
    if ! grep -qwE "${thunk}_[0-9a-f]{8}" "$_CG_OUT"/generated*; then
        echo "FAIL: PalSurface no longer emits $thunk" >&2
        echo "      The section still passes, but it stopped reaching this wasm PAL" >&2
        echo "      entry, so a regression in it would be invisible. If the lowering" >&2
        echo "      moved on purpose, move this assert with it." >&2
        exit 1
    fi
done
echo "PAL reach OK: PalSurface still lowers the C heap, the stderr write and the full MEMFS filesystem closure to libSystem.Native"

}

if [ "$DN2CPP_WASM_CONSOLE_FULL" = 1 ]; then
    wasm_console_section_checks
else
    _wasm_console_corelib=$(locate_corelib_cross_posix pinned)
    _CG_CORELIB_IN="$_wasm_console_corelib" \
        _corelib_gate_core WasmConsole artifacts/wasmconsole-wasm System.Linq System.Net.Primitives Microsoft.Win32.Primitives --direct-pinvoke __Internal
    if _corelib_gate_check "$_CG_OUT" "wasm-console-sections|host:$DN2CPP_OS|$_CG_CORELIB$(_gate_ctx_extras)"; then
        gate_cache_hit_msg
    else
        compile_console_wasm "$_CG_OUT" WasmConsole
        wasm_console_section_checks
        gate_cache_commit
    fi
fi
unset -f wasm_console_diff_gate wasm_console_section_checks

wasm_corelib_diff_gate Finalizers --link-xml samples/dotnet/Finalizers/link.xml
gate_expected_partial "FinalizerSuppressQueuedSubset's post-enqueue window never opens here: this build never collects an object first named inside a finalizer body while that frame is live, so nothing is observed queued and no setting on either side changes it — the section runs and folds the window into its booleans, and gates/build-and-run-finalizers.sh asserts that surface for real."

# ── The Web lane's HTTP carve-out ────────────────────────────────
# The one section here that is NOT a diff against real .NET, and it cannot be:
# real .NET has a transport, so the oracle would perform the very request this
# section exists to prove impossible. A browser has no TCP socket layer
# (Emscripten's socket() reaches only a WebSocket proxy), so runtime/CMakeLists.txt
# forces DN2CPP_USE_CURL off on this axis and dn2cpp_http2_stream.cpp's Emscripten
# fallback arm defines the dn2cpp_http2_call_* surface instead — every call failing
# with a sentence naming the cause.
#
# The expectation is frozen inline because that sentence IS the contract: the C++
# arm writes it, DnHttpBackend hands it to HttpRequestException unchanged, and a
# gate that only checked "an exception was thrown" would pass just as happily on
# the benign-stub shape that arm's header forbids. Which is also why this is not
# `grep -q`: the point is that the message survives the whole path intact.
#
# The build succeeding at all is the other half of the assertion — the
# transpiler's HttpClient route names dn2cpp_http2_call_* unconditionally, so a
# regression that removed the fallback arm surfaces here as a wasm-ld failure
# rather than as a diff.
#
# Pinned like build-and-run-http-get.sh: the sample builds the supported TFM
# and another major's CoreLib carries a different System.Net.Http surface.
echo "== Web-lane HTTP carve-out: HttpClient links, then degrades =="
_wh_corelib=$(resolve_pinned_corelib)
_wh_bcl=$(dirname "$_wh_corelib")
_wh_nethttp="$_wh_bcl/System.Net.Http.dll"
[ -f "$_wh_nethttp" ] || { echo "error: System.Net.Http.dll not found: $_wh_nethttp" >&2; exit 1; }
build_proj internal/DnHttp/src/DnHttp/DnHttp.csproj
_wh_dnhttp="internal/DnHttp/src/DnHttp/bin/$CONFIG/$TFM/DnHttp.dll"
[ -f "$_wh_dnhttp" ] || { echo "error: not built: $_wh_dnhttp" >&2; exit 1; }
build_proj samples/dotnet/WasmHttpProbe/WasmHttpProbe.csproj
_wh_app="samples/dotnet/WasmHttpProbe/bin/$CONFIG/$TFM/WasmHttpProbe.dll"
[ -f "$_wh_app" ] || { echo "error: not built: $_wh_app" >&2; exit 1; }

_wh_out=artifacts/wasmhttpprobe-wasm
mkdir -p "$_wh_out"
invoke_cli "$_wh_app" -r "$_wh_corelib" -r "$_wh_nethttp" -r "$_wh_dnhttp" --auto-ref -o "$_wh_out"

# The fallback's own words, verbatim (runtime/core/intrinsics/dn2cpp_http2_stream.cpp,
# Emscripten arm). Kept ASCII there precisely so this comparison is byte-stable on
# every host that can run the gate.
#
# Two probes (samples/dotnet/WasmHttpProbe/Program.cs says why the split matters):
# "default" is a DEFAULT-configured HttpClient — its 100 s timeout arms
# CancellationTokenSource.CancelAfter inside Send, which without a thread-free
# arm aborts the module with the THREAD carve-out ("thread constructor failed:
# Not supported") before the handler runs. The runtime's Emscripten CancelAfter
# arm (dn2cpp_tasks.cpp) now arms the deadline with no thread, so the first
# diagnostic a naive port sees is the HTTP carve-out below — the right cause.
# "infinite" keeps the CancelAfter-skipped-entirely shape covered.
_wh_msg='dn2cpp: the Web export has no TCP socket layer, so System.Net.Http has no transport here. Emscripten'"'"'s socket() reaches only a WebSocket proxy, not a server. Use the engine'"'"'s HTTPRequest node for HTTP on the Web.'
_wh_expected='default: caught HttpRequestException
default: message='"$_wh_msg"'
infinite: caught HttpRequestException
infinite: message='"$_wh_msg"'
still running'

if gate_cache_check "$_wh_out" "wasm-http-carveout|$_wh_corelib|$_wh_nethttp|$_wh_expected$(_gate_ctx_extras)" \
        "$_wh_app" "${_wh_app%.dll}.runtimeconfig.json" "${_wh_app%.dll}.deps.json" "$_wh_dnhttp"; then
    gate_cache_hit_msg
else
    compile_console_wasm "$_wh_out" WasmHttpProbe
    gate_capture_ok "$_wh_out/native" run_bounded node "./$_wh_out/WasmHttpProbe.js"
    gate_assert_text "$_wh_out/native.stdout" "$_wh_expected"
    gate_cache_commit
fi

source gates/_md-readonly-byrefs.sh
(md_readonly_byrefs_gate wasm)
