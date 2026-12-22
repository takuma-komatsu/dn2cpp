"""Check the acceleration selector's stderr against the backend or CLR profile."""
from itertools import zip_longest
from pathlib import Path
import sys


mode, path = sys.argv[1:]
data = Path(path).read_bytes().replace(b"\r\n", b"\n")
if b"\r" in data or b"\0" in data or not data.endswith(b"\n"):
    raise SystemExit(f"{path}: invalid acceleration records")
lines = data[:-1].decode("ascii").split("\n")

# Vector, Vector64, Vector128, Vector256, Vector512. The host CLR can use
# narrower Numerics vectors than its widest accelerated fixed-width type.
highway = [(True,) * 5]
software = [(False,) * 5]
clr128 = [(True, True, True, False, False), (True, False, True, False, False)]
profiles = {
    "highway": highway, "wasm-default": highway, "wasm-simd": highway,
    "scalar": software, "software": software,
    "128": clr128,
    "default": clr128 + [(True, False, True, True, False), (True, False, True, True, True)],
}
pointer = 4 if mode.startswith("wasm-") else 8
for flags in profiles[mode]:
    if lines[0] == "accelerated Vector,64,128,256,512=" + ",".join(map(str, flags)):
        break
else:
    raise SystemExit(f"{path}: unexpected {mode} acceleration flags: {lines[0]!r}")


def counts(width):
    sizes = (width, 8, 16, 32, 64)
    ints = ",".join(str(size // 4) for size in sizes)
    native = ",".join(str(size // pointer) for size in sizes)
    return f"pointer={pointer} int={ints} nint={native}"


widths = [16]
if mode == "default":
    widths += [size for size, active in zip((32, 64), flags[3:]) if active]
if len(lines) < 2 or lines[1] not in {counts(width) for width in widths}:
    raise SystemExit(f"{path}: unexpected {mode} pointer size or lane counts: {lines[1:2]}")

# CoreCLR accelerates Vector64 on Arm64. Native backends run on either architecture.
if mode.startswith("wasm-"):
    arm64 = (False,)
elif mode in ("highway", "scalar"):
    arm64 = (False, True)
else:
    arm64 = (flags[1],)
isa = {f"PackedSimd={mode == 'wasm-simd'} AdvSimd.Arm64={supported}" for supported in arm64}
if len(lines) < 3 or lines[2] not in isa:
    raise SystemExit(f"{path}: unexpected {mode} ISA flags: {lines[2:3]}")


def signed_minimum(accelerated, bits=32):
    return str(-(1 << (bits - 1))) if accelerated else "OverflowException"


# CopySign descends through halves until the first accelerated width.
# Harmonic lower lanes can lose precision at the 256-bit split, while
# the upper cancellation inputs already distinguish the 512-bit split.
fixed64 = signed_minimum(flags[1])
types = ",".join(signed_minimum(flags[1], bits) for bits in (8, 16, 64, pointer * 8))
wider = ",".join(signed_minimum(any(flags[1:end])) for end in (3, 4, 5))
infinity = "7F800000,7FF0000000000000"
split256 = "4D000000,C360000000000000"
split512 = "4C800000,4360000000000000"
expected = [
    f"copy sign Vector,64={signed_minimum(flags[0])},{fixed64}",
    f"copy sign 64 zero last={fixed64}",
    f"copy sign 64 sbyte,short,long,nint={types}",
    f"copy sign 128,256,512 last={wider}",
    "harmonic 256=" + (infinity if flags[3] else split256),
    "harmonic 512 lower=" + (infinity if flags[3] or flags[4] else split256),
    "harmonic 512 upper=" + (infinity if flags[4] else split512),
]
for observed, wanted in zip_longest(lines[3:], expected):
    if observed != wanted:
        raise SystemExit(f"{path}: expected {wanted!r}, got {observed!r}")
