#!/usr/bin/env bash
# Provision only the Android compilers for the scheduled/manual smoke suite.
set -euo pipefail
cd "$(dirname "$0")/.."
source gates/_setup-premerge.sh
: "${LOGDIR:?smoke evidence directory required}"
DN2CPP_PREMERGE_LOGROOT="$LOGDIR"
mkdir -p "$LOGDIR"
premerge_setup_init "$1"

# Ignore inherited NDK overrides; probe only the exact side-by-side revision.
premerge_prepare_android_compilers "${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
ANDROID_NDK_HOME="$ANDROID_NDK_ROOT"
ANDROID_NDK="$ANDROID_NDK_ROOT"
premerge_export DN2CPP_DECLANG_COMPILER ANDROID_NDK_ROOT ANDROID_NDK_HOME ANDROID_NDK
printf 'Android NDK %s: %s\nDeClang: %s\n' \
    "$DN2CPP_ANDROID_NDK_VERSION" "$ANDROID_NDK_ROOT" "$DN2CPP_DECLANG_COMPILER"
