#!/usr/bin/env bash
# Real Godot script registration, callbacks, static calls, properties and signals under
# reflection trimming. ILDiet retains reflection rows without unused script bodies;
# the same scene also runs with --no-ildiet. Both paths apply the wrapper trim.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_ildiet.sh"
source "$(dirname "$0")/_godot_dotnet.sh"

LEGACY_TRIM="${DN2CPP_GODOT_TRIM_NO_ILDIET:-0}"
run_legacy_trim() {
    if [ "$LEGACY_TRIM" = 0 ]; then
        # A standalone gate owns the lock itself; a suite passes its owner in.
        local owner="${DN2CPP_MACHINE_LOCK_HELD:-}"
        if [ -z "$owner" ] || [ "$(cat "$DN2CPP_SUITE_MACHINE_LOCK_DIR/pid" 2>/dev/null)" != "$owner" ]; then
            owner="$$"
        fi
        DN2CPP_MACHINE_LOCK_HELD="$owner" DN2CPP_GODOT_TRIM_NO_ILDIET=1 bash "$0"
    fi
}

godot_dotnet_transpile() {
    local out="$1"
    echo "-- Generating the sample's nuget.config (local feed + nuget.org)"
    godot_dotnet_nuget_config "$GODOT_DOTNET_SAMPLE_DIR"
    echo "-- Building the sample game assembly (real Godot.NET.Sdk)"
    dotnet build "$GODOT_DOTNET_SAMPLE_DIR/DotnetSample.csproj" -c ExportRelease --nologo -v q
    local app="$GODOT_DOTNET_SAMPLE_DIR/.godot/mono/temp/bin/ExportRelease/DotnetSample.dll"
    [ -f "$app" ] || { echo "error: not built: $app" >&2; return 1; }
    echo "-- Transpiling (--dotnet-module --reflection-trim-level conservative --trim-godot-classes, real GodotSharp + pinned CoreLib)"
    build_proj src/Dn2Cpp.Cli/Dn2Cpp.Cli.csproj
    local corelib; corelib=$(resolve_pinned_corelib)
    rm -rf "$out"
    mkdir -p "$out"   # tee opens its file before the CLI creates the dir
    local diet_args=(--auto-ref)
    if [ "$LEGACY_TRIM" = 1 ]; then diet_args+=(--no-ildiet); fi
    invoke_cli "$app" "${diet_args[@]}" --dotnet-module -r "$corelib" -r "$GODOT_DOTNET_GODOTSHARP" \
        --reflection-trim-level conservative --trim-godot-classes \
        --project-root "$GODOT_DOTNET_SAMPLE_DIR" --godot-class-root Godot.Sprite3D \
        --godot-class-root Godot.LightmapperRD -o "$out" | tee "$out/transpile.log"
    local released registered redirected
    released=$(LC_ALL=C sed -n 's/^dn2cpp: godot-class-trim: \([0-9][0-9]*\) released of .*/\1/p' "$out/transpile.log")
    registered=$(LC_ALL=C sed -n 's/^dn2cpp: godot-class-trim: [0-9][0-9]* released of \([0-9][0-9]*\) registered .*/\1/p' "$out/transpile.log")
    redirected=$(LC_ALL=C sed -n 's/^dn2cpp: godot-class-trim: .* registered engine wrappers, \([0-9][0-9]*\) lambdas redirected$/\1/p' "$out/transpile.log")
    [ -n "$released" ] && [ -n "$registered" ] && [ -n "$redirected" ] \
        || { echo "FAIL: wrapper trim did not report its registry counts" >&2; return 1; }
    [ "$redirected" -gt 0 ] \
        || { echo "FAIL: wrapper trim did not redirect any factory" >&2; return 1; }
    if grep -q 'godot-class-trim warning:' "$out/transpile.log"; then
        echo "FAIL: wrapper trim reported an internal-cast warning" >&2
        return 1
    fi
    if [ "$LEGACY_TRIM" = 1 ]; then
        [ ! -d "$out/ildiet" ] || { echo "FAIL: --no-ildiet created rewritten DLLs" >&2; return 1; }
        # These bounds describe the original registry, not ILDiet's retained set.
        [ "$released" -le 200 ] \
            || { echo "FAIL: wrapper trim released $released wrappers (> 200)" >&2; return 1; }
        [ "$registered" -ge 900 ] \
            || { echo "FAIL: wrapper trim recognized only $registered factories (< 900)" >&2; return 1; }
        [ "$redirected" -ge 700 ] \
            || { echo "FAIL: wrapper trim redirected only $redirected factories (< 700)" >&2; return 1; }
    else
        godot_dotnet_check_ildiet "$app" "$out"
        # ILDiet keeps this concrete factory; the downstream trim must redirect
        # it again while retaining the registry keys checked by the metadata probe.
        dotnet exec "$out/.metadata-probe/bin/MetadataValidation.dll" \
            --check-godot-factory "$(ildiet_generation "$out/ildiet")/GodotSharp.dll" Godot.WeakRef
    fi
    if grep -q '^// Godot.WeakRef::\.ctor$' "$out"/generated*.cpp; then
        echo "FAIL: unused WeakRef factory kept its concrete constructor" >&2
        return 1
    fi
    grep -q '^// Godot.RefCounted::\.ctor$' "$out"/generated*.cpp \
        || { echo "FAIL: ancestor factory constructor disappeared" >&2; return 1; }
    local keep_mode keep_out keep_args
    for keep_mode in reflection descriptor; do
        keep_out="$out-keep-$keep_mode"
        rm -rf "$keep_out"
        mkdir -p "$keep_out"
        keep_args=(--reflection-root Godot.WeakRef)
        if [ "$keep_mode" = descriptor ]; then
            keep_args=(--link-xml "$PWD/gates/fixtures/godot-trim-link.xml")
        fi
        invoke_cli "$app" "${diet_args[@]}" --dotnet-module -r "$corelib" -r "$GODOT_DOTNET_GODOTSHARP" \
            --reflection-trim-level conservative --trim-godot-classes --project-root "$GODOT_DOTNET_SAMPLE_DIR" \
            --godot-class-root Godot.Sprite3D --godot-class-root Godot.LightmapperRD \
            "${keep_args[@]}" -o "$keep_out" >"$keep_out/transpile.log"
        grep -q '^// Godot.WeakRef::\.ctor$' "$keep_out"/generated*.cpp \
            || { echo "FAIL: $keep_mode root lost the concrete WeakRef factory" >&2; return 1; }
        echo "godot-factory-keep=$keep_mode no-ildiet=$LEGACY_TRIM"
    done
}

