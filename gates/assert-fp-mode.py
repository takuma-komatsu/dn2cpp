#!/usr/bin/env python3
"""Check the effective floating-point options on every generated translation unit."""
import argparse
import json
from pathlib import Path
import re

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("build_dir", type=Path)
parser.add_argument("mode", choices=("strict", "precise"))
parser.add_argument("--require-fast", action="store_true")
args = parser.parse_args()

commands = json.loads((args.build_dir / "compile_commands.json").read_text(encoding="utf-8"))
assert commands, "No native compile commands"
fast_files = {"generated_fast.cpp", "generated_hot_fast.cpp"}
speed_files = {"generated_hot.cpp", "generated_hot_fast.cpp"}
fast_seen = set()
for entry in commands:
    command = entry["command"]
    name = Path(entry["file"]).name
    fast = name in fast_files
    if fast:
        fast_seen.add(name)
    modes = re.findall(r"(?<!\S)/fp:(\w+)(?!\S)", command)
    if re.search(r"(?<!\S)/bigobj(?!\S)", command):
        expected = [args.mode, "fast"] if fast else [args.mode]
        assert modes == expected, (entry["file"], expected, modes)
    else:
        assert not modes, (entry["file"], modes)
        if name.startswith("generated") and name.endswith(".cpp"):
            math_flags = re.findall(r"(?<!\S)-f(?:no-)?fast-math(?!\S)", command)
            assert (math_flags[-1:] == ["-ffast-math"]) == fast, (name, math_flags)
            optimization = re.findall(r"(?<!\S)-O[0-3sgz](?!\S)", command)
            expected = "-O3" if name in speed_files else "-O2"
            assert optimization[-1:] == [expected], (name, expected, optimization)
if args.require_fast:
    assert fast_seen == fast_files, ("missing FastMath translation units", fast_files - fast_seen)
print(f"OK: native floating-point mode {args.mode}; FastMath precedence preserved")
