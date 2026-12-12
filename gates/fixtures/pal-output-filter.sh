#!/usr/bin/env bash
# Exercise the actual sink adapter without building the reference runtime.
set -euo pipefail
cd "$(dirname "$0")/../.."
source gates/_python.sh
source gates/_scratch.sh
export DN2CPP_PYTHON="${1:-${DN2CPP_PYTHON:-}}"
eval "$(sed -n '/^pal_remove_sink_tags() {/,/^}/p' gates/build-and-run-pal-reference.sh)"
fixture=$(gate_tmpdir)
trap 'rm -rf "$fixture"' EXIT
gate_python - "$fixture" <<'PY'
from pathlib import Path
import sys
root = Path(sys.argv[1])
# This is a once-normalized view: remaining CR before LF is payload, not EOL.
root.joinpath('input').write_bytes(b'[O]payload\r\n[E]nul\0\n\n[E[O]][O[E]]\n[O]unterminated\r')
root.joinpath('expected').write_bytes(b'payload\r\nnul\0\n\n[E][O]\nunterminated\r')
PY
pal_remove_sink_tags "$fixture/input" "$fixture/output"
gate_python gates/gate-output.py compare "$fixture/output" "$fixture/expected"
printf '%s\n' 'OK: PAL sink tag adapter preserves binary records and payload CR'
