#!/usr/bin/env bash
# Console.Out and Console.Error defaults, redirection, virtual dispatch and restoration.
# Diff both streams separately so a write to the wrong stream fails.
source "$(dirname "$0")/_common.sh"

gate_extra_asserts() {
    assert_exit_code "$2" 0 || return 1
    assert_exit_code "$3" 0 || return 1
    gate_output byte-witness "$1/native.out" 'STDOUT: restored=True' 'raw stdout' 'STDOUT: slice=ArgumentException' --policy crlf || return 1
    gate_output byte-witness "$1/native.err" 'E:capture=error~captured~' 'raw stderr' --policy crlf || return 1
    if grep -q '^E:' "$1/native.out"; then
        echo "FAIL: stderr content leaked onto stdout" >&2
        return 1
    fi
}
corelib_diff_split_gate ConsoleErrorSubset
