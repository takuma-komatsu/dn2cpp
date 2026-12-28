#!/usr/bin/env bash
# Full-CLI self-hosting fixpoint harness (NOT a regression gate — the
# filename is deliberately outside the `build-and-run-*.sh` glob so
# run-all-gates.sh ignores it, same treatment as the sibling selfhost-measure*.sh
# / selfhost-emit-console.sh).
#
# This drives the FULL CLI (`dn2cpp.dll` = Transpiler + Godot + Runtime, which
# statically roots the `--generate-bindings` STJ-source-gen subtree) all the way
# to a self-host FIXPOINT, in three escalating proofs:
#
#   (3) EMIT     — the managed CLI transpiles its own `dn2cpp.dll` to C++.
#   (4) BUILD    — that self-transpiled C++ compiles + links into a native binary
#                  via CMake (runtime/CMakeLists.txt, the sole build backend).
#   (5) FIXPOINT — the *native* binary re-transpiles `dn2cpp.dll` and the output
#                  is byte-identical to the managed emit from (3). f(f) = f: a
#                  natively-compiled dn2cpp reproduces the managed transpiler's
#                  output exactly, over its own whole source — console transpile
#                  path, GodotBackend codegen, and the binding-generation closure.
#
# Where selfhost-emit-console.sh only emits + syntax-checks the *console* CLI
# (no Godot) and build-and-run-godot-bindgen.sh proves the binding-gen subtree's
# runtime byte-match, this closes the loop on the entire transpiler.
#
# Pins the CoreLib and references the real System.Text.Json with --auto-ref,
# exactly like selfhost-measure.sh / build-and-run-godot-bindgen.sh: the STJ
# source-gen JsonTypeInfo<T> graph otherwise resolves as external generics and
# aborts, and another major's CoreLib shape skews the transpile.
#
# Dn2Cpp.Runtime.dll is deliberately NOT passed with -r: each side must find its
# own sibling copy through the auto-reference (AppContext.BaseDirectory), which is
# the path every real caller takes — the exported-game toolchain among them. Since
# a missing shim now fails the transpile outright, step 5 doubles as the regression
# oracle for the native binary resolving its own base directory.
#
# The emitted assembly registry includes every loaded module. The reference
# closure of System.Reflection.Metadata includes System.IO.Compression, so the
# self-host loads DnZlib and DnZstd even when no codec body is reachable. Copy
# every conditional default reference beside the native CLI so both stages
# resolve the same inputs as the framework closure changes.
#
# The real BCL System.Linq is referenced directly, mirroring how samples
# transpile since the transpiler closed the gap on it. Both stages (the managed
# emit and the native re-emit) get it through the same -r set below, so the
# fixpoint compares like against like.
if [ "${1:-}" = --help ] || [ "${1:-}" = -h ]; then
    printf 'usage: %s [output-dir] [dn2cpp options]\n' "$0"
    printf '       %s --mingw-root <GCC 15.2.0 UCRT root> [dn2cpp options] (Windows x64 Release)\n' "$0"
    exit 0
fi

# Read one toolchain field without discarding payload CR or extra records.
mingw_toolchain_scalar() {
    local value read_status=0
    {
        IFS= read -r -d '' value || read_status=$?
        [ "$read_status" -ne 0 ] || cat >/dev/null
    } < <("$@")
    wait "$!" || return "$?"
    if [[ "$value" == *$'\n' ]]; then
        value=${value%$'\n'}
        value=${value%$'\r'}
    fi
    if [ "$read_status" -ne 1 ] || [[ -z "$value" || "$value" == *$'\n'* || "$value" == *$'\r'* ]]; then
        printf 'error: expected one toolchain value from %s\n' "$*" >&2
        return 2
    fi
    printf '%s' "$value"
}

