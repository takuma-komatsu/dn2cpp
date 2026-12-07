#!/usr/bin/env bash
# Godot editor-export E2E gate, Web lane: the *forked editor* exports a C# game
# with `dotnet/export_backend = dn2cpp` to WebAssembly, and the exported game
# runs in a real browser and restores System.IO saves from IndexedDB across reloads.
#
# Godot 4 does not support C# on the Web at all -- a mono-enabled editor refuses
# every Web export outright. This gate is the proof that dn2cpp closes that hole,
# and it is an end-to-end one: one `--export-release`, then a browser.
#
# The mechanism, and what each assertion below is really pinning:
#
#   * The drop-in is an Emscripten SIDE MODULE staged as `<Assembly>.so`. The C#
#     export plugin hands it to the platform exporter with AddSharedObject(), the
#     Web exporter copies it FLAT next to index.html (it takes .get_file(), so the
#     target sub-directory every other platform uses is ignored here) and lists it
#     in the generated HTML's config as a `gdextensionLibs` entry.
#   * That list becomes Emscripten's Module.dynamicLibraries, which the loader
#     preloads before main() runs.
#   * GDMono finds no hostfxr and no coreclr, falls through to
#     try_load_native_aot_library(), and asks OS_Web::open_dynamic_library() for
#     `<api_assemblies_dir>/<Assembly>.so`. That function STRIPS THE DIRECTORY and
#     dlopen()s the bare file name -- which is already in the loaded-library
#     registry. The load never touches a file system, which is why the assemblies
#     directory the other platforms need does not exist here and does not have to.
#
# So the staged file name is the entire contract, and section 6 asserts it three
# ways: the file is beside index.html, the HTML names it, and it exports the
# entry symbol.
#
# Section 6 is also the differential gate for `dn2cpp --check-wasm-imports`, the
# shipped no-node port of gates/_wasm_symbols.js `unsatisfied`: the self-hosted
# binary and the node oracle are diffed on this page's own artifacts, including
# a control pairing whose unsatisfied set is non-empty by construction.
#
# The keep_symbols export also carries the preset's initial-memory override:
# its main module must match the template except for the memory minimum, and
# the next export, with the override off, must match it byte for byte. Section
# 6 pins `dn2cpp --set-wasm-initial-memory` on copies of the template's main
# module. The browser runs without the override, so startup keeps fitting in
# the template's own initial memory, which cannot grow while modules preload.
#
# A Web ExportRelease publish must hand ILDiet IL-only assemblies even when the
# project requests ReadyToRun; the staged project requests it to prove that.
#
# Requires the artifacts of gates/setup-godot-fork.sh AND gates/setup-godot-fork-web.sh
# (the Web template: upstream ships no C#-capable one), plus emcc, node, a python
# new enough for emcc to launch, and a headless Chrome. Skips (exit 77) when any
# is absent.
#
# Registered in run-all-gates.sh's SERIAL Godot phase, in the chain that writes
# $FORK_GODOTSHARP/Dn2Cpp: it launches the engine, and every launch runs
# under a watchdog because a broken Godot run hangs rather than fails.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_godot_fork.sh"

OUT=gates/out-godot-editor-export-web
SAMPLE=samples/godot-dotnet/EditorExportSample
PROJECT_NAME=EditorExportSample

# V8's hard per-function ceiling, a compiled-in constant (Chrome enforces it too).
V8_MAX_FUNCTION_SIZE=7654321

godot_fork_preflight
if [ ! -f "$FORK_ROOT/web_template.zip" ] || [ ! -f "$FORK_ROOT/web_template_debug.zip" ]; then
    gate_skip "no Release/Debug Web template pair under $FORK_ROOT — run gates/setup-godot-fork-web.sh"
fi
# Bundled SDK: the subject is the export shape its frozen cache is baked to.
dn2cpp_emsdk_resolve
for tool in emcc em++ emcmake node; do
    command -v "$tool" >/dev/null 2>&1 || gate_skip "$tool not on PATH (needed to build and run a Web export)"
done
# Python is two questions, and the loop above answers neither. The first is which
# interpreter EMCC starts, since every Emscripten front-end is a launcher over one
# and the export refuses a stale one — $EMSDK_PYTHON stands in for the export's,
# because the SDK dn2cpp_emsdk_resolve just chose is the one stage_editor_toolchain
# installs below and the export section asserts was compiled through.
godot_fork_emcc_python_check "$PATH" "${EMSDK_PYTHON:-}"
# The second is the interpreter THIS SCRIPT runs, for the wasm export reader and
# the http.server below — a different interpreter, and no floor. resolve_python
# probes by RUNNING one, the only thing that tells a real interpreter from the
# app-execution-alias stub a stock Windows install answers `python3` with.
gate_python -c 'pass' >/dev/null || gate_skip "no working Python 3 interpreter (needed to read wasm exports and serve the export)"

# Read a wasm module's export names. A release side module has no name section,
# so grepping the file for a symbol would also match an import; parse the export
# section instead.
wasm_exports() {
    gate_python - "$1" <<'PY'
import sys

def leb(b, i):
    r = s = 0
    while True:
        x = b[i]; i += 1
        r |= (x & 0x7f) << s
        if not (x & 0x80):
            return r, i
        s += 7

b = open(sys.argv[1], "rb").read()
if b[:4] != b"\0asm":
    sys.exit("not a wasm module: " + sys.argv[1])
i = 8
while i < len(b):
    sid = b[i]; i += 1
    size, i = leb(b, i)
    end = i + size
    if sid == 7:  # export section
        n, j = leb(b, i)
        for _ in range(n):
            nl, j = leb(b, j)
            print(b[j:j + nl].decode("utf8", "replace"))
            j += nl
            j += 1                      # kind
            _, j = leb(b, j)            # index
    i = end
PY
}

# Set one of the C# export plugin's Web-only dn2cpp options without depending on
# its position among the other plugin options. The staged preset starts without
# these keys so the first export also proves the declared defaults.
set_web_dn2cpp_option() {
    local key="dotnet/dn2cpp/$1" value="$2" tmp
    tmp="$(mktemp)"
    awk -v key="$key" -v value="$value" '
        /^\[preset\./ { inweb = ($0 ~ /^\[preset\.3[.\]]/) }
        inweb && index($0, key "=") == 1 {
            print key "=" value
            found = 1
            next
        }
        inweb && /^dotnet\/export_backend=/ {
            print
            if (!found) {
                print key "=" value
                found = 1
            }
            next
        }
        { print }
        END { if (!found) exit 1 }
    ' "$PROJ/export_presets.cfg" > "$tmp" || {
        rm -f "$tmp"
        echo "FAIL: could not set $key in the Web preset" >&2
        exit 1
    }
    mv "$tmp" "$PROJ/export_presets.cfg"
}

echo "== 1/9 Fork pin + interop-ABI tripwire =="
# This lane is the first to change engine C++ at all, so the ABI surfaces the
# mono-module handshake hard-codes assumptions about matter MORE here, not less:
# they must still be byte-identical to the pinned base, or the fork has stopped
# being a drop-in host and every other claim in this gate is void.
godot_fork_pin_abi_check

# The template is the second engine in this gate, and the only one nothing else
# checks: the preset points `custom_template/release` at it and Godot validates
# that path with FileAccess::exists alone (platform/web/export/export_plugin.cpp),
# so a zip baked before a re-pin exports, runs and matches every expectation in
# this file while shipping the older engine, which a re-pin has already produced
# once. Live, before gate_cache_check, for the reason the
# preflight is: `tmpl=` in the key fingerprints the stale zip itself, so a warm
# key replays a green *because* nothing changed.
godot_fork_template_check "$FORK_ROOT/web_template.zip" "Web export template" \
    "FORCE=1 gates/setup-godot-fork-web.sh"
godot_fork_template_check "$FORK_ROOT/web_template_debug.zip" "Debug Web export template" \
    "FORCE=1 gates/setup-godot-fork-web.sh"

