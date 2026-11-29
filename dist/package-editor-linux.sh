#!/usr/bin/env bash
# Build a release archive from the freshly built fork and self-hosted CLI.
# Run on Ubuntu 24.04 x86_64. See docs/RELEASE.md.
source "$(dirname "$0")/../gates/_common.sh"
source "$(dirname "$0")/../gates/_godot_fork.sh"

die() { echo "error: $*" >&2; exit 1; }

VERSION= DN2CPP_PIN= OUT=artifacts/release
while [ "$#" -gt 0 ]; do
    case "$1" in
        --version|--dn2cpp-commit|--out)
            [ "$#" -ge 2 ] || die "$1 requires a value"
            case "$1" in
                --version) VERSION="$2" ;;
                --dn2cpp-commit) DN2CPP_PIN="$2" ;;
                --out) OUT="$2" ;;
            esac
            shift 2 ;;
        -h|--help)
            echo "Usage: dist/package-editor-linux.sh --version V --dn2cpp-commit SHA [--out DIR]"
            exit 0 ;;
        *) die "unknown argument: $1" ;;
    esac
done
[ -n "$VERSION" ] && [ -n "$DN2CPP_PIN" ] || die "--version and --dn2cpp-commit are required"
release_version_split "$VERSION" || exit 1
[ "$DN2CPP_OS" = linux ] && [ "$(uname -m)" = x86_64 ] \
    || die "the Linux release is built on Ubuntu 24.04 x86_64"
(
    . /etc/os-release
    [ "$ID" = ubuntu ] && [ "$VERSION_ID" = 24.04 ]
) || die "build on Ubuntu 24.04, not on a newer host with a newer libc"
command -v readelf >/dev/null || die "binutils (readelf) is required"

dn2cpp_commit_pin_resolve "$DN2CPP_PIN" || exit 1
godot_fork_pin_abi_check
FORK_HEAD="$(git -C "$FORK" rev-parse HEAD)"
# The release names the fork tree by its commit alone, and publication never
# inspects this host's fork. bin/ and export artifacts are untracked by design;
# untracked files under the managed-assembly sources are built in.
dirty="$(git -C "$FORK" status --porcelain --untracked-files=no)"
[ -z "$dirty" ] || die "the fork has uncommitted changes to tracked files; commit or stash them:
$dirty"
untracked="$(git -C "$FORK" ls-files --others --exclude-standard -- "${TOOLS_OWNED[@]}")"
[ -z "$untracked" ] || die "the fork has untracked managed-assembly sources; commit or remove them:
$untracked"
godot_fork_cache_fresh || die "$FORK_CACHE_WHY; run gates/setup-godot-fork.sh"
[ -x "$SELFHOST_BIN" ] && [ "$(cat "$(dirname "$SELFHOST_BIN")/dn2cpp.src-hash")" = "$(src_tree_hash)" ] \
    || die "missing or stale native CLI; run gates/selfhost-emit.sh"

TEMPLATE="$(godot_fork_desktop_template "$FORK_ROOT")"
ENGINE_PROVENANCE="$(godot_fork_engine_provenance)"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
stage_editor_toolchain "$FORK_GODOTSHARP" "$SELFHOST_BIN" "$OUT/package-linux.log" "$DN2CPP_PIN_COMMIT"

WORK="$(mktemp -d "$OUT/.editor-linux.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT
NAME=Godot-dn2cpp
PKG="$WORK/stage/$NAME"
mkdir -p "$PKG/templates"
cp -p "$FORK_EDITOR" "$PKG/$NAME"
cp -p "$TEMPLATE" "$PKG/templates/linux_template.x86_64"
cp -R "$FORK_GODOTSHARP" "$PKG/GodotSharp"
PY="$(resolve_python)"
$PY - "$PKG" <<'PY'
from pathlib import Path
import sys

