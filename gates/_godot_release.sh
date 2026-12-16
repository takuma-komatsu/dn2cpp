#!/usr/bin/env bash
# One allowlist for fork setup, packaging, GitHub publication and Ubuntu CI.
# The SDK/tag always has three components; the engine omits a zero patch.
# Experimental is a distribution channel, NOT the upstream engine status.
godot_release_profile() {
    GODOT_FORK_SDK="$1"
    case "$1" in
        4.7.2)
            GODOT_ENGINE_VERSION=4.7.2
            GODOT_SAMPLE_TFM=net8.0
            GODOT_ANDROID_TFM=net9.0
            FORK_BRANCH=dn2cpp/main
            FORK_PIN_EXPECTED=gates/expected/godot-fork-pin.txt
            ABI_EXPECTED=gates/expected/godot-dotnet-abi.sha256
            FORK_CACHE_DEFAULT="$HOME/.cache/dn2cpp-godot-fork"
            RELEASE_OUT_DEFAULT=artifacts/release
            RELEASE_PRERELEASE=false ;;
        4.8.0)
            GODOT_ENGINE_VERSION=4.8
            GODOT_SAMPLE_TFM=net10.0
            GODOT_ANDROID_TFM=net10.0
            FORK_BRANCH=dn2cpp/4.8-experimental
            FORK_PIN_EXPECTED=gates/expected/godot-fork-pin-4.8.txt
            ABI_EXPECTED=gates/expected/godot-dotnet-abi-4.8.sha256
            FORK_CACHE_DEFAULT="$HOME/.cache/dn2cpp-godot-fork-4.8"
            RELEASE_OUT_DEFAULT=artifacts/release-4.8
            RELEASE_PRERELEASE=true ;;
        *)
            echo "error: unsupported Godot fork version '$1' (expected 4.7.2 or 4.8.0)" >&2
            return 1 ;;
    esac
}

# release_version_split VERSION — split a release version into RELEASE_BASE_VER
# (the Godot version) and RELEASE_DN2CPP_VER (dn2cpp's own semver). Every dist/
# script asks here rather than spelling the form again: a second spelling drifts,
# and the one that drifts accepts a version the release is not named for.
release_version_split() {
    if [[ ! "$1" =~ ^([0-9]+\.[0-9]+\.[0-9]+)-dn2cpp\.([0-9]+\.[0-9]+)$ ]]; then
        echo "error: --version must read <major>.<minor>.<patch>-dn2cpp.<X>.<Y>, got: $1" >&2
        return 1
    fi
    RELEASE_BASE_VER="${BASH_REMATCH[1]}"
    RELEASE_DN2CPP_VER="${BASH_REMATCH[2]}"
    if [ -n "${DN2CPP_GODOT_FORK_VERSION:-}" ] && [ "$DN2CPP_GODOT_FORK_VERSION" != "$RELEASE_BASE_VER" ]; then
        echo "error: --version $1 conflicts with DN2CPP_GODOT_FORK_VERSION=$DN2CPP_GODOT_FORK_VERSION" >&2
        return 1
    fi
    godot_release_profile "$RELEASE_BASE_VER" || return 1
    # Also select this line in setup, staging and the packaged editor's gates.
    export DN2CPP_GODOT_FORK_VERSION="$RELEASE_BASE_VER"
}

# Contract keys, not a list of interchangeable ABIs. Require exactly one
# complete fingerprint set for the chosen line, including NativeFuncs.
godot_release_contract() {
    GODOT_PIN="$(cat "$FORK_PIN_EXPECTED")" || return 1
    GODOT_ABI_UC="$(awk '$2=="unmanaged_callbacks"{print $1}' "$ABI_EXPECTED")" || return 1
    GODOT_ABI_MC="$(awk '$2=="ManagedCallbacks.cs"{print $1}' "$ABI_EXPECTED")" || return 1
    GODOT_ABI_NF="$(awk '$2=="NativeFuncs.cs"{print $1}' "$ABI_EXPECTED")" || return 1
    if ! [[ "$GODOT_PIN" =~ ^[0-9a-f]{40}$ && "$GODOT_ABI_UC" =~ ^[0-9a-f]{64}$ \
            && "$GODOT_ABI_MC" =~ ^[0-9a-f]{64}$ && "$GODOT_ABI_NF" =~ ^[0-9a-f]{64}$ ]] \
            || [ "$(awk 'END {print NR}' "$ABI_EXPECTED")" != 3 ]; then
        echo "error: invalid Godot pin or ABI contract for $GODOT_FORK_SDK" >&2
        return 1
    fi
}

godot_release_editor_check() {
    case "$1" in
        "$GODOT_ENGINE_VERSION.stable.mono"|"$GODOT_ENGINE_VERSION.stable.mono."*) ;;
        *) echo "error: editor reports '$1', expected $GODOT_ENGINE_VERSION.stable.mono" >&2; return 1 ;;
    esac
}

# A reused --out contains unversioned metadata and a single SHA256SUMS.txt.
# Refuse a different cut before any one packager can overwrite its siblings.
godot_release_output_check() {  # OUT VERSION
    local file
    for file in "$1"/*.metadata; do
        [ -f "$file" ] || continue
        if [ "$(sed -n 's/^release_version=//p' "$file")" != "$2" ]; then
            echo "error: $file belongs to another release; use a separate --out" >&2
            return 1
        fi
    done
}

godot_release_manifest_check() {
    godot_release_contract || return 1
    gate_python - "$1" "$GODOT_FORK_SDK" "$GODOT_PIN" "$GODOT_ABI_UC" "$GODOT_ABI_MC" "$GODOT_ABI_NF" <<'PYCODE'
import json, sys
path, sdk, pin, uc, mc, nf = sys.argv[1:]
with open(path, encoding="utf-8") as source:
    manifest = json.load(source)
abi = {"unmanaged_callbacks": uc, "ManagedCallbacks.cs": mc, "NativeFuncs.cs": nf}
if (manifest.get("godot_sdk_version") != sdk or manifest.get("godot_pin") != pin
        or manifest.get("abi_fingerprint") != abi):
    raise SystemExit(f"{path}: toolchain Godot pin/ABI does not match {sdk}")
PYCODE
}
