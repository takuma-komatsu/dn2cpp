#!/usr/bin/env bash
# Boxing a PRIMITIVE value type: what `box`/`unbox.any` do to a type the runtime
# models as an intrinsic (no emitted ti_*), and what the Object virtuals recover
# from the resulting handle. Consolidated bucket — one sample project, one .cs per
# section, driven in order by samples/dotnet/BoxingPrimitives/Program.cs. CoreLib
# only; the program is its own oracle (exact diff vs real .NET).
#
#   * BoxPrimitiveSubset — char + the small integers (Byte/SByte/Int16/UInt16/
#     UInt32): box, ToString (Object.ToString / value concat), unbox round trip.
#     Each gained a runtime Dn2CppTypeInfo + TypeInfoExpr entry; before that,
#     `box of Char is not supported`.
#   * IntPtrBox — IntPtr/UIntPtr as primitives (dn2cpp_intptr_type /
#     dn2cpp_uintptr_type, 8-byte payload): GetType().FullName, statically typed
#     and boxed ToString, interpolation holes, unbox round trip, `is`
#     discrimination, boxed Equals/GetHashCode, and the >int-range boundary.
#   * BoxedComparableSubset — NOT a boxing test at heart: the unconstrained
#     `(IComparable<T>)box.CompareTo` cast form and the box-to-interface form,
#     both devirtualized to a typed three-way compare, plus the
#     Comparer<T>.Default order real .NET routes through ObjectComparer<T>
#     (Comparer<object>, object[] Array.Sort) and the Vector128<T> case that must
#     throw on both sides because Vector128<T> is not orderable.
#   * PrimitiveCompareHashSubset — an EMIT-ONLY intercept (Int32/UInt32 are
#     already intrinsic types, so reachability already cut the BCL bodies):
#     int/uint CompareTo returning the SIGN not the difference, and the
#     int/long/ulong/IntPtr GetHashCode folds — through comparer lambdas as well
#     as direct calls, which is the shape dn2cpp's own catch-clause and flag-enum
#     sorts reach them in.
#   * BoxedBuiltinItfDispatchSubset — NOT a boxing test either: the runtime ITABLE
#     over a boxed built-in. The const primitive/Decimal/date-time type-infos
#     take no dispatch map, so dn2cpp_resolve_interface_walk's last arm hands back a
#     slot table built from the interface's own emitted method rows; the section
#     prints each type TEST beside the CALL, since the invariant is that the set
#     answering `is IConvertible` and the set that can dispatch one are one set. Its
#     IComparable half is also the only coverage of dn2cpp_object_compare's Decimal
#     and date/time ordering arms.
#   * BoxedNegativeItfSubset — the NEGATIVE half of that itable test, and not a
#     boxing test either: `is IEnumerable` / IList / IDictionary / ICollection /
#     IEnumerable<char> over boxed float/double/int/enum/DateTime/decimal, each
#     of which must answer False, against string and int[] as the True controls.
#     The positive matrix above cannot see a type test that OVER-admits, and the
#     arm one lets run reads the box payload as a type pointer.
#   * ConstrainedObjectEqualsSubset — the RECEIVER side of that hazard, over a
#     generic wrapper: `constrained. !T; callvirt object::Equals(object)` boxes
#     only the ARGUMENT, so a receiver left unboxed at the call site is its own
#     bits read as a type-info (0.003f as a Dn2CppTypeInfo* — a SIGSEGV, seen in
#     a real game's settings comparison). Every T kind that reaches the prefix:
#     the primitives, enum, an overriding struct, decimal/DateTime, string and
#     object — the last four being the arms that already boxed.
#   * PrimitiveObjectCompareSubset — both CompareTo siblings on every scalar primitive:
#     typed ordering, plus the object overload's null, exact-box and foreign-type paths.
#     Sub-word integers and Char pin their raw difference directly and via IComparable.
#   * PrimitiveEqualsObjectSubset — Equals(object) over every non-floating primitive
#     value type: same-type payload, sub-word/pointer edge cases, wrapper structs, and
#     virtual method groups over boxed byte/int/nint receivers.
#   * BoxedClrRelationSubset — the CLR interfaces a boxed primitive, decimal or date
#     type implements beyond its dispatch arm (INumber<T>, IBinaryInteger<T>,
#     IAdditionOperators, IMinMaxValue<T>, IParsable<T>/ISpanParsable<T>,
#     IUtf8SpanFormattable, ISerializable, IDeserializationCallback), asked through the
#     type test and IsAssignableFrom with negatives beside them; String's asked through
#     reflection alone; and IUtf8SpanFormattable.TryFormat called through the
#     interface into a fitting and a too-small buffer. Its extra asserts pin that
#     Int32's answers come from the relation rows the init prologue installs, and that
#     the output before the section is unchanged.
#   * StringTypedComparisonSubset — String's typed comparison interface map,
#     including canonical reference dispatch, null arguments and custom receivers.
#   * NullReceiverVirtualSubset's final section preserves the result of a constrained
#     String ToString call, so a null return cannot mask a missing receiver fault.
#   * NullableBoxDispatchSubset calls ToString, Equals and GetHashCode on one
#     closed Nullable<T> and formats another only through interpolation.
#   * UnboxPointerStoreSubset writes Int16, SByte, UInt16, Char and enums over the signed
#     two into their boxes through Unsafe.Unbox, across a change of sign, and reads each
#     back by unboxing, text, equality, hash, conversion, array element widening and an
#     invocation of a method that an enum inherits.
#     Marshal.StructureToPtr writes only the bytes of such a value.
#
# The culture pin is the driver's first two statements, NOT an InvariantGlobalization
# property — that one pins only the oracle and drops ICU (stated at the
# csproj's own PropertyGroup, where the absence would otherwise read as an oversight).
source "$(dirname "$0")/_common.sh"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|boxed-clr-relations-prefix:${DN2CPP_BEFORE_BOXED_CLR_RELATIONS:-}"

