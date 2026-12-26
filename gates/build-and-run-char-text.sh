#!/usr/bin/env bash
# Consolidated char/text gate: System.Char classification & casing, the remaining
# char predicates (including every indexed-string classification sibling),
# char-in-concat lowering, UTF-16 surrogate predicates, sub-word ToString,
# primitive ToString, and Encoding.GetString. Diffed exactly vs real .NET.
# Former gates: char, char-rest, char-concat, char-issurrogate, subword-tostring,
# tostring, encoding-getstring.
# Indexed Char APIs preserve named null/index faults, UTF-16 messages, and fields
# across collection; classification and ConvertToUtf32 use their own index text.
# String.GetHashCode(StringComparison) matches each comparer and rejects invalid values.
# Char value equality and hashes agree across direct, boxed and generic calls.
# TextInfo preserves instance state and the input CoreLib's invariant scalar casing.
# GetString honors receiver byte order, fallbacks, overrides and registered code
# pages across whole arrays, ranges, spans and pointers.
source "$(dirname "$0")/_common.sh"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|before-comparison-hashes|textinfo-named"

gate_extra_asserts() {
    local out="$1" native before prefix line
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/CharText"
    native="$out/assert-native-1.stdout"

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-comparison-hashes
    before="$out/assert-before-2.stdout"
    prefix="$out/assert-prefix-6.stdout"
    gate_output select "$native" "$prefix" --before '== String comparison hashes ==' --policy crlf \
        --compare-exact "$before"
    gate_capture_ok "$out/assert-before-3" run_bounded "./$out/CharText" before-comparison-hashes
    before="$out/assert-before-3.stdout"
    gate_output compare "$prefix" "$before"
    gate_output witness "$native" --policy crlf '== String comparison hashes ==' \
        'hash en-US:0=True:True:True:True' 'hash tr-TR:5=True:True:True:True' \
        'unicode ordinal ignore case=True' 'hash fault=text:-2147483648:ArgumentException:comparisonType' \
        'hash null=4' 'hash null=6' 'String comparison hashes end' || exit 1
    gate_output witness "$native" --policy crlf '== Char value methods ==' \
        'char 65: equals=True/False, hashes=4259905/4259905/4259905/4259905' \
        'char 65535: equals=True/False, hashes=-1/-1/-1/-1' \
        'packed chars: True/False, -2147450880' \
        'local ref: True/True, -2147450880/-2147450880' \
        'packed ref: True/True, -2147450880/-2147450880' 'Char value methods end' || exit 1
    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-encoding-receivers
    before="$out/assert-before-4.stdout"
    prefix="$out/assert-prefix-7.stdout"
    gate_output select "$native" "$prefix" --before '== encoding receivers ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" 'encoding receivers end' --count any --policy crlf \
        || { echo "FAIL: Encoding receiver section did not run" >&2; exit 1; }
    gate_output witness "$native" --count 1 --policy crlf '== GetString receiver dispatch ==' \
        'CP932: n=3 [65E5 672C 8A9E] | n=3 [65E5 672C 8A9E] | n=3 [65E5 672C 8A9E] | n=3 [65E5 672C 8A9E]' \
        'GetString receiver dispatch end' || exit 1
    gate_capture_ok "$out/assert-before-5" run_bounded dotnet "$_CG_APP" before-argument-fields
    before="$out/assert-before-5.stdout"

    prefix="$out/assert-prefix-8.stdout"

    gate_output select "$native" "$prefix" --before '== Char indexed validation fields ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== Char indexed validation fields ==' \
        'digit:0:2147483647 param=s' 'letter:2:-2147483648 param=index' 'utf32:2:2147483647 param=index' \
        'valid utf32 pair success=128578' 'valid surrogate pair success=True' 'char index after GC:0 param=s' \
        'char index after GC:1 param=index' 'char index after GC:2 param=index' \
        'Char indexed validation fields end' || exit 1

    gate_output witness "$native" --policy crlf '== Invariant TextInfo.ToTitleCase ==' \
        'words=Hello USA' 'title letter=n=4 [01C5 0075 0072 006F]' \
        'empty=n=0 []' 'null=str' 'method group=Good USA' 'TextInfo titlecase end' || exit 1
    gate_output witness "$native" --policy crlf '== TextInfo object and casing ==' \
        'identity=True/False' 'separators=+:,:|:|:|:|' 'read-only=True/False/False/True' \
        'separator null=value' 'separator read-only' 'rune=66560/66600' 'textinfo rune=66560:66600:97' \
        'lower null=str' 'upper null=str' 'TextInfo object and casing end' || exit 1
    gate_capture_ok "$out/assert-textinfo-named" run_bounded "./$out/CharText" textinfo-named
    gate_output witness "$out/assert-textinfo-named.stdout" --policy crlf \
        'named culture=PlatformNotSupportedException' 'named upper refused' 'named lower refused' \
        'named rune refused' 'named default separator refused' 'named identity=tr-TR/1055/|' || exit 1
}

corelib_diff_gate CharText System.Text.Encoding.CodePages
