#!/usr/bin/env python3
"""Keep Emscripten's POSIX shell entry points from writing into the bundle."""

import re
import stat
import sys
from pathlib import Path


PATTERN = re.compile(rb'(?m)^([ \t]*exec "\$_EM_PY" )(?:-B )?-E(?= )')


def suppress_bytecode(emscripten):
    edits = {}
    for path in sorted(emscripten.glob("em*")):
        mode = path.lstat().st_mode
        if not stat.S_ISREG(mode) or not mode & 0o111:
            continue
        with path.open("rb") as source:
            if source.readline() != b"#!/bin/sh\n":
                continue
            data = b"#!/bin/sh\n" + source.read()
        patched, count = PATTERN.subn(rb"\g<1>-B -E", data)
        if count != 1:
            raise ValueError(f"{path}: expected one Emscripten POSIX Python exec line, found {count}")
        if patched != data:
            edits[path] = patched
        else:
            edits[path] = None
    if not {"emcc", "em++"} <= {path.name for path in edits}:
        raise ValueError(f"{emscripten}: expected the emcc and em++ POSIX launchers")
    for path, data in edits.items():
        if data is not None:
            path.write_bytes(data)
    return len(edits)


if __name__ == "__main__":
    try:
        n = suppress_bytecode(Path(sys.argv[1]))
    except (OSError, ValueError) as error:
        sys.exit(f"error: {error}")
    print(f"-- emsdk: {n} POSIX Python launchers suppress bytecode writes")
