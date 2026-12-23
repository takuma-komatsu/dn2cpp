#!/usr/bin/env bash
# Nested finally pipeline: a `leave` (return/goto) that exits several nested
# try/finally regions must run every enclosing finally in turn, an exception
# thrown by a finally body replaces the one unwinding through it, and the
# replaced one is not re-raised when the region's next pass leaves normally.
# Driven by the real System.Private.CoreLib (passed with -r) -> cross-assembly
# resolve + tree-shake -> native binary -> run. Diffed exact vs real .NET. The
# three core gates (sample/multiassembly/godot) remain the regression set.
source "$(dirname "$0")/_common.sh"

# A backedge entirely within a protected region must not leave and reenter
# the native try. Both variants can print the same output; MSVC can ICE when
# optimizing the outside-label form on a real, larger method.
gate_extra_asserts() {
    gate_python - "$1" <<'PY'
import re
import sys
from pathlib import Path

for path in Path(sys.argv[1]).glob("generated*.cpp"):
    body = re.search(r"^int32_t Program_ReenterLoopHead_m\d+\([^;\n]*\)\n\{(.*?)^\}",
                     path.read_text(encoding="utf-8"), re.M | re.S)
    if body:
        target = re.search(r"\btry \{\s*(IL_[0-9a-fA-F]+):;", body[1])
        if not target or not re.search(r"\bgoto " + target[1] + r";", body[1]):
            raise SystemExit("loop backedge is not within its native try")
        break
else:
    raise SystemExit("missing protected-loop fixture body")
PY
}

corelib_diff_gate NestedFinallySubset
