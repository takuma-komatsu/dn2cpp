#!/usr/bin/env bash
# Package the fork's macOS arm64 Release and Debug export templates in one ZIP.
# Godot looks for the exact godot_macos_<cfg>.arm64 name, and the dn2cpp backend
# does not cross-compile. Use the fork's engine, not an upstream universal slice:
# core runtime fixes must reach exported games as well as the editor.
#
# Usage:
#   dist/package-macos-template.sh --version V [options]
#     --version V   release version, e.g. 4.7.2-dn2cpp.18.0 (required)
#     --out DIR     asset directory (default: artifacts/release; 4.8: artifacts/release-4.8)
#     -h | --help
#
# Build the inputs with gates/setup-godot-fork.sh --macos-template-debug.
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
source "$SCRIPT_DIR/../gates/_common.sh"

VERSION=
OUT_DIR=

while [ $# -gt 0 ]; do
    case "$1" in
        --version) VERSION="$2"; shift 2 ;;
        --out)     OUT_DIR="$2"; shift 2 ;;
        -h|--help) awk 'NR > 1 && !/^#/ { exit } NR > 1 { print }' "$0"; exit 0 ;;
        *) echo "error: unknown argument: $1" >&2; exit 2 ;;
    esac
done

die() { echo "error: $*" >&2; exit 1; }

[ -n "$VERSION" ] || die "--version is required (e.g. --version 4.7.2-dn2cpp.18.0)"
source gates/_godot_release.sh
release_version_split "$VERSION" || exit 1
OUT_DIR="${OUT_DIR:-$RELEASE_OUT_DEFAULT}"
godot_release_output_check "$OUT_DIR" "$VERSION" || exit 1
source gates/_godot_fork.sh
BASE_VER="$GODOT_ENGINE_VERSION"
[ "$DN2CPP_OS" = macos ] && [ "$(uname -m)" = arm64 ] \
    || die "macOS arm64 is required to package and verify the templates"

echo "== packaging the macOS arm64 export templates: $VERSION =="
godot_fork_resolve || exit 1
FORK_HEAD="$(git -C "$FORK" rev-parse HEAD)"
BASE_COMMIT="$(godot_fork_base_commit)"
godot_fork_source_check
dirty="$(git -C "$FORK" status --porcelain --untracked-files=all)"
[ -z "$dirty" ] || die "the fork worktree must be clean to package its templates:
$dirty"
# SCons can read the ignored custom.py even when the tracked tree is clean.
if { [ -f "$FORK/custom.py" ] || [ -L "$FORK/custom.py" ]; } \
    && ! git -C "$FORK" ls-files --error-unmatch -- custom.py >/dev/null 2>&1; then
    die "untracked custom.py can change the fork template build"
fi
ENGINE_HASH="$(godot_fork_engine_hash)"
ENGINE_PROVENANCE="$(godot_fork_engine_provenance)"
echo "fork:  $FORK @ $FORK_HEAD ($ENGINE_PROVENANCE)"

release_template_bin() {
    printf '%s/%s\n' "$FORK" "$(godot_fork_template_executable macos arm64 "$1")"
}

for cfg in release debug; do
    bin="$(release_template_bin "$cfg")"
    stamped="$(head -1 "$bin.engine-hash" 2>/dev/null || true)"
    [ -x "$bin" ] && [ "$stamped" = "$ENGINE_HASH" ] \
        || die "$cfg template is missing or stale: $bin (engine ${stamped:-<no stamp>}, wanted $ENGINE_HASH)
       Build the pair: gates/setup-godot-fork.sh --macos-template-debug"
done
if cmp -s "$(release_template_bin release)" "$(release_template_bin debug)"; then
    die "the Release and Debug template executables are byte-identical"
fi

STAGE="$(gate_tmpdir)"
gate_add_exit_hook 'rm -rf "$STAGE"'
APP="$STAGE/macos_template.app"
MACOS_DIR="$APP/Contents/MacOS"
mkdir -p "$MACOS_DIR"
SKEL="$FORK/misc/dist/macos_template.app/Contents"
cp -R "$SKEL/Info.plist" "$SKEL/PkgInfo" "$SKEL/Resources" "$APP/Contents/"