OUT=gates/out-godot-dotnet-trim
if [ "$LEGACY_TRIM" = 1 ]; then OUT="$OUT-no-ildiet"; fi
ROOT="$GODOT_DOTNET_ROOT"
PINNED_COMMIT=ed1daf0bf001b61586d9930840f2f1394092c079
ABI_EXPECTED=gates/expected/godot-dotnet-abi.sha256

if ! godot_dotnet_root_ok || [ ! -x "$GODOT_DOTNET_EDITOR" ] || [ ! -x "$GODOT_DOTNET_TEMPLATE" ] \
    || [ ! -f "$ROOT/pin.txt" ]; then
    gate_skip "godot-dotnet artifacts absent/incomplete at $ROOT — run gates/setup-godot-dotnet.sh (or set DN2CPP_GODOT_DOTNET_ROOT)"
fi

echo "== 1/6 Pin + interop-ABI tripwire =="
godot_dotnet_pin_abi_check "$PINNED_COMMIT" "$ABI_EXPECTED"

echo "== 2/6 Building the mono-module shared library =="
godot_dotnet_transpile "$OUT"
# Everything past this point — the native link, import, export-pack, the engine
# run and its marker asserts — is a pure function of the transpile surface in
# $OUT, this script (which carries the trimmed transpile half), the shared link
# helper, the sample project, the app/GodotSharp assemblies and the pinned
# engine binaries (pin + editor/template identity live in the context string).
# The pin/ABI tripwire above stays always-on, so a drifted clone still fails on
# a hit. The link is deliberately below the check: a hit exits here and never
# names $DYLIB, so building it first is pure waste.
if gate_cache_check "$OUT" \
    "godot-dotnet-trim|no-ildiet=$LEGACY_TRIM|trim-reflection|trim-godot-classes|shared-generics=1|godot-class-root=Godot.Sprite3D,Godot.LightmapperRD|project-root=$GODOT_DOTNET_SAMPLE_DIR|pin=$(file_text "$ROOT/pin.txt")|editor=$(file_sig_deref "$GODOT_DOTNET_EDITOR")|template=$(file_sig_deref "$GODOT_DOTNET_TEMPLATE")" \
    "$GODOT_DOTNET_SAMPLE_DIR/.godot/mono/temp/bin/ExportRelease/DotnetSample.dll" \
    "$GODOT_DOTNET_GODOTSHARP" \
    gates/fixtures/godot-trim-link.xml \
    "$GODOT_DOTNET_SAMPLE_DIR"; then
    { gate_cache_hit_msg; run_legacy_trim; exit 0; }