# gate_cache_check is (OUT, CONTEXT, MATERIAL...). The OUT argument was missing
# here, which shifted every other one: the context string landed in OUT (so the
# `cd "$OUT"` that hashes the transpile output surface silently failed into its
# `|| true`), and $SELFHOST_BIN landed in CONTEXT, where only its PATH is read and
# never its content. The transpiler could be rebuilt from end to end and this
# gate's key would not move -- which is precisely the stale-binary false green
# that the maxfunc assert in section 6 exists to catch, wired into the cache.
#
# The shared terms (pins, editor, the load-bearing GodotTools content hash) are
# godot_fork_ctx -- see gates/_godot_fork.sh for why `tools=` must be a CONTENT
# hash and nothing else in this key covers the exporter (this gate's
# --trim-reflection rebuild produced a DLL of byte-identical SIZE, 200192 -- a
# size test would have looked right through it).
# OUT holds the export, never a transpile output surface, so its surface term in
# the key is the `no-generated` marker — but only once OUT EXISTS. Create it here
# rather than at the staging step below: an absent OUT is unreadable, not empty,
# and gate_cache_check answers that with a warning and no key, which
# would leave this gate uncached on every fresh clone.
#
# `emsdk=` is the STAGED bundle's SDK stamp (version, upstream archive sha256,
# staging recipe). The drop-in is compiled through that SDK and `emcc=` names the
# one that baked the TEMPLATE, so nothing else here moves when a re-packaged
# bundle brings a different SDK to the half of the link this gate builds.
#
# The checker differential in section 6 diffs two tools, so BOTH are material:
# gates/_wasm_symbols.js (the oracle), and WasmSymbols.cs plus the CLI arg
# parsing in Program.cs directly — the C# side reaches the run through
# $SELFHOST_BIN, but a source edit must move the key even before the re-bake
# refreshes that binary.
mkdir -p "$OUT"
if gate_cache_check "$OUT" \
    "godot-editor-export-web|project-readytorun=true|trim-reflection=default-on|trim-godot-classes=default-on|shared-generics=default-on|wasm-optimization=2,1,2|$(godot_fork_ctx)|tmpl=$(file_sig "$FORK_ROOT/web_template.zip")|tmpl_debug=$(file_sig "$FORK_ROOT/web_template_debug.zip")|emcc=$(file_text "$FORK_ROOT/web_emcc.txt")|emcc_debug=$(file_text "$FORK_ROOT/web_emcc_debug.txt")|emsdk=$(file_text "$FORK_GODOTSHARP/Dn2Cpp/emsdk/.emsdk-stamp")" \
    "$SELFHOST_BIN" \
    dist/package-toolchain.sh \
    "$SAMPLE" \
    gates/_wasm_symbols.js \
    src/Dn2Cpp.Transpiler/WasmSymbols.cs \
    src/Dn2Cpp.Cli/Program.cs \
    "$ABI_EXPECTED"; then
    { gate_cache_hit_msg; exit 0; }
fi

echo "== 2/9 Installing the working tree's toolchain into the fork editor =="
# Packaging runs every run (keeps a dn2cpp-side regression visible here); the
# install is content-idempotent and atomic — see stage_editor_toolchain in
# gates/_common.sh.
stage_editor_toolchain "$FORK_GODOTSHARP" "$SELFHOST_BIN" "$OUT/package.log"

echo "== 3/9 Staging the sample project =="
# Staged fresh every run. The exporter deliberately persists its CMake build dir
# under .godot/mono/dn2cpp/build to compile the runtime once, and CMake never
# resets an already-cached variable to its default — so a build dir a PRIOR
# exporter configured with -DDN2CPP_USE_GC=OFF would keep the GC off no matter
# what the current exporter passes (or stops passing). Reusing that stale dir is
# exactly how this gate could report GC-on green while shipping a GC-off drop-in;
# a clean stage is what makes "the exporter builds GC on" an honest assertion.
PROJ="$OUT/project"
rm -rf "$PROJ"
mkdir -p "$PROJ"
cp -R "$SAMPLE/." "$PROJ/"

# The export must override this ReadyToRun request (see the header).
cat > "$PROJ/Directory.Build.targets" <<'EOF'
<Project>
  <PropertyGroup Condition="'$(Configuration)' == 'ExportRelease'">
    <PublishReadyToRun>true</PublishReadyToRun>
  </PropertyGroup>
</Project>
EOF

# A harmless project link flag makes the symbol arm prove composition as well as
# toggling: keep_symbols must append -g2, then remove only -g2 when switched off.
project_tmp="$(mktemp)"
awk '
    { print }
    /^project\/assembly_name=/ {
        print "dn2cpp/extra_link_flags=PackedStringArray(\"-sASSERTIONS=0\")"
    }
' "$PROJ/project.godot" > "$project_tmp"
mv "$project_tmp" "$PROJ/project.godot"

cat > "$PROJ/nuget.config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<!-- GENERATED by gates/build-and-run-godot-editor-export-web.sh — do not commit.
     The feed path is native (godot_fork_native_path): the restore runs under the
     editor, and NuGet on Windows cannot read an MSYS /c/... feed. -->
<configuration>
  <packageSources>
    <clear />
    <add key="dn2cpp-godot-fork-local" value="$(godot_fork_native_path "$FORK_ROOT/nuget")" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF

# Only the Web preset's template path is machine-specific. The desktop/iOS/Android
# presets in the same file keep their empty custom_template, which is fine: we
# never export them here.
#
# The path written is native (godot_fork_native_path): the editor resolves it with
# FileAccess, and an MSYS /c/... custom_template/release reaches Godot as a missing
# file — reported as "Custom release template not found", not as a path-format bug.
#
# The scope test names the preset it wants rather than the ones it does not: an
# "everything below preset.3 until preset.0-2" rule silently extends over any
# preset ADDED after the Web one (the Windows desktop preset is preset.4), and
# would then write a Web template zip into a desktop preset's custom_template.
WEB_TEMPLATE_NATIVE="$(godot_fork_native_path "$FORK_ROOT/web_template.zip")"
WEB_TEMPLATE_DEBUG_NATIVE="$(godot_fork_native_path "$FORK_ROOT/web_template_debug.zip")"
presets_tmp="$(mktemp)"
awk -v tmpl="$WEB_TEMPLATE_NATIVE" -v debug_tmpl="$WEB_TEMPLATE_DEBUG_NATIVE" '
    /^\[preset\./ { inweb = ($0 ~ /^\[preset\.3[.\]]/) }
    inweb && /^custom_template\/release=""/ { print "custom_template/release=\"" tmpl "\""; next }
    inweb && /^custom_template\/debug=""/ { print "custom_template/debug=\"" debug_tmpl "\""; next }
    { print }
' "$PROJ/export_presets.cfg" > "$presets_tmp"
mv "$presets_tmp" "$PROJ/export_presets.cfg"
grep -qF "$WEB_TEMPLATE_NATIVE" "$PROJ/export_presets.cfg" \
    || { echo "FAIL: could not patch custom_template/release into the Web preset" >&2; exit 1; }
grep -qF "$WEB_TEMPLATE_DEBUG_NATIVE" "$PROJ/export_presets.cfg" \
    || { echo "FAIL: could not patch custom_template/debug into the Web preset" >&2; exit 1; }

echo "== 4/9 Importing the project (fork editor, headless) =="
run_with_watchdog 600 "$FORK_EDITOR" --headless \
    --path "$PWD/$PROJ" --import >"$OUT/import.log" 2>&1 || true

echo "== 5/9 Exporting with dotnet/export_backend = dn2cpp =="
WEBDIR="$PWD/$OUT/web"
rm -rf "$WEBDIR"
mkdir -p "$WEBDIR"
if ! godot_export_step 2400 "$OUT/export.log" "$WEBDIR/index.html" \
    "$FORK_EDITOR" --headless \
    --path "$PWD/$PROJ" --export-release dn2cpp-web "$WEBDIR/index.html"; then
    echo "FAIL: --export-release failed (see below)" >&2
    cat "$OUT/export.log" >&2
    exit 1
fi
# An export plugin's Error fails the export, so godot_export_step above already
# asserted the exit code. This grep pins the MESSAGE: which plugin objected, and
# in a run whose exit code the teardown race made unreadable.
if grep -q "ERROR: Export .NET Project" "$OUT/export.log"; then
    echo "FAIL: the C# export plugin reported an error (see below)" >&2
    cat "$OUT/export.log" >&2
    exit 1
fi
for marker in "dn2cpp: transpiling" "dn2cpp: compiling the drop-in library" "dn2cpp: staged"; do
    grep -qF "$marker" "$OUT/export.log" \
        || { echo "FAIL: export log lacks the dn2cpp marker: $marker" >&2; cat "$OUT/export.log" >&2; exit 1; }
done
# The slot imported the bundle's web prebuilt runtime. What identifies this axis
# is the emsdk both sides compile through, and both now reach for the SAME one --
# the bundle's own emsdk/ -- so the key records its toolchain file relative to the
# bundle root and matching no longer rests on two repositories resolving one host
# path alike. A drift is still fail-safe and therefore silent: the slot builds the
# runtime from source, correct and ~3 s slower, and nothing else here can tell.
# The line lands in the exporter's own log, which tees the configure's stdout; the
# engine's export.log never sees it.
EXPORTER_LOG="$(first_line "$(ls -t "$PROJ"/.godot/mono/temp/bin/dn2cpp/logs/export-*.log 2>/dev/null)")"
[ -n "$EXPORTER_LOG" ] || { echo "FAIL: the exporter wrote no log under .godot/mono/temp/bin/dn2cpp/logs" >&2; exit 1; }
grep -qF "using the prebuilt runtime" "$EXPORTER_LOG" || {
    echo "FAIL: the Web slot did not import the bundle's prebuilt runtime ($EXPORTER_LOG)" >&2
    grep -i "prebuilt" "$EXPORTER_LOG" >&2 || echo "  (the configure said nothing about a prebuilt at all)" >&2
    exit 1; }
# Command records start with `$` and join argv with spaces. These two option
# tokens contain no whitespace, so require them as adjacent fields on the same
# --dotnet-module record; an unrelated transcript mention cannot satisfy this.
awk '
    $1 == "$" {
        transpile = direct_all = 0
        for (i = 2; i <= NF; i++) {
            if ($i == "--dotnet-module") transpile = 1
            if (i < NF && $i == "--direct-pinvoke" && $(i + 1) == "*") direct_all = 1
        }
        if (transpile && direct_all) found = 1
    }
    END { exit found ? 0 : 1 }
' "$EXPORTER_LOG" || {
    echo "FAIL: the Web transpiler invocation lacks the literal '--direct-pinvoke *' argv pair" >&2
    grep -F -- '--dotnet-module' "$EXPORTER_LOG" >&2 || true
    exit 1; }
