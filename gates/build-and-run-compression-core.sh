#!/usr/bin/env bash
# Compare zlib, Brotli and Zstandard streams and codecs against the pinned CLR.
# Exercise both the native opt-outs and the managed defaults. Round trips are
# backend-independent, so keep linker symbols to verify which codecs ran.
source "$(dirname "$0")/_common.sh"
source gates/_compression-reference.sh
compression_require_brotli_reference

# Snapshot nm once: grep -q in a pipe can SIGPIPE nm under pipefail.
assert_native_codecs() {
    local out="$1" project="$2" syms
    compression_assert_output_tail "$out" || return 1
    echo "== Checking vendored zlib, Brotli and Zstandard symbols =="
    syms="$(dump_symbols "$out/$project")" || return 1
    if ! grep -qE " [Tt] _?deflate$" <<<"$syms"; then
        echo "FAIL: $project has no native zlib deflate — the native arm is not native any more." >&2
        echo "      Most likely --no-default-ref DnZlib was dropped from the arm below; the" >&2
        echo "      round-trip diff passes either way, so this line is the only symptom." >&2
        return 1
    fi
    if ! grep -qE " [Tt] _?BrotliEncoderCompress$" <<<"$syms"; then
        echo "FAIL: $project has no native BrotliEncoderCompress — the native arm is not native" >&2
        echo "      any more. Most likely --no-default-ref DnBrotli was dropped from the arm" >&2
        echo "      below; the round-trip diff passes either way." >&2
        return 1
    fi
    local symbol
    for symbol in ZSTD_compressStream2 ZSTD_decompressStream ZDICT_trainFromBuffer; do
        if ! grep -qE " [Tt] _?${symbol}$" <<<"$syms"; then
            echo "FAIL: native Zstandard is missing $symbol" >&2
            return 1
        fi
    done
}

# Exchange a checksummed dictionary frame across the CLR/managed boundary in
# both directions. Each producer trains the dictionary consumed by its peer.
check_zstd_interop() {
    local out="$1" project="$2" producer path
    local clr=(dotnet "samples/dotnet/$project/bin/$CONFIG/$TFM/$project.dll")
    local binary="./$out/$project$EXE_EXT" writer reader
    for producer in clr dn2cpp; do
        if [ "$producer" = clr ]; then
            writer=("${clr[@]}")
            reader=("$binary")
        else
            writer=("$binary")
            reader=("${clr[@]}")
        fi
        path="$out/$producer.zst"
        rm -f "$path" "$path.dict" || return 1
        gate_capture_ok "$out/$producer-encode" run_bounded "${writer[@]}" zstd-write "$path" || return 1
        gate_capture_ok "$out/$producer-cross-decode" run_bounded "${reader[@]}" zstd-read "$path" || return 1
        gate_assert_text "$out/$producer-cross-decode.stdout" 'Zstandard external dictionary frame verified' || return 1
    done
}

assert_managed_codecs() {
    local out="$1" project="$2" syms
    compression_assert_output_tail "$out" || return 1
    echo "== Checking managed zlib, Brotli and Zstandard symbols =="
    syms="$(dump_symbols "$out/$project")" || return 1
    if grep -qE " [TUtu] _?(ZSTD_|ZDICT_)" <<<"$syms"; then
        echo "FAIL: $project still links or references native Zstandard" >&2
        return 1
    fi
    if grep -qE " [TUtu] _?CompressionNative_" <<<"$syms"; then
        echo "FAIL: $project still references CompressionNative_* — DnZlib was not injected" >&2
        return 1
    fi
    if grep -qE " [Tt] _?(deflate|inflate)$" <<<"$syms"; then
        echo "FAIL: $project still links native zlib deflate/inflate — DnZlib was not injected" >&2
        return 1
    fi
    if grep -qE " [TUtu] _?Brotli" <<<"$syms"; then
        echo "FAIL: $project still links native brotli — DnBrotli was not injected" >&2
        return 1
    fi
    check_zstd_interop "$out" "$project"
}

echo "#### Arm 1/2: the NATIVE codecs, with default shims declined ####"
bcl_diff_gate \
    --out-suffix -native --keep-symbols --post-assert assert_native_codecs \
    --cli-arg --no-default-ref --cli-arg DnZlib \
    --cli-arg --no-default-ref --cli-arg DnBrotli \
    --cli-arg --no-default-ref --cli-arg DnZstd \
    CompressionCore System.IO.Compression System.IO.Compression.Brotli

echo "#### Arm 2/2: the DEFAULT shape — no flag, managed codecs injected ####"
bcl_diff_gate \
    --out-suffix -default --keep-symbols --post-assert assert_managed_codecs \
    CompressionCore System.IO.Compression System.IO.Compression.Brotli

echo OK