root = Path(sys.argv[1]).resolve()
for link in root.rglob("*"):
    if link.is_symlink() and (link.readlink().is_absolute()
                              or not link.resolve(strict=True).is_relative_to(root)):
        raise SystemExit(f"non-portable symlink in the editor package: {link}")
PY
BUNDLE_EMCC="$($PY -c 'import json,sys; print(json.load(open(sys.argv[1]))["emcc_version"])' "$PKG/GodotSharp/Dn2Cpp/manifest.json")"
[ -n "$BUNDLE_EMCC" ] || die "the staged editor must include the Web toolchain"
# The publishing host compares this version with its Web template metadata.
for f in GodotSharp/Api/Release/GodotSharp.dll GodotSharp/Tools/GodotTools.dll \
    GodotSharp/Dn2Cpp/bin/dn2cpp GodotSharp/Dn2Cpp/manifest.json; do
    [ -f "$PKG/$f" ] || die "missing $f in the assembled editor"
done
compgen -G "$PKG/GodotSharp/Tools/nupkgs/Godot.NET.Sdk.*.nupkg" >/dev/null \
    || die "the assembled editor is missing its SDK NuGet package"
EDITOR_VERSION="$(first_line "$(run_with_watchdog 60 "$PKG/$NAME" --headless --version)")"
case "$EDITOR_VERSION" in
    "$RELEASE_BASE_VER".stable.mono*) ;;
    *) die "the editor reported '$EDITOR_VERSION', not $RELEASE_BASE_VER.stable.mono" ;;
esac
cat >"$PKG/RELEASE.txt" <<EOF
Godot-dn2cpp $VERSION
Linux x86_64; Ubuntu 24.04 LTS baseline
Fork: $FORK_HEAD
dn2cpp: $DN2CPP_PIN_COMMIT
Linux export: use templates/linux_template.x86_64 as the Release custom template.
EOF

ASSET="Godot-$VERSION-linux-x86_64.tar.gz"
# Preserve modes and normalize only archive metadata. Gzip omits its own clock.
epoch="$(git -C "$FORK" show -s --format=%ct HEAD)"
tar --sort=name --mtime="@$epoch" --owner=0 --group=0 --numeric-owner \
    -cf - -C "$WORK/stage" "$NAME" | gzip -n >"$WORK/$ASSET"
mkdir "$WORK/unpacked"
tar -xzf "$WORK/$ASSET" -C "$WORK/unpacked"
PKG="$WORK/unpacked/$NAME"
[ -x "$PKG/$NAME" ] && [ -x "$PKG/templates/linux_template.x86_64" ] \
    && [ -x "$PKG/GodotSharp/Dn2Cpp/bin/dn2cpp" ] || die "archive lost an executable mode"
[ "$(first_line "$(run_with_watchdog 60 "$PKG/$NAME" --headless --version)")" = "$EDITOR_VERSION" ] \
    || die "unpacked editor did not start"

# The staged SDK may include externally built executables and shared libraries.
# Require compatibility for the x86_64 ELF files that can load on this host.
$PY - "$PKG" <<'PY'
from pathlib import Path
import os
import re
import subprocess
import sys

for path in Path(sys.argv[1]).rglob("*"):
    if not path.is_file():
        continue
    with path.open("rb") as f:
        header = f.read(20)
    if header[:6] != b"\x7fELF\x02\x01" or header[18:20] != b"\x3e\x00":
        continue
    # A translated readelf renames the "Name:" field this parses.
    result = subprocess.check_output(["readelf", "--version-info", "--wide", path],
                                     text=True, env=dict(os.environ, LC_ALL="C"))
    versions = set(re.findall(r"\bName: GLIBC_(\d+(?:\.\d+)+)\b", result))
    for version in versions:
        if tuple(map(int, version.split("."))) > (2, 39):
            raise SystemExit(f"{path} requires glibc {version}, above Ubuntu 24.04's 2.39")
PY

