#!/usr/bin/env bash
# The gate that drives the release scripts' REFUSALS, over synthetic inputs.
#
# A release cut is hand-run, on two hosts, a few times a year — so its checks are
# the code in this repository least likely to be executed before it is needed,
# and every one of them is an error path nobody sees until the day it matters. A
# check that has never been seen to fail is not a check. This runs each one
# against inputs built to break it, and asserts the message it produces: exit
# status alone would still pass a refusal that lost the sentence naming the
# remedy, which is the half a reader at 2am actually needs.
#
# It builds nothing, transpiles nothing and reaches no network, so it can never
# `gate_skip` and deliberately takes no result cache — the same reasoning as
# gates/build-and-run-doc-claims.sh, whose shape this copies.
#
# Four fixtures, because the subjects ask different questions:
#   * a throwaway git repository for `dn2cpp_commit_pin_resolve`, which asks
#     about the tree it is run in. Asking it about THIS tree would mean dirtying
#     the tree the rest of the suite is hashing, and would answer differently
#     depending on whether the developer had uncommitted work.
#   * a directory holding a file called `dn2cpp` and a stamp beside it, for
#     `dn2cpp_pin_bin_assert` — which compares two arguments and reads nothing
#     ambient, which is what lets a fixture supply both sides.
#   * a synthetic artifacts directory of `<lane>.metadata` + empty assets for
#     dist/release-github.sh, whose agreement checks read nothing else.
#   * a complete synthetic release with stubbed git and gh views, which reaches
#     uploaded-lane verification and the notes renderer without network access.
#
# The first `gh` stub belongs to the cross-lane fixture, not the operator's
# environment: section 1 of the release script demands an authenticated gh, and
# every arm in section 4 dies before a release is read. A stub that refuses
# everything else keeps that true — an arm that runs too far fails loudly here
# instead of reaching GitHub from a gate.
source "$(dirname "$0")/_common.sh"

FAILS=0
CHECKS=0
ok()  { CHECKS=$((CHECKS + 1)); printf '  ok    %s\n' "$1"; }
bad() { CHECKS=$((CHECKS + 1)); FAILS=$((FAILS + 1)); printf '  FAIL  %s\n' "$1" >&2; }

WORK="$(gate_tmpdir)"
gate_add_exit_hook 'rm -rf "$WORK"'

# refused LABEL RC OUTPUT NEEDLE... — the run must have failed AND said each
# needle. Both halves matter: a refusal is a status and a sentence, and the
# sentence is the part that rots.
refused() {
    local label="$1" rc="$2" out="$3"; shift 3
    if [ "$rc" -eq 0 ]; then
        bad "$label: the run succeeded; nothing refused it"
        printf '%s\n' "$out" | sed 's/^/        | /' >&2
        return
    fi
    local needle missing=
    for needle in "$@"; do
        case "$out" in *"$needle"*) ;; *) missing="$missing
        missing: $needle" ;; esac
    done
    if [ -n "$missing" ]; then
        bad "$label: refused, but not in the words that tell the operator what to do:$missing"
        printf '%s\n' "$out" | sed 's/^/        | /' >&2
    else
        ok "$label"
    fi
}

# ── 1/5 the pin resolver's arms ──────────────────────────────────────────────
echo "== 1/5 dn2cpp_commit_pin_resolve — against a throwaway repository =="
FIX="$WORK/pinrepo"
mkdir -p "$FIX/src" "$FIX/runtime" "$FIX/third_party"
# src_tree_hash enumerates exactly these three, and a git checkout is its own
# precondition; one file apiece is all the fixture owes it.
for d in src runtime third_party; do printf 'x\n' > "$FIX/$d/a.txt"; done

# Everything ambient that can reach a throwaway repository is neutralised here,
# and it is the CLASS rather than the variable that last bit us: the hooks a
# global core.hooksPath supplies, the hooks (and more) a global init.templateDir
# would install as the repo is created, a global gitignore that could hide the
# fixture's own files from `add -A`, and identity + signing. Each of them fails
# the FIXTURE and would be read as a failure of the subject.
#
# `status.showUntrackedFiles` is deliberately NOT neutralised. The fixture must
# see what the operator's git sees — that setting is the subject of an arm below,
# and a fixture immune to it could not speak for the resolver at all.
mkdir -p "$WORK/nohooks" "$WORK/notemplate"
# An empty file, not /dev/null: git for Windows maps that to nul and refuses it.
: > "$WORK/noexcludes"
fixture_git() {
    git -C "$FIX" \
        -c core.hooksPath="$WORK/nohooks" \
        -c core.excludesFile="$WORK/noexcludes" \
        -c user.name=dn2cpp -c user.email=dn2cpp@invalid \
        -c commit.gpgsign=false "$@"
}
git init -q --template="$WORK/notemplate" "$FIX"
fixture_commit() {
    fixture_git add -A
    fixture_git commit -q -m "$1"
}
fixture_commit one
printf 'y\n' > "$FIX/src/b.txt"
fixture_commit two
FIX_HEAD="$(fixture_git rev-parse HEAD)"
FIX_PREV="$(fixture_git rev-parse HEAD~1)"

# pin_try PIN — the resolver run inside the fixture. A subshell for the cd, so
# the gate's own working directory (the repo root _common.sh moved us to) is
# what every other section still sees.
pin_try() {
    PIN_OUT="$( cd "$FIX" && dn2cpp_commit_pin_resolve "$1" 2>&1 \
                && printf 'RESOLVED=%s\n' "$DN2CPP_PIN_COMMIT" )" && PIN_RC=0 || PIN_RC=$?
}

pin_try 0123456789012345678901234567890123456789
refused "a commit the repository does not have" "$PIN_RC" "$PIN_OUT" \
    "is not a commit in this repository" "git fetch origin"

pin_try "$FIX_PREV"
refused "a real commit that is not HEAD" "$PIN_RC" "$PIN_OUT" \
    "but this tree is at $FIX_HEAD" "git checkout $FIX_PREV"

pin_try "$FIX_HEAD"
if [ "$PIN_RC" -eq 0 ] && [ "$PIN_OUT" = "RESOLVED=$FIX_HEAD" ]; then
    ok "HEAD on a clean tree resolves to the full sha"
else
    bad "HEAD on a clean tree was refused, or resolved to something else: rc=$PIN_RC out='$PIN_OUT'"
fi

printf 'edited\n' >> "$FIX/src/a.txt"
pin_try "$FIX_HEAD"
refused "an uncommitted edit to a tracked file" "$PIN_RC" "$PIN_OUT" \
    "the working tree is not $FIX_HEAD" " M src/a.txt" "Commit or stash them"
fixture_git checkout -q -- src/a.txt

printf 'stray\n' > "$FIX/src/stray.txt"
pin_try "$FIX_HEAD"
refused "an untracked file the compiler would read" "$PIN_RC" "$PIN_OUT" \
    "the working tree is not $FIX_HEAD" "?? src/stray.txt"

