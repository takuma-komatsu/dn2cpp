#!/usr/bin/env bash
# Android DeClang compatibility and selective flattening in the linked AArch64 ELF.
source "$(dirname "$0")/_common.sh"
[[ "$DN2CPP_OS" == macos || "$DN2CPP_OS" == linux || "$DN2CPP_OS" == windows ]] \
    || gate_skip "Android DeClang validation requires macOS, Linux, or Windows"
source gates/_declang.sh
android_require_ndk
gate_python -c 'pass' >/dev/null || gate_skip "Android DeClang validation requires Python"
gate_python gates/declang_discovery_checks.py "$PWD"
gate_python gates/declang_android_host_checks.py "$PWD"
ensure_declang_android_compiler
gate_python gates/declang_android_checks.py "$PWD" "$DN2CPP_DECLANG_COMPILER"
DN2CPP_DECLANG_ANDROID=1 gate_python gates/declang_native_checks.py "$PWD" "$DN2CPP_DECLANG_COMPILER" \
    "$PWD/artifacts/declang-android-proof"