fi
godot_dotnet_link_lib "$OUT"
DYLIB="$OUT/$(lib_name DotnetSample)"

echo "== 3/6 Importing the sample project (mono editor, headless) =="
RUN="$OUT/run"
rm -rf "$RUN"
mkdir -p "$RUN"
# The first import may abort in editor doc-gen teardown (Godot headless bug,
# harmless — the import data is already written), so tolerate a non-zero exit.
run_with_watchdog 300 "$GODOT_DOTNET_EDITOR" --headless \
    --path "$GODOT_DOTNET_SAMPLE_DIR" --import >"$RUN/import.log" 2>&1 || true

echo "== 4/6 Exporting the scripted-scene pack (--export-pack) =="
# Named after the run dir's engine binary: a release export template rejects
# every path/scene CLI override, so the only way it finds a project is the
# exported-game convention <exe_basename>.pck next to the executable; the
# packed default run/main_scene is the scripted main.tscn.
PCK="$PWD/$RUN/godot.pck"
if ! godot_export_step 300 "$RUN/export.log" "$PCK" \
    "$GODOT_DOTNET_EDITOR" --headless \
    --path "$GODOT_DOTNET_SAMPLE_DIR" --export-pack sample-pack "$PCK"; then
    echo "FAIL: --export-pack sample-pack failed (see below)" >&2
    cat "$RUN/export.log" >&2
    exit 1
fi
[ -f "$PCK" ] || { echo "FAIL: export produced no $PCK" >&2; cat "$RUN/export.log" >&2; exit 1; }

echo "== 5/6 Assembling the loose run dir =="
# try_load_native_aot_library opens <exe_dir>/data_<AssemblyName>_<platform>_<arch>/
# <AssemblyName>.<dylib|dll|so> (no lib prefix — the NativeAOT publish naming,
# not ours). Both halves are per-platform and neither is $DN2CPP_OS: the engine
# maps Linux to "linuxbsd" (see GODOT_DOTNET_PLATFORM in _godot_dotnet.sh).
ARCH="$(godot_dotnet_host_arch)"
cp -L "$GODOT_DOTNET_TEMPLATE" "$RUN/godot$EXE_EXT"
chmod +x "$RUN/godot$EXE_EXT"
mkdir -p "$RUN/data_DotnetSample_${GODOT_DOTNET_PLATFORM}_$ARCH"
cp -f "$DYLIB" "$RUN/data_DotnetSample_${GODOT_DOTNET_PLATFORM}_$ARCH/DotnetSample.$LIB_EXT"