comparison_prior_extra_asserts() {
    local out="$1" managed
    for managed in Byte SByte Int16 UInt16 IntPtr UIntPtr; do
        if awk -v managed="$managed" '
                BEGIN {
                    sig = managed "_Equals_m[0-9]+\\(t_System_" managed "\\* [^,]+, Dn2CppObject\\*"
                }
                $0 == "// System." managed "::Equals" { real_body = 1; next }
                real_body {
                    if ($0 ~ sig) found = 1
                    real_body = 0
                }
                END { exit !found }
            ' "$out/generated.h" "$out"/generated*.cpp; then
            echo "FAIL: real System.${managed}.Equals(object) body remained emitted" >&2
            return 1
        fi
    done
    echo "sub-word and pointer Equals(object) real bodies are absent: OK"

    gate_capture_ok "$out/boxed-relations" run_bounded "$out/BoxingPrimitives$EXE_EXT"
    gate_output witness "$out/boxed-relations.stdout" --policy crlf --count any \
        '== boxed CLR relations ==' \
        'int INumber<int>: is=True assignable=True' \
        'int INumber<long>: is=False assignable=False' \
        'utf8 int X4: True:4:30304646'
    DN2CPP_BEFORE_BOXED_CLR_RELATIONS=1 gate_capture_ok "$out/before-boxed-clr-relations" \
        run_bounded "$out/BoxingPrimitives$EXE_EXT"
    gate_output select "$out/boxed-relations.stdout" "$out/boxed-clr-relations-prefix.stdout" \
        --before '== boxed CLR relations ==' --policy crlf
    gate_output compare "$out/before-boxed-clr-relations.stdout" "$out/boxed-clr-relations-prefix.stdout"
    # Int32's row set in the init prologue's relation table names INumber<int>.
    local int_rows
    int_rows=$(grep -ho '{ &dn2cpp_int32_type, rel_itfs_[0-9]*,' "$out"/generated*.cpp \
        | grep -o 'rel_itfs_[0-9]*' || true)
    if [ -z "$int_rows" ] || ! grep -Eq "^static const Dn2CppInterfaceEntry $int_rows\[\] = .*\{ &ti_System_Numerics_INumber_Int32, nullptr \}" \
            "$out"/generated*.cpp; then
        echo "FAIL: Int32's relation rows do not name INumber<int>" >&2
        return 1
    fi
    echo "boxed CLR relations answered from the relation rows: OK"
}