# The same file, in a repository configured to not mention untracked files. The
# setting is the fixture's own, not the host's: a `git status --porcelain` that
# does not say --untracked-files reads this tree as clean, and the pin would then
# vouch for a commit whose content was never built. Nothing else here would
# notice — the arm above stays green on a machine whose git is configured the
# ordinary way, which is how this reached a review in the first place.
fixture_git config status.showUntrackedFiles no
pin_try "$FIX_HEAD"
refused "an untracked file, in a repo configured to hide untracked files" \
    "$PIN_RC" "$PIN_OUT" "the working tree is not $FIX_HEAD" "?? src/stray.txt"
fixture_git config --unset status.showUntrackedFiles
rm -f "$FIX/src/stray.txt"

# ── 2/5 the pinned bundle's own CLI ──────────────────────────────────────────
# The tree being the pinned commit says nothing about a binary built elsewhere,
# and under --dn2cpp-bin the stamp beside it is the only witness. Driven against
# a fixture rather than the real artifacts/: asking about the real one needs this
# tree to be clean AND at the pin, which a suite run cannot promise — and an
# assertion that runs only when it happens to be both is the fail-open shape.
echo "== 2/5 dn2cpp_pin_bin_assert — a named binary's stamp =="
BINFIX="$WORK/bin"
mkdir -p "$BINFIX"
: > "$BINFIX/dn2cpp"
PIN_SHA=1111111111111111111111111111111111111111

bin_try() {
    BIN_OUT="$(dn2cpp_pin_bin_assert "$BINFIX/dn2cpp" "$1" "$PIN_SHA" 2>&1)" && BIN_RC=0 || BIN_RC=$?
}

printf 'abc123\n' > "$BINFIX/dn2cpp.src-hash"
bin_try abc123
if [ "$BIN_RC" -eq 0 ] && [ -z "$BIN_OUT" ]; then
    ok "a binary stamped with the sources now in the tree"
else
    bad "a matching stamp was refused: rc=$BIN_RC out='$BIN_OUT'"
fi

bin_try def456
refused "a binary stamped with other sources" "$BIN_RC" "$BIN_OUT" \
    "was not built from dn2cpp $PIN_SHA" "stamped abc123 != def456" \
    "gates/selfhost-emit.sh"

rm -f "$BINFIX/dn2cpp.src-hash"
bin_try abc123
refused "a binary with no stamp at all (provenance unknown, not a pass)" \
    "$BIN_RC" "$BIN_OUT" "stamped <no stamp> != abc123"

# The three arms above prove the helper; this proves it is still WIRED. By name
# and not by execution, because reaching that line for real needs this tree
# clean and at the pin — the condition the section header refuses to depend on.
# Deleting the call is otherwise invisible here: the arms would stay green over
# a pinned bundle that had stopped asking about its own binary.
if grep -q '^    dn2cpp_pin_bin_assert "\$DN2CPP_BIN"' dist/package-toolchain.sh; then
    ok "dist/package-toolchain.sh's pinned arm still calls it"
else
    bad "dist/package-toolchain.sh no longer calls dn2cpp_pin_bin_assert on its --dn2cpp-bin — a pinned bundle would carry an unvouched-for CLI"
fi

# ── 3/5 the editor packagers demand a pin at all ─────────────────────────────
# The arm that makes the rest reachable: without the flag there is no pin to
# verify, and the metadata falls back to whatever HEAD said. Both scripts exit
# on it before touching a fork, a host check or a file, so this costs nothing
# and runs on either host.
echo "== 3/5 the editor packagers' required --dn2cpp-commit =="
# This fixture exercises both channels regardless of the caller's fork.
unset DN2CPP_GODOT_FORK_VERSION
source gates/_godot_release.sh
V=4.7.2-dn2cpp.18.1
EDITOR=4.7.2
CHANNEL=false
BRANCH=dn2cpp/main
for lane in macos windows; do
    out="$(bash "dist/package-editor-$lane.sh" --version "$V" 2>&1)" && rc=0 || rc=$?
    case "$lane" in
        macos)   hint='$(git rev-parse HEAD)' ;;
        windows) hint='editor-macos.metadata' ;;
    esac
    refused "dist/package-editor-$lane.sh without --dn2cpp-commit" "$rc" "$out" \
        "--dn2cpp-commit is required" "$hint"
done

# ── 4/5 dist/release-github.sh's cross-lane agreement ────────────────────────
echo "== 4/5 dist/release-github.sh — one value per release, across the lanes =="
STUB="$WORK/stub"
mkdir -p "$STUB"
cat > "$STUB/gh" <<'STUBEOF'
#!/bin/sh
if [ "$1 $2" = "auth status" ]; then echo "stub gh: authenticated"; exit 0; fi
echo "stub gh: this gate's arms must die before any release is read; got: gh $*" >&2
exit 1
STUBEOF
chmod +x "$STUB/gh"