echo "== 6/6 Running the scripted scene in the real engine =="
# The scripted quit: Player's awaited ToSignal continuation flags the sibling
# ParityNode (a cross-script static), which calls GetTree().Quit() only once
# its own input/physics markers are out too (~0.05s in), so a green run ends
# deterministically and no marker races the quit; the _ExitTree /
# NOTIFY_EXIT_TREE markers then fire on the quit-driven scene teardown.
# --quit-after is only the backstop for a run whose managed side broke before
# reaching the quit (headless frames tick at the low-processor-usage pace, so
# 900 frames ≈ several seconds — far past the 0.05s timer, far short of the
# watchdog).
LOG="$RUN/sample.log"
rc=0
run_with_watchdog 120 env DN2CPP_DM_TRACE=1 "$PWD/$RUN/godot$EXE_EXT" --headless \
    --quit-after 900 >"$LOG" 2>&1 || rc=$?
cat "$LOG"
if [ "$rc" -ne 0 ]; then
    echo "FAIL: engine exited with $rc (137 = watchdog kill — a hung run)" >&2
    exit 1
fi
# Positive markers: every init stage reached, the engine's main loop drove the
# wrapped FrameCallback, and the script instances went through the full
# surface: construction/_Ready/_Process (with the node's real name proving the
# native tie), exported properties (the scene's baked Speed override arrived
# through the instance Set bridge, the untouched ones kept their C# defaults,
# and the sibling Probe read them back through the engine's Variant Get path),
# and signals (a C# [Signal] emitted through the engine back into a C#
# handler, a delegate-backed Callable connection found by managed hash/
# equality and invoked through its trampoline, and an awaited ToSignal
# continuation resumed by the signal callback).
for marker in \
    "dn2cpp-dm: interop received" \
    "dn2cpp-dm: managed callbacks written" \
    "dn2cpp-dm: init ok" \
    "dn2cpp-dm: frame" \
    "DN2CPP_DM_READY name=Player" \
    "DN2CPP_DM_EXPORT speed=100 label=default-label factor=1.5 spawn=(3, 4)" \
    "DN2CPP_DM_GET speed=100 label=default-label" \
    "DN2CPP_DM_TRIMFALLBACK class=Sprite2D isNode2D=True name=TrimProbe posOk=True managed=Node2D" \
    "DN2CPP_DM_AUTOLOAD" \
    "DN2CPP_DM_SCENE_RESOURCE value=73" \
    "DN2CPP_DM_CONNECTED True" \
    "DN2CPP_DM_SIGNAL amount=7" \
    "DN2CPP_DM_TIMEOUT" \
    "DN2CPP_DM_TOSIGNAL" \
    "DN2CPP_DM_ASYNC resumeOnMain=True workerDiffers=True delayOnMain=True delayElapsedOk=True" \
    "DN2CPP_DM_SYNCCTX mainHasCtx=True workerCtxNull=True postedOnMain=True" \
    "DN2CPP_DM_STATIC own=alpha:23 base=47 repeat=beta:91" \
    "DN2CPP_DM_PROCESS"; do
    grep -qF "$marker" "$LOG" \
        || { echo "FAIL: missing marker: $marker" >&2; exit 1; }
done
# Parity markers (ParityNode): the full engine-virtual set incl. the exact raw
# notification constants, headless input injection (a C#-built InputEventKey
# whose properties round-trip through ptrcalls before the push — EVKEY),
# both input virtuals receiving the borrowed engine event as a typed wrapper
# with the injected keycode intact, the reverse-direction engine-call battery
# (ENGINE), and the teardown-driven exit pair (EXIT_TREE fires after Quit()).
for marker in \
    "DN2CPP_DM_ENTER_TREE" \
    "DN2CPP_DM_NOTIFY_ENTER_TREE what=10" \
    "DN2CPP_DM_NOTIFY_READY what=13" \
    "DN2CPP_DM_ENGINE inTree=True class=Node2D pos=(30.5, 40.5) desc=True parent=Main path=True hasSelf=True selfAncestor=False" \
    "DN2CPP_DM_PARITY_PROCESS deltaOk=True" \
    "DN2CPP_DM_PHYSICS deltaOk=True" \
    "DN2CPP_DM_EVKEY roundtrip=True" \
    "DN2CPP_DM_INPUT pressed=True keycodeOk=True" \
    "DN2CPP_DM_UNHANDLED pressed=True keycodeOk=True" \
    "DN2CPP_DM_PARITY_DONE" \
    "DN2CPP_DM_NOTIFY_EXIT_TREE what=11" \
    "DN2CPP_DM_EXIT_TREE"; do
    grep -qF "$marker" "$LOG" \
        || { echo "FAIL: missing marker: $marker" >&2; exit 1; }
