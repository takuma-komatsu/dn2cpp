#!/usr/bin/env bash
# Consolidated in-memory ZipArchive gate: Create-mode round-trips (default +
# every CompressionLevel, subdirectory names, an empty entry), full metadata
# reads over a byte-fixed embedded blob (including CompressedLength/Crc32,
# which are deterministic ONLY because the blob is frozen -- self-created
# archives never print them: real .NET links zlib-ng, the native binary
# classic zlib), Update-mode delete/append/add rewrites, archive/entry
# comments incl. 65535-byte Rune-boundary truncation, and corrupted-archive
# error paths -- transpiled once against the tree-shaken real pinned
# CoreLib + real System.IO.Compression, and diffed exactly against real .NET.
# Everything is in-memory (MemoryStream); no filesystem/ZipFile surface here.
#
# Pinned CoreLib (resolve_pinned_corelib, not locate_corelib) for the same
# reason the compression-core/JSON gates are: this host has multiple
# side-by-side shared runtimes installed and the System.IO.Compression
# native surface can shift shape across them. See bcl_diff_gate /
# resolve_pinned_corelib in _common.sh.
#
# Use the vendored codecs for this arm. The DnZlib gate exercises the managed
# implementation of ZIP compression and CRC-32.
source "$(dirname "$0")/_common.sh"

bcl_diff_gate \
    --cli-arg --no-default-ref --cli-arg DnZlib \
    --cli-arg --no-default-ref --cli-arg DnBrotli \
    --cli-arg --no-default-ref --cli-arg DnZstd \
    ZipCore System.IO.Compression