# Default order and equality preserve the earlier bucket and run the appended cases.
gate_extra_asserts() {
    local out="$1" native before prefix line
    comparison_prior_extra_asserts "$out"
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/BoxingPrimitives"
    native="$out/assert-native-1.stdout"

    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-default-comparison
    before="$out/assert-before-2.stdout"

    prefix="$out/assert-prefix-6.stdout"

    gate_output select "$native" "$prefix" --before '== default comparison validation ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== default comparison validation ==' \
        '== constrained CompareTo(object) ==' 'interface: 42 43 42 43 True False' \
        'constrained cross slots=23463/23452/456/-777/True/True/False' \
        'constrained struct comparer=True/False/2' 'default comparison validation end' || exit 1
    gate_capture_ok "$out/assert-before-3" run_bounded dotnet "$_CG_APP" before-ordinary-object-leaves
    before="$out/assert-before-3.stdout"

    prefix="$out/assert-prefix-7.stdout"

    gate_output select "$native" "$prefix" --before '== ordinary Object and value-type dispatch ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== ordinary Object and value-type dispatch ==' \
        '== constrained typed calls in a generic class ==' \
        '== null receivers of Object and IComparable members ==' '== boxed Nullable<T> dispatch ==' \
        '== null receivers of GetType ==' 'Equals override arguments end' 'constrained typed slots end' \
        'framework box equality end' 'constrained interface shapes end' 'GetType owner: System.String' \
        'GetType Array element: True/True' 'enum value-type fold: True' \
        'ordinary closed casts and owner checks end' 'ordinary Object and value-type dispatch end' || exit 1
    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-string-interface-dispatch
    before="$out/assert-before-4.stdout"

    prefix="$out/assert-prefix-8.stdout"

    gate_output select "$native" "$prefix" --before '== string typed interface dispatch ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== string typed interface dispatch ==' \
        'generic cast string compare: 1 0 -1 1 NRE' 'generic held string compare: 1 0 -1 1 NRE' \
        'custom typed string comparison: 17' 'string comparison relations: True False False' \
        'string typed interface dispatch end' || exit 1
    if ! awk '
            { sub(/\r$/, "") }
            $0 == "// StringTypedComparisonSubset.Program::Cast" { subject = 1; next }
            subject && /^(inline )?int32_t Program_Cast_TisCnRef_m[0-9]+\(.*\)$/ {
                body = 1; subject = 0; next
            }
            subject && /^\/\// { subject = 0 }
            body {
                if (/dn2cpp_resolve_interface/ && /&ti_System_IComparable__CnRef/) found = 1
                if (/^}/) body = 0
            }
            END { exit !found }
        ' "$out/generated.h" "$out"/generated*.cpp; then
        echo 'FAIL: string comparison did not exercise canonical interface dispatch' >&2
        exit 1
    fi
    gate_capture_ok "$out/assert-before-5" run_bounded dotnet "$_CG_APP" before-string-constrained-text
    before="$out/assert-before-5.stdout"

    prefix="$out/assert-prefix-9.stdout"

    gate_output select "$native" "$prefix" --before '== constrained String ToString receiver ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== constrained String ToString receiver ==' \
        'monomorphic string text: text NRE' 'shared string text: text NRE' \
        'constrained string text identity: True True' 'constrained String ToString receiver end' || exit 1
    if ! awk '
            { sub(/\r$/, "") }
            $0 == "// NullReceiverVirtualSubset.MonomorphicStringText_String::Read" { subject = 1; next }
            subject && /^(inline )?Dn2CppString\* MonomorphicStringText_[^(]+\(Dn2CppString\* a0\)$/ {
                body = 1; subject = 0; next
            }
            subject && /^\/\// { subject = 0 }
            body {
                if (/dn2cpp_null_check/ && /Dn2CppString\*\*/) found = 1
                if (/^}/) body = 0
            }
            END { exit !found }
        ' "$out/generated.h" "$out"/generated*.cpp; then
        echo 'FAIL: concrete constrained String ToString body was not exercised' >&2
        exit 1
    fi
    if grep -Eq '^// NullReceiverVirtualSubset.MonomorphicStringText_[^:]*CnRef::Read' "$out/generated.h" "$out"/generated*.cpp; then
        echo 'FAIL: monomorphic String ToString witness was shared' >&2
        exit 1
    fi
    gate_output witness "$native" --policy crlf '== nonescaping boxes ==' \
        'null results: False/20:True/10:True/10:False/20' 'null operands: 8' \
        'constrained nullable: Five/True/5 interpolated=Seven' || exit 1
    # Allocation counts need not match CoreCLR's optimization choices.
    gate_capture_ok "$out/nonescaping-box-allocations" \
        run_bounded "./$out/BoxingPrimitives" nonescaping-box-allocations
    gate_output witness "$out/nonescaping-box-allocations.stdout" --policy crlf \
        'null-check bytes int: 0; outcome: 640' 'null-check bytes nullable: 0; outcome: 640' || exit 1
    gate_capture_ok "$out/assert-before-6" run_bounded dotnet "$_CG_APP" before-unbox-pointer-stores
    gate_output select "$native" "$out/assert-prefix-10.stdout" --before '== stores through unbox pointers ==' \
        --policy crlf --compare-exact "$out/assert-before-6.stdout"
    gate_output witness "$native" --policy crlf \
        'Int16 -5 -5 45/2 -5 -5 equals=True/True/True/True hash=True key=True' \
        'Tilt Right Right 7 7 7 Right Right 7 equals=True hash=True flag=True' \
        'marshalled 65531 -5' 'invoked True' 'stores through unbox pointers end' || exit 1
}

corelib_diff_gate BoxingPrimitives