# And it compiled through the SDK inside that bundle, not one this host happens to
# carry. Nothing downstream can tell the two apart -- a host SDK of the same
# version produces the same artifacts -- so a bundle that quietly stopped shipping
# an emsdk would be invisible everywhere a machine has one, which is every machine
# that develops this lane. The origin is matched as a PREFIX: an SDK named by the
# editor setting says so after the path.
EMSDK_ORIGIN="$(first_line "$(grep -E '^emscripten: ' "$EXPORTER_LOG" || true)")"
case "$EMSDK_ORIGIN" in
    *"(bundled: "*) ;;
    *) echo "FAIL: the export did not compile through a bundled Emscripten SDK: ${EMSDK_ORIGIN:-<no emscripten line in $EXPORTER_LOG>}" >&2
       exit 1 ;;
esac
EMSDK_USED="${EMSDK_ORIGIN#*\(bundled: }"
EMSDK_USED="${EMSDK_USED%%,*}"
EMSDK_USED="${EMSDK_USED%%)*}"
STAGED_EMSDK="$FORK_GODOTSHARP/Dn2Cpp/emsdk"
[ -d "$EMSDK_USED" ] && [ "$(cd "$EMSDK_USED" && pwd -P)" = "$(cd "$STAGED_EMSDK" && pwd -P)" ] || {
    echo "FAIL: the export's Emscripten SDK is not the staged bundle's" >&2
    echo "      used:   $EMSDK_USED" >&2
    echo "      staged: $STAGED_EMSDK" >&2
    exit 1; }

# The build directory is deliberately reused across all three exports below.
# CMake caches DN2CPP_APP_LINK_FLAGS, so false -> true -> false is the regression
# shape: the last export must actively overwrite the cached -g2 rather than inherit
# it. The project flag stays present in every arm to prove the option composes with
# user-supplied flags instead of replacing them.
LINK_CACHE="$(first_line "$(find "$PROJ/.godot/mono/dn2cpp/build" -path '*/web-ExportRelease-*/CMakeCache.txt' -type f -print)")"
[ -n "$LINK_CACHE" ] || {
    echo "FAIL: no persistent Web CMakeCache.txt after the first export" >&2
    exit 1
}
assert_wasm_optimization_level() {
    local level="$1"
    grep -qxF "DN2CPP_WASM_OPTIMIZATION_LEVEL:STRING=$level" "$LINK_CACHE" \
        && grep -qF -- "-sBINARYEN_EXTRA_PASSES=--flatten,--spill-pointers,-O$level,--skip-pass=local-cse" \
            "${LINK_CACHE%/*}/build.ninja" || {
        echo "FAIL: Web optimization O$level did not reach the persistent cache and postspill link flags" >&2
        exit 1
    }
}
assert_wasm_optimization_level 2
BASE_LINK_FLAGS='DN2CPP_APP_LINK_FLAGS:STRING=-sASSERTIONS=0'
grep -qxF -- "$BASE_LINK_FLAGS" "$LINK_CACHE" || {
    echo "FAIL: default keep_symbols export did not preserve only the project link flags" >&2
    grep '^DN2CPP_APP_LINK_FLAGS' "$LINK_CACHE" >&2 || true
    exit 1
}
DEFAULT_DROPIN="$WEBDIR/$PROJECT_NAME.so"
node gates/_wasm_symbols.js sections "$DEFAULT_DROPIN" > "$OUT/default-sections.txt"
if grep -qx 'custom:name' "$OUT/default-sections.txt"; then
    echo "FAIL: keep_symbols defaults false, but the default Web drop-in has a name section" >&2
    exit 1
fi

set_web_dn2cpp_option keep_symbols true
set_web_dn2cpp_option wasm_optimization_level 1
set_web_dn2cpp_option override_initial_memory true
set_web_dn2cpp_option initial_memory_mb 128
SYMBOL_WEBDIR="$PWD/$OUT/web-symbols"
rm -rf "$SYMBOL_WEBDIR"
mkdir -p "$SYMBOL_WEBDIR"
if ! godot_export_step 2400 "$OUT/export-symbols.log" "$SYMBOL_WEBDIR/index.html" \
    "$FORK_EDITOR" --headless \
    --path "$PWD/$PROJ" --export-release dn2cpp-web "$SYMBOL_WEBDIR/index.html"; then
    echo "FAIL: Web export with keep_symbols=true failed" >&2
    cat "$OUT/export-symbols.log" >&2
    exit 1
fi
grep -qxF 'DN2CPP_APP_LINK_FLAGS:STRING=-sASSERTIONS=0 -g2' "$LINK_CACHE" || {
    echo "FAIL: keep_symbols=true did not append -g2 to the persistent link flags" >&2
    grep '^DN2CPP_APP_LINK_FLAGS' "$LINK_CACHE" >&2 || true
    exit 1
}
assert_wasm_optimization_level 1
SYMBOL_DROPIN="$SYMBOL_WEBDIR/$PROJECT_NAME.so"
node gates/_wasm_symbols.js sections "$SYMBOL_DROPIN" > "$OUT/symbol-sections.txt"
grep -qx 'custom:name' "$OUT/symbol-sections.txt" || {
    echo "FAIL: keep_symbols=true produced no wasm name section" >&2
    exit 1
}
node gates/_wasm_symbols.js names "$SYMBOL_DROPIN" > "$OUT/symbol-names.txt"
grep -qE 'ExportProbe__Ready_m[0-9]+' "$OUT/symbol-names.txt" || {
    echo "FAIL: the wasm name section does not name ExportProbe._Ready" >&2
    awk '/ExportProbe/ { print; if (++matches == 20) exit }' \
        "$OUT/symbol-names.txt" >&2
    exit 1
}
godot_fork_web_export_template_assert "$FORK_ROOT/web_template.zip" \
    "$FORK_ROOT/web_template_debug.zip" "$SYMBOL_WEBDIR" "keep_symbols Release" 2048

