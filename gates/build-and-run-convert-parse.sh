#!/usr/bin/env bash
# Consolidated Convert/Parse gate: Convert.To* surface, base conversions, Base64,
# Convert from object, Convert.ChangeType (+ extended + UInt64 TypeCode), and
# primitive Parse, including UTF-8 and span float parsing across fast, slow,
# subnormal, and overflow paths. Also System.Uri basics (TryCreate/ctor + component
# properties, ASCII hosts), transpiled from the real System.Private.Uri —
# hence the extra BCL reference. Also the System.ComponentModel TypeConverter
# surface (ArrayConverter / CollectionConverter ConvertTo + the
# GetConvertToException path), transpiled from the real
# System.ComponentModel.TypeConverter — its methods open with the BCL's
# bool-returning SR.UsingResourceKeys() guard, asserting the SR intrinsic
# pushes a bool for it instead of dropping the return value.
# TypeDescriptor's default attribute lookup also exercises an annotated
# parameter that retains a public static field's type initializer.
# A value-type converter lookup applies that parameter's member mask to a
# closed value type and converts through the found converter.
#
# Also integer-primitive TryFormat (TryFormatSubset, folded in from its own gate,
# with the three sections it already drove from its own tail). dn2cpp's own
# Compilation.Build SRM-decodes field signatures; SignatureDecoder.CheckHeader
# reaches Byte.TryFormat, so before that slice every integer primitive's real body
# routed through System.Number.TryFormat* (Int32ToHexChars / UInt32ToDecChars→
# Math.DivRem / NumberFormatInfo / IUtfChar.CastFrom / Span.TryCopyTo→
# Buffer.BulkMove / FastAllocateString / UInt32.LeadingZeroCount) — the dominant
# remaining console-self-host cascade. MethodCompiler lowers all eight integer
# primitives' TryFormat to dn2cpp_try_format_int|uint (the same byteWidth-aware
# formatters as ToString(format)), copying into the Span<char> buffer with .NET
# semantics (fits => write + charsWritten + true; too short => buffer untouched +
# charsWritten=0 + false); Compilation.ResolveCallTarget cuts the real bodies from
# reachability. The section also covers the .NET 8+ "B"/"b" binary specifier
# (BinaryFormatSubset), the shape-identical IUtf8SpanFormattable.TryFormat(
# Span<byte>, ...) UTF-8 twin (Utf8TryFormatSubset — direct + constrained-generic
# calls; the destination span's element type is the only discriminator between the
# two interface methods) and the float overload (FloatTryFormatSubset). The retired
# project set <InvariantGlobalization>true</…>; this one cannot — its NumberStyles /
# FloatParse sections assert real de-DE and fr-FR separators, which ICU-off would
# answer invariant — so the folded section pins CurrentCulture itself, for its own
# duration, at the tail of the driver. See the comment at that pin. That per-section
# pin is not the whole story: the oracle reads CurrentCulture for every
# double this bucket PRINTS, not only for the one "N0" that section formats, so the
# driver pins invariant for the whole program and the section's scope is now a
# statement of its own requirement rather than the thing that makes the gate green.
#
# Diffed exactly vs real .NET.
# Former gates: convert, convert-base, convert-base64, convert-object,
# convert-changetype, convert-changetype-ext, convert-changetype-uint64, parse,
# try-format-subset, float-parse-format-info.
# Convert validates Base64/Hex slices, Boolean text, radix syntax, empty result
# identity, and named faults with boxed bounds and UTF-16 messages.
# Integer string conversions cover null, overflow, and explicit and current culture signs.
# Convert from decimal checks rounding to even before integer overflow, floating-point
# bits, signed zero as a Boolean, and current-culture text with trailing zeros.
# Convert.ToString honors numeric providers, current date culture and user conversion interfaces.
# Boolean span Parse/TryParse and upper/lower hex encoding cover both UTF-16 and
# UTF-8 destinations, including short buffers that must remain untouched.
# Scalar Parse/TryParse overloads cover every string/UTF-16/UTF-8 entry point,
# native integers, Half, Decimal and wide integers, invalid styles and custom symbols.
# Currency styles cover signed affixes, culture-specific separators and symbol refusal.
# ChangeType forwards custom numeric providers only to consumed conversions.
# Unsupported DateTime, Boolean, Char and object conversions retain CLR faults.
# Checked Int128 and UInt128 widening runs through direct, constrained and delegate routes.
# Malformed checked-wide signatures are refused with and without ILDiet.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_numeric-signatures.sh"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} gates/_numeric-signatures.sh gates/fixtures/numeric-signatures"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|integer-utf8-prefix:before-invalid-integer-utf8|currency-prefix:before-currency-symbol|converter-prefix:before-default-type-converter|cli:$(_gate_cli_hash)"

