#!/usr/bin/env bash
# A catch that ends at the IL boundary still emits a complete C++ handler.
# System.Exception.get_Message + GetType, including TypeLoadException's public
# constructor messages without entering its VM-only lazy formatter.
# Includes collection changes during enumeration and List.ForEach, empty
# Nullable.Value and invalid enum formats, with their specific messages.
# Runtime-created fault HResults match their types while constructor and explicit codes survive.
# dn2cpp's own catch+inspect code reads a caught exception's .Message and
# .GetType().Name to build a wrapped exception (MethodCompiler.Compile /
# Compilation.ScanBodyForGenerics) or a measure-gap record (MeasureGap.From), so
# before this slice ex.Message / ex.GetType() had no intrinsic mapping (5 self-host
# gaps: 2 own-code get_Message + 1 own-code GetType + 2 BCL *Exception.ToString
# GetType). An Exception-derived newobj is now intercepted to a message-carrying
# object (dn2cpp_exception_new) whose Dn2CppString* message slot get_Message reads;
# GetType reads the object header (== Object.GetType). The exception type-info + base
# chain still emit (the real ctor stays reached, only its message-dropping output is
# unused), so catch/throw/filter are unchanged. Output (Message, GetType().Name /
# .FullName across with-message / empty / (string,Exception) / base-default / null /
# typed catch / catch(Exception) / nested) diffs exact vs real .NET. CoreLib only.
# HResult storage is real (Exception.HResult get/set + GetBaseException), which also
# makes a parameterless Argument*/FileNotFound* exception's per-type default Message
# exact — its get_Message override picks the resource default via the real
# `HResult == COR_E_*` probe. All exercised below and diffed exact.
#
# Consolidated bucket — one sample project, one .cs per section, driven in order
# by samples/dotnet/ExceptionMessageSubset/Program.cs. Its last two sections are
# NOT about messages or type names, and this is the only place that says so; a
# later reader pruning the bucket by its heading would delete the suite's only
# desktop coverage of two EH region kinds:
#   * FaultSubset — a `fault` region. A C# try/finally inside a `yield` iterator
#     is lowered into the state machine's MoveNext as `try { } fault { }`, so an
#     exception unwinding through MoveNext runs the finally and re-raises, while
#     the normal path runs it through Dispose instead.
#   * FilterSubset — `filter`/`endfilter`. `catch (E) when (cond)` becomes an IL
#     region yielding 1 (run this handler) or 0 (continue the search); handlers
#     are tried in order, and a false filter on an inner try must let the
#     exception reach the outer one. Faults in a filter, including after an
#     async suspension, preserve the original exception and its throw site.
# Both arrived as `corelib_subset_gate` calls passing NO expected string at all,
# i.e. they only asserted exit 0; here they gain real .NET as an oracle.
#
# The third EH-region gate, build-and-run-nested-finally-subset.sh, deliberately
# did NOT fold: build-and-run-ios-sim-console.sh and build-and-run-wasm-console.sh
# each re-transpile NestedFinallySubset as their cross-compile EH probe, so the
# project has to keep existing.
#
# ConstBodyNullFaultSubset is the callvirt null check at a call site folded to a
# constant: a non-virtual callee whose body is `ldc; ret` never touches its
# receiver, so without the check kept at the fold a null receiver answers the
# constant instead of raising NullReferenceException.
#
# Runtime-raised argument fields and the shared-source whitespace guard are compared
# with .NET. Separate fixtures cover layouts without explicit exception constructors
# and Message-only fallback, including NUL and unpaired UTF-16 surrogates.
# UInt32 and Int32 bound messages retain their suffixes after a collection.
# Aggregate messages evaluate virtual inner getters lazily on each read.
# Enumerable aggregate constructors preserve collection and enumerator semantics.
# Aggregate ToString preserves nested virtual detail and each sibling's original index.
# Derived aggregate constructors retain snapshots and cached read-only collections;
# user fields and virtual or non-virtual Message reads preserve the aggregate prefix.
# Reflective constructor reachability retains unused legacy aggregate serialization bodies.
# MemberAccessException constructors retain messages, inner identity and the SystemException chain.
# StackTrace, Source and GetBaseException reach their overrides from calls, a delegate and
# ToString; assigned Source and Data stay with the exception, including a runtime-raised one.
source "$(dirname "$0")/_common.sh"
case "${DN2CPP_EXCEPTION_MESSAGE_FULL:-0}" in
    0|1) DN2CPP_EXCEPTION_MESSAGE_FULL=${DN2CPP_EXCEPTION_MESSAGE_FULL:-0} ;;
    *) echo 'DN2CPP_EXCEPTION_MESSAGE_FULL must be 0 or 1' >&2; exit 1 ;;
