#!/usr/bin/env bash
# Consolidated string-build gate. Merges the former string formatting / building
# subset gates into one multi-section program, transpiled once against the
# tree-shaken real CoreLib and diffed exactly against real .NET. Covers
# String.Format (index/alignment/format specifiers, the params-span overloads, and
# the net8+ System.Text.CompositeFormat overload family) and StringBuilder
# (Append/AppendFormat/Insert/Remove/Replace and edit operations), including null
# receiver fault precedence, repeat and string-window validation, null object
# insertion, and argument evaluation for calls and interpolation.
# CopyTo preserves destination-first fault fields and unchecked room arithmetic.
# StringBuilder.Remove and Replace preserve named faults and validation order.
# StringBuilder.Length, EnsureCapacity and indexer preserve distinct fault fields.
# StringBuilder.Insert preserves named index/count faults, count-first validation and end insertion capacity.
# Array Insert validates its index before the slice; Append validates slice signs first.
# StringBuilder range Append preserves value faults and zero-count shortcuts.
# Former gates: string-format, stringbuilder, stringbuilder-edit.
# String.Format preserves argument precedence and reports argument-list index faults.
# Composite formatting consumes managed number providers only for numeric specifiers.
# StringBuilder covers buffer transfers, rune edits, and provider-aware interpolation and composite formatting.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_headerless-reference-identity.sh"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_headerless-reference-identity.sh"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|managed-format-provider"

