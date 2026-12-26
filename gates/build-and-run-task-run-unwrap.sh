#!/usr/bin/env bash
# Task.Run(Func<Task>) / Task.Run(Func<Task<T>>) — the async-lambda unwrap. The delegate
# returns an INNER Task; the outer Task completes with the inner's result/fault/cancellation
# (unwrap), exactly like real .NET (the outer is Task / Task<T>, never Task<Task>).
# Sections: typed results (int/long/double/float/ref), a void Func<Task> side effect, inner
# faults re-raised through the outer await, a nested Task.Run, and the existing non-unwrap
# Task.Run(Func<int>)/Task.Run(Action) cohabiting to prove no regression. The void case
# checks the elapsed time of Task.Delay on both the console thread and the worker.
# The handoff cases test both directions of dependency between a continuation and a
# blocking work item. More nested Task.Run calls than workers must all return results.
# A pool delay must reach a captured Post while the registering worker is blocked,
# and a later delay on that same worker must complete while Post waits for it.
# Both TaskExtensions.Unwrap overloads follow pending nested tasks, preserve
# faults and cancellation tokens, and cancel when the inner task is null.
source "$(dirname "$0")/_common.sh"

export DN2CPP_RUN_WATCHDOG_SECS=60
gate_extra_asserts() {
    gate_output witness "$1/native.stdout" --policy crlf --count 1 \
        'blocked worker handoff: True' 'nested pool completed' 'blocked worker delay handoff' \
        'unwrap async: True/5' 'unwrap pending: True/True/42' 'unwrap faults: True/True' \
        'unwrap canceled: True/True' 'unwrap null: True/True' 'run outer cancellation: True' \
        'unwrap array: True'
}

corelib_diff_gate TaskRunUnwrap