gate_extra_asserts() {
    local out="$1" native before prefix line
    # Primitive parse inputs contain NUL; parity is raw and witness needles are text-only.
    native="$out/native.stdout"
    gate_capture_ok "$out/assert-before-int128" run_bounded dotnet "$_CG_APP" before-int128-checked
    gate_output select "$native" "$out/assert-prefix-int128.stdout" --before '== Int128 checked widening ==' --policy crlf \
        --compare-exact "$out/assert-before-int128.stdout"
    gate_output byte-witness "$native" 'Int128 checked widening end' 'UInt128 checked widening end' --count 1 --policy crlf
    gate_output status "$(cat "$out/native.status")" 0 || return 1

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-char-faults
    before="$out/assert-before-2.stdout"

    prefix="$out/assert-prefix-10.stdout"

    gate_output select "$native" "$prefix" --before '== Convert string char faults ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf '== Convert string char faults ==' \
        'char:0 param=value' 'char provider:0 param=value' 'char:1 type=FormatException' 'char:4 success' \
        'char:5 success' 'char after GC param=value' 'char object:2 success' 'object unit=97' 'object unit=55' \
        'char object:4 type=FormatException' 'Convert string char faults end' || exit 1
    gate_capture_ok "$out/assert-before-3" run_bounded dotnet "$_CG_APP" before-conversion-fields
    before="$out/assert-before-3.stdout"

    prefix="$out/assert-prefix-11.stdout"

    gate_output select "$native" "$prefix" --before '== Conversion validation fields ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf '== Conversion validation fields ==' \
        'base64 range:2:-1:-1:2 param=length' 'base64 chars:2:2:0:0:2147483647:0 success=0' \
        'try null string:4:0 success=False:0' 'try null string:4:4 type=NullReferenceException' \
        'empty base64 array=True' 'empty from hex=True' 'empty from base64 string=True' \
        'empty from base64 chars=True' 'white from base64 chars=True' \
        'conversion after GC:0 type=FormatException' 'conversion after GC:3 type=OverflowException' \
        'Conversion validation fields end' || exit 1
    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-span-conversions
    before="$out/assert-before-4.stdout"

    prefix="$out/assert-prefix-12.stdout"

    gate_output select "$native" "$prefix" --before '== Boolean spans and hex destinations ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf '== Boolean spans and hex destinations ==' \
        'bool span:0 success=False:False' 'bool span:4 success=True:True' 'bool span:5 success=True:False' \
        'bool slice=True' 'hex chars:5:False=False:0:?????' 'hex chars:6:True=True:6:00abff' \
        'hex bytes:6:False=True:6:30-30-41-42-46-46' 'empty hex chars=True:0' 'empty hex bytes=True:0' \
        'Boolean spans and hex destinations end' || exit 1
    gate_capture_ok "$out/assert-before-5" run_bounded dotnet "$_CG_APP" before-hex-decoding
    before="$out/assert-before-5.stdout"

    prefix="$out/assert-prefix-13.stdout"

    gate_output select "$native" "$prefix" --before '== hex decoding overloads ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf 'hex array utf8:00aBff success=00-AB-FF' \
        'hex decode utf8:00aBff:2=DestinationTooSmall:4:2:00-AB' 'empty hex chars array=True' \
        'empty hex utf8 array=True' 'hex decoding overloads end' || exit 1
    gate_capture_ok "$out/assert-before-6" run_bounded dotnet "$_CG_APP" before-primitive-parses
    before="$out/assert-before-6.stdout"

    prefix="$out/assert-prefix-14.stdout"

    gate_output select "$native" "$prefix" --before '== Primitive parse overloads ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf 'Boolean:Parse:chars=True' \
        'Char:Parse:string=漢' 'Primitive parse overloads end' || exit 1
    local type
    for type in SByte Byte Int16 UInt16 Int32 UInt32 Int64 UInt64 IntPtr UIntPtr Single Double Half Decimal; do
        gate_output byte-witness "$native" "$type:TryParse:utf8/styles/provider/out=True:42" --count any --policy crlf \
            || { echo "FAIL: scalar UTF-8 parsing did not run: $type" >&2; exit 1; }
    done
    for type in Int128 UInt128; do
        gate_output byte-witness "$native" "$type:TryParse:utf8/styles/provider/out=True:0:42" --count any --policy crlf \
            || { echo "FAIL: wide UTF-8 parsing did not run: $type" >&2; exit 1; }
    done
    gate_capture_ok "$out/assert-before-7" run_bounded dotnet "$_CG_APP" before-change-type-providers
    before="$out/assert-before-7.stdout"

    prefix="$out/assert-prefix-15.stdout"

    gate_output select "$native" "$prefix" --before '== ChangeType format providers ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf '== ChangeType format providers ==' \
        'provider Type:format Int32=minus12/1' 'provider TypeCode:format Int32=minus12/1' \
        'provider Type:parse fraction=-12.5/1' 'provider TypeCode:parse decimal=-12.5/1' \
        'provider Type:parse overflow=OverflowException/1' 'provider TypeCode:numeric=-12/0' \
        'provider Type:parse Char=x/0' 'provider TypeCode:wrong format=-12.5/1' \
        'ChangeType format providers end' || exit 1
    for type in Byte UInt16 UInt32 UInt64; do
        for line in "provider Type:parse $type=12/1" "provider TypeCode:parse $type=12/1"; do
            gate_output byte-witness "$native" "$line" --count any --policy crlf \
                || { echo "FAIL: ChangeType unsigned parsing witness missing: $line" >&2; exit 1; }
        done
    done
    gate_capture_ok "$out/assert-before-8" run_bounded dotnet "$_CG_APP" before-change-type-faults
    before="$out/assert-before-8.stdout"

    prefix="$out/assert-prefix-16.stdout"

    gate_output select "$native" "$prefix" --before '== ChangeType unsupported conversions ==' --policy crlf \
        --compare-exact "$before"
    gate_output byte-witness "$native" --count any --policy crlf '== ChangeType unsupported conversions ==' \
        'ChangeType fault Type:Int32 to DateTime=InvalidCastException' \
        'ChangeType fault TypeCode:Int32 to DateTime=InvalidCastException' \
        'ChangeType fault Type:DateTime to Decimal=InvalidCastException' \
        'ChangeType fault TypeCode:DateTime to Double=InvalidCastException' \
        'ChangeType fault Type:DateTime identity=01/02/2024 03:04:05' \
        'ChangeType fault TypeCode:DateTime string=01/02/2024 03:04:05' \
        'ChangeType fault Type:DateTime bad parse=FormatException' \
        'ChangeType fault TypeCode:Boolean to Char=InvalidCastException' \
        'ChangeType fault Type:Char to Decimal=InvalidCastException' \
        'ChangeType fault TypeCode:Object to Int32=InvalidCastException' \
        'ChangeType unsupported conversions end' || exit 1
    gate_capture_ok "$out/integer-utf8-before" run_bounded dotnet "$_CG_APP" before-invalid-integer-utf8
    gate_output select "$out/native.stdout" "$out/integer-utf8-prefix.stdout" \
        --before '== integer UTF8 validation ==' --policy crlf \
        --compare-exact "$out/integer-utf8-before.stdout"
    gate_output byte-witness "$out/native.stdout" '== integer UTF8 validation ==' \
        'valid replacement sign=True:-1' \
        'illegal lead try=False:0' \
        'illegal lead parse=FormatException:Input string was not in a correct format.' \
        'invalid style=ArgumentException:style' \
        'integer UTF8 validation end' \
        --count 1 --policy crlf

    gate_capture_ok "$out/currency-before" run_bounded dotnet "$_CG_APP" before-currency-symbol
    gate_output select "$native" "$out/currency-prefix.stdout" \
        --before='-- NumberStyles.Any / Currency (currency symbols) --' --policy crlf
    gate_output compare "$out/currency-prefix.stdout" "$out/currency-before.stdout"
    gate_output byte-witness "$native" --policy crlf 'currency en-US = 1234.50' \
        'currency signed en-US = -1234/-1234.5' 'currency suffix separators = 1234.50' \
        'currency suffix number fallback = 1234.50' 'currency prefix no number fallback ! FormatException' \
        'currency duplicate = False:0' 'currency disallowed = False:0' 'HexFloat parse=3/3'

    gate_capture_ok "$out/converter-before" run_bounded dotnet "$_CG_APP" before-default-type-converter
    gate_output select "$native" "$out/converter-prefix.stdout" \
        --before 'Default type converter: System.ComponentModel.TypeConverter' --policy crlf \
        --compare-exact "$out/converter-before.stdout"
    gate_output byte-witness "$native" 'Default type converter: System.ComponentModel.TypeConverter' \
        --count 1 --policy crlf

    gate_capture_ok "$out/annotated-attributes-before" run_bounded dotnet "$_CG_APP" before-annotated-attributes
    gate_output select "$native" "$out/annotated-attributes-prefix.stdout" \
        --before 'Annotated converter: SettingsConverter' --policy crlf \
        --compare-exact "$out/annotated-attributes-before.stdout"
    gate_output byte-witness "$native" 'Annotated converter: SettingsConverter' \
        'Attribute fixed: FixedPayload' 'Attribute named: NamedPayload' --count 1 --policy crlf

    gate_capture_ok "$out/generic-converter-before" run_bounded dotnet "$_CG_APP" before-generic-type-converter
    gate_output select "$native" "$out/generic-converter-prefix.stdout" \
        --before 'Generic converter: GenericSettingsConverter' --policy crlf \
        --compare-exact "$out/generic-converter-before.stdout"
    gate_output byte-witness "$native" 'Generic converter: GenericSettingsConverter' --count 1 --policy crlf

    gate_capture_ok "$out/value-type-converter-before" run_bounded dotnet "$_CG_APP" before-value-type-converter
    gate_output select "$native" "$out/value-type-converter-prefix.stdout" \
        --before 'Value type converter: Int32Converter 42' --policy crlf \
        --compare-exact "$out/value-type-converter-before.stdout"
    gate_output byte-witness "$native" 'Value type converter: Int32Converter 42' --count 1 --policy crlf

    gate_capture_ok "$out/powers-of-two-before" run_bounded dotnet "$_CG_APP" before-powers-of-two
    gate_output select "$native" "$out/powers-of-two-prefix.stdout" \
        --before 'Powers of two: 5.960464477539063E-08 1.5474251E+26' --policy crlf \
        --compare-exact "$out/powers-of-two-before.stdout"
    gate_output byte-witness "$native" 'Powers of two: 5.960464477539063E-08 1.5474251E+26' \
        '== Convert integer strings ==' 'i32 null success=0' 'i64 null success=0' \
        'i32 null provider success=0' 'i64 null provider success=0' \
        'i32 overflow type=OverflowException' 'i64 overflow type=OverflowException' \
        'i64 long overflow type=OverflowException' 'i16 provider success=-5' \
        'i32 provider success=-5' 'i64 provider success=-5' 'i32 current success=-5' 'i64 current success=-5' \
        'boxed fractions=1,5/1,5/1,5' 'boxed and typed signs=~3/~3/~3' \
        'boxed date=26.12.2026 00:00:00' 'formatted provider=null/same' 'convertible text=1' \
        'typed fractions=1,5/1,5' 'typed date=26.12.2026 00:00:00' 'typed text=True/x/text/True' \
        'decimal byte overflow type=OverflowException' \
        'decimal i32=2/-4' 'decimal i64=2/-4/9007199254740993' \
        'decimal i32 overflow type=OverflowException' 'decimal i64 overflow type=OverflowException' \
        'decimal bool=False/True' 'decimal text=-1,50' \
        --count 1 --policy crlf

    # Parsing plain digits still depends on the culture: a neutral one gets its number format
    # created, and a sign is matched before digits even when it is one.
    gate_capture_ok "$out/digit-cultures-oracle" run_bounded dotnet "$_CG_APP" digit-cultures-only
    gate_capture_ok "$out/digit-cultures-native" run_bounded "./$out/ConvertParse" digit-cultures-only
    gate_output compare "$out/digit-cultures-native.stdout" "$out/digit-cultures-oracle.stdout"
    gate_output byte-witness "$out/digit-cultures-native.stdout" 'Neutral culture: ~1' --count 1 --policy crlf
    gate_output byte-witness "$out/digit-cultures-native.stdout" 'Digit sign: -12 -12' --count 1 --policy crlf

    numeric_signature_regressions checked
}