set_web_dn2cpp_option keep_symbols false
set_web_dn2cpp_option wasm_optimization_level 2
set_web_dn2cpp_option override_initial_memory false
rm -rf "$WEBDIR"
mkdir -p "$WEBDIR"
if ! godot_export_step 2400 "$OUT/export-symbols-off.log" "$WEBDIR/index.html" \
    "$FORK_EDITOR" --headless \
    --path "$PWD/$PROJ" --export-release dn2cpp-web "$WEBDIR/index.html"; then
    echo "FAIL: Web re-export with keep_symbols=false failed" >&2
    cat "$OUT/export-symbols-off.log" >&2
    exit 1
fi
grep -qxF -- "$BASE_LINK_FLAGS" "$LINK_CACHE" || {
    echo "FAIL: keep_symbols=false left -g2 in the persistent CMake cache" >&2
    grep '^DN2CPP_APP_LINK_FLAGS' "$LINK_CACHE" >&2 || true
    exit 1
}
assert_wasm_optimization_level 2
node gates/_wasm_symbols.js sections "$WEBDIR/$PROJECT_NAME.so" > "$OUT/final-sections.txt"
if grep -qx 'custom:name' "$OUT/final-sections.txt"; then
    echo "FAIL: false after true left the wasm name section in the rebuilt drop-in" >&2
    exit 1
fi
echo "Web diagnostic symbols OK: false -> true -> false reused one CMake slot; project flags survived and -g2 did not"
echo "Web wasm optimization OK: default O2 -> O1 -> O2 reused one CMake slot and retained the GC passes"

echo "== 6/9 Asserting the artifacts =="
DROPIN="$WEBDIR/$PROJECT_NAME.so"
godot_fork_web_export_template_assert "$FORK_ROOT/web_template.zip" \
    "$FORK_ROOT/web_template_debug.zip" "$WEBDIR" "stock Release"
# (a) the drop-in is beside the HTML, under the exact name the engine will dlopen
[ -f "$DROPIN" ] || {
    echo "FAIL: no drop-in beside index.html at $DROPIN" >&2; ls -la "$WEBDIR" >&2; exit 1; }
# (b) it is a wasm side module exporting the entry point GDMono resolves
wasm_exports "$DROPIN" > "$OUT/dropin-exports.txt"
grep -qx "godotsharp_game_main_init" "$OUT/dropin-exports.txt" || {
    echo "FAIL: $DROPIN does not export godotsharp_game_main_init" >&2
    head -20 "$OUT/dropin-exports.txt" >&2; exit 1; }
# (c) the generated HTML tells the loader to preload it -- without this the
#     dlopen finds nothing, and it is the exporter's job, not the engine's
grep -q "\"gdextensionLibs\":\[\"$PROJECT_NAME.so\"\]" "$WEBDIR/index.html" || {
    echo "FAIL: index.html does not list $PROJECT_NAME.so in gdextensionLibs" >&2
    head -c 600 >&2 <<<"$(grep -o 'GODOT_CONFIG = .*' "$WEBDIR/index.html")"; echo >&2; exit 1; }
# (d) the engine itself is a side module: this is a dlink template, and only a
#     dlink template has a dlopen that is not a stub returning NULL
[ -f "$WEBDIR/index.side.wasm" ] || {
    echo "FAIL: no index.side.wasm — the export used a non-dlink template" >&2; exit 1; }
# (e) no function in the drop-in exceeds V8's per-function ceiling.
#
# This is the assert that makes the gate an oracle for the trim, and it must be on
# the ARTIFACT, never on an exit code. The exporter passes --trim-reflection to the
# transpiler; a transpiler old enough to predate both the flag and the argument
# loop's unknown-option rejection ACCEPTS it, exits 0, and emits fully untrimmed
# output. Every exit code in this gate stays green, the export log keeps
# all three dn2cpp markers, the .so is produced, it exports the entry point, and
# index.html preloads it -- (a) through (d) above all pass -- and the module is
# simply one no browser can instantiate. That is a stale toolchain, and the only
# thing that can see it is the size of the function the trim exists to shrink:
# __wasm_apply_data_relocs, one i32.store per pointer in static data, emitted by
# wasm-ld as a SINGLE function. Untrimmed it was 9,031,961 bytes against a ceiling
# of 7,654,321; with --trim-reflection (and --trim-godot-classes beside it)
# it is ~0.77 MB.
#
# Section 7 would eventually catch it in the browser, but only for as long as a
# browser is reachable: it degrades to gate_partial when Chrome is absent, so on a
# machine without one the gate would report a green having asserted nothing about
# the one property that blocks the ship. Assert it here, where nothing can opt out.
read -r maxfn maxfn_name < <(node gates/_wasm_symbols.js maxfunc "$DROPIN")
if [ "$maxfn" -ge "$V8_MAX_FUNCTION_SIZE" ]; then
    echo "FAIL: the drop-in's largest function is $maxfn bytes ($maxfn_name), at or over V8's" >&2
    echo "      hard per-function ceiling of $V8_MAX_FUNCTION_SIZE — no browser will instantiate it." >&2
    echo "      Expected the exporter to pass --trim-reflection and the transpiler to honour it." >&2
    echo "      A transpiler predating the flag ignores it silently and exits 0; re-bake the" >&2
    echo "      self-host CLI (gates/selfhost-emit.sh) if $SELFHOST_BIN is stale." >&2
    exit 1
fi
# (f) every import the drop-in makes resolves against the page's own main module
#     plus its JS glue. This one belongs beside (e) rather than in the browser
#     section for (e)'s reason: section 7 degrades to gate_partial without Chrome,
#     and an unresolved import is invisible to every exit code upstream of it.
#     emscripten's dlopen hands back a valid handle and dlsym resolves; the lazy
#     stub throws `TypeError: resolved is not a function` at the instant the symbol
#     is first CALLED, naming a wasm function index and never the symbol. So a game
#     touching a PAL symbol the wasm build lacks ships, loads, and dies in the
#     player's browser with nothing in any log to point at.
unsat="$(node gates/_wasm_symbols.js unsatisfied "$DROPIN" "$WEBDIR/index.wasm" "$WEBDIR/index.js")"
if [ -n "$unsat" ]; then
    echo "FAIL: the exported main module + glue do not satisfy every drop-in import:" >&2
    printf '%s\n' "$unsat" | LC_ALL=C sed 's/^/  /' >&2
    echo "      A SystemNative_* name here is a .NET PAL symbol the wasm build does not" >&2
    echo "      define — runtime/core/platform/wasm/ carries only the sliver this target" >&2
    echo "      needs, and the POSIX translation unit is excluded from the Emscripten" >&2
    echo "      build (runtime/CMakeLists.txt's EMSCRIPTEN arm)." >&2
    exit 1
fi
echo "drop-in: $(wc -c < "$DROPIN" | tr -d ' ') bytes, exports godotsharp_game_main_init; index.html preloads it"
echo "largest wasm function: $maxfn bytes ($maxfn_name), $((V8_MAX_FUNCTION_SIZE - maxfn)) under V8's $V8_MAX_FUNCTION_SIZE ceiling"
echo "import closure OK: every function and GOT.mem/GOT.func import resolves against the exported page"
# (g) the shipped checker agrees with the gate oracle. The toolchain bundle runs
#     `dn2cpp --check-wasm-imports` — the no-node C# port of _wasm_symbols.js
#     `unsatisfied` — and the exporter branches on its exit code, so a divergence
#     ships a checker that greenlights what (f) fails. On the drop-in both
#     outputs are empty, which asserts nothing beyond the exit code; the control
#     pairs the ENGINE's own side module against the page's main module, where
#     the unsatisfied set is non-empty by construction (without the glue, the
#     whole JS-library surface is missing). An EMPTY control means the
#     differential stopped testing anything — that is a failure, not a pass.
#     The glue arm is the only one that proves the C# glue scanner's key set
#     equivalent, and its set shrinking below the no-glue arm's is what proves
#     the scanner contributed at all (that stays assertable even if a future
#     template closes the glue arm's set to zero).
WDIFF="$OUT/wasm-import-differential"
rm -rf "$WDIFF"
mkdir -p "$WDIFF"
cs_rc=0
"$SELFHOST_BIN" --check-wasm-imports "$DROPIN" "$WEBDIR/index.wasm" "$WEBDIR/index.js" \
    > "$WDIFF/cs-dropin.txt" || cs_rc=$?
