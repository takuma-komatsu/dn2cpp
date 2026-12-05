#!/usr/bin/env bash
# The real MessagePack-CSharp 4.0.0 NuGet packages and source generator:
# indexed and map-keyed objects, ignored members and serialization constructors,
# collection formatters, interface unions, a composite factory with a custom
# formatter, direct reader/writer use, ReadOnlySequence input and Lz4BlockArray
# compression, exact-diffed against real .NET.
#
# The generated factory and formatters land in the driver assembly. Their IL is part
# of the subject and the machinery-symbol assertion proves it reached the native tree.
source "$(dirname "$0")/_common.sh"

project=MessagePackSample
project_file="samples/dotnet/$project/$project.csproj"
out="artifacts/messagepack"
measure="artifacts/messagepack-measure"
DLLS_EXPECTED=gates/expected/messagepack-dlls.sha256
LZ4_EXPECTED=gates/expected/messagepack-lz4-pin.txt
MARKERS_EXPECTED=gates/expected/messagepack-markers.txt

echo "== 1/7 Locating the real pinned CoreLib =="
corelib=$(resolve_pinned_corelib)
echo "corelib: $corelib"

echo "== 2/7 Building the driver against the real NuGet MessagePack-CSharp =="
nuget_packages="$(nuget_global_packages_root)"
packages=(messagepack/4.0.0 messagepack.lz4/4.0.0 serializerfoundation/1.4.2
    nativecompressions.lz4{,.core,.runtime}/1.3.4
    nativecompressions.lz4.runtime.{android-arm,android-arm64,android-x64,ios-arm64,ios-x64}/1.3.4
    nativecompressions.lz4.runtime.{linux,linux-musl,maccatalyst,osx,win}-{arm64,x64}/1.3.4)
for package in "${packages[@]}"; do
    [ -d "$nuget_packages/$package" ] && continue
    curl -fsI --max-time 15 https://api.nuget.org/v3/index.json >/dev/null 2>&1 \
        || gate_skip "$package is missing from the NuGet cache and nuget.org is unreachable"
    break
done
build_gate_proj "$project_file"
app="samples/dotnet/$project/bin/$CONFIG/$TFM/$project.dll"
appbin="samples/dotnet/$project/bin/$CONFIG/$TFM"
[ -f "$app" ] || { echo "FAIL: not built: $app" >&2; exit 1; }
rid=$(dotnet msbuild "$project_file" -nologo -getProperty:NETCoreSdkPortableRuntimeIdentifier)
rid=${rid%$'\r'}
lz4="$appbin/runtimes/$rid/native/$(lib_name lz4)"
lz4_sha=$(pin_field "$LZ4_EXPECTED" "$rid")
[ "$(file_hash "$lz4")" = "$lz4_sha" ] \
    || { echo "FAIL: $lz4 does not match the $rid pin in $LZ4_EXPECTED" >&2; exit 1; }

package_refs=()
package_dlls=()
while read -r want name; do
    [ -n "$want" ] || continue
    dll="$appbin/$name"
    [ -f "$dll" ] || { echo "FAIL: pinned assembly did not restore to $dll" >&2; exit 1; }
    got="$(shasum -a 256 "$dll" | awk '{print $1}')"
    if [ "$got" != "$want" ]; then
        echo "FAIL: $name is not the pinned build" >&2
        echo "      expected: $want  ($DLLS_EXPECTED)" >&2
        echo "      actual:   $got" >&2
        echo "      A different assembly means different IL — re-audit before re-freezing." >&2
        exit 1
    fi
    package_refs+=(-r "$dll")
    package_dlls+=("$dll")
done < "$DLLS_EXPECTED"
echo "OK: ${#package_dlls[@]} pinned assemblies verified against $DLLS_EXPECTED"

echo "== 3/7 Transpiling the real package =="
prepare_cli
args=(-r "$corelib" "${package_refs[@]}" --auto-ref --direct-pinvoke lz4 --max-heap-mb 1024)
rm -rf "$out"
( export DN2CPP_MAX_INSTANTIATIONS=30000
  invoke_cli "$app" "${args[@]}" -o "$out" )