corelib_diff_gate ConvertParse System.Private.Uri System.ComponentModel.TypeConverter --auto-ref

(
    gate_extra_asserts() {
        local out="$1" native
        native="$out/native.stdout"
        gate_output status "$(cat "$out/native.status")" 0 || return 1

        gate_output byte-witness "$native" --count any --policy crlf 'ChangeType unused provider=True' \
            'ChangeType unused identity=-12/-12' 'ChangeType unused numeric=-12/-12' \
            'ChangeType unused Boolean=True/True' 'ChangeType unused Char=x/x' \
            'ChangeType unused parse Boolean=True/True' 'ChangeType unused parse Char=x/x' \
            'ChangeType NumberFormatInfo=minus12/minus12' 'ChangeType unused Byte=12/12' \
            'ChangeType unused UInt16=12/12' 'ChangeType unused UInt32=4294967295/4294967295' \
            'ChangeType unused UInt64=18446744073709551615/18446744073709551615' \
            'ToInt32 null unused provider=0'
        if grep -Eq 'UnusedProvider_GetFormat_m[0-9]+[[:space:]]*\(' "$out/generated.h" "$out"/generated*.cpp; then
            echo 'FAIL: known ChangeType providers retained an unused GetFormat body' >&2
            exit 1
        fi
    }
    DN2CPP_SAMPLE_PROJECT_DIR=samples/dotnet/ConvertParse
    DN2CPP_GATE_EXTRA_INPUTS=samples/dotnet/ConvertParse
    corelib_diff_gate ChangeTypeKnownProvidersOnly
)