# An opt-in MinGW run must choose both compilers before _common.sh imports MSVC.
_mingw_selfhost_dir=
_mingw_selfhost_cc=
if [ "${1:-}" = --mingw-root ]; then
    set -euo pipefail
    case "$(uname -s):$(uname -m)" in
        MINGW*:x86_64|MSYS*:x86_64) ;;
        *) echo "error: --mingw-root requires Windows x64 Git Bash" >&2; exit 2 ;;
    esac
    if [ "$#" -lt 2 ] || [ "${CONFIG:-Release}" != Release ]; then
        echo "usage: CONFIG=Release $0 --mingw-root <MinGW-w64 GCC 15.2.0 UCRT root> [dn2cpp options]" >&2
        exit 2
    fi
    if [ -n "${WASM:-}${IOS_DEV:-}${IOS_SIM:-}${ANDROID:-}" ] ||
        [ -n "${SCALAR:-}${HIGHWAY:-}${PAL_REFERENCE:-}${DN2CPP_NO_GC:-}${DN2CPP_NO_CURL:-}${DN2CPP_GC_BACKEND:-}" ] ||
        [ -n "${DN2CPP_EXTRA_CMAKE_ARGS:-}${DN2CPP_EXTRA_LINK_FLAGS:-}${DN2CPP_EXTRA_LINK_LIBS:-}" ]; then
        echo "error: --mingw-root supports the default Windows Release self-host build only" >&2
        exit 2
    fi
    mingw_bin=$(cd -P -- "$(cygpath -u "$2")/bin" && pwd -P) || exit 2
    shift 2
    export PATH="$mingw_bin:$PATH"
    unset GCC_EXEC_PREFIX COMPILER_PATH LIBRARY_PATH CPATH C_INCLUDE_PATH CPLUS_INCLUDE_PATH
    unset CMAKE_TOOLCHAIN_FILE CFLAGS CXXFLAGS LDFLAGS DN2CPP_CMAKE_RUNTIME_EXPORT
    export DN2CPP_NO_CCACHE=1
    toolchain_files=("$mingw_bin"/{gcc.exe,g++.exe,libgcc_s_seh-1.dll,libstdc++-6.dll,libwinpthread-1.dll})
    for file in "${toolchain_files[@]}"; do
        if [ ! -f "$file" ]; then
            echo "error: --mingw-root is missing $file" >&2
            exit 2
        fi
    done
    for lang in c c++; do
        compiler="$mingw_bin/gcc.exe"
        backend=cc1
        if [ "$lang" = c++ ]; then
            compiler="$mingw_bin/g++.exe"
            backend=cc1plus
        fi
        machine=$(mingw_toolchain_scalar "$compiler" -dumpmachine)
        version=$(mingw_toolchain_scalar "$compiler" -dumpfullversion)
        if [ "$machine" != x86_64-w64-mingw32 ] || [ "$version" != 15.2.0 ] ||
            ! printf '#include <_mingw.h>\n' | "$compiler" -dM -E -x "$lang" - |
                grep -E '^#define _UCRT([[:space:]]|$)' >/dev/null; then
            echo "error: $compiler must target x86_64-w64-mingw32 with GCC 15.2.0 UCRT" >&2
            exit 2
        fi
        frontend=$(mingw_toolchain_scalar "$compiler" -print-prog-name="$backend")
        toolchain_files+=("$frontend")
    done
    # Include both front ends and loader DLLs, not just the driver basenames.
    mingw_key=$(
        { printf '%s\n' "$mingw_bin" "$machine" "$version" UCRT
          sha256sum "${toolchain_files[@]}"
        } | sha256sum | cut -c1-20
    )
    _mingw_selfhost_dir="artifacts/selfhost-mingw-$mingw_key"
    _mingw_selfhost_cc=$(cygpath -am "$mingw_bin/gcc.exe")
    export CMAKE_CXX_COMPILER
    CMAKE_CXX_COMPILER=$(cygpath -am "$mingw_bin/g++.exe")
fi
source "$(dirname "$0")/_common.sh"
source "$PWD/gates/_ildiet.sh"

if [ -n "$_mingw_selfhost_dir" ]; then
    mkdir -p "$_mingw_selfhost_dir"
    if [ "$(cd -P "$_mingw_selfhost_dir" && pwd -P)" != "$PWD/$_mingw_selfhost_dir" ]; then
        echo "error: MinGW output root must stay in this checkout" >&2
        exit 2
    fi
    OUT="$_mingw_selfhost_dir/fullcli"
    echo "MinGW-w64 GCC $version UCRT ($machine): $mingw_bin -> $_mingw_selfhost_dir"
else
    if [ "$DN2CPP_OS" = windows ] && ! is_msvc_compiler; then
        echo "error: Windows self-host uses MSVC by default; use --mingw-root for MinGW-w64" >&2
        exit 2
    fi
    OUT="${1:-artifacts/selfhost-fullcli}"
    [ "$#" -eq 0 ] || shift
fi
# Trailing CLI arguments select the same policy for every transpile stage.
transpile_args=("$@")

echo "== 1/5 Building the full CLI =="
build_proj src/Dn2Cpp.Cli/Dn2Cpp.Cli.csproj
BIN="src/Dn2Cpp.Cli/bin/$CONFIG/$TFM"
CLI="$BIN/dn2cpp.dll"
[ -f "$CLI" ]  || { echo "error: CLI not built: $CLI"   >&2; exit 1; }

echo "== 2/5 Locating the real pinned CoreLib + BCL + System.Text.Json =="
corelib=$(resolve_pinned_corelib)
bcl=$(dirname "$corelib")
echo "corelib: $corelib"
echo "bcl dir: $bcl"

# Reference set: dn2cpp's own DLLs (Transpiler + Godot), the real
# System.Text.Json (the --generate-bindings closure), and the real BCL
# assemblies (including the real System.Linq) dn2cpp's reachable code touches.
# Only files that exist are added, so a different runtime layout degrades
# gracefully. Dn2Cpp.Runtime.dll is absent on purpose — see the header.
refs=()
add_ref() { [ -f "$1" ] && refs+=(-r "$1"); return 0; }
add_ref "$BIN/Dn2Cpp.Transpiler.dll"
add_ref "$BIN/Dn2Cpp.Godot.dll"
add_ref "$BIN/Dn2Cpp.DotnetModule.dll"
add_ref "$corelib"
add_ref "$bcl/System.Text.Json.dll"
for dep in System.Linq System.Reflection.Metadata System.Collections.Immutable System.Collections \
           System.Runtime System.Memory System.Console System.Linq.Expressions \
           System.Text.Encodings.Web System.Threading System.Threading.Tasks; do
    add_ref "$bcl/$dep.dll"
