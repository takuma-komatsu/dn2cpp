#!/usr/bin/env bash
# Resolve once, before a gate can change directory. Sourcing this file does
# not create anything: probes and dry runs must leave the checkout alone.
_DN2CPP_WORKTREE=$(CDPATH= cd -P "$(dirname "${BASH_SOURCE[0]}")/.." && pwd -P) || return 1

# Atomic, private allocation per use. Keep the prefix short on Windows.
gate_tmpdir() {
    mkdir -p "$_DN2CPP_WORKTREE/tmp" || return 1
    mktemp -d "$_DN2CPP_WORKTREE/tmp/${1:-run}.XXXXXX"
}

# Single-use scratch files (e.g. /usr/bin/time output) need no directory
# cleanup of their own. Git Bash also accepts --suffix=.bat.
gate_tmpfile() {
    mkdir -p "$_DN2CPP_WORKTREE/tmp" || return 1
    mktemp "$@" "$_DN2CPP_WORKTREE/tmp/file.XXXXXX"
}

# A gate may discard these on success but retain them on failure or retry.
gate_evidence_dir() {
    mkdir -p "$_DN2CPP_WORKTREE/artifacts/logs" || return 1
    mktemp -d "$_DN2CPP_WORKTREE/artifacts/logs/$1.XXXXXX"
}