esac
if [ "$DN2CPP_EXCEPTION_MESSAGE_FULL" = 1 ]; then
    echo 'exception message coverage: aggregate and full isolated layout matrix'
else
    echo 'exception message coverage: aggregate, constructor-free fields and Message-only fallback'
    echo 'exception ancestry and general BCL fallback isolation: skipped (not selected); not counted as passed'
fi
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|exception-message-full:$DN2CPP_EXCEPTION_MESSAGE_FULL"
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/ExceptionMessageSubset/OrdinaryReflectionArgumentSubset.cs"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|ordinary-reflection-arguments:${DN2CPP_BEFORE_ORDINARY_REFLECTION_ARGUMENTS:-}"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|before-array-shape-fields|before-runtime-hresult|before-lazy-aggregate-message|before-aggregate-enumerable|before-derived-aggregate|before-aggregate-serialization"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|before-member-access-constructors|before-aggregate-details|before-help-link"

ancestry_app="gates/fixtures/runtime-exception-ancestry/bin/$CONFIG/$TFM/RuntimeExceptionAncestry.dll"
fields_app="gates/fixtures/runtime-argument-fields/bin/$CONFIG/$TFM/RuntimeArgumentFields.dll"
fallback_app="gates/fixtures/runtime-argument-fallback/bin/$CONFIG/$TFM/RuntimeArgumentFallback.dll"
general_app="gates/fixtures/general-argument-fallback/bin/$CONFIG/$TFM/GeneralArgumentFallback.dll"
build_gate_proj gates/fixtures/runtime-argument-fields/RuntimeArgumentFields.csproj
build_gate_proj gates/fixtures/runtime-argument-fallback/RuntimeArgumentFallback.csproj
argument_apps=("$fields_app" "$fallback_app")
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} $fields_app ${fields_app%.dll}.runtimeconfig.json ${fields_app%.dll}.deps.json $fallback_app ${fallback_app%.dll}.runtimeconfig.json ${fallback_app%.dll}.deps.json"
if [ "$DN2CPP_EXCEPTION_MESSAGE_FULL" = 1 ]; then
    build_gate_proj gates/fixtures/runtime-exception-ancestry/RuntimeExceptionAncestry.csproj
    build_gate_proj gates/fixtures/general-argument-fallback/GeneralArgumentFallback.csproj
    fallback_bcl="$(dirname "$(resolve_pinned_corelib)")/System.Collections.Concurrent.dll"
    argument_apps+=("$general_app")
    DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS $ancestry_app ${ancestry_app%.dll}.runtimeconfig.json ${ancestry_app%.dll}.deps.json $fallback_bcl $general_app ${general_app%.dll}.runtimeconfig.json ${general_app%.dll}.deps.json"
fi
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|runtime-argument-fixtures|cli:$(_gate_cli_hash)"