if [ "$cs_rc" -ne 0 ] || [ -s "$WDIFF/cs-dropin.txt" ]; then
    echo "FAIL: --check-wasm-imports disagrees with (f) on the drop-in: exit $cs_rc (expected 0)" >&2
    LC_ALL=C sed 's/^/  /' "$WDIFF/cs-dropin.txt" >&2
    exit 1
fi
node gates/_wasm_symbols.js unsatisfied "$WEBDIR/index.side.wasm" "$WEBDIR/index.wasm" \
    > "$WDIFF/js-noglue.txt"
node gates/_wasm_symbols.js unsatisfied "$WEBDIR/index.side.wasm" "$WEBDIR/index.wasm" "$WEBDIR/index.js" \
    > "$WDIFF/js-glue.txt"
if [ ! -s "$WDIFF/js-noglue.txt" ]; then
    echo "FAIL: the no-glue control's unsatisfied set is EMPTY — the differential below" >&2
    echo "      would compare nothing to nothing and prove nothing; find a new control" >&2
    echo "      pairing before trusting --check-wasm-imports again." >&2
    exit 1
fi
cs_rc=0
"$SELFHOST_BIN" --check-wasm-imports "$WEBDIR/index.side.wasm" "$WEBDIR/index.wasm" \
    > "$WDIFF/cs-noglue.txt" || cs_rc=$?
if [ "$cs_rc" -ne 3 ]; then
    echo "FAIL: --check-wasm-imports exited $cs_rc on the non-empty no-glue control (expected 3)" >&2
    exit 1
fi
diff -u "$WDIFF/js-noglue.txt" "$WDIFF/cs-noglue.txt" || {
    echo "FAIL: --check-wasm-imports and gates/_wasm_symbols.js diverge on the no-glue control" >&2
    echo "      (order included — the C# port's contract is a literal match)" >&2
    exit 1
}
cs_rc=0
"$SELFHOST_BIN" --check-wasm-imports "$WEBDIR/index.side.wasm" "$WEBDIR/index.wasm" "$WEBDIR/index.js" \
    > "$WDIFF/cs-glue.txt" || cs_rc=$?
diff -u "$WDIFF/js-glue.txt" "$WDIFF/cs-glue.txt" || {
    echo "FAIL: --check-wasm-imports and gates/_wasm_symbols.js diverge on the glue control" >&2
    echo "      (the C# glue scanner's wasmImports key set is not equivalent)" >&2
    exit 1
}
if [ -s "$WDIFF/js-glue.txt" ]; then
    [ "$cs_rc" -eq 3 ] || {
        echo "FAIL: --check-wasm-imports exited $cs_rc on the non-empty glue control (expected 3)" >&2
        exit 1; }
else
    [ "$cs_rc" -eq 0 ] || {
        echo "FAIL: --check-wasm-imports exited $cs_rc on the empty glue control (expected 0)" >&2
        exit 1; }
fi
noglue_n="$(wc -l < "$WDIFF/js-noglue.txt" | tr -d ' ')"
glue_n="$(wc -l < "$WDIFF/js-glue.txt" | tr -d ' ')"
if [ "$glue_n" -ge "$noglue_n" ]; then
    echo "FAIL: the glue control satisfied nothing the no-glue control missed ($glue_n >= $noglue_n)" >&2
    echo "      — the glue scanner found no wasmImports keys, and the glue arm proved nothing" >&2
    exit 1