done
# RefCounted lifetime markers (LifetimeProbe + MyResource): the strong/weak
# GCHandle swap kept a C#-created script Resource (and its managed-only Tag)
# alive and identical while engine storage referenced it (SWAP), the wrapper
# died and freed the native object once the engine dropped its last reference
# (SWAP_RELEASED / RELEASED), an engine-created RefCounted round-tripped the
# instance-binding path with wrapper identity and finalizer-driven unref
# (BINDING), explicit Dispose()/Free() deleted the native side exactly once
# with double disposal a no-op (DISPOSE), and 1000 create/store/drop cycles —
# two handle swaps each — finalized with no refcount drift (STRESS; drift in
# the other direction would show as "ObjectDB instances leaked" below).
#
# SWAP_RELEASED and STRESS are pin-tolerant booleans self-checked against a
# per-id ledger, not raw counts — a conservative collector does not promise to
# collect any GIVEN object. Full reasoning in the sibling comment in
# gates/build-and-run-godot-dotnet-sample.sh.
for marker in \
    "DN2CPP_DM_RC_SWAP first=True tag=5678 valid=True" \
    "DN2CPP_DM_RC_SWAP_RELEASED enough=True ledgerOk=True" \
    "DN2CPP_DM_RC_RELEASED heldAlive=True finalized=True nativeFreed=True" \
    "DN2CPP_DM_RC_BINDING alive=True identity=True freed=True" \
    "DN2CPP_DM_RC_DISPOSE resFreed=True resPtrCleared=True nodeFreed=True nodePtrCleared=True" \
    "DN2CPP_DM_RC_STRESS created=True enough=True ledgerOk=True" \
    "DN2CPP_DM_RC_DONE"; do
    grep -qF "$marker" "$LOG" \
        || { echo "FAIL: missing marker: $marker" >&2; exit 1; }
done
# Boundary degrade (res://FaultProbe.cs), asserted here for the same
# reason every other marker is: the trims must not change it. A keep-set that
# stripped the exception's own metadata, or the ExceptionUtils pair the sink
# calls, would show up as a missing report rather than as a console PNSE.
# Full reasoning for each of these greps — and why the ^ERROR: anchor is the
# load-bearing part — is in the sibling block in
# gates/build-and-run-godot-dotnet-sample.sh.
grep -qF "DN2CPP_DM_FAULTPOSTED" "$LOG" \
    || { echo "FAIL: FaultProbe never posted its SynchronizationContext fault" >&2; exit 1; }
grep -qF "DN2CPP_DM_FAULTCALL" "$LOG" \
    || { echo "FAIL: FaultProbe._Process never ran (script class not registered?)" >&2; exit 1; }
grep -q "^ERROR: dn2cpp: unhandled managed exception in the engine frame callback (SynchronizationContext drain)$" "$LOG" \
    || { echo "FAIL: the frame-callback boundary did not report through the engine error log" >&2; exit 1; }
grep -q "^ERROR: System.InvalidOperationException: DN2CPP_DM_FAULT_INJECTED raised from a SynchronizationContext callback" "$LOG" \
    || { echo "FAIL: the frame-callback report carried no exception type/message" >&2; exit 1; }