done

echo "== 3/5 Emitting the full CLI from the managed transpiler (--auto-ref) =="
rm -rf "$OUT"
mkdir -p "$OUT"
dotnet exec "$CLI" "$CLI" "${refs[@]}" ${transpile_args[@]+"${transpile_args[@]}"} --auto-ref --ildiet-output "$OUT/stripped" -o "$OUT"
[ -f "$OUT/generated.cpp" ] || { echo "error: no generated.cpp produced" >&2; exit 1; }
tus=("$OUT"/generated*.cpp)
echo "emitted ${#tus[@]} translation unit(s), $(cat "${tus[@]}" | wc -l | tr -d ' ') C++ lines"

echo "== 4/5 Native build of the self-transpiled full CLI (CMake) =="
compile_console "$OUT" dn2cpp
[ -x "$OUT/dn2cpp$EXE_EXT" ] || { echo "error: native binary not produced: $OUT/dn2cpp$EXE_EXT" >&2; exit 1; }
# Lay the artifact out the way the distributed bundle is (bin/dn2cpp next to
# bin/Dn2Cpp.Runtime.dll and the managed backends), so the native binary
# auto-references them from its own directory in step 5 — the same resolution an
# installed toolchain performs. The backends are load-set inputs, so omitting one
# would not merely lose fidelity, it would make step 5 diff two different programs;
# see the header.
cp -f "$BIN/Dn2Cpp.Runtime.dll" "$OUT/Dn2Cpp.Runtime.dll"
# --runtime-il consumes the converter as managed input during transpilation.
cp -f "$BIN/Dn2Cpp.Transpiler.dll" "$OUT/Dn2Cpp.Transpiler.dll"
cp -f "$BIN/DnZlib.dll"   "$OUT/DnZlib.dll"
cp -f "$BIN/DnBrotli.dll" "$OUT/DnBrotli.dll"
cp -f "$BIN/DnZstd.dll"   "$OUT/DnZstd.dll"
cp -f "$BIN/DnZstd.NOTICES.txt" "$OUT/DnZstd.NOTICES.txt"
cp -f "$BIN/DnHttp.dll"   "$OUT/DnHttp.dll"
ildiet_stage_native "$OUT/ildiet"
# Stamp the binary with the source tree it was built from, beside it. This is what
# lets dist/package-toolchain.sh reuse a prebuilt binary WITHOUT reusing a stale
# one: `[ -x ]` alone says a file is there, never that it describes today's `src/`
# and `runtime/`, and a bundle is exactly where that difference stops being visible
# (the exported game's compile fails on a header or a CLI flag, naming neither the
# binary nor its age). Written after the link and before the fixpoint proof, for the
# same reason step 5's failure is not a reason to leave the binary unpackaged: what
# the stamp describes is the artifact step 4 produced.
# Assign first: a src_tree_hash failure inside a command-substitution argument
# would not propagate through set -e, and the stamp must never be a lie.
if [ -z "$_mingw_selfhost_dir" ]; then
    srchash="$(src_tree_hash)"
    printf '%s\n' "$srchash" > "$OUT/dn2cpp.src-hash"
    echo "built native binary: $OUT/dn2cpp$EXE_EXT (src $srchash)"
else
    # A MinGW developer build must not qualify as a release prebuild.
    echo "built native binary: $OUT/dn2cpp$EXE_EXT"
fi

echo "== 5/5 Fixpoint: native binary re-transpiles dn2cpp.dll, diff vs managed =="
native_out="$OUT/native-retranspile"
rm -rf "$native_out"; mkdir -p "$native_out"
# A host culture that writes U+2212 before negative numbers must not reach the emitted text.
LC_ALL=sv_SE.UTF-8 "./$OUT/dn2cpp$EXE_EXT" "$CLI" "${refs[@]}" ${transpile_args[@]+"${transpile_args[@]}"} --auto-ref --ildiet-output "$native_out/stripped" -o "$native_out"
[ -f "$native_out/generated.cpp" ] || { echo "error: native re-transpile produced no output" >&2; exit 1; }
fail=0
for f in generated.h "${tus[@]##*/}"; do
    if ! diff -q "$OUT/$f" "$native_out/$f" >/dev/null 2>&1; then
        echo "FAIL: native re-transpile differs from managed emit in $f" >&2
        head -20 >&2 <<<"$(diff "$OUT/$f" "$native_out/$f" 2>&1)"
        fail=1
    fi
done
[ "$fail" -eq 0 ] || exit 1
echo "OK: full CLI fixpoint — native binary reproduces the managed emit byte-for-byte (${#tus[@]} TUs)"
