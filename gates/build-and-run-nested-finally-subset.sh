#!/usr/bin/env bash
# Nested finally pipeline: a `leave` (return/goto) that exits several nested
# try/finally regions must run every enclosing finally in turn, an exception
# thrown by a finally body replaces the one unwinding through it, and the
# replaced one is not re-raised when the region's next pass leaves normally.
# Driven by the real System.Private.CoreLib (passed with -r) -> cross-assembly
# resolve + tree-shake -> native binary -> run. Diffed exact vs real .NET. The
# three core gates (sample/multiassembly/godot) remain the regression set.
source "$(dirname "$0")/_common.sh"

corelib_diff_gate NestedFinallySubset