# Use the unpacked editor, toolchain and template with the real desktop export
# gate. Supporting provenance markers stay in temporary files, not the archive.
SMOKE_ROOT="$WORK/smoke"
mkdir "$SMOKE_ROOT"
for name in pin.txt fork_head.txt clone.txt template.txt; do
    cp "$FORK_ROOT/$name" "$SMOKE_ROOT/$name"
done
ln -s "$(cd "$FORK_ROOT" && pwd)/nuget" "$SMOKE_ROOT/nuget"
printf '%s\n' "$PKG/$NAME" >"$SMOKE_ROOT/editor.txt"
printf '%s\n' "$ENGINE_PROVENANCE" >"$SMOKE_ROOT/linux_template.x86_64.provenance"
ln -s "$PKG/templates/linux_template.x86_64" "$SMOKE_ROOT/linux_template.x86_64"
cp "$FORK_EDITOR.engine-hash" "$PKG/$NAME.engine-hash"
DN2CPP_GODOT_FORK_ROOT="$SMOKE_ROOT" DN2CPP_GATE_CACHE=0 DN2CPP_REQUIRE_ALL=1 \
    bash gates/build-and-run-godot-editor-export.sh >"$OUT/editor-linux-smoke.log" 2>&1 \
    || { tail -35 "$OUT/editor-linux-smoke.log" >&2; die "unpacked editor export failed"; }

# The gate restages the bundle; ensure it exercised the same staged content.
tar -xOzf "$WORK/$ASSET" "$NAME/GodotSharp/Dn2Cpp/manifest.json" >"$WORK/archived.manifest"
cmp -s "$WORK/archived.manifest" "$PKG/GodotSharp/Dn2Cpp/manifest.json" \
    || die "export smoke changed the archived toolchain manifest"
dn2cpp_root="$PKG/GodotSharp/Dn2Cpp"
sha="$(sha256sum "$WORK/$ASSET" | awk '{print $1}')"
$PY - "$dn2cpp_root" "$DN2CPP_PIN_COMMIT" >"$WORK/toolchain.metadata" <<'PY'
import json, sys
from pathlib import Path

root = Path(sys.argv[1])
def read(path):
    return json.loads((root / path).read_text(encoding="utf-8"))

manifest = read("manifest.json")
if manifest["dn2cpp_commit"] != sys.argv[2]:
    raise SystemExit("the unpacked toolchain does not match the pinned dn2cpp commit")
axes = sorted(p.name for p in (root / "prebuilt").iterdir() if p.is_dir())
if "host" not in axes or "web-wasm32" not in axes:
    raise SystemExit("the unpacked toolchain is missing the host or Web prebuilt runtime")
tools = read("buildtools/buildtools.json")
sdk = read("emsdk/emsdk.json")
for key, value in {
    "dn2cpp_commit": sys.argv[2],
    "corelib_framework": manifest["corelib_framework"],
    "toolchain_content_hash": manifest["content_hash"],
    "prebuilt_axes": " ".join(axes),
    "cmake_version": tools["cmake_version"],
    "ninja_version": tools["ninja_version"],
    "node_version": sdk["node_version"],
}.items():
    if not value or "\n" in value:
        raise SystemExit(f"invalid toolchain metadata: {key}")
    print(f"{key}={value}")
PY
cat >"$WORK/editor-linux.metadata" <<EOF
release_version=$VERSION
asset=$ASSET
asset_sha256=$sha
fork_commit=$FORK_HEAD
base_pin=$BASE_COMMIT
engine_provenance=$ENGINE_PROVENANCE
editor_version_string=$EDITOR_VERSION
emcc=$BUNDLE_EMCC
EOF
cat "$WORK/toolchain.metadata" >>"$WORK/editor-linux.metadata"
mv -f "$WORK/$ASSET" "$OUT/$ASSET"
mv -f "$WORK/editor-linux.metadata" "$OUT/editor-linux.metadata"
printf 'OK: %s (sha256 %s)\n' "$OUT/$ASSET" "$sha"