PRISTINE="$WORK/release-pristine"
REL="$WORK/release"
mkdir -p "$PRISTINE"
FORK_SHA=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
BASE_SHA="$(cat gates/expected/godot-fork-pin.txt)"
DN2_SHA=cccccccccccccccccccccccccccccccccccccccc
WEB_RELEASE_NAME=godot_web_release.zip
WEB_DEBUG_NAME=godot_web_debug.zip
printf 'web release template fixture\n' > "$WORK/$WEB_RELEASE_NAME"
printf 'web debug template fixture\n' > "$WORK/$WEB_DEBUG_NAME"
WEB_RELEASE_SHA="$(shasum -a 256 "$WORK/$WEB_RELEASE_NAME" | awk '{print $1}')"
WEB_DEBUG_SHA="$(shasum -a 256 "$WORK/$WEB_DEBUG_NAME" | awk '{print $1}')"
gate_python -c 'pass' >/dev/null
lane_asset_name() {
    case "$1" in
        editor-macos)   printf 'Godot-%s-macos-arm64.zip\n' "$V" ;;
        editor-windows) printf 'Godot-%s-windows-x86_64.zip\n' "$V" ;;
        editor-linux)   printf 'Godot-%s-linux-x86_64.tar.gz\n' "$V" ;;
        web)            printf 'godot-%s-web-templates.zip\n' "$V" ;;
        macos)          printf 'Godot-%s-macos-template.zip\n' "$V" ;;
    esac
}
# git diff in the fixture returns no changes. Calculate the fingerprint
# independently, using the pin the release is expected to enforce.
write_lanes() {
PROVENANCE="engine=$(printf 'base %s\n' "$BASE_SHA" | shasum -a 256 | cut -c1-16) base=$BASE_SHA"
# The keys are the lane table's own demand (dist/release-github.sh, lane_row):
# section 2 requires every one of them non-empty before an agreement is asked.
for lane in editor-macos editor-windows editor-linux web macos; do
    asset="$(lane_asset_name "$lane")"
    if [ "$lane" = web ]; then
        # Web is likewise a nested pair; release validation checks its exact
        # member set and hashes, not merely the outer digest.
        gate_python - "$PRISTINE/$asset" "$WORK/$WEB_RELEASE_NAME" "$WEB_RELEASE_NAME" \
                "$WORK/$WEB_DEBUG_NAME" "$WEB_DEBUG_NAME" <<'PY'
import sys
import zipfile

archive, release_path, release_name, debug_path, debug_name = sys.argv[1:]
with zipfile.ZipFile(archive, "w", zipfile.ZIP_STORED) as z:
    z.write(release_path, release_name)
    z.write(debug_path, debug_name)
PY
    else
        : > "$PRISTINE/$asset"
    fi
    sha="$(shasum -a 256 "$PRISTINE/$asset" | awk '{print $1}')"
    {
        printf 'release_version=%s\nasset=%s\nasset_sha256=%s\n' "$V" "$asset" "$sha"
        printf 'fork_commit=%s\nbase_pin=%s\nengine_provenance=%s\n' "$FORK_SHA" "$BASE_SHA" "$PROVENANCE"
        case "$lane" in
            editor-*)
                printf 'editor_version_string=%s.stable.mono\ndn2cpp_commit=%s\n' "$EDITOR" "$DN2_SHA"
                printf 'toolchain_content_hash=stubhash\ncorelib_framework=10.0.0\n'
                printf 'prebuilt_axes=host\ncmake_version=0.0.0\nninja_version=0.0.0\nnode_version=0.0.0\n'
                if [ "$lane" = editor-linux ]; then
                    printf 'emcc=stub emcc 6.0.5-git (abcdef)\n'
                fi ;;
            web)
                printf 'flavor=stock\nemcc=stub emcc 6.0.5-git (abcdef)\nemsdk_version=6.0.5\n'
                printf 'release_template=%s\nrelease_template_sha256=%s\n' "$WEB_RELEASE_NAME" "$WEB_RELEASE_SHA"
                printf 'debug_template=%s\ndebug_template_sha256=%s\n' "$WEB_DEBUG_NAME" "$WEB_DEBUG_SHA" ;;
        esac
    } > "$PRISTINE/$lane.metadata"
done
( cd "$PRISTINE" && for lane in editor-macos editor-windows editor-linux web macos; do
    asset="$(lane_asset_name "$lane")"
    sha="$(shasum -a 256 "$asset")"
    printf '%s  %s\n' "${sha%% *}" "$asset"
done > SHA256SUMS.txt )
}
write_lanes

# meta_set FILE KEY VALUE — rewrite one key in place, the whole file through awk
# so no other line can be reformatted by the edit.
meta_set() {
    awk -F= -v k="$2" -v v="$3" '$1 == k { print k "=" v; next } { print }' "$1" > "$1.new"
    mv -f "$1.new" "$1"
}

meta_drop() {
    awk -F= -v k="$2" '$1 != k' "$1" > "$1.new"
    mv -f "$1.new" "$1"
}

# rel_try — the release script over $REL, restored from pristine first, with the
# caller's `meta_set` edits applied in between.
rel_reset() { rm -rf "$REL"; cp -R "$PRISTINE" "$REL"; }
rel_try() {
    REL_OUT="$(PATH="$STUB:$PATH" bash dist/release-github.sh --dry-run \
        --version "$V" --prev-version 4.7.1-dn2cpp.3 --out "$REL" \
        --lane editor-macos --lane editor-windows --lane editor-linux --lane web --lane macos 2>&1)" \
        && REL_RC=0 || REL_RC=$?
}

# The positive control, and the only arm that must NOT be refused here: the
# lanes agree, so the run walks past every agreement check and dies further
# down, on a fork commit no clone has. Without this arm the four below would
# all pass on a script that refused everything.
rel_reset
rel_try
if [ "$REL_RC" -ne 0 ] && [[ "$REL_OUT" != *disagree* ]] \
        && [[ "$REL_OUT" == *"-- engine_provenance:"* ]]; then
    ok "lanes that agree walk past every agreement check"
else
    bad "agreeing lanes did not get past the agreement checks: rc=$REL_RC"
    printf '%s\n' "$REL_OUT" | sed 's/^/        | /' >&2
fi

REL_OUT="$(PATH="$STUB:$PATH" bash dist/release-github.sh --dry-run \
    --version "$V" --prev-version 4.7.1-dn2cpp.3 --out "$REL" \
    --lane windows 2>&1)" && REL_RC=0 || REL_RC=$?
refused "the retired Windows template lane" "$REL_RC" "$REL_OUT" \
    "unknown lane 'windows'" "editor-macos editor-windows editor-linux web macos"

wrong_inner_sha=eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee
printf 'unexpected archive entry\n' > "$WORK/unexpected.txt"
# Web exposes the same pair contract, with stock flavor as an additional public
# invariant. Each malformed nested archive must fail before ambient git state.
for key in flavor release_template release_template_sha256 \
        debug_template debug_template_sha256; do
    rel_reset
    meta_drop "$REL/web.metadata" "$key"
    rel_try
    refused "Web template metadata without $key" "$REL_RC" "$REL_OUT" \
        "web.metadata carries no '$key=' value"
done

rel_reset
meta_set "$REL/web.metadata" flavor cri
rel_try
refused "a non-stock public Web bundle" "$REL_RC" "$REL_OUT" \
    "web.metadata says flavor=cri" "must be stock"

rel_reset
meta_set "$REL/web.metadata" debug_template "$WEB_RELEASE_NAME"
rel_try
refused "Web metadata that names one inner ZIP for both configurations" \
    "$REL_RC" "$REL_OUT" \
    "names '$WEB_RELEASE_NAME' as both the release and debug template"

rel_reset
meta_set "$REL/web.metadata" debug_template_sha256 "$WEB_RELEASE_SHA"
rel_try
refused "Web metadata that gives both configurations the same bytes" \
    "$REL_RC" "$REL_OUT" \
    "release and debug templates the same sha256: $WEB_RELEASE_SHA"

rel_reset
meta_set "$REL/web.metadata" release_template unexpected-web-release.zip
rel_try
refused "Web metadata with a noncanonical release entry name" \
    "$REL_RC" "$REL_OUT" \
    "names release template 'unexpected-web-release.zip'" \
    "expected godot_web_release.zip"

rel_reset
meta_set "$REL/web.metadata" debug_template unexpected-web-debug.zip
rel_try
refused "Web metadata with a noncanonical debug entry name" \
    "$REL_RC" "$REL_OUT" \
    "names debug template 'unexpected-web-debug.zip'" \
    "expected godot_web_debug.zip"

rel_reset
meta_set "$REL/web.metadata" release_template_sha256 "$wrong_inner_sha"
rel_try
refused "a Web archive whose entry hash differs from metadata" \
    "$REL_RC" "$REL_OUT" \
    "$WEB_RELEASE_NAME hashes to $WEB_RELEASE_SHA, metadata says $wrong_inner_sha"