fi
echo "checker differential OK: --check-wasm-imports matches _wasm_symbols.js on the drop-in (exit 0)"
echo "  and on the engine-side control: $noglue_n unsatisfied without glue, $glue_n with (exit 3), byte-identical"
# (h) synthetic fixtures, asserted ABSOLUTELY, not merely tool-against-tool: the
#     differential above cannot see a defect both tools share, which is exactly
#     how the glue scanner once mis-lexed template literals and comments in both
#     at once. The fixture glue plants every lexical trap; the fixture wasms pin
#     the tag check, --peer-module, and the malformed-input exit-2 contract.
FIX="$WDIFF/fixtures"
mkdir -p "$FIX"
node - "$FIX" <<'EOF'
// Minimal wasm binaries carrying only import/export sections — enough for the
// two symbol readers, which never instantiate them.
const fs = require('fs');
const leb = n => { const out = []; do { let b = n & 0x7f; n >>>= 7; if (n) b |= 0x80; out.push(b); } while (n); return Buffer.from(out); };
const name = s => Buffer.concat([leb(s.length), Buffer.from(s, 'utf8')]);
const sec = (id, body) => Buffer.concat([Buffer.from([id]), leb(body.length), body]);
const header = Buffer.from([0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
const impFunc = (m, f) => Buffer.concat([name(m), name(f), Buffer.from([0x00]), leb(0)]);
const impTag = (m, f) => Buffer.concat([name(m), name(f), Buffer.from([0x04, 0x00]), leb(0)]);
const impGlobal = (m, f) => Buffer.concat([name(m), name(f), Buffer.from([0x03, 0x7f, 0x00])]);
const expo = (n, kind, idx) => Buffer.concat([name(n), Buffer.from([kind]), leb(idx)]);
const importSec = e => sec(2, Buffer.concat([leb(e.length), ...e]));
const exportSec = e => sec(7, Buffer.concat([leb(e.length), ...e]));
const dir = process.argv[2];
fs.writeFileSync(`${dir}/side.wasm`, Buffer.concat([header, importSec([
    impFunc('env', 'provided_by_glue'),
    impFunc('env', 'lost_after_template'),
    impFunc('env', 'phantom_only'),
    impFunc('env', 'peer_fn'),
    impTag('env', '__cpp_exception'),
    impTag('env', '__missing_tag'),
    impGlobal('GOT.mem', 'main_data'),
])]));
fs.writeFileSync(`${dir}/main.wasm`, Buffer.concat([header, exportSec([
    expo('main_fn', 0, 0), expo('__cpp_exception', 4, 0), expo('main_data', 3, 0),
])]));
fs.writeFileSync(`${dir}/peer.wasm`, Buffer.concat([header, exportSec([expo('peer_fn', 0, 0)])]));
// import section declares more bytes than the file holds
fs.writeFileSync(`${dir}/truncated.wasm`, Buffer.concat([header, Buffer.from([0x02, 100, 0x00])]));
const badver = Buffer.from(header); badver[4] = 0x02;
fs.writeFileSync(`${dir}/badversion.wasm`, badver);
EOF
cat > "$FIX/glue.js" <<'EOF'
// var wasmImports = { phantom_only: 1 };
var s = "wasmImports = { phantom_str: 1 }";
/* wasmImports = { phantom_block: 1 } */
var wasmImports = {
  provided_by_glue: () => 0,
  wrapped: function () { return `}`; },
  tmpl: `${ { a: 1 } } trailing`,
  re: "x".replace(/[}]/g, "y"),
  lost_after_template: () => 0
};
EOF
# phantom_only: only a commented-out wasmImports provides it (a scanner that
# reads comments fails open here). peer_fn: only the peer exports it.
# __missing_tag: no module exports the tag. provided_by_glue / lost_after_template
# must NOT appear — losing them is the template-literal false positive.
printf 'phantom_only\npeer_fn\n__missing_tag\n' > "$FIX/expected.txt"
node gates/_wasm_symbols.js unsatisfied "$FIX/side.wasm" "$FIX/main.wasm" "$FIX/glue.js" > "$FIX/js.txt"
diff -u "$FIX/expected.txt" "$FIX/js.txt" || {
    echo "FAIL: _wasm_symbols.js mis-answers the lexical/tag fixture" >&2; exit 1; }
cs_rc=0
"$SELFHOST_BIN" --check-wasm-imports "$FIX/side.wasm" "$FIX/main.wasm" "$FIX/glue.js" > "$FIX/cs.txt" || cs_rc=$?
[ "$cs_rc" -eq 3 ] || { echo "FAIL: --check-wasm-imports exited $cs_rc on the fixture (expected 3)" >&2; exit 1; }
diff -u "$FIX/expected.txt" "$FIX/cs.txt" || {
    echo "FAIL: --check-wasm-imports mis-answers the lexical/tag fixture" >&2; exit 1; }
cs_rc=0
"$SELFHOST_BIN" --check-wasm-imports "$FIX/side.wasm" "$FIX/main.wasm" "$FIX/glue.js" \
    --peer-module "$FIX/peer.wasm" > "$FIX/cs-peer.txt" || cs_rc=$?
[ "$cs_rc" -eq 3 ] || { echo "FAIL: --check-wasm-imports exited $cs_rc with a peer (expected 3)" >&2; exit 1; }
printf 'phantom_only\n__missing_tag\n' | diff -u - "$FIX/cs-peer.txt" || {
    echo "FAIL: --peer-module did not satisfy exactly the peer's export" >&2; exit 1; }
for bad in truncated badversion; do
    cs_rc=0
    "$SELFHOST_BIN" --check-wasm-imports "$FIX/$bad.wasm" "$FIX/main.wasm" \
        > "$FIX/$bad.out" 2> "$FIX/$bad.err" || cs_rc=$?
    [ "$cs_rc" -eq 2 ] && grep -q "^error:" "$FIX/$bad.err" || {
        echo "FAIL: a $bad wasm must exit 2 with an error: line (got $cs_rc) — a malformed" >&2
        echo "      module reading as 'no imports found' is the fail-open this pins" >&2
        cat "$FIX/$bad.err" >&2; exit 1; }
done
echo "checker fixtures OK: lexical glue traps, env tag, --peer-module, malformed-input exit 2"
# (i) `dn2cpp --set-wasm-initial-memory` on copies of this page's template
#     modules. An accepted size rewrites only the memory minimum (checked by
#     the independent reader in _godot_fork.sh); repeating it writes nothing;
#     sizes outside the module's own range and a module that imports its
#     memory are refused with exit 2 and the file untouched.
MEMFIX="$WDIFF/initial-memory"
mkdir -p "$MEMFIX"
cp "$WEBDIR/index.wasm" "$MEMFIX/main.wasm"
cs_rc=0
"$SELFHOST_BIN" --set-wasm-initial-memory "$MEMFIX/main.wasm" 64 > "$MEMFIX/set.out" || cs_rc=$?
[ "$cs_rc" -eq 0 ] || { echo "FAIL: --set-wasm-initial-memory exited $cs_rc on 64 MiB (expected 0)" >&2; exit 1; }
godot_fork_wasm_initial_memory_assert "$WEBDIR/index.wasm" "$MEMFIX/main.wasm" 1024 \
    "--set-wasm-initial-memory 64 MiB" || exit 1
cp "$MEMFIX/main.wasm" "$MEMFIX/main-64.wasm"
for spec in "main.wasm 64 0 main-64.wasm" "main.wasm 1 2 main-64.wasm" \
    "main.wasm 2049 2 main-64.wasm" "side.wasm 64 2 side.wasm"; do
    read -r file mib want ref <<<"$spec"
    [ "$file" = side.wasm ] && cp "$WEBDIR/index.side.wasm" "$MEMFIX/side.wasm"
    cs_rc=0
    "$SELFHOST_BIN" --set-wasm-initial-memory "$MEMFIX/$file" "$mib" \
        > "$MEMFIX/case.out" 2> "$MEMFIX/case.err" || cs_rc=$?
    reference="$MEMFIX/$ref"
    [ "$file" = side.wasm ] && reference="$WEBDIR/index.side.wasm"
    [ "$cs_rc" -eq "$want" ] && { [ "$want" -eq 0 ] || grep -q "^error:" "$MEMFIX/case.err"; } \
        && cmp -s "$MEMFIX/$file" "$reference" || {
        echo "FAIL: --set-wasm-initial-memory $file $mib exited $cs_rc (expected $want) or changed the file" >&2
        cat "$MEMFIX/case.err" >&2; exit 1; }
done
rm -f "$MEMFIX/side.wasm"
echo "initial-memory fixtures OK: accepted size rewrites only the minimum; same size, out-of-range sizes and an imported memory leave the file untouched"

DEBUG_WEBDIR="$PWD/$OUT/web-debug"
rm -rf "$DEBUG_WEBDIR"
mkdir -p "$DEBUG_WEBDIR"
if ! godot_export_step 2400 "$OUT/export-debug.log" "$DEBUG_WEBDIR/index.html" \
    "$FORK_EDITOR" --headless \
    --path "$PWD/$PROJ" --export-debug dn2cpp-web "$DEBUG_WEBDIR/index.html"; then
    echo "FAIL: --export-debug failed (see below)" >&2
    cat "$OUT/export-debug.log" >&2
    exit 1
fi
godot_fork_web_export_template_assert "$FORK_ROOT/web_template_debug.zip" \
    "$FORK_ROOT/web_template.zip" "$DEBUG_WEBDIR" "stock Debug"

echo "== 7/9 Running the Debug export in a real browser =="
# Browser execution is deliberately the Debug arm. Release received the deeper
# linker/checker assertions above; running Debug closes the other template slot
# through the actual loader instead of duplicating a second Release launch.
WEBDIR="$DEBUG_WEBDIR"
# node cannot host a Godot web build (the engine JS targets ENVIRONMENT=web,worker
# and needs a DOM), so this runs in a real Chrome — see gates/_run_in_chrome.js for
# why that browser is not headless and rasterizes through SwiftShader.
#
# The harness reuses the EXPORTER'S OWN config verbatim -- gdextensionLibs and all
# -- and overrides only the arguments, so what runs is what a user would get.
#
# The engine gets NO --headless, and that is the point. This used to pass Godot
# `--headless`, which picks DisplayServerHeadless: registered on every platform and
# rasterizing to nothing, so the browser only had to run wasm, not draw. It made the
# gate cheap and it made it a liar. Godot's driver fallback deliberately never
# selects the headless display server, so a game in a browser ALWAYS gets a real
# DisplayServerWeb -- the gate was asserting a path no shipped game takes, and
# skipping the one that ships. It is also the path with the bug: upstream's
# DisplayServerWeb::get_singleton() static_casts whatever display server exists, so
# under --headless it reinterprets a DisplayServerHeadless and main_loop_callback()
# reads past the end of the object. Whether that traps is an address lottery -- any
# dlopen'd side module with a data segment shifts the wasm heap and can turn it on --
# which is exactly the kind of failure a gate must not be structurally blind to.
# The run below proves the real one comes up: the engine reports a WebGL2 context.
#
# Audio, and ONLY audio, is stubbed out, because the real Web audio driver cannot
# survive a program that quits as fast as a probe does. GodotAudioWorklet.create()
# reads GodotAudio.ctx inside the .then() of an async audioWorklet.addModule(), while
# the engine's shutdown (close_async) sets that same ctx to null -- so a game that
# quits inside the module-load window gets `new AudioWorkletNode(null, ...)`, a
# TypeError thrown into the page from engine JS. It is not cosmetic and it is not
# ours: it also kills the exit path, so the module never calls onExit and the run can
# only end by timing out. A real game cannot lose that race -- it quits minutes after
# boot, not milliseconds -- but this probe quits on its FIRST _Process frame, which is
# precisely the pathological timing. Stubbing the driver keeps the assertion the gate
# actually makes (the drop-in, the display server, the managed lifecycle) exact and
# deterministic; this gate never asserted anything about audio.
#
# FIXED in the fork (`web: don't build an audio worklet on a closed context`)
# -- and the stub stays anyway, which is the opposite of a leftover. Taking
# it out would not assert the fix: on a local server the module lands in
# milliseconds, so this probe wins the race and exits cleanly with the real driver
# even against a template WITHOUT the fix (measured, 2026-08-02). What it would buy
# is a real AudioContext in a headed browser -- an autoplay policy and an output
# device this gate has no assertion about. Reproducing the race takes stalling the
# worklet module's own request: with `index.audio.worklet.js` delayed 10 s, the
# pre-fix template throws 'TypeError: Failed to construct AudioWorkletNode' and
# never reaches onExit inside 60 s, the fixed one exits 0 in 13 s.
cat > "$WEBDIR/harness.html" <<'EOF'
<!DOCTYPE html>
<html>
<head><meta charset="utf-8"><title>dn2cpp web export gate</title></head>
<body>
<canvas id="canvas" width="64" height="64"></canvas>
<script src="index.js"></script>
<script>
function exportedConfig(html) {
    // Brace-match rather than regex: the config is JSON and may contain braces.
    var key = 'const GODOT_CONFIG = ';
    var at = html.indexOf(key);
    if (at < 0) { throw new Error('index.html carries no GODOT_CONFIG'); }
    var i = html.indexOf('{', at), depth = 0, inStr = false, esc = false;
    for (var j = i; j < html.length; j++) {
        var c = html[j];
        if (inStr) {
            if (esc) { esc = false; } else if (c === '\\') { esc = true; } else if (c === '"') { inStr = false; }
        } else if (c === '"') { inStr = true; }
        else if (c === '{') { depth++; }
        else if (c === '}' && --depth === 0) { return JSON.parse(html.slice(i, j + 1)); }
    }
    throw new Error('unterminated GODOT_CONFIG');
}

function idbResult(request) {
    return new Promise((resolve, reject) => {
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });
}

// A normal engine exit performs its own final sync. Observe committed data
// from a read-only connection, then reload the live game without asking it to quit.
async function reloadAfterCommit(save, phase) {
    const [current, pending, next] = {
        seed: ['initial', 'replacement', 'replace'],
        replace: ['replacement', undefined, 'delete'],
        delete: [undefined, undefined, 'verify'],
    }[phase];
    const expectedJournal = phase === 'delete' ? '' : 'entry';
    const open = indexedDB.open('/userfs');
    open.onupgradeneeded = () => open.transaction.abort();
    const db = await idbResult(open);
    const contents = entry => entry && new TextDecoder().decode(entry.contents);
    try {
        const deadline = performance.now() + 30000;
        do {
            const store = db.transaction('FILE_DATA', 'readonly').objectStore('FILE_DATA');
            const [savedFile, tempFile, journal] = await Promise.all([
                idbResult(store.get(save)),
                idbResult(store.get(save + '.tmp')),
                idbResult(store.get(save + '.journal')),
            ]);
            if (contents(savedFile) === current && contents(tempFile) === pending
                    && contents(journal) === expectedJournal) {
                sessionStorage.setItem('userfs-phase', next);
                location.reload();
                return;
            }
            await new Promise(resolve => setTimeout(resolve, 100));
        } while (performance.now() < deadline);
        throw new Error('IndexedDB did not commit the ' + phase + ' operation for ' + save);
    } finally {
        db.close();
    }
}

function harnessFailed(e) {
    console.log('HARNESS_FAILED ' + (e && e.message ? e.message : e));
    console.log('HARNESS_EXIT code=-1');
}

fetch('index.html').then(function (r) { return r.text(); }).then(function (html) {
    var cfg = exportedConfig(html);
    console.log('HARNESS_CONFIG gdextensionLibs=' + JSON.stringify(cfg.gdextensionLibs || []));
    cfg.canvas = document.getElementById('canvas');
    const phase = sessionStorage.getItem('userfs-phase') || 'seed';
    cfg.args = ['--audio-driver', 'Dummy', '--', 'userfs-' + phase];
    cfg.onPrint = function (...args) {
        const line = args.join(' ');
        console.log(line);
        const prefix = 'DN2CPP_EXPORT_USERFS_WAIT ';
        if (line.startsWith(prefix)) {
            reloadAfterCommit(line.slice(prefix.length), phase).catch(harnessFailed);
        }
    };
    cfg.onPrintError = function () { console.log('[stderr] ' + Array.prototype.join.call(arguments, ' ')); };
    cfg.onExit = function (code) { console.log('HARNESS_EXIT code=' + code); };
    var engine = new Engine(cfg);
    return engine.startGame().then(function () { console.log('HARNESS_START_OK'); });
}).catch(harnessFailed);
</script>
</body>
</html>
EOF

SRV_LOG="$OUT/httpd.log"
# -u: python block-buffers stdout when it is a file, so the "Serving HTTP on …
# port N" line would sit in the buffer and the port scrape below would time out.
(gate_python_exec -u -m http.server 0 --bind 127.0.0.1 --directory "$WEBDIR" >"$SRV_LOG" 2>&1) &
SRV_PID=$!
# A hook, not a bare `trap … EXIT`: this gate holds the machine lock for its
# whole run (gate_machine_lock in _common.sh), and the shell's single trap slot
# would evict that lock's release.
gate_add_exit_hook 'kill "$SRV_PID" 2>/dev/null || true'
PORT=""
for _ in $(seq 1 60); do
    PORT="$(LC_ALL=C sed -n 's/.*port \([0-9][0-9]*\).*/\1/p' "$SRV_LOG")"
    PORT="${PORT%%$'\n'*}"
    [ -n "$PORT" ] && break
    sleep 0.2
done
[ -n "$PORT" ] || { echo "FAIL: the local http server never reported a port" >&2; cat "$SRV_LOG" >&2; exit 1; }
# .wasm must be served as application/wasm: the loader uses instantiateStreaming
# with no MIME fallback. python3's mimetypes has mapped it since 3.9.
echo "serving $WEBDIR on 127.0.0.1:$PORT"

LOG="$OUT/run.log"
rc=0
node gates/_run_in_chrome.js "http://127.0.0.1:$PORT/harness.html" 180000 "HARNESS_EXIT" \
    >"$LOG" 2>&1 || rc=$?
kill "$SRV_PID" 2>/dev/null || true
cat "$LOG"
if [ "$rc" -eq 77 ]; then
    # gate_partial does not exit: the assertions below have nothing to read, so
    # they must not run.
    gate_partial "no headless Chrome — the export was asserted but never run"
else
    if [ "$rc" -ne 0 ]; then
        echo "FAIL: the browser runner failed with $rc" >&2
        exit 1
    fi
    for marker in \
        "DN2CPP_EXPORT_READY name=Main answer=42" \
        "DN2CPP_EXPORT_GDPRINT engine logger path ok" \
        "DN2CPP_EXPORT_PROCESS class=Node inTree=True deltaOk=True" \
        "DN2CPP_EXPORT_GC finalized=True bounded=True" \
        "DN2CPP_EXPORT_INTEROP resizeOk=True sized=True" \
        "DN2CPP_EXPORT_SIGNAL awaited=True" \
        "DN2CPP_EXPORT_SIMD sum=43" \
        "DN2CPP_EXPORT_CLOCK ticks=True elapsed=True" \
        "DN2CPP_EXPORT_CSPRNG native=True directEntropy=True publicEntropy=True" \
        "DN2CPP_EXPORT_FILESYSTEM createDir=True writeBytes=True enumDir=True copyMoveReplace=True metadata=True symlink=True tempDir=True randomAccess=True deleteDir=True" \
        "DN2CPP_EXPORT_DONE"; do
        grep -qF "$marker" "$LOG" || { echo "FAIL: missing marker: $marker" >&2; exit 1; }
    done
    for once in "DN2CPP_EXPORT_READY" "DN2CPP_EXPORT_GDPRINT" "DN2CPP_EXPORT_PROCESS" "DN2CPP_EXPORT_GC" \
        "DN2CPP_EXPORT_INTEROP" "DN2CPP_EXPORT_SIGNAL" "DN2CPP_EXPORT_CLOCK" "DN2CPP_EXPORT_CSPRNG" \
        "DN2CPP_EXPORT_SIMD" "DN2CPP_EXPORT_FILESYSTEM" "DN2CPP_EXPORT_DONE"; do
        n="$(grep -c "$once" "$LOG" || true)"
        [ "$n" -eq 1 ] || { echo "FAIL: marker $once appeared $n times (expected exactly 1)" >&2; exit 1; }
    done
    gate_output byte-witness "$LOG" --policy crlf \
        "DN2CPP_EXPORT_USERFS_SEED restored=True" \
        "DN2CPP_EXPORT_USERFS_REPLACE restored=True" \
        "DN2CPP_EXPORT_USERFS_DELETE restored=True truncated=True" \
        "HARNESS_EXIT code=0"
    # The C# side must have come up through the AOT drop-in, and nothing may have
    # trapped on the way. A wasm trap escaping into the page is not cosmetic: the
    # exported shell reports it to the player as a failure notice.
    #
    # "ERROR" is the engine's own error-log prefix, in this log only because the
    # harness routes cfg.onPrintError into it. Rejected for the reason the native
    # .NET-module gates reject it, which binds harder in a browser: the engine
    # reports and keeps running, so no exit code ever carries the failure.
    for bad in \
        "GodotPlugins initialization failed" \
        "Failed to load hostfxr" \
        "Unable to find the .NET assemblies directory" \
        "HARNESS_FAILED" \
        "function signature mismatch" \
        "__PAGE_EXCEPTION" \
        "SCRIPT ERROR"; do
        if grep -q "$bad" "$LOG"; then
            echo "FAIL: the browser run reported \"$bad\"" >&2
            exit 1
        fi
    done
    # Godot's WorkerThreadPool::Group is never freed on a single-threaded
    # (Web) build: wait_for_group_task_completion is compiled out under
    # !THREADS_ENABLED, and the physics step unconditionally allocates one
    # group per tick. Upstream engine behavior, unrelated to dn2cpp or the
    # fork; exclude only this exact benign shutdown line from the ERROR sweep.
    if grep "ERROR" "$LOG" \
        | grep -qv "Pages in use exist at exit in PagedAllocator: N16WorkerThreadPool5GroupE"; then
        echo "FAIL: the browser run reported \"ERROR\"" >&2
        exit 1
    fi
fi

echo "== 8/9 Failing the export when the transpile fails =="
# A failed transpile must fail the EXIT CODE of the export, because the exported
# page cannot be read for it: index.html, index.wasm and index.side.wasm all come
# out of the template, so a run that produced no drop-in still looks complete.
FAILPROJ="$OUT/project-transpile-fail"
rm -rf "$FAILPROJ"
mkdir -p "$FAILPROJ"
cp -R "$PROJ/." "$FAILPROJ/"
# extra_transpile_args reaches the transpiler verbatim, and dn2cpp rejects an
# unrecognized option with an `error:` line and exit 1 — the shortest path to a
# transpile that fails for a reason nothing else in the export can absorb.
# Godot's ConfigFile merges repeated section headers, so appending re-opens the
# sample's own [dotnet] section.
cat >> "$FAILPROJ/project.godot" <<'EOF'

[dotnet]

dn2cpp/extra_transpile_args=PackedStringArray("--not-a-real-flag")
EOF

FAILWEB="$PWD/$OUT/web-transpile-fail"
FAIL_LOG="$OUT/export-transpile-fail.log"
rm -rf "$FAILWEB"
mkdir -p "$FAILWEB"
fail_rc=0
run_with_watchdog 900 "$FORK_EDITOR" --headless \
    --path "$PWD/$FAILPROJ" --export-release dn2cpp-web "$FAILWEB/index.html" \
    >"$FAIL_LOG" 2>&1 || fail_rc=$?
# The sabotage landed: without this the section could pass on any other failure.
grep -qF "dn2cpp: extra transpile args (project setting): --not-a-real-flag" "$FAIL_LOG" \
    || { echo "FAIL: the export never read the extra_transpile_args project setting" >&2
         cat "$FAIL_LOG" >&2; exit 1; }
[ "$fail_rc" -ne 0 ] \
    || { echo "FAIL: a failed transpile still exited 0" >&2; cat "$FAIL_LOG" >&2; exit 1; }
for needle in "ERROR: Export .NET Project" \
              "dn2cpp export failed while transpiling the game assembly"; do
    grep -qF "$needle" "$FAIL_LOG" \
        || { echo "FAIL: the export log lacks \"$needle\"" >&2; cat "$FAIL_LOG" >&2; exit 1; }
done
grep -qE "Project export for preset .* failed\." "$FAIL_LOG" \
    || { echo "FAIL: the editor did not report the export as failed" >&2
         cat "$FAIL_LOG" >&2; exit 1; }
if grep -qF "completed with warnings" "$FAIL_LOG"; then
    echo "FAIL: an export-plugin error was downgraded to a warning" >&2
    cat "$FAIL_LOG" >&2
    exit 1
fi
if grep -qF "dn2cpp: compiling the drop-in library" "$FAIL_LOG"; then
    echo "FAIL: the export compiled a drop-in after the transpile had failed" >&2
    cat "$FAIL_LOG" >&2
    exit 1
fi
if [ -f "$FAILWEB/$PROJECT_NAME.so" ]; then
    echo "FAIL: a failed transpile still shipped a drop-in at $FAILWEB/$PROJECT_NAME.so" >&2
    exit 1
fi
echo "a failed transpile fails the export (exit $fail_rc), and ships no drop-in"

echo "== 9/9 Refusing a preset the engine could not load the drop-in from =="
# Without Extensions Support the template is not a dlink build, so its dlopen is
# an Emscripten stub that returns NULL: the drop-in would be built, staged,
# shipped, and then silently fail to load in the player's browser. The backend
# must refuse before it transpiles anything.
BADPROJ="$OUT/project-nodlink"
rm -rf "$BADPROJ"
mkdir -p "$BADPROJ"
cp -R "$PROJ/." "$BADPROJ/"
bad_tmp="$(mktemp)"
sed 's|^variant/extensions_support=true|variant/extensions_support=false|' \
    "$BADPROJ/export_presets.cfg" > "$bad_tmp"
mv "$bad_tmp" "$BADPROJ/export_presets.cfg"
grep -q '^variant/extensions_support=false' "$BADPROJ/export_presets.cfg" \
    || { echo "FAIL: could not turn Extensions Support off in the preset" >&2; exit 1; }

BADWEB="$PWD/$OUT/web-nodlink"
rm -rf "$BADWEB"
mkdir -p "$BADWEB"
nodlink_rc=0
run_with_watchdog 600 "$FORK_EDITOR" --headless \
    --path "$PWD/$BADPROJ" --export-release dn2cpp-web "$BADWEB/index.html" \
    >"$OUT/export-nodlink.log" 2>&1 || nodlink_rc=$?
# The refusal is an AddMessage(Error), so it fails the export like any other.
[ "$nodlink_rc" -ne 0 ] \
    || { echo "FAIL: a non-dlink preset was refused but the export exited 0" >&2
         cat "$OUT/export-nodlink.log" >&2; exit 1; }
grep -qE "Project export for preset .* failed\." "$OUT/export-nodlink.log" \
    || { echo "FAIL: the editor did not report the refused export as failed" >&2
         cat "$OUT/export-nodlink.log" >&2; exit 1; }
if grep -qF "dn2cpp: transpiling" "$OUT/export-nodlink.log"; then
    echo "FAIL: a non-dlink preset got as far as transpiling — the refusal is too late" >&2
    cat "$OUT/export-nodlink.log" >&2
    exit 1
fi
if [ -f "$BADWEB/$PROJECT_NAME.so" ]; then
    echo "FAIL: a non-dlink preset still shipped a drop-in at $BADWEB/$PROJECT_NAME.so" >&2
    exit 1
fi
echo "a non-dlink Web preset is refused before the transpile"

# Tripwire: a concurrent suite re-staging the shared toolchain mid-run must
# surface as this self-explaining FAIL, not as a cryptic include error inside
# the export above.
assert_editor_toolchain_current "$FORK_GODOTSHARP"
gate_cache_commit
echo "OK"
