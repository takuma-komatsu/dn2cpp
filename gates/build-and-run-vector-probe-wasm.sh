#!/usr/bin/env bash
# IEEE arithmetic, CopySign and harmonic cancellation on EMU128 and Web SIMD.
# The default wasm32 image also checks value methods, the unsupported-element
# ABI and aligned-memory exception order.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_vector-floating-point.sh"
source "$(dirname "$0")/_vector-corelib-checks.sh"
source "$(dirname "$0")/_vector-alignment-probe.sh"

dn2cpp_emsdk_resolve --no-bundled
for tool in em++ emcmake node; do
    command -v "$tool" >/dev/null 2>&1 || gate_skip "$tool not found — vector Wasm not verified"
done
export WASM=1
unset SCALAR HIGHWAY DN2CPP_WASM_SIMD
vector_acceleration_setup wasm
vector_alignment_setup
vector_floating_wasm_gate