rel_reset
web_asset="$(lane_asset_name web)"
gate_python - "$REL/$web_asset" "$WORK/unexpected.txt" <<'PY'
import sys
import zipfile

with zipfile.ZipFile(sys.argv[1], "a", zipfile.ZIP_STORED) as z:
    z.write(sys.argv[2], "unexpected.txt")
PY
rel_try
refused "a Web archive with an undeclared entry" "$REL_RC" "$REL_OUT" \
    "entries are" "unexpected.txt" "expected exactly"

rel_reset
meta_set "$REL/editor-windows.metadata" dn2cpp_commit dddddddddddddddddddddddddddddddddddddddd
rel_try
refused "two editors, two dn2cpp commits" "$REL_RC" "$REL_OUT" \
    "disagree on dn2cpp_commit" \
    "editor-macos.metadata: dn2cpp_commit=$DN2_SHA" \
    "dist/package-editor-windows.sh --version $V --dn2cpp-commit"

rel_reset
meta_set "$REL/web.metadata" engine_provenance "another engine"
rel_try
refused "two engine trees" "$REL_RC" "$REL_OUT" \
    "disagree on engine_provenance" "dist/package-web-template.sh --version $V"

rel_reset
meta_set "$REL/macos.metadata" base_pin eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee
rel_try
refused "two upstream base pins" "$REL_RC" "$REL_OUT" \
    "disagree on base_pin" "dist/package-macos-template.sh --version $V"

rel_reset
meta_set "$REL/editor-windows.metadata" corelib_framework 9.9.9
rel_try
refused "two .NET SDKs" "$REL_RC" "$REL_OUT" \
    "disagree on corelib_framework" "re-package the stale one"

# ── 5/5 uploaded lanes and the simplified public notes ───────────────────────
# This fixture reaches the read-only GitHub view and renderer. git supplies the
# two repository identities the release script asks about; gh serves one
# release, a draft unless the arm sets FULL_DRAFT, with its asset digests and
# its body. Any command outside that read-only vocabulary is a gate failure, so
# --dry-run cannot accidentally mutate external state.
echo "== 5/5 dist/release-github.sh — uploaded lanes and public-note bindings =="
FULL_STUB="$WORK/full-stub"
FULL_FORK_ROOT="$WORK/full-fork-root"
FULL_FORK="$WORK/full-fork"
FULL_BODY="$WORK/release-body.md"
mkdir -p "$FULL_STUB" "$FULL_FORK_ROOT" "$FULL_FORK/modules/mono/mono_gd"
: > "$FULL_FORK/modules/mono/mono_gd/gd_mono.cpp"
printf '%s\n' "$FULL_FORK" > "$FULL_FORK_ROOT/clone.txt"

cat > "$FULL_STUB/git" <<'GITEOF'
#!/bin/sh
repo=dn2cpp
if [ "$1" = -C ]; then
    repo="$2"
    shift 2
