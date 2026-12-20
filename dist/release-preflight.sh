#!/usr/bin/env bash
# Check the selected release environment before a self-host or editor build.
source "$(dirname "$0")/../gates/_common.sh"
source gates/_godot_release.sh

die() { printf 'error: %s\n' "$*" >&2; exit 1; }

if [ "$#" -lt 1 ] || [ "$#" -gt 2 ] ||
    { [ "$#" -eq 2 ] && [ "$2" != --with-gate-fixture ]; }; then
    printf 'usage: %s VERSION [--with-gate-fixture]\n' "$0" >&2
    exit 2
fi
release_version_split "$1"
case "$DN2CPP_OS" in
    macos|windows) ;;
    *) die "this preflight checks the macOS and Windows release hosts" ;;
esac

source gates/_godot_fork.sh
godot_release_contract
BASE_COMMIT="$GODOT_PIN"
FORK="${DN2CPP_GODOT_FORK_CLONE:-$(dirname "$PWD")/godot-dn2cpp}"
fork_head="$(git -C "$FORK" rev-parse --verify HEAD)" ||
    die "set DN2CPP_GODOT_FORK_CLONE to the release fork checkout"
fork_expected="$(git -C "$FORK" rev-parse --verify "refs/remotes/origin/$FORK_BRANCH")" ||
    die "fetch origin in the fork to get $FORK_BRANCH"
git -C "$FORK" merge-base --is-ancestor "$fork_head" "$fork_expected" ||
    die "the checked-out fork commit is not reachable from origin/$FORK_BRANCH"
fork_status="$(git -C "$FORK" status --porcelain --untracked-files=no)" ||
    die "could not check the fork working tree"
[ -z "$fork_status" ] || die "the selected fork contains uncommitted tracked changes"
godot_fork_source_check

android_select_ndk ||
    die "install Android NDK $DN2CPP_ANDROID_NDK_VERSION in the selected Android SDK, or set ANDROID_NDK_ROOT"
printf 'Android NDK: %s\n' "$ANDROID_NDK_ROOT"

if [ "$DN2CPP_OS" = windows ]; then
    version_dir="$GODOT_ENGINE_VERSION.stable.mono"
    release_template="$(godot_official_windows_template "$version_dir" release)"
    debug_template="$(godot_official_windows_template "$version_dir" debug)"
    godot_official_windows_template_check "$release_template" "$version_dir" "$BASE_COMMIT" \
        "official release Windows template"
    godot_official_windows_template_check "$debug_template" "$version_dir" "$BASE_COMMIT" \
        "official debug Windows template"
    if cmp -s "$release_template" "$debug_template"; then
        die "the official Windows release and debug templates must be distinct"
    fi
fi

if [ "${2:-}" = --with-gate-fixture ]; then
    source gates/_godot_dotnet.sh
    # This is the standalone fixture used by the gates, not the release fork.
    godot_dotnet_root_ok &&
        [ -x "$GODOT_DOTNET_EDITOR" ] && [ -x "$GODOT_DOTNET_TEMPLATE" ] ||
        die "the Godot .NET gate fixture is incomplete at $GODOT_DOTNET_ROOT; run gates/setup-godot-dotnet.sh here"
    godot_dotnet_pin_abi_check "$(cat gates/expected/godot-fork-pin.txt)" \
        gates/expected/godot-dotnet-abi.sha256
fi

# Select the unpacked input, not the frozen copy produced by editor packaging.
emsdk_version="$(pin_field "$EMSDK_PIN" version)"
sdk="${DN2CPP_EMSDK:-artifacts/emsdk/$emsdk_version-$(dn2cpp_host_tag)}"
[ -x "$sdk/emscripten/emcc" ] ||
    die "no release Emscripten SDK at $sdk; run gates/setup-emsdk.sh or fix DN2CPP_EMSDK"
export DN2CPP_EMSDK="$sdk"
dn2cpp_emsdk_resolve --no-bundled
if [ "$DN2CPP_OS" = macos ]; then
    web_python="$(command -v python3 || command -v python)" ||
        die "put Python 3.10 or later on PATH for Emscripten"
    "$web_python" -c 'import sys; sys.exit(sys.version_info < (3, 10))' ||
        die "Emscripten selects $web_python; put Python 3.10 or later first on PATH (DN2CPP_PYTHON alone does not select it)"
    printf 'Emscripten Python: %s\n' "$web_python"
fi
version_file="$sdk/emscripten/emscripten-version.txt"
got_version="$(LC_ALL=C tr -d '" \r\n' < "$version_file")" ||
    die "no Emscripten version file at $version_file"
[ "${got_version%-git}" = "$emsdk_version" ] ||
    die "Emscripten must be $emsdk_version, not $got_version"
# A surviving version stamp does not prove the sysroot actually links.
work="$(gate_tmpdir)"
gate_add_exit_hook 'rm -rf -- "$work"'
printf 'int main(void) { return 0; }\n' > "$work/probe.c"
run_with_watchdog 120 "$sdk/emscripten/emcc" "$work/probe.c" -o "$work/probe.js" ||
    die "the Web SDK at $sdk cannot link; repair DN2CPP_EMSDK or re-unpack the default with gates/setup-emsdk.sh --force"
[ -s "$work/probe.wasm" ] || die "Emscripten did not produce a WebAssembly binary"
printf 'Release preflight OK: %s\n' "$1"