gate_extra_asserts() {
    local out="$1" native before prefix line app name fixture expected actual
    gate_capture_ok "$out/assert-native-1" run_bounded "./$out/ExceptionMessageSubset"
    native="$out/assert-native-1.stdout"

    local modified='InvalidOperationException: Collection was modified; enumeration operation may not execute.'
    gate_output witness "$native" --count 1 --policy crlf \
        "List enumeration: $modified" "Dictionary enumeration: $modified" \
        "HashSet enumeration: $modified" "Queue enumeration: $modified" "List.ForEach: $modified" \
        'Nullable.Value: InvalidOperationException: Cannot read the Value property of a Nullable object that has no value. Check HasValue before reading Value.' \
        'enum format: FormatException: Format string can be only "G", "g", "X", "x", "F", "f", "D" or "d".' || return $?

    gate_output witness "$native" --count 1 --policy crlf \
        'filter null: InvalidOperationException/first same=True origin=True' \
        'filter divide: InvalidOperationException/first same=True origin=True' \
        'async filter entered' 'filter async: InvalidOperationException/first same=True origin=True' || return $?

    gate_capture_ok "$out/before-help-link" run_bounded dotnet "$_CG_APP" before-help-link
    gate_output prefix "$native" "$out/before-help-link.stdout" --before '== exception help link ==' --policy crlf || return $?
    gate_output witness "$native" --count 1 --policy crlf 'help link default=True/True' \
        'help link values=link/first/second' 'help link empty=True' 'help link reset=True/second' \
        'help link virtual=3/1' 'help link runtime default=True' 'help link runtime=runtime' || return $?
    gate_output witness "$native" --count 1 --policy crlf \
        'member overrides=remote trace/remote source/remote base/remote base' 'member override in text=True' \
        'member aggregate base=child' 'member storage=assigned/5/1' 'member runtime storage=True' || return $?

    gate_capture_ok "$out/before-terminal-catch" run_bounded dotnet "$_CG_APP" before-terminal-catch
    gate_output prefix "$native" "$out/before-terminal-catch.stdout" --before 'terminal catch entered' --policy crlf || return $?
    gate_output witness "$native" 'terminal catch entered' 'terminal catch preserved exception=True' --count 1 --policy crlf || return $?

    gate_capture_ok "$out/before-aggregate-details" run_bounded dotnet "$_CG_APP" before-aggregate-details
    gate_output select "$native" "$out/aggregate-details-prefix.stdout" --before-prefix 'aggregate details=' \
        --policy crlf --compare-exact "$out/before-aggregate-details.stdout" || return 1

    prefix="$out/assert-prefix-22.stdout"

    gate_output select "$native" "$prefix" --before '== member access exception constructors ==' --policy crlf
    gate_capture_ok "$out/assert-before-2" run_bounded dotnet "$_CG_APP" before-member-access-constructors
    before="$out/assert-before-2.stdout"
    gate_output compare "$prefix" "$before"
    gate_capture_ok "$out/assert-before-3" run_bounded "./$out/ExceptionMessageSubset$EXE_EXT" before-member-access-constructors
    before="$out/assert-before-3.stdout"
    gate_output compare "$prefix" "$before"
    gate_output witness "$native" --policy crlf '== member access exception constructors ==' \
        'member access ctor: MemberAccessException/Cannot access member./8013151A/True' \
        'member access ctor: MemberAccessException/member/8013151A/True' \
        'member access ctor: MemberAccessException/nested/8013151A/True' 'member access inner: True' \
        'member access exception constructors end'
    prefix="$out/assert-prefix-23.stdout"
    gate_output select "$native" "$prefix" --before '== aggregate legacy serialization reachability ==' --policy crlf
    gate_capture_ok "$out/assert-before-4" run_bounded dotnet "$_CG_APP" before-aggregate-serialization
    before="$out/assert-before-4.stdout"
    gate_output compare "$prefix" "$before"
    gate_capture_ok "$out/assert-before-5" run_bounded "./$out/ExceptionMessageSubset$EXE_EXT" before-aggregate-serialization
    before="$out/assert-before-5.stdout"
    gate_output compare "$prefix" "$before"
    gate_output witness "$native" --count any --policy crlf \
        '== aggregate legacy serialization reachability ==' 'legacy aggregate message=legacy (inner)' \
        'legacy aggregate inner=True/fields=53/normal' 'legacy serialization calls=0' \
        'aggregate legacy serialization reachability end' || return 1
    prefix="$out/assert-prefix-24.stdout"
    gate_output select "$native" "$prefix" --before '== derived aggregate constructors and getters ==' --policy crlf
    gate_capture_ok "$out/assert-before-6" run_bounded dotnet "$_CG_APP" before-derived-aggregate
    before="$out/assert-before-6.stdout"
    gate_output compare "$prefix" "$before"
    gate_capture_ok "$out/assert-before-7" run_bounded "./$out/ExceptionMessageSubset$EXE_EXT" before-derived-aggregate
    before="$out/assert-before-7.stdout"
    gate_output compare "$prefix" "$before"
    gate_output witness "$native" --count any --policy crlf '== derived aggregate constructors and getters ==' \
        'derived ctor default fields=37/ctor' \
        'derived ctor message array count=2 first=True order=True cached=True' \
        'derived ctor list snapshot count=2 first=True order=True cached=True' \
        'derived custom sequence trace=Get/Move/Current/Move/Current/Move/Dispose/' \
        'derived custom collection trace=Count/Copy/' 'derived rewritten fields=41/after' \
        'derived read-only=True' 'derived read-only add=NotSupportedException' 'derived read-only count=2' \
        'derived null array=ArgumentNullException param=innerExceptions' \
        'derived null single=ArgumentNullException param=innerException' 'derived constructed reads=0/0' \
        'derived first message=lazy (derived-left:1) (derived-right:1)' 'derived second reads=2/2' \
        'derived nonvirtual base reads=3/3' 'derived own constructed reads=0/0/0' \
        'derived own virtual message=own/own base (own-left:1) (own-right:1)' 'derived own getter reads=1' \
        'derived own fault getter threw=InvalidOperationException:own getter' \
        'derived own fault getter reads=2' 'derived further fields=73/further' \
        'derived further level=9 constructed reads=0/0' 'derived inner fault reads=1/0' \
        'derived base inner fault reads=2/0' 'derived caught identity=True first=True' \
        'derived aggregate constructors and getters end' || return 1
    gate_capture_ok "$out/assert-before-8" run_bounded dotnet "$_CG_APP" before-aggregate-enumerable
    before="$out/assert-before-8.stdout"
    prefix="$out/assert-prefix-25.stdout"
    gate_output select "$native" "$prefix" --before '== aggregate enumerable constructors ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== aggregate enumerable constructors ==' \
        'enumerable constructed reads=0/0' 'custom sequence trace=Get/Move/Current/Move/Current/Move/Dispose/' \
        'collection trace=Count/Copy/' \
        'enumerable first message=One or more errors occurred. (first:1) (second:1)' \
        'enumerable second message=One or more errors occurred. (first:2) (second:2)' \
        'enumerable custom message=custom (first:3) (second:3)' \
        'ctor empty enumerable=One or more errors occurred. count=0' 'ctor empty custom sequence= count=0' \
        'enumerable null=ArgumentNullException param=innerExceptions' \
        'enumerable custom null=ArgumentNullException param=innerExceptions' \
        'enumerable null element=ArgumentException param=' \
        'enumerable null element trace=Get/Move/Current/Move/Current/Move/Dispose/ reads=3' \
        'sequence Get fault=sequence fault original=True dispose=False' 'sequence Get trace=Get/' \
        'sequence Move fault=sequence fault original=True dispose=False' \
        'sequence Move trace=Get/Move/Dispose/' \
        'sequence Current fault=sequence fault original=True dispose=False' \
        'sequence Current trace=Get/Move/Current/Dispose/' \
        'sequence Dispose fault=dispose fault original=False dispose=True' \
        'sequence Dispose trace=Get/Move/Current/Move/Dispose/' \
        'sequence Current+Dispose fault=dispose fault original=False dispose=True' \
        'sequence Current+Dispose trace=Get/Move/Current/Dispose/' 'aggregate enumerable constructors end' || return 1
    gate_output view "$native" "$out/enumerable-witnesses.lf" --policy crlf
    test "$(grep -Fc 'enumerable snapshot count=2 first=True order=True' "$out/enumerable-witnesses.lf")" = 5
    gate_capture_ok "$out/assert-before-9" run_bounded dotnet "$_CG_APP" before-lazy-aggregate-message
    before="$out/assert-before-9.stdout"
    prefix="$out/assert-prefix-26.stdout"
    gate_output select "$native" "$prefix" --before '== lazy aggregate Message ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== lazy aggregate Message ==' \
        'pair constructed reads=0/0 first=True order=True' \
        'pair first message=One or more errors occurred. (left:1) (right:1)' \
        'pair second message=One or more errors occurred. (left:2) (right:2)' 'ordinary stored=stored reads=2' \
        'throwing constructed reads=0/0 first=True order=True' \
        'throwing first getter threw=InvalidOperationException:message getter' 'throwing second reads=2/0' \
        'nested constructed reads=0 identity=True' \
        'nested second message=outer (One or more errors occurred. (nested:2)) (tail)' \
        'ctor snapshot=One or more errors occurred. (original) first=True element=True' \
        'ctor null array=ArgumentNullException param=innerExceptions' \
        'ctor null element=ArgumentException param=' \
        'ctor null single=ArgumentNullException param=innerException' \
        'aggregate UTF16=0062 0061 0073 0065 DFFF 0020 0028 0078 0000 D800 0079 0029' \
        'derived Message=derived/derived base base=derived base' 'lazy aggregate Message end' || return 1
    grep -Eq '^.*vt_ExceptionMessageSubset_ExceptionVirtualMembers_ChangingMessage\[\].*ChangingMessage_get_Message_m[0-9]+' "$out"/generated*.cpp \
        || { echo 'FAIL: the side-effecting Message override was not installed' >&2; return 1; }
    DN2CPP_BEFORE_ORDINARY_REFLECTION_ARGUMENTS=1 gate_capture_ok "$out/assert-before-10" run_bounded "./$out/ExceptionMessageSubset$EXE_EXT"
    before="$out/assert-before-10.stdout"
    prefix="$out/assert-prefix-27.stdout"
    gate_output select "$native" "$prefix" --before '-- ordinary reflection argument fields --' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '-- ordinary reflection argument fields --' \
        'Type.GetEnumUnderlyingType null receiver: NullReferenceException' \
        'Type.GetEnumNames null receiver: NullReferenceException' \
        'Type.GetEnumValuesAsUnderlyingType null receiver: NullReferenceException' \
        'ordinary reflection argument fields end' || return 1
    gate_capture_ok "$out/assert-before-11" run_bounded dotnet "$_CG_APP" before-runtime-hresult
    before="$out/assert-before-11.stdout"
    prefix="$out/assert-prefix-28.stdout"
    gate_output select "$native" "$prefix" --before '== runtime exception HResult ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '== runtime exception HResult ==' \
        'null receiver: NullReferenceException/80004003' 'throw null: NullReferenceException/80004003' \
        'array index: IndexOutOfRangeException/80131508' 'cast: InvalidCastException/80004002' \
        'unbox: InvalidCastException/80004002' 'checked conversion: OverflowException/80131516' \
        'checked addition: OverflowException/80131516' 'integer division: DivideByZeroException/80020012' \
        'integer remainder: DivideByZeroException/80020012' 'integer format: FormatException/80131537' \
        'parse null: ArgumentNullException/80004003' 'substring range: ArgumentOutOfRangeException/80131502' \
        'duplicate key: ArgumentException/80070057' 'missing key: KeyNotFoundException/80131577' \
        'read-only collection: NotSupportedException/80131515' \
        'changed collection: InvalidOperationException/80131509' \
        'disposed stream: ObjectDisposedException/80131622' \
        'missing constructor: MissingMethodException/80131513' 'array rank: RankException/80131517' \
        'array element type: ArrayTypeMismatchException/80131503' \
        'constructed null: NullReferenceException/80004003' \
        'constructed index: IndexOutOfRangeException/80131508' \
        'constructed cast: InvalidCastException/80004002' 'constructed overflow: OverflowException/80131516' \
        'constructed division: DivideByZeroException/80020012' 'constructed format: FormatException/80131537' \
        'constructed base: Exception/80131500' 'custom constructor code: CustomCode/81234567' \
        'custom argument: CustomArgument/80070057' 'aggregate default: AggregateException/80131500' \
        'assigned thrown code: Exception/0000007B' 'explicit HRESULT: COMException/81234567' \
        'runtime exception HResult end' || return 1
    gate_capture_ok "$out/assert-before-12" run_bounded "./$out/ExceptionMessageSubset" before-runtime-exception-chains
    before="$out/assert-before-12.stdout"
    prefix="$out/assert-prefix-29.stdout"
    gate_output select "$native" "$prefix" --before '== runtime exception ancestry ==' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" 'runtime exception ancestry end' --count any --policy crlf \
        || { echo 'FAIL: runtime exception ancestry section did not run' >&2; exit 1; }
    if [ "$DN2CPP_EXCEPTION_MESSAGE_FULL" = 1 ]; then
        fixture="$out/RuntimeExceptionAncestry"
        DN2CPP_STRICT_COMPLETION=1 invoke_cli "$ancestry_app" -r "$_CG_CORELIB" -o "$fixture"
        compile_console "$fixture" RuntimeExceptionAncestry
        gate_capture_ok "$out/assert-expected-13" run_bounded dotnet "$ancestry_app"
        expected="$out/assert-expected-13.stdout"
        gate_capture_ok "$out/assert-actual-14" run_bounded "./$fixture/RuntimeExceptionAncestry"
        actual="$out/assert-actual-14.stdout"

        gate_output compare "$actual" "$expected"
        gate_output byte-witness "$actual" --count any --policy crlf \
            'array index: IndexOutOfRangeException > SystemException > Exception > Object' \
            'no parameterless ctor: MissingMethodException > MissingMemberException > MemberAccessException > SystemException > Exception > Object' \
            'HRESULT E_FAIL: COMException > ExternalException > SystemException > Exception > Object' || exit 1
    fi
    gate_capture_ok "$out/assert-before-15" run_bounded dotnet "$_CG_APP" before-general-argument-fields
    before="$out/assert-before-15.stdout"
    prefix="$out/assert-prefix-30.stdout"
    gate_output select "$native" "$prefix" --before '-- general BCL argument fields --' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '-- general BCL argument fields --' \
        'console null array pair=[<><>]' 'general BCL argument fields end' || exit 1
    gate_capture_ok "$out/assert-before-16" run_bounded dotnet "$_CG_APP" before-runtime-fields
    before="$out/assert-before-16.stdout"

    prefix="$out/assert-prefix-31.stdout"

    gate_output select "$native" "$prefix" --before '-- runtime-raised argument fields --' --policy crlf \
        --compare-exact "$before"
    gate_output witness "$native" --count any --policy crlf '-- runtime-raised argument fields --' \
        'dictionary null key: ArgumentNullException param=key' \
        'builder repeat: ArgumentOutOfRangeException param=repeatCount actual=-1 actual-type=Int32' \
        'builder window null: ArgumentNullException param=value' '-- runtime-raised parameter names --' \
        'polyfill blank NUL message: ArgumentException param=Argument is whitespace' \
        'polyfill blank surrogate message: ArgumentException param=Argument is whitespace' || exit 1
    local array_before array_prefix
    gate_capture_ok "$out/assert-array_before-17" run_bounded "$out/ExceptionMessageSubset$EXE_EXT" before-array-shape-fields
    array_before="$out/assert-array_before-17.stdout"
    array_prefix="$out/assert-prefix-32.stdout"
    gate_output select "$native" "$array_prefix" --before '-- runtime Array argument fields --' --policy crlf \
        --compare-exact "$array_before"
    gate_output witness "$native" --count any --policy crlf '-- runtime Array argument fields --' \
        'array-createinstance-length2: ArgumentOutOfRangeException param=length2 actual=-1 actual-type=Int32' \
        'array-getvalue-null-indices: ArgumentNullException param=indices' 'runtime Array argument fields end' || exit 1
    for app in "${argument_apps[@]}"; do
        name=$(basename "${app%.dll}")
        fixture="$out/$name"
        if [ "$name" = GeneralArgumentFallback ]; then
            invoke_cli "$app" -r "$_CG_CORELIB" -r "$fallback_bcl" -o "$fixture"
        else
            invoke_cli "$app" -r "$_CG_CORELIB" -o "$fixture"
        fi
        compile_console "$fixture" "$name"
        gate_capture_ok "$fixture/assert-expected-18" run_bounded dotnet "$app"
        expected="$fixture/assert-expected-18.stdout"
        gate_capture_ok "$fixture/assert-actual-19" run_bounded "./$fixture/$name"
        actual="$fixture/assert-actual-19.stdout"

        gate_output compare "$actual" "$expected"
        if [ "$app" = "$fields_app" ]; then
            for line in '-- argument fields without constructors --' \
                'substring negative start: ArgumentOutOfRangeException:startIndex' \
                'actual=-1:Int32' \
                'builder count: ArgumentOutOfRangeException:repeatCount' \
                'join null: ArgumentNullException:value' \
                'dictionary null: ArgumentNullException:key' \
                'ilist null: ArgumentNullException:item'; do
                gate_output byte-witness "$actual" "$line" --count any --policy crlf \
                    || { echo "FAIL: constructor-free argument witness missing: $line" >&2; exit 1; }
            done
        elif [ "$name" = GeneralArgumentFallback ]; then
            local binds
            binds=$(grep '^const Dn2CppTypeBind dn2cpp_type_binds' "$fixture/generated.cpp")
            if [[ "$binds" == *'&dn2cpp_argument_exception_type'* ||
                "$binds" == *'&dn2cpp_argument_null_exception_type'* ||
                "$binds" == *'&dn2cpp_argument_out_of_range_exception_type'* ||
                "$binds" == *'&dn2cpp_culture_not_found_exception_type'* ]]; then
                echo 'FAIL: general Message-only fixture bound an argument exception layout' >&2
                exit 1
            fi
            gate_output byte-witness "$actual" 'general BCL Message fallback end' --count any --policy crlf \
                || { echo 'FAIL: general Message-only fixture did not run' >&2; exit 1; }
            local decimal_prefix decimal_before
            decimal_prefix="$out/assert-prefix-33.stdout"
            gate_output select "$actual" "$decimal_prefix" --before '-- decimal parse Message fallback --' --policy crlf
            gate_capture_ok "$out/assert-decimal_before-20" run_bounded dotnet "$app" before-decimal-fault-text
            decimal_before="$out/assert-decimal_before-20.stdout"
            gate_output compare "$decimal_prefix" "$decimal_before"
            gate_output byte-witness "$actual" 'decimal parse Message fallback end' --count any --policy crlf \
                || { echo 'FAIL: decimal Message-only faults did not run' >&2; exit 1; }
            local culture_prefix culture_before
            culture_prefix="$out/assert-prefix-34.stdout"
            gate_output select "$actual" "$culture_prefix" --before '-- culture Message fallback --' --policy crlf
            gate_capture_ok "$out/assert-culture_before-21" run_bounded dotnet "$app" before-culture-fault-text
            culture_before="$out/assert-culture_before-21.stdout"
            gate_output compare "$culture_prefix" "$culture_before"
            gate_output byte-witness "$actual" 'culture Message fallback end' --count any --policy crlf \
                || { echo 'FAIL: culture Message-only faults did not run' >&2; exit 1; }
        else
            grep -Fxq 'const int32_t dn2cpp_type_bind_count = 0;' "$fixture/generated.cpp" \
                || { echo 'FAIL: fallback fixture reached a managed exception layout' >&2; exit 1; }
            for line in '-- argument Message fallback --' \
                "Value cannot be null. (Parameter 'a<nul>b')" \
                "Value cannot be null. (Parameter 'a<sur>b')" \
                "a<nul>b (Parameter 'Argument is whitespace')" \
                "a<sur>b (Parameter 'Argument is whitespace')" \
                '-- bound Message fallback --' 'bound Message fallback end' \
                "insert unsigned: startIndex ('4294967295') must be less than or equal to '3'. (Parameter 'startIndex')|Actual value was 4294967295." \
                "array wrapped room: startIndex ('0') must be less than or equal to '-2147483645'. (Parameter 'startIndex')|Actual value was 0."; do
                gate_output byte-witness "$actual" "$line" --count any --policy crlf \
                    || { echo "FAIL: fallback argument witness missing: $line" >&2; exit 1; }
            done
        fi
    done
}

corelib_diff_gate ExceptionMessageSubset