gate_extra_asserts() {
    local out="$1" native before prefix line
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/StringBuild"
    native="$out/assert-native-1.stdout"

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-null-receivers
    before="$out/assert-before-2.stdout"

    prefix="$out/assert-prefix-11.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder null receivers ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder null receivers ==' \
        'append repeat zero: NullReferenceException' \
        'append format array: NullReferenceException' \
        'interpolated int: NullReferenceException' \
        'literal argument evaluation: []' \
        'formatted values: 0' \
        'interpolated custom value: NullReferenceException' \
        'interpolated throwing value: InvalidOperationException' \
        'interpolated formatters: 3' \
        'interpolated invalid int format: NullReferenceException' \
        'interpolated boxed span formatter: NullReferenceException' \
        'generic object null next evaluation: H' \
        'generic string null next evaluation: H' \
        'generic reference null next evaluation: H' \
        'generic nullable null next evaluation: H' \
        'interpolated enum: NullReferenceException' \
        'struct formatters: 4' \
        'generic object zero alignment next evaluation: [H]' \
        'generic object positive alignment next evaluation: []' \
        'generic nullable zero alignment next evaluation: [H]' \
        'generic nullable positive alignment next evaluation: []' \
        'argument evaluation: RSIC' \
        'throwing argument: InvalidOperationException' \
        'throwing argument evaluation: RT' \
        'recovery: ok!'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: null receiver witness missing: $line" >&2; exit 1; }
    done
    gate_capture_ok "$out/assert-before-3" run_bounded dotnet "$_CG_APP" before-builder-ranges
    before="$out/assert-before-3.stdout"

    prefix="$out/assert-prefix-12.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder ranges ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder ranges ==' \
        'repeat negative: ArgumentOutOfRangeException' \
        'repeat minimum: ArgumentOutOfRangeException' \
        'repeat evaluation: CN' \
        'repeat null receiver: NullReferenceException' \
        'repeat null evaluation: CN' \
        'repeat content: abxx' \
        'window null start: ArgumentNullException' \
        'window null count: ArgumentNullException' \
        'window zero beyond end: ok' \
        'window maximum count: ArgumentOutOfRangeException' \
        'window evaluation: SIN' \
        'window null receiver: NullReferenceException' \
        'window null evaluation: SIN' \
        'failed window content: abxx' \
        'window content: abxxcdexx' \
        'insert null identity: True' \
        'insert null maximum index: ok' \
        'insert evaluation: I' \
        'insert throwing formatter: InvalidOperationException' \
        'insert null receiver formatter: NullReferenceException' \
        'insert formatters: 2' \
        'final content: abxxcdexx' \
        'recovery identity: True' \
        'recovery content: abxxcdexx!'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder range witness missing: $line" >&2; exit 1; }
    done
    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-builder-copy-faults
    before="$out/assert-before-4.stdout"

    prefix="$out/assert-prefix-13.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder copy faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder copy faults ==' \
        '0:-1:-1:-1:-1 param=destination' \
        '2:-1:-1:-1:-1 type=NullReferenceException' \
        '0:4:-1:-1:-1 param=destinationIndex' \
        '0:4:-1:-1:-1 actual=Int32:-1' \
        '0:4:-1:0:-1 param=count' '0:4:-1:0:-1 actual=Int32:-1' \
        '0:4:0:5:-1 type=ArgumentOutOfRangeException' '0:4:0:5:-1 param=' \
        '0:4:0:0:-2147483648 type=ArgumentException' \
        '0:4:2147483647:0:0 param=sourceIndex' \
        '0:4:2147483647:0:0 actual=null' \
        '0:4:3:0:4 message=Source string was not long enough. Check sourceIndex and count.' \
        '0:4:3:0:4 destination=002E 002E 002E 002E ' \
        '0:4:4:4:0 copied' '1:0:0:0:0 copied' \
        '0:4:0:0:4 destination=0061 0062 0063 0061 ' \
        'copy utf16=0041 0000 D800 005A ' \
        'copy null evaluation=RSADC' 'copy throwing count evaluation=RSADC' \
        'copy fault after GC param=destinationIndex' \
        'copy fault after GC actual=Int32:-7' 'StringBuilder copy faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder CopyTo fault witness missing: $line" >&2; exit 1; }
    done
    gate_capture_ok "$out/assert-before-5" run_bounded dotnet "$_CG_APP" before-builder-edit-faults
    before="$out/assert-before-5.stdout"

    prefix="$out/assert-prefix-14.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder edit faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder edit faults ==' \
        'remove:0:-1:-1 param=length' 'remove:0:-1:-1 actual=Int32:-1' \
        'remove:0:-1:0 param=startIndex' 'remove:0:-1:0 actual=Int32:-1' \
        'remove:0:2147483647:0 param=length' 'remove:0:2147483647:0 actual=null' \
        'remove:0:2147483647:0 content=0061 0062 0061 0063 0061 0000 D800 ' \
        'replace string:0:0:0:-1:-1 param=oldValue' \
        'replace string:0:1:0:-1:-1 param=oldValue' \
        'replace string:0:1:0:-1:-1 message=The value cannot be an empty string. (Parameter '\''oldValue'\'')' \
        'replace char:0:8:-1 param=startIndex' 'replace char:0:0:-1 param=count' \
        'replace char:0:7:0 success' \
        'replace string:0:2:2:0:7 content=0058 0059 0062 0058 0059 0063 0058 0059 0000 D800 ' \
        'replace null evaluation type=NullReferenceException' 'replace null evaluation=RONSC' \
        'remove throwing evaluation type=InvalidOperationException' 'remove throwing evaluation=RSL' \
        'edit fault after GC param=length' 'edit fault after GC actual=Int32:-7' \
        'StringBuilder edit faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder edit fault witness missing: $line" >&2; exit 1; }
    done
    gate_capture_ok "$out/assert-before-6" run_bounded dotnet "$_CG_APP" before-builder-state-faults
    before="$out/assert-before-6.stdout"

    prefix="$out/assert-prefix-15.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder state faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder state faults ==' \
        'length:0:-2147483648 param=value' 'length:0:-2147483648 actual=Int32:-2147483648' \
        'ensure:0:-1 param=capacity' 'ensure:0:-1 actual=Int32:-1' \
        'set index:0:-1 param=index' 'set index:0:-1 actual=null' \
        'get index:0:-1 type=IndexOutOfRangeException' 'get index:0:-1 param=' \
        'length:0:1 content=0061 ' 'length:0:7 content=0061 0062 0000 D800 0000 0000 0000 ' \
        'set index:0:1 content=0061 D800 0000 D800 ' 'get unit=D800' 'ensure value=17' \
        'length null evaluation type=NullReferenceException' 'length null evaluation=RV' \
        'index throwing evaluation type=InvalidOperationException' 'index throwing evaluation=RIV' \
        'state fault after GC param=capacity' 'state fault after GC actual=Int32:-7' \
        'StringBuilder state faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder state fault witness missing: $line" >&2; exit 1; }
    done

    gate_capture_ok "$out/assert-before-7" run_bounded dotnet "$_CG_APP" before-builder-insert-faults

    before="$out/assert-before-7.stdout"

    prefix="$out/assert-prefix-16.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder insert faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder insert faults ==' \
        'insert char:0:-2147483648 param=index' 'insert char:0:-2147483648 actual=null' \
        'insert string:0:0:-1 param=index' 'insert string:0:0:4 identity=True' \
        'insert repeat:0:0:-1:-1 param=count' 'insert repeat:0:0:-1:-1 actual=Int32:-1' \
        'insert repeat:0:0:-1:0 param=index' 'insert repeat:0:2:1:2 identity=True' \
        'insert repeat:0:2:1:2 content=0061 0058 0000 D800 0058 0000 D800 0062 0000 D800 ' \
        'insert overflow type=OutOfMemoryException' \
        'insert null maximum count identity=True' 'insert empty maximum count identity=True' \
        'insert null evaluation type=NullReferenceException' 'insert null evaluation=RIVC' \
        'insert throwing evaluation type=InvalidOperationException' 'insert throwing evaluation=RIVC' \
        'insert fault after GC param=count' 'insert fault after GC actual=Int32:-7' \
        'StringBuilder insert faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder insert fault witness missing: $line" >&2; exit 1; }
    done

    gate_capture_ok "$out/assert-before-8" run_bounded dotnet "$_CG_APP" before-builder-collection-faults

    before="$out/assert-before-8.stdout"

    prefix="$out/assert-prefix-17.stdout"

    gate_output select "$native" "$prefix" --before '== StringBuilder collection faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== StringBuilder collection faults ==' \
        'array append:0:3:-1:-1 param=startIndex' 'array append:0:3:-1:-1 actual=Int32:-1' \
        'array append:0:3:0:-1 param=charCount' 'array append:0:3:1:0 param=value' \
        'array append:0:0:1:2147483647 param=charCount' \
        'array insert:0:3:-1:-1:-1 param=index' 'array insert:0:3:0:-1:-1 param=value' \
        'array insert:0:0:0:-1:-1 param=startIndex' 'array insert:0:0:0:0:-1 param=charCount' \
        'array insert:0:0:0:4:1 param=startIndex' \
        'array insert:0:0:1:1:1 content=0061 0000 0062 0000 D800 ' \
        'builder append:0:2:-1:-1 param=startIndex' 'builder append:0:2:0:-1 param=count' \
        'builder append:0:2:1:0 param=value' 'builder append:0:0:2147483647:0 identity=True' \
        'builder self append content=0061 0062 0000 D800 0062 0000 D800 ' \
        'array append null evaluation type=NullReferenceException' 'array append null evaluation=RASC' \
        'array insert throwing evaluation type=InvalidOperationException' 'array insert throwing evaluation=RIASC' \
        'builder append null evaluation type=NullReferenceException' 'builder append null evaluation=RBSC' \
        'array append fault after GC param=startIndex' 'array insert fault after GC param=charCount' \
        'builder append fault after GC actual=Int32:-7' 'StringBuilder collection faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: builder collection fault witness missing: $line" >&2; exit 1; }
    done

    gate_capture_ok "$out/assert-native-9" run_bounded "./$out/StringBuild"

    native="$out/assert-native-9.stdout"

    gate_capture_ok "$out/assert-before-10" run_bounded dotnet "$_CG_APP" before-format-faults
    before="$out/assert-before-10.stdout"

    prefix="$out/assert-prefix-18.stdout"

    gate_output select "$native" "$prefix" --before '== String format faults ==' --policy crlf
    gate_output compare "$prefix" "$before"
    for line in '== String format faults ==' \
        'format:0:0 param=format' \
        'format:1:0 param=args' \
        'format provider:0:0 param=format' \
        'format provider:1:0 param=args' \
        'format:4:3 type=FormatException' \
        'format:4:3 message=Index (zero based) must be greater than or equal to zero and less than the size of the argument list.' \
        'format fault after GC:0 param=format' \
        'format fault after GC:1 message=Index (zero based) must be greater than or equal to zero and less than the size of the argument list.' \
        'String format faults end'; do
        gate_output witness "$native" "$line" --count any --policy crlf \
            || { echo "FAIL: String format fault witness missing: $line" >&2; exit 1; }
    done

    headerless_format_provider_asserts "$out"

    gate_capture_ok "$out/before-builder-public-overloads" run_bounded dotnet "$_CG_APP" before-builder-public-overloads
    gate_output prefix "$native" "$out/before-builder-public-overloads.stdout" \
        --before '== StringBuilder public overloads ==' --policy crlf
    gate_output witness "$native" 'span edits=abIQpq-/.IQp.' 'moved=ab/4/5 source=0/0/5' \
        'rune access=128578/False/0' 'enumerated runes=/128578/89/65533' 'value join=|1.5|v1::' \
        'reentrant formatting=aXzzz\0|' 'provider line=[  1,5]|True' 'builder formats=1,5/43/765/21/21' \
        'custom line=>!  2:null| bc|' 'partial composite=>[2:x]' \
        'StringBuilder public overloads end' --count 1 --policy crlf

    gate_output select "$out/oracle.stdout" "$out/before-end-insertion.stdout" \
        --through 'StringBuilder public overloads end' --policy crlf
    gate_output prefix "$native" "$out/before-end-insertion.stdout" \
        --before '== StringBuilder end insertion capacity ==' --policy crlf
    gate_output witness "$native" 'initial capacity 32: 33/64 -> 34/64' 'initial capacity 64: 33/64 -> 34/65' \
        'bounded append after insert: ArgumentOutOfRangeException' 'bounded length/capacity=34/64' \
        'full remove after insert: length=0 capacity=16 allocated=0' --count 1 --policy crlf
}

corelib_diff_gate StringBuild
