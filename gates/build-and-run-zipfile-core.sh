#!/usr/bin/env bash
# Consolidated ZipFile/ZipFileExtensions gate: the real-filesystem Zip face --
# ZipFile.CreateFromDirectory / ExtractToDirectory round trips (nested
# subdirectories, an empty-directory entry, both includeBaseDirectory
# settings), ZipFile.Open in all three modes with the ZipFileExtensions
# file-backed helpers (CreateEntryFromFile / ExtractToFile incl. every
# overwrite shape), and the error paths (missing archive / missing source /
# existing destination / duplicate extraction, printed as exception TYPE
# names only) -- transpiled once against the tree-shaken real pinned CoreLib
# + real System.IO.Compression + real System.IO.Compression.ZipFile, and
# diffed exactly against real .NET. This is also the end-to-end exercise of
# the directory-PAL surface (readdir/mkdir/rmdir/utimens/chmod) through
# ZipFile rather than through Directory.* alone.
#
# Determinism: the sample works under fixed pre-cleaned subdirectories of
# Path.GetTempPath() (fresh per run and cleaned in try/finally), prints only
# sorted relative paths / booleans / counts / exception type names, and never
# prints timestamps (DOS-time restore is second-granular) or compressed sizes
# (real .NET links zlib-ng, the native binary classic zlib).
#
# Pinned CoreLib (resolve_pinned_corelib, not locate_corelib) for the same
# reason the compression-core/zip-core gates are: this host has multiple
# side-by-side shared runtimes and the System.IO.Compression native surface
# can shift shape across them.
#
# Use the vendored codecs for this arm. The DnZlib gate exercises the managed
# implementation of ZIP compression and CRC-32.
source "$(dirname "$0")/_common.sh"

bcl_diff_gate \
    --cli-arg --no-default-ref --cli-arg DnZlib \
    --cli-arg --no-default-ref --cli-arg DnBrotli \
    --cli-arg --no-default-ref --cli-arg DnZstd \
    ZipFileCore System.IO.Compression System.IO.Compression.ZipFile