native_path "$PWD/$lz4" > "$out/native-assets.txt"
echo "OK (bounded: <=30,000 instantiations, <=1,024 MB heap)"

if gate_cache_check "$out" \
        "messagepack|cli:$(_gate_cli_hash)|corelib=$corelib|--direct-pinvoke lz4" \
        "$app" "$DLLS_EXPECTED" "${package_dlls[@]}" "$MARKERS_EXPECTED" "$LZ4_EXPECTED" "$lz4" \
        "${app%.dll}.runtimeconfig.json" "${app%.dll}.deps.json"; then
    gate_cache_hit_msg
    exit 0
fi

echo "== 4/7 ASSERT: ZERO gaps, ZERO cuts =="
rm -rf "$measure"
( export DN2CPP_MAX_INSTANTIATIONS=30000
  invoke_cli "$app" "${args[@]}" --measure -o "$measure" >/dev/null )
[ -f "$measure/s0-gaps.tsv" ] \
    || { echo "FAIL: --measure produced no gap report ($measure/s0-gaps.tsv)" >&2; exit 1; }
gaps=$(wc -l < "$measure/s0-gaps.tsv" | tr -d ' ')
if [ "$gaps" -ne 0 ]; then
    echo "FAIL: MessagePack-CSharp produced $gaps gap(s):" >&2
    LC_ALL=C cut -f2,3,5 "$measure/s0-gaps.tsv" | LC_ALL=C sed 's/^/        /' >&2
    exit 1
fi
echo "0 gaps, 0 cuts"

echo "== 5/7 The package and generated machinery MUST be in the tree =="
while IFS= read -r sym; do
    [ -n "$sym" ] || continue
    grep -qh "$sym" "$out/generated.h" \
        || { echo "FAIL: generated tree lacks $sym" >&2; exit 1; }
done < "$MARKERS_EXPECTED"
echo "OK ($(grep -c . "$MARKERS_EXPECTED") machinery symbols present)"
gate_output witness "$out/pinvoke-symbols.txt" --count any --policy crlf \
    $'lz4\tLZ4_compress_default' $'lz4\tLZ4_decompress_safe'

echo "== 6/7 Compiling C++ =="
compile_console "$out" "$project"
generation=$(cat "$out/.native-generation-current.txt")
[ -f "$out/.dn2cpp-native/$generation/$(basename "$lz4")" ] \
    || { echo "FAIL: the native binary's LZ4 library was not staged" >&2; exit 1; }

echo "== 7/7 Running (exact diff vs real .NET) =="
gate_run_logs_init messagepack MessagePack
log_dir="$_GATE_RUN_LOG_DIR"
expected="$log_dir/oracle.stdout"
expected_code=
native="$log_dir/native.stdout"
native_code=

gate_run_diagnostics() {
    gate_run_diag_files "MessagePack native" "$native_code" "$native" "$log_dir/native.stderr"
    gate_run_diag_files "MessagePack oracle" "$expected_code" "$expected" "$log_dir/oracle.stderr"
}
gate_capture "$log_dir/oracle" run_bounded dotnet "$app"
expected_code=$(cat "$log_dir/oracle.status")
gate_capture "$log_dir/native" run_bounded "./$out/$project$EXE_EXT"
native_code=$(cat "$log_dir/native.status")
assertions_failed=0
gate_output compare "$native" "$expected" || assertions_failed=1
gate_output status "$native_code" 0 || assertions_failed=1
gate_output status "$expected_code" 0 || assertions_failed=1
if [ -s "$log_dir/oracle.stderr" ]; then
    echo "FAIL: real .NET wrote to stderr; the diff only covers stdout:" >&2
    cat "$log_dir/oracle.stderr" >&2
    assertions_failed=1
fi
if [ -s "$log_dir/native.stderr" ]; then
    echo "FAIL: the native binary wrote to stderr; it must stay silent:" >&2
    cat "$log_dir/native.stderr" >&2
    assertions_failed=1
fi
if [ "$assertions_failed" -ne 0 ]; then
    gate_run_diag_once
    exit 1
fi
echo "stderr: empty on both sides"
gate_cache_commit
echo "OK — the real MessagePack-CSharp 4.0.0 ran byte-identically to real .NET."
