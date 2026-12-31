#!/usr/bin/env bash
# Consolidated list/comparer gate: List<T> (core/enumeration), an array of a type
# the image does not contain as an IEnumerable and an IList, the values read from
# such an array, List.Sort (default/IComparer/Comparison/string), Array.Sort by a
# combined Comparison, Comparer<T>.Default (its order and its one object per T) and
# custom comparers.
# Diffed exactly vs real .NET.
# Former gates: list, list-enum, list-sort, list-sort-comparer,
# list-sort-comparison, list-sort-string, comparer-default, custom-comparer.
source "$(dirname "$0")/_common.sh"

corelib_diff_gate ListCollections