grep -q "^ERROR: System.InvalidOperationException: DN2CPP_DM_FAULT_INJECTED raised from an engine-invoked _Process" "$LOG" \
    || { echo "FAIL: the script-call boundary did not report the _Process fault" >&2; exit 1; }
grep -qF "DN2CPP_DM_FAULTPROBE posted=True method=True" "$LOG" \
    || { echo "FAIL: FaultProbe did not survive both faults (engine died, or a fault never fired)" >&2; exit 1; }
# Exactly-once markers: a double construction (the ctor-invoke risk: a
# reflective ctor invoke allocating a NEW instance instead of running
# in-place), a broken _Process latch, a double-dispatched signal handler or a
# double-resumed awaiter shows up as a count != 1.
for once in "DN2CPP_DM_CTOR" "DN2CPP_DM_READY" "DN2CPP_DM_PROCESS" \
    "DN2CPP_DM_STATIC " \
    "DN2CPP_DM_AUTOLOAD" "DN2CPP_DM_SCENE_RESOURCE" \
    "DN2CPP_DM_EXPORT" "DN2CPP_DM_GET" "DN2CPP_DM_TRIMFALLBACK" "DN2CPP_DM_CONNECTED" \
    "DN2CPP_DM_SIGNAL" "DN2CPP_DM_TIMEOUT" "DN2CPP_DM_TOSIGNAL" \
    "DN2CPP_DM_ASYNC" "DN2CPP_DM_SYNCCTX" \
    "DN2CPP_DM_RC_SWAP first=" "DN2CPP_DM_RC_SWAP_RELEASED" \
    "DN2CPP_DM_RC_RELEASED" "DN2CPP_DM_RC_BINDING" "DN2CPP_DM_RC_DISPOSE" \
    "DN2CPP_DM_RC_STRESS" "DN2CPP_DM_RC_DONE" \
    "DN2CPP_DM_ENTER_TREE" "DN2CPP_DM_NOTIFY_ENTER_TREE" \
    "DN2CPP_DM_NOTIFY_READY" "DN2CPP_DM_ENGINE" \
    "DN2CPP_DM_PARITY_PROCESS" "DN2CPP_DM_PHYSICS" "DN2CPP_DM_EVKEY" \
    "DN2CPP_DM_INPUT" "DN2CPP_DM_UNHANDLED" "DN2CPP_DM_PARITY_DONE" \
    "DN2CPP_DM_NOTIFY_EXIT_TREE" "DN2CPP_DM_EXIT_TREE" \
    "DN2CPP_DM_FAULTPOSTED" "DN2CPP_DM_FAULTCALL" "DN2CPP_DM_FAULTPROBE"; do
    n="$(grep -c "$once" "$LOG" || true)"
    if [ "$n" -ne 1 ]; then
        echo "FAIL: marker $once appeared $n times (expected exactly 1)" >&2
        exit 1
    fi
done
# Negative markers: the mono module must not have fallen over (it only logs and
# keeps running, so these never affect the exit code). The FaultProbe reports
# this gate asserts above are subtracted first — a scoped subtraction, argued in
# the sibling comment in gates/build-and-run-godot-dotnet-sample.sh.
FILTERED="$RUN/trim.no-expected-faults.log"
grep -v -e "DN2CPP_DM_FAULT_INJECTED" -e "unhandled managed exception in" "$LOG" >"$FILTERED" || true
for bad in \
    "GodotPlugins initialization failed" \
    "Failed to load hostfxr" \
    "ERROR" \
    "SCRIPT ERROR" \
    "ObjectDB instances leaked"; do
    if grep -q "$bad" "$FILTERED"; then
        echo "FAIL: log contains \"$bad\"" >&2
        exit 1
    fi
done
if [ "$LEGACY_TRIM" = 0 ] && grep -q 'DN2CPP_DM_UNUSED_SCRIPT_CCTOR' "$LOG"; then
    echo "FAIL: unused script initializer survived ILDiet" >&2
    exit 1
fi
gate_cache_commit
run_legacy_trim
echo "OK"