fi
case "$1" in
    rev-parse)
        if [ "$repo" = "$TEST_FORK_DIR" ] && [ "$#" = 4 ] \
            && [ "$2" = --verify ] && [ "$3" = --quiet ] \
            && [ "${4#refs/tags/}" = "$4" ]; then
            printf '%s\n' "${4%^{commit\}}"
            exit 0
        fi
        case "$*" in
            *refs/tags/*) exit 1 ;;
            *--short*)
                if [ "$repo" = "$TEST_FORK_DIR" ]; then
                    printf '%.7s\n' "$TEST_FORK_SHA"
                else
                    printf '%.7s\n' "$TEST_DN2_SHA"
                fi ;;
            *)
                if [ "$repo" = "$TEST_FORK_DIR" ]; then
                    printf '%s\n' "$TEST_FORK_SHA"
                else
                    printf '%s\n' "$TEST_DN2_SHA"
                fi ;;
        esac ;;
    status|diff) exit 0 ;;
    merge-base) exit 0 ;;
    ls-remote)
        case " $* " in
            *' --tags '*) exit 0 ;;
            *" refs/heads/$TEST_FORK_BRANCH "*)
                printf '%s\trefs/heads/%s\n' "$TEST_FORK_SHA" "$TEST_FORK_BRANCH" ;;
            *' refs/heads/main '*)
                printf '%s\trefs/heads/main\n' "$TEST_DN2_SHA" ;;
            *)
                echo "stub git: unsupported ls-remote: $*" >&2
                exit 1 ;;
        esac ;;
    *)
        echo "stub git: this dry-run must not execute: git $*" >&2
        exit 1 ;;
esac
GITEOF

cat > "$FULL_STUB/gh" <<'GHEOF'
#!/bin/sh
if [ "$1 $2" = "auth status" ]; then
    echo "stub gh: authenticated"
    exit 0
fi
if [ "$1 $2" != "release view" ]; then
    echo "stub gh: this dry-run must only view the release; got: gh $*" >&2
    exit 1
fi
[ "$TEST_RELEASE_EXISTS" = true ] || exit 1
case " $* " in
    *' --json targetCommitish '*) printf '%s\n' "$TEST_RELEASE_TARGET" ;;
    *' --json isPrerelease '*) printf '%s\n' "$TEST_PRERELEASE" ;;
    *' --json isDraft '*) printf '%s\n' "$TEST_RELEASE_DRAFT" ;;
    *' --json assets '*)
        while IFS= read -r row; do
            hash="${row%%  *}"
            name="${row#*  }"
            if [ "${TEST_BAD_DIGEST_ASSET:-}" = "$name" ]; then
                hash=ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff
            fi
            printf '%s\tsha256:%s\n' "$name" "$hash"
        done < "$TEST_RELEASE_DIR/SHA256SUMS.txt" ;;
    *' --json body '*)
        cat "$TEST_RELEASE_BODY" ;;
    *) exit 0 ;;
esac
GHEOF
chmod +x "$FULL_STUB/git" "$FULL_STUB/gh"

public_body_write() {
    {
        printf 'engine provenance: %s\n' "$PROVENANCE"
        printf 'dn2cpp commit: %s\n' "$DN2_SHA"
        printf 'Web emcc: stub emcc 6.0.5-git (abcdef)\n'
        printf 'Web Emscripten: 6.0.5\n'
        printf 'macOS template fork: %s\n' "$FORK_SHA"
    } > "$FULL_BODY"
}

public_body_drop() {
    grep -vF "$1" "$FULL_BODY" > "$FULL_BODY.new" || true
    mv -f "$FULL_BODY.new" "$FULL_BODY"
}

full_reset() {
    rel_reset
    # macos is an uploaded-only lane: its checksum row and metadata remain here,
    # but only GitHub's digest can speak for the absent asset bytes. Web stays
    # local so the same fixture also exercises shasum and lane_zip validation.
    rm -f "$REL/$(lane_asset_name macos)"
    public_body_write
    FULL_BAD_DIGEST=
    FULL_DRAFT=true
    FULL_EXISTS=true
    FULL_PRE="$CHANNEL"
    FULL_TARGET="$FORK_SHA"
    FULL_LANES=(--uploaded-lane editor-macos --uploaded-lane editor-windows
                --lane editor-linux --uploaded-lane web --uploaded-lane macos)
}

# full_without_linux — a release whose lanes, metadata and checksum rows are
# the four other than editor-linux.
full_without_linux() {
    local asset
    asset="$(lane_asset_name editor-linux)"
    rm -f "$REL/editor-linux.metadata" "$REL/$asset"
    awk -v n="$asset" '$2 != n' "$REL/SHA256SUMS.txt" > "$REL/SHA256SUMS.txt.new"
    mv -f "$REL/SHA256SUMS.txt.new" "$REL/SHA256SUMS.txt"
    FULL_LANES=(--uploaded-lane editor-macos --uploaded-lane editor-windows
                --uploaded-lane web --uploaded-lane macos)
}

full_try() {
    FULL_OUT="$(TEST_FORK_DIR="$FULL_FORK" TEST_FORK_SHA="$FORK_SHA" \
        TEST_FORK_BRANCH="$BRANCH" TEST_PRERELEASE="$FULL_PRE" TEST_RELEASE_EXISTS="$FULL_EXISTS" \
        TEST_DN2_SHA="$DN2_SHA" TEST_RELEASE_DIR="$REL" \
        TEST_RELEASE_BODY="$FULL_BODY" TEST_BAD_DIGEST_ASSET="$FULL_BAD_DIGEST" \
        TEST_RELEASE_DRAFT="$FULL_DRAFT" TEST_RELEASE_TARGET="$FULL_TARGET" \
        DN2CPP_GODOT_FORK_ROOT="$FULL_FORK_ROOT" \
        DN2CPP_GODOT_FORK_CLONE="$FULL_FORK" PATH="$FULL_STUB:$PATH" \
        bash dist/release-github.sh --dry-run --version "$V" \
        --prev-version 4.7.1-dn2cpp.3 --out "$REL" "${FULL_LANES[@]}" "$@" 2>&1)" \
        && FULL_RC=0 || FULL_RC=$?
}

# Values retained in metadata for packaging and tag integrity are intentionally
# absent from the public body. Make the host-local ones differ as well: if the
# uploaded check regresses to all required keys, this positive control fails.
full_reset
meta_set "$REL/editor-macos.metadata" editor_version_string 4.7.2.stable.mono.macos
meta_set "$REL/editor-windows.metadata" editor_version_string 4.7.2.stable.mono.windows
meta_set "$REL/editor-macos.metadata" toolchain_content_hash macos-toolchain-hash
meta_set "$REL/editor-windows.metadata" toolchain_content_hash windows-toolchain-hash
meta_set "$REL/editor-macos.metadata" prebuilt_axes macos-axes
meta_set "$REL/editor-windows.metadata" prebuilt_axes windows-axes
full_try
if [ "$FULL_RC" -eq 0 ] && [[ "$FULL_OUT" == *"every precondition passed"* ]] \
        && [[ "$FULL_OUT" == *"4 row(s) checked against the files here, 1 against the release's digests"* ]]; then
    ok "an uploaded draft regenerates notes without body witnesses for internal metadata"
else
    bad "the simplified uploaded draft did not regenerate: rc=$FULL_RC"
    printf '%s\n' "$FULL_OUT" | sed 's/^/        | /' >&2
fi

rendered="$REL/RELEASE-NOTES.md"
if grep -qF "Godot フォーク \`$FORK_SHA\`" "$rendered"; then
    ok "the macOS template provenance names its fork commit"
else
    bad "the rendered notes do not name the macOS template's fork commit"
fi
render_faults=
[ -f "$rendered" ] || render_faults="$render_faults missing output"
if [ -f "$rendered" ]; then
    grep -nE '@@|<!--|^## アセット$|^>' "$rendered" > "$WORK/render-faults" || true
    [ ! -s "$WORK/render-faults" ] || render_faults="$render_faults $(tr '\n' ' ' < "$WORK/render-faults")"
fi
if [ -z "$render_faults" ]; then
    ok "rendered notes contain no placeholders, lane markers, asset table or trailing blockquote"
else
    bad "rendered notes retain removed or unrendered material:$render_faults"
fi

full_reset
meta_set "$REL/editor-linux.metadata" emcc 'different emcc'
full_try --publish
refused "a Linux editor with a different Web compiler" "$FULL_RC" "$FULL_OUT" "disagree on emcc"

full_reset
full_try --publish
if [ "$FULL_RC" -eq 0 ] && [[ "$FULL_OUT" == *"every precondition passed"* ]] \
        && [[ "$FULL_OUT" == *"--draft=false --prerelease=false --latest"* ]] \
        && ! grep -qF 'Experimental' "$REL/RELEASE-NOTES.md" \
        && grep -qF 'Ubuntu 24.04 LTS' "$REL/RELEASE-NOTES.md"; then
    ok "the five-lane release includes the Linux asset and its download instructions"
else
    bad "the complete five-lane dry-run could not publish: rc=$FULL_RC"
    printf '%s\n' "$FULL_OUT" | sed 's/^/        | /' >&2
fi

full_reset
full_without_linux
full_try --publish
refused "a draft release publishes only with every lane" "$FULL_RC" "$FULL_OUT" \
    "cannot publish without required lane 'editor-linux'"

full_reset
full_without_linux
FULL_DRAFT=false
full_try --publish
if [ "$FULL_RC" -eq 0 ] && [[ "$FULL_OUT" == *"every precondition passed"* ]] \
        && [[ "$FULL_OUT" == *"carries only the active lanes' assets"* ]]; then
    ok "a published release republishes with the lanes it already carries"
else
    bad "a published four-lane release could not be republished: rc=$FULL_RC"
    printf '%s\n' "$FULL_OUT" | sed 's/^/        | /' >&2
fi

full_reset
rm -f "$REL/$(lane_asset_name web)"
meta_set "$REL/web.metadata" debug_template "$WEB_RELEASE_NAME"
full_try
refused "an uploaded-only Web lane with one name for both templates" \
    "$FULL_RC" "$FULL_OUT" "as both the release and debug template"

full_reset
rm -f "$REL/$(lane_asset_name web)"
meta_set "$REL/web.metadata" debug_template_sha256 "$WEB_RELEASE_SHA"
full_try
refused "an uploaded-only Web lane with one hash for both templates" \
    "$FULL_RC" "$FULL_OUT" "release and debug templates the same sha256"

full_reset
rm -f "$REL/$(lane_asset_name web)"
meta_set "$REL/web.metadata" flavor cri
full_try
refused "an uploaded-only non-stock Web lane" "$FULL_RC" "$FULL_OUT" \
    "web.metadata says flavor=cri" "must be stock"

full_reset
rm -f "$REL/$(lane_asset_name web)"
meta_set "$REL/web.metadata" release_template uploaded-release.zip
full_try
refused "uploaded-only Web metadata with a noncanonical release name" \
    "$FULL_RC" "$FULL_OUT" "names release template 'uploaded-release.zip'" \
    "expected godot_web_release.zip"

full_reset
rm -f "$REL/$(lane_asset_name web)"
meta_set "$REL/web.metadata" debug_template uploaded-debug.zip
full_try
refused "uploaded-only Web metadata with a noncanonical debug name" \
    "$FULL_RC" "$FULL_OUT" "names debug template 'uploaded-debug.zip'" \
    "expected godot_web_debug.zip"

# Every value still published has the existing body as its uploaded-lane
# witness. Web provenance is one public item backed by two scalar metadata
# values, and both must remain visible.
for spec in \
    "engine provenance:$PROVENANCE:engine_provenance=$PROVENANCE" \
    "dn2cpp commit:$DN2_SHA:dn2cpp_commit=$DN2_SHA" \
    "Web emcc:stub emcc 6.0.5-git (abcdef):emcc=stub emcc 6.0.5-git (abcdef)" \
    "macOS template:$FORK_SHA:fork_commit=$FORK_SHA"; do
    label="${spec%%:*}"
    rest="${spec#*:}"
    value="${rest%%:*}"
    needle="${rest#*:}"
    full_reset
    public_body_drop "$value"
    full_try
    refused "$label missing from an uploaded release body" "$FULL_RC" "$FULL_OUT" "$needle"
done

full_reset
other_fork=dddddddddddddddddddddddddddddddddddddddd
meta_set "$REL/macos.metadata" fork_commit "$other_fork"
full_try
refused "a macOS template pair from a different fork commit" "$FULL_RC" "$FULL_OUT" \
    "the packaged macos was built from $other_fork" "the tag would name $FORK_SHA"

full_reset
meta_set "$REL/web.metadata" emsdk_version 9.9.9
full_try
refused "an uploaded Web lane whose Emscripten value differs" "$FULL_RC" "$FULL_OUT" \
    "emsdk_version=9.9.9"

full_reset
FULL_BAD_DIGEST="$(lane_asset_name macos)"
full_try
refused "an uploaded asset whose GitHub digest differs" "$FULL_RC" "$FULL_OUT" \
    "release $V serves '$(lane_asset_name macos)' as sha256:ffffffff" \
    "macos.metadata says asset_sha256="

# With the remote digest changed to the same value as metadata, the byte witness
# passes and the independent checksum-file row must be what refuses the lane.
full_reset
remote_wrong=ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff
meta_set "$REL/macos.metadata" asset_sha256 "$remote_wrong"
FULL_BAD_DIGEST="$(lane_asset_name macos)"
full_try
refused "an uploaded-only lane whose checksum row differs from metadata" \
    "$FULL_RC" "$FULL_OUT" \
    "SHA256SUMS.txt gives '$(lane_asset_name macos)' as" \
    "macos.metadata says $remote_wrong"

full_reset
web_asset="$(lane_asset_name web)"
web_sha="$(awk -v n="$web_asset" '$2 == n { print $1 }' "$REL/SHA256SUMS.txt")"
wrong_sha=eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee
awk -v n="$web_asset" -v h="$wrong_sha" '$2 == n { print h "  " n; next } { print }' \
    "$REL/SHA256SUMS.txt" > "$REL/SHA256SUMS.txt.new"
mv -f "$REL/SHA256SUMS.txt.new" "$REL/SHA256SUMS.txt"
full_try
refused "SHA256SUMS.txt whose hash differs from a local asset" "$FULL_RC" "$FULL_OUT" \
    "SHA256SUMS.txt does not describe the files in $REL" "FAILED"
[ -n "$web_sha" ] || bad "the Web fixture had no checksum row"

full_reset
meta_set "$REL/web.metadata" asset_sha256 "$wrong_sha"
full_try
refused "metadata whose SHA-256 differs from its asset" "$FULL_RC" "$FULL_OUT" \
    "web.metadata says asset_sha256=$wrong_sha" "hashes to"

full_reset
FULL_PRE=true
full_try --publish
refused "an Experimental draft under a stable tag" "$FULL_RC" "$FULL_OUT" "isPrerelease=true" "expected false"

full_reset
meta_set "$REL/editor-linux.metadata" editor_version_string 4.8.stable.mono
full_try
refused "a 4.8 editor in a stable 4.7.2 release" "$FULL_RC" "$FULL_OUT" "expected 4.7.2.stable.mono"

# All lanes agreeing on the wrong base is still a mix-up.
full_reset
for lane in editor-macos editor-windows editor-linux web macos; do
    meta_set "$REL/$lane.metadata" base_pin "$(cat gates/expected/godot-fork-pin-4.8.txt)"
done
full_try
refused "wrong unanimous upstream pin" "$FULL_RC" "$FULL_OUT" "not the approved pin for 4.7.2"

full_reset
for lane in editor-macos editor-windows editor-linux web macos; do
    meta_set "$REL/$lane.metadata" engine_provenance "engine=ffffffffffffffff base=$BASE_SHA"
done
full_try
refused "stale but unanimous engine hash" "$FULL_RC" "$FULL_OUT" "does not describe the tagged fork commit"

out="$(bash dist/package-web-template.sh --version 4.8.1-dn2cpp.1.0 2>&1)" && rc=0 || rc=$?
refused "a release with no assigned profile" "$rc" "$out" "unsupported Godot fork version"
V=4.8.0-dn2cpp.19.0
out="$(DN2CPP_GODOT_FORK_VERSION=4.7.2 bash dist/package-web-template.sh --version "$V" 2>&1)" && rc=0 || rc=$?
refused "a conflicting fork selection" "$rc" "$out" "conflicts with DN2CPP_GODOT_FORK_VERSION"
out="$(bash dist/package-web-template.sh --version "$V" --out "$REL" 2>&1)" && rc=0 || rc=$?
refused "an Experimental cut reusing a stable output directory" "$rc" "$out" "another release"

EDITOR=4.8
CHANNEL=true
BRANCH=dn2cpp/4.8-experimental
BASE_SHA="$(cat gates/expected/godot-fork-pin-4.8.txt)"
PRISTINE="$WORK/pristine-4.8"
mkdir "$PRISTINE"
write_lanes
full_reset
full_try --publish
if [ "$FULL_RC" -eq 0 ] && [[ "$FULL_OUT" == *"origin/$BRANCH: contains"* ]] \
        && [[ "$FULL_OUT" == *"--draft=false --prerelease --latest=false"* ]] \
        && grep -qF "Experimental" "$REL/RELEASE-NOTES.md" \
        && grep -qF "Godot 4.8.0" "$REL/RELEASE-NOTES.md"; then
    ok "4.8 engine / 4.8.0 SDK publishes as Experimental without moving Latest"
else
    bad "the Experimental five-lane dry-run failed: $FULL_OUT"
fi
full_reset
FULL_TARGET="$BASE_SHA"
full_try --publish
refused "an Experimental draft targeting another fork commit" "$FULL_RC" "$FULL_OUT" "targets $BASE_SHA" "not the packaged fork"

full_reset
FULL_PRE=false
full_try --publish
refused "a stable draft under the Experimental tag" "$FULL_RC" "$FULL_OUT" "isPrerelease=false" "expected true"

full_reset
meta_set "$REL/editor-macos.metadata" editor_version_string 4.8.0.stable.mono
full_try
refused "SDK version used as 4.8's engine version" "$FULL_RC" "$FULL_OUT" "expected 4.8.stable.mono"

full_reset
FULL_EXISTS=false
FULL_LANES=(--lane editor-macos --lane editor-windows --lane editor-linux --lane web --lane macos)
cp "$PRISTINE/$(lane_asset_name macos)" "$REL/"
full_try
if [ "$FULL_RC" -eq 0 ] && [[ "$FULL_OUT" == *"gh release create"* ]] \
        && [[ "$FULL_OUT" == *"--draft --prerelease=true"* ]] && [[ "$FULL_OUT" == *Experimental* ]]; then
    ok "the Experimental draft starts in the correct channel"
else
    bad "the Experimental draft creation dry-run failed: $FULL_OUT"
fi

# Simulate a fork bin directory that has seen two different Godot versions.
# Do not let the staged copy contaminate either a cold restore or a later cut.
test_stage() (
    export DN2CPP_GODOT_FORK_VERSION=4.8.0 DN2CPP_GODOT_FORK_ROOT="$WORK/cache"
    source gates/_godot_fork.sh
    FORK="$WORK/feed-fork"
    FORK_GODOTSHARP="$FORK/bin/GodotSharp"
    packages="$FORK_GODOTSHARP/Tools/nupkgs"
    mkdir -p "$packages" "$FORK_ROOT/nuget"
    printf 'major = 4\nminor = 8\npatch = 0\nstatus = "stable"\n' > "$FORK/version.py"
    for id in Godot.NET.Sdk Godot.SourceGenerators GodotSharp GodotSharpEditor; do
        echo "$id" > "$FORK_ROOT/nuget/$id.4.8.0.nupkg"
        cp "$FORK_ROOT/nuget/$id.4.8.0.nupkg" "$packages/"
        echo stale > "$packages/$id.4.7.2.nupkg"
    done
    godot_fork_stage_managed_tree "$WORK/staged" || return 1
    [ -f "$packages/GodotSharp.4.7.2.nupkg" ] || return 1
    [ ! -e "$WORK/staged/Tools/nupkgs/GodotSharp.4.7.2.nupkg" ] || return 1
    echo wrong > "$packages/GodotSharp.4.8.0.nupkg"
    if godot_fork_stage_managed_tree "$WORK/stale" 2>/dev/null; then return 1; fi
    rm -f "$packages/GodotSharp.4.8.0.nupkg"
    ! godot_fork_stage_managed_tree "$WORK/missing" 2>/dev/null
)
if test_stage; then
    ok "only the staged editor drops old packages; wrong or missing current bytes are refused"
else
    bad "a staged editor must contain the selected fork's exact managed packages"
fi

# Model the release handoff of a staged toolchain. The package path must not
# repair a bad archive from a working tree or use a developer CLI.
test_package_smoke() (
    export DN2CPP_GODOT_FORK_VERSION=4.8.0 DN2CPP_GODOT_FORK_ROOT="$WORK/package-cache"
    source gates/_godot_fork.sh
    FORK_GODOTSHARP="$WORK/package/GodotSharp"
    bundle="$FORK_GODOTSHARP/Dn2Cpp"
    receipt="$WORK/receipt"
    node="$(bundled_node "$bundle")" || return 1
    mkdir -p "$bundle/bin/ildiet" "$bundle/emsdk/emscripten" "$bundle/prebuilt/host" \
        "$(dirname "$node")" "$receipt" || return 1
    for rel in "bin/dn2cpp$FORK_EXE" "bin/ildiet/ILDiet$EXE_EXT" emsdk/emscripten/emcc; do
        printf '#!/usr/bin/env bash\nexit 0\n' > "$bundle/$rel" && chmod +x "$bundle/$rel" || return 1
    done
    printf '#!/usr/bin/env bash\nexit 0\n' > "$node" && chmod +x "$node" || return 1
    for rel in bin/ildiet/{LICENSE.txt,Mono.Cecil.LICENSE.txt,runtime-LICENSE.TXT,runtime-THIRD-PARTY-NOTICES.TXT} \
            bin/{Dn2Cpp.Runtime,Dn2Cpp.Transpiler,DnZlib,DnBrotli,DnZstd,DnHttp}.dll \
            prebuilt/host/runtime.lib emsdk/{.emsdk-stamp,emsdk.json,emscripten/.emscripten}; do
        printf '%s\n' "$rel" > "$bundle/$rel" || return 1
    done
    # Finder files can come from the checkout even when git reports it clean.
    # Verify the pre-assembly hash sees the same bytes as the final editor.
    local sources="$WORK/package-sources" clean_digest
    mkdir -p "$sources/runtime/core" "$sources/third_party/lib" || return 1
    printf 'config\n' > "$sources/runtime/core/.config" || return 1
    printf 'header\n' > "$sources/third_party/lib/source.h" || return 1
    cp -R "$sources/runtime" "$sources/third_party" "$bundle/" || return 1
    clean_digest="$(editor_toolchain_content_hash "$bundle")" || return 1
    printf 'Finder\n' > "$sources/runtime/core/.DS_Store" || return 1
    printf 'AppleDouble\n' > "$sources/third_party/lib/._source.h" || return 1
    cp "$sources/runtime/core/.DS_Store" "$bundle/runtime/core/" || return 1
    cp "$sources/third_party/lib/._source.h" "$bundle/third_party/lib/" || return 1
    [ "$(editor_toolchain_content_hash "$bundle")" != "$clean_digest" ] || return 1
    source gates/_package-toolchain-sources.sh
    strip_toolchain_source_finder_metadata "$bundle" || return 1
    [ "$(editor_toolchain_content_hash "$bundle")" = "$clean_digest" ] &&
        [ -f "$sources/runtime/core/.DS_Store" ] &&
        [ -f "$sources/third_party/lib/._source.h" ] || return 1
    godot_release_contract || return 1
    digest="$(editor_toolchain_content_hash "$bundle")" || return 1
    cat > "$bundle/manifest.json" <<EOF
{"schema":1,"dn2cpp_commit":"$(git rev-parse HEAD)","host_os":"$DN2CPP_OS","host_arch":"$(uname -m)",
 "godot_pin":"$GODOT_PIN","godot_sdk_version":"$GODOT_FORK_SDK",
 "abi_fingerprint":{"unmanaged_callbacks":"$GODOT_ABI_UC","ManagedCallbacks.cs":"$GODOT_ABI_MC","NativeFuncs.cs":"$GODOT_ABI_NF"},
 "content_hash":"$digest"}
EOF
    touch "$bundle/.dn2cpp-staged-atomic" || return 1
    cp "$bundle/manifest.json" "$receipt/" || return 1
    link="$bundle/emsdk/emscripten/em++"
    if [ "$DN2CPP_OS" != windows ]; then ln -s emcc "$link" || return 1; fi
    editor_toolchain_sdk_hash "$bundle/emsdk" > "$receipt/emsdk.sha256" || return 1

    # Only provisioned editor/engine freshness is outside this fixture.
    godot_fork_cache_complete() { return 0; }
    godot_fork_cache_fresh() { return 0; }
    selfhost_bin_fresh() { [ -z "$GODOT_PACKAGE_RECEIPT" ]; }
    stage_editor_toolchain() { [ -z "$GODOT_PACKAGE_RECEIPT" ] && echo source-staged; }
    developer_cli="$SELFHOST_BIN"

    godot_fork_export_preflight --packaged-toolchain "$receipt" || return 1
    [ "$SELFHOST_BIN" = "$bundle/bin/dn2cpp$FORK_EXE" ] &&
        [ "$DN2CPP_GATE_CACHE/$DN2CPP_REQUIRE_ALL" = 0/1 ] || return 1
    godot_fork_export_toolchain_prepare unused || return 1
    godot_fork_export_toolchain_finish || return 1

    printf 'runtime generated a file\n' > "$bundle/emsdk/stray.pyc" || return 1
    if out="$(godot_fork_export_toolchain_finish 2>&1)"; then return 1; fi
    [[ "$out" == *"Emscripten SDK bytes differ from the staged input"* ]] || return 1
    rm "$bundle/emsdk/stray.pyc" || return 1

    if [ "$DN2CPP_OS" != windows ]; then
        rm "$link" || return 1
        if out="$(godot_fork_export_toolchain_finish 2>&1)"; then return 1; fi
        [[ "$out" == *"Emscripten SDK bytes differ from the staged input"* ]] || return 1
        ln -s .emscripten "$link" || return 1
        if out="$(godot_fork_export_toolchain_finish 2>&1)"; then return 1; fi
        [[ "$out" == *"Emscripten SDK bytes differ from the staged input"* ]] || return 1
        rm "$link" && ln -s emcc "$link" || return 1
    fi

    printf 'corrupted archive\n' >> "$bundle/prebuilt/host/runtime.lib" || return 1
    if out="$(godot_fork_export_toolchain_finish 2>&1)"; then return 1; fi
    [[ "$out" == *"payload does not match manifest content_hash"* ]] || return 1
    rm "$bundle/prebuilt/host/runtime.lib" || return 1
    if out="$(godot_fork_export_preflight --packaged-toolchain "$receipt" 2>&1)"; then return 1; fi
    [[ "$out" == *"payload does not match manifest content_hash"* ]] || return 1

    SELFHOST_BIN="$developer_cli"
    godot_fork_export_preflight || return 1
    [ "$SELFHOST_BIN" = "$developer_cli" ] &&
        [ "$(godot_fork_export_toolchain_prepare unused)" = source-staged ]
)
# The POSIX driver ignores Python environment flags. Drive real imports
# through both historical and staged launchers, including a tools/ frontend.
if [ "$DN2CPP_OS" != windows ]; then
    if gate_python - "$WORK/posix-sdk" "$PWD/dist/_emsdk_posix_launchers.py" <<'PY'
import os
import shutil
import stat
import subprocess
import sys
from pathlib import Path

root, patch = map(Path, sys.argv[1:])
tools = root / "tools"
tools.mkdir(parents=True)
direct = b'#!/bin/sh\n_EM_PY=$EMSDK_PYTHON\n  exec "$_EM_PY" -E "$0.py" "$@"\n  exec ccache "$0" "$@"\n'
tools_exec = b'#!/bin/sh\n_EM_PY=$EMSDK_PYTHON\nexec "$_EM_PY" -E "$(dirname "$0")/tools/emnm.py" "$@"\n'
launchers = {"emcc": direct, "em++": direct, "emnm": tools_exec}
for name, wrapper in launchers.items():
    launcher = root / name
    launcher.write_bytes(wrapper)
    launcher.chmod(0o751)
    program = (tools if name == "emnm" else root) / (name + ".py")
    (program.parent / "dependency.py").write_text("VALUE = 17\n")
    program.write_text("import dependency, sys\nprint(dependency.VALUE, repr(sys.argv[1:]))\n")

env = dict(os.environ, EMSDK_PYTHON=sys.executable, PYTHONDONTWRITEBYTECODE="1")
env.pop("PYTHONPYCACHEPREFIX", None)
expected = "17 ['arg with space', '--flag']\n"


def run(name):
    return subprocess.check_output([root / name, "arg with space", "--flag"], text=True, env=env)


assert run("emcc") == expected
assert list(root.glob("__pycache__/*.pyc")), "unpatched -E should ignore the environment"
shutil.rmtree(root / "__pycache__")
env.pop("PYTHONDONTWRITEBYTECODE")
subprocess.run([sys.executable, patch, root], check=True)
for name, original in launchers.items():
    launcher = root / name
    assert launcher.read_bytes() == original.replace(b'"$_EM_PY" -E ', b'"$_EM_PY" -B -E ')
    assert stat.S_IMODE(launcher.stat().st_mode) == 0o751
    assert run(name) == expected
assert not list(root.rglob("*.pyc")), "the staged launchers must not create bytecode"
subprocess.run([sys.executable, patch, root], check=True)
(root / "emcc").write_bytes(direct)
(root / "em++").write_bytes(direct.replace(b' -E ', b' -I '))
bad = subprocess.run([sys.executable, patch, root], capture_output=True, text=True)
assert bad.returncode != 0 and "em++: expected one Emscripten POSIX Python exec line" in bad.stderr
assert (root / "emcc").read_bytes() == direct, "reject changed upstream layout before staging any launcher"
PY
    then
        ok "bundled POSIX Emscripten launchers preserve argv and do not write Python bytecode"
    else
        bad "the staged POSIX Emscripten launchers did not prevent bytecode writes"
    fi
fi

if test_package_smoke; then
    ok "packaged exports use and verify the staged toolchain; developer exports still stage"
else
    bad "packaged exports must refuse missing or changed bytes without staging"
fi

echo
if [ "$FAILS" -ne 0 ]; then
    printf 'error: %d of %d release preconditions did not refuse what they exist to refuse.\n' \
        "$FAILS" "$CHECKS" >&2
    exit 1
fi
printf '== OK — %d release preconditions checked, each refused its own input ==\n' "$CHECKS"