for cfg in release debug; do
    bin="$MACOS_DIR/godot_macos_$cfg.arm64"
    cp "$(release_template_bin "$cfg")" "$bin"
    chmod +x "$bin"
    xattr -c "$bin"
    # The signature cannot depend on the template name or location in its ZIP.
    codesign --force --sign - --timestamp=none "$bin" \
        || die "failed to ad-hoc sign the $cfg template"
    codesign --verify --strict --verbose=2 "$bin" \
        || die "the $cfg template has an invalid code signature"
done

# Verify the actual distributed ZIP, including launchability after unpacking.
ASSET="godot-$VERSION-macos-arm64-template.zip"
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"
rm -f "$OUT_DIR/$ASSET"
(cd "$STAGE" && zip -qry "$OUT_DIR/$ASSET" macos_template.app)

entries="$(unzip -Z1 "$OUT_DIR/$ASSET" | grep '^macos_template.app/Contents/MacOS/[^/]' | sort)"
want="$(printf 'macos_template.app/Contents/MacOS/godot_macos_debug.arm64\nmacos_template.app/Contents/MacOS/godot_macos_release.arm64\n')"
[ "$entries" = "$want" ] || die "the archive's template binaries are not the two arm64 ones:
$entries"
RT="$(gate_tmpdir)"
gate_add_exit_hook 'rm -rf "$RT"'
unzip -q "$OUT_DIR/$ASSET" -d "$RT"
for cfg in release debug; do
    bin="$RT/macos_template.app/Contents/MacOS/godot_macos_$cfg.arm64"
    [ -x "$bin" ] || die "the unpacked godot_macos_$cfg.arm64 lost its executable bit"
    archs="$(lipo -archs "$bin")"
    [ "$archs" = arm64 ] || die "the unpacked godot_macos_$cfg.arm64 is '$archs', not arm64"
    codesign --verify --strict --verbose=2 "$bin" \
        || die "the unpacked godot_macos_$cfg.arm64 has an invalid code signature"
    exported="$RT/exported-$cfg"
    cp "$bin" "$exported"
    codesign --verify --strict --verbose=2 "$exported" \
        || die "the renamed godot_macos_$cfg.arm64 signature is bound to its template bundle"

    ver="$(first_line "$(run_with_watchdog 60 "$exported" --headless --version)")"
    case "$ver" in
        "$BASE_VER".stable.mono.custom_build.*) ;;
        *) die "the $cfg template reports '$ver', which is not a $BASE_VER .NET custom build" ;;
    esac
    # Cache reuse across managed-only changes is valid, but a binary from a
    # different engine tree may not ship even if its version or stamp matches.
    build="${ver##*.}"
    [[ "$build" =~ ^[0-9a-f]{7,40}$ ]] && git -C "$FORK" rev-parse --verify --quiet "$build^{commit}" >/dev/null \
        && git -C "$FORK" diff --quiet --no-ext-diff --no-textconv "$build" "$FORK_HEAD" -- "${FORK_OWNED[@]}" \
        || die "the $cfg template reports build $build, not from the current fork's engine sources"
    help="$(run_with_watchdog 60 "$exported" --headless --help)" \
        || die "could not read the $cfg template's CLI options"
    # This Godot option is only compiled into Debug (not template_release).
    if [[ "$help" == *--debug-collisions* ]]; then
        [ "$cfg" = debug ] || die "the Release template is a Debug build"
    else
        [ "$cfg" = release ] || die "the Debug template is not a Debug build"
    fi
    echo "$cfg: $ver ($archs)"
done
rm -rf "$RT"

ASSET_SHA="$(shasum -a 256 "$OUT_DIR/$ASSET")"
ASSET_SHA="${ASSET_SHA%% *}"

# Replace the row on a re-run, leaving the other release lanes alone.
SUMS="$OUT_DIR/SHA256SUMS.txt"
if [ -f "$SUMS" ]; then
    awk -v asset="$ASSET" '$2 != asset' "$SUMS" > "$SUMS.tmp"
    mv -f "$SUMS.tmp" "$SUMS"
fi
printf '%s  %s\n' "$ASSET_SHA" "$ASSET" >> "$SUMS"

cat > "$OUT_DIR/macos.metadata" <<EOF
asset=$ASSET
asset_sha256=$ASSET_SHA
architecture=arm64
base_pin=$BASE_COMMIT
engine_provenance=$ENGINE_PROVENANCE
fork_commit=$FORK_HEAD
release_version=$VERSION
EOF

echo "OK: $OUT_DIR/$ASSET ($ASSET_SHA)"
