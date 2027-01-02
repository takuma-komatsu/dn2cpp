#!/usr/bin/env bash
# Delegate.Method retains known selected owners, while unrelated member metadata strips.
# The full program compares each trim policy with live .NET. Its Object-virtual
# identities can select each allocated receiver's override, so their owners keep
# metadata. The isolated driver reads the same library types without those
# identities and pins the stripped reads and exact/generic-definition roots.
# A stripped type without an initializer still answers RunClassConstructor, and
# System.Enum's runtime handle refuses it when the image compiles no Enum initializer.
# GetMember over a stripped type's nested types refuses, as GetNestedTypes does.
# Activator argument binding refuses a trimmed constructor table, as GetConstructors does.
# Keep original IL metadata while comparing the native reflection policies.
# ILDiet with Conservative reflection trimming is covered by build-and-run-preserve-control.sh.
# A recognized lookup keeps its owner's metadata without a root; an unrecognized lookup
# warns when metadata or unreached method rows can strip; a root keeps rows, not bodies.
# A rooted interface that only a runtime name reaches keeps its implementers' rows.
# An array of an interface only a reflected property type names keeps its relations,
# a class argument's base chain included, even when code uses another instantiation.
# A closed generic only a rooted field names has its exact type and arguments. Creating a
# class only a signature names refuses, and does not report that it has no constructor.
# A constant Type.GetType or Assembly.GetType name emits its type without bodies.
# An inheriting attribute read passes a base class whose members are trimmed.
# GetMember("*") on an unknown type finds the members of a type the runtime owns. The rows
# of a runtime type that only a field names declare the generic definitions they name.
source "$(dirname "$0")/_common.sh"
source "$(dirname "$0")/_ildiet.sh"
# Delegate name lookup refuses stripped receiver metadata even for a soft bind failure.
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} samples/dotnet/TrimReflect/StrippedMembersOnly.csproj samples/dotnet/TrimReflect/StrippedMembersOnlyProgram.cs samples/dotnet/TrimReflect/keep-signature-template.xml samples/dotnet/TrimReflect/RecognizedLookupOnly.csproj samples/dotnet/TrimReflect/RecognizedLookupOnlyProgram.cs"
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|delegate-method-prefix:${DN2CPP_BEFORE_DELEGATE_METHOD:-}|member-enum-prefix:${DN2CPP_BEFORE_MEMBER_ENUM:-}|object-virtual-prefix:${DN2CPP_BEFORE_OBJECT_VIRTUAL:-}|unrecorded-receiver-prefix:${DN2CPP_BEFORE_UNRECORDED_RECEIVER:-}|reflected-unrecorded-receiver-prefix:${DN2CPP_BEFORE_REFLECTED_UNRECORDED_RECEIVER:-}|runtime-template-prefix-argv:before-runtime-template-members|property-accessors-prefix-argv:before-property-accessors"
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|delegate-name-bindings-prefix-argv:before-delegate-name-bindings|isolated-stripped-members:plain,trimmed,rooted|recognized-lookup-owners:plain,trimmed,rooted|recognized-lookup-prefix:${DN2CPP_BEFORE_RECOGNIZED_LOOKUP:-}|unknown-method-prefix:${DN2CPP_BEFORE_UNKNOWN_METHOD_LOOKUP:-}|runtime-name-prefix:${DN2CPP_BEFORE_RUNTIME_LOOKUP_NAME:-}"

case "${DN2CPP_TRIM_REFLECTION_FULL:-0}" in
    0|1) DN2CPP_TRIM_REFLECTION_FULL=${DN2CPP_TRIM_REFLECTION_FULL:-0} ;;
    *) echo 'DN2CPP_TRIM_REFLECTION_FULL must be 0 or 1' >&2; exit 1 ;;
esac
DN2CPP_GATE_EXTRA_CONTEXT="$DN2CPP_GATE_EXTRA_CONTEXT|trim-reflection-full:$DN2CPP_TRIM_REFLECTION_FULL"
if [ "$DN2CPP_TRIM_REFLECTION_FULL" = 1 ]; then
    echo 'trim-reflection profile: full policy and preprocessing matrices'
else
    echo 'trim-reflection profile: trimmed aggregate, rooted isolated members and unrooted lookup owners'
    echo 'trim-reflection plain/root/preprocessing matrix checks: skipped (not selected); not counted as passed'
fi

PROJECT=TrimReflect
LIBNAME=TrimReflectLib

echo "== Building the app + reference library assemblies =="
build_proj "samples/dotnet/$PROJECT/$PROJECT.csproj"
APP="samples/dotnet/$PROJECT/bin/$CONFIG/$TFM/$PROJECT.dll"
# Named LIBDLL, not LIB: on Windows, ensure_msvc_env (_common.sh) exports LIB as
# the real MSVC library-search-path env var, and bash's export attribute sticks
# across a later plain reassignment — a same-named `LIB=` here would silently
# clobber it with this one DLL path, and link.exe would then fail to find even
# kernel32.lib.
LIBDLL="samples/dotnet/$PROJECT/bin/$CONFIG/$TFM/$LIBNAME.dll"
CORELIB=$(locate_corelib)
echo "corelib: $CORELIB"
# TemplateMembers builds its generic types from Type parameters, which no site resolves.
TEMPLATE_KEEP="samples/dotnet/$PROJECT/keep-template-members.xml"

# Delegate.Method witnesses keep every selected-owner answer observable.
assert_delegate_method_lines() {
    local out="$1" line
    gate_output view "$out" "$out.records" --policy crlf
    shift
    gate_output witness "$out" '== Delegate.Method over stripped receivers ==' --count any --policy crlf \
        || { echo "FAIL: the Delegate.Method section did not run" >&2; exit 1; }
    local enum_before enum_prefix
    enum_before="$OUT/check-enum_before-1.stdout"
    DN2CPP_BEFORE_MEMBER_ENUM=1 gate_capture_ok "${enum_before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT"
    enum_prefix="$out.prefix"
    gate_output select "$out" "$enum_prefix" --before '== enum named by a reflected field ==' --policy crlf
    gate_output compare "$enum_prefix" "$enum_before" --policy crlf
    gate_output witness "$out" '  GetFields -> LibShade fields=3' --count any --policy crlf \
        || { echo 'FAIL: member-only enum section did not run' >&2; exit 1; }
    for line in "$@"; do
        grep -Fq -- "$line" "$out.records" \
            || { echo "FAIL: Delegate.Method witness missing: $line" >&2; exit 1; }
    done
}

# The Object-virtual Delegate.Method witnesses. The output before the section's
# header must equal a run that stops before it.
assert_object_virtual_lines() {
    local out="$1" line before prefix
    gate_output view "$out" "$out.records" --policy crlf
    shift
    gate_output witness "$out" '== Delegate.Method of Object virtuals over stripped receivers ==' --count any --policy crlf \
        || { echo "FAIL: the Object-virtual Delegate.Method section did not run" >&2; exit 1; }
    before="$OUT/check-before-2.stdout"
    DN2CPP_BEFORE_OBJECT_VIRTUAL=1 gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT"
    prefix="$out.prefix"
    gate_output select "$out" "$prefix" --before '== Delegate.Method of Object virtuals over stripped receivers ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    for line in "$@"; do
        grep -Fq -- "$line" "$out.records" \
            || { echo "FAIL: Object-virtual Delegate.Method witness missing: $line" >&2; exit 1; }
    done
}

# The reflection-bound section is the program's last: the output before its header
# must equal a run that stops before it, and every arm names the row.
assert_reflected_unrecorded_lines() {
    local out before prefix
    out="$1"
    gate_output view "$out" "$out.records" --policy crlf
    gate_output witness "$out" '== reflection-bound Delegate.Method over a receiver without a recorded case ==' --count any --policy crlf \
        || { echo "FAIL: the reflection-bound unrecorded-receiver section did not run" >&2; exit 1; }
    before="$OUT/check-before-3.stdout"
    DN2CPP_BEFORE_REFLECTED_UNRECORDED_RECEIVER=1 gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT"
    prefix="$out.prefix"
    gate_output select "$out" "$prefix" --before '== reflection-bound Delegate.Method over a receiver without a recorded case ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    gate_output witness "$out" '  reflected unrecorded generic virtual -> LibGvmShape/gvm-base' --count any --policy crlf \
        || { echo "FAIL: reflection-bound unrecorded-receiver witness missing" >&2; exit 1; }
}

# The witnesses for receivers without a recorded case. The output before its header
# must equal a run that stops before it.
assert_unrecorded_receiver_lines() {
    local out="$1" line before prefix
    gate_output view "$out" "$out.records" --policy crlf
    shift
    gate_output witness "$out" '== Delegate.Method over receivers without a recorded case ==' --count any --policy crlf \
        || { echo "FAIL: the unrecorded-receiver Delegate.Method section did not run" >&2; exit 1; }
    before="$OUT/check-before-4.stdout"
    DN2CPP_BEFORE_UNRECORDED_RECEIVER=1 gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT"
    prefix="$out.prefix"
    gate_output select "$out" "$prefix" --before '== Delegate.Method over receivers without a recorded case ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    for line in "$@"; do
        grep -Fq -- "$line" "$out.records" \
            || { echo "FAIL: unrecorded-receiver Delegate.Method witness missing: $line" >&2; exit 1; }
    done
}

# The template section matches CLR under each trim policy; stripped reads remain frozen.
assert_runtime_template_members() {
    local actual="$1" before prefix expected_section actual_section line
    before="$OUT/check-before-5.stdout"
    gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT" before-property-accessors || return $?
    prefix="$actual.prefix"
    gate_output select "$actual" "$prefix" --before '== property accessors under trim ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    before="$OUT/check-before-6.stdout"
    gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT" before-runtime-template-members || return $?
    prefix="$actual.prefix"
    gate_output select "$actual" "$prefix" --before '== typeof-kept runtime template members ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    expected_section="$OUT/check-expected_section-7.stdout"
    gate_capture_ok "${expected_section%.stdout}" run_bounded dotnet "$APP" || return $?
    actual_section="$actual.template-section"
    gate_output select "$actual" "$actual_section.from" --from '== typeof-kept runtime template members ==' --policy crlf
    gate_output select "$actual_section.from" "$actual_section" --before 'typeof-kept runtime template members end' --policy crlf
    gate_output select "$expected_section" "$expected_section.from" --from '== typeof-kept runtime template members ==' --policy crlf
    gate_output select "$expected_section.from" "$expected_section.selected" --before 'typeof-kept runtime template members end' --policy crlf
    gate_output compare "$actual_section" "$expected_section.selected"
    gate_output witness "$actual" --count any --policy crlf '== typeof-kept runtime template members ==' \
        '  application Widget GetMethod/Invoke -> AppTemplateRead`1/application:Widget/same=True' \
        '  library Widget GetMethod/Invoke -> LibTemplateRead`1/library:Widget/same=True' \
        '  library Widget Delegate.Method -> LibTemplateRead`1/library:Widget' \
        '  library Int32 GetMethod/Invoke -> LibTemplateRead`1/library:Int32/same=True' \
        '  library Int32 Delegate.Method -> LibTemplateRead`1/library:Int32' \
        '  library Widget generic Delegate.Method -> LibTemplateRead`1/Widget/Int32' \
        '  library Int32 generic Delegate.Method -> LibTemplateRead`1/Int32/Int32' \
        'typeof-kept runtime template members end' '== property accessors under trim ==' \
        '  app accessor=get_Name/same=True' 'property accessors under trim end' || return 1
}

assert_named_delegate_lines() {
    local out="$1" before prefix line
    gate_output view "$out" "$out.records" --policy crlf
    shift
    before="$OUT/check-before-8.stdout"
    gate_capture_ok "${before%.stdout}" run_bounded "$OUT/$PROJECT$EXE_EXT" before-delegate-name-bindings
    prefix="$out.prefix"
    gate_output select "$out" "$prefix" --before '== delegate method names under trim ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    for line in '== delegate method names under trim ==' '  app name=42' \
        '  inherited name=1' 'delegate method names under trim end' "$@"; do
        grep -Fq -- "$line" "$out.records" \
            || { echo "FAIL: delegate name trim witness missing: $line" >&2; return 1; }
    done
}

if [ "$DN2CPP_TRIM_REFLECTION_FULL" = 1 ]; then
# ── Arm 1: explicit opt-out — live diff against real .NET ──────────────────────────────
echo "== Arm 1/4: --reflection-trim-level none, exact diff vs real .NET =="
OUT=artifacts/trimreflect
invoke_cli "$APP" --no-ildiet -r "$CORELIB" -r "$LIBDLL" --link-xml "$TEMPLATE_KEEP" --reflection-trim-level none -o "$OUT"
if gate_cache_check "$OUT" "trim-reflection-plain|no-ildiet|--reflection-trim-level none|$CORELIB$(_gate_ctx_extras)" \
        "$APP" "$LIBDLL" "${APP%.dll}.runtimeconfig.json" "${APP%.dll}.deps.json" "$TEMPLATE_KEEP"; then
    gate_cache_hit_msg
else
    compile_console "$OUT" "$PROJECT"
    native="$OUT/check-native-9.stdout"
    gate_capture "${native%.stdout}" run_bounded "./$OUT/$PROJECT" || exit 1
    native_code=$(cat "${native%.stdout}.status")
    expected="$OUT/check-expected-10.stdout"
    gate_capture "${expected%.stdout}" run_bounded dotnet "$APP" || exit 1
    expected_code=$(cat "${expected%.stdout}.status")
    gate_output compare "$native" "$expected"
    gate_output status "$native_code" "$expected_code"
    assert_delegate_method_lines "$native" \
        '  inherited slot -> LibShape/shape' \
        '  overriding level -> LibCircle/circle' \
        '  inherited override -> LibCircle/circle' \
        '  generic virtual -> LibGvmLeaf/gvm-leaf' \
        '  interface slot -> LibWidget/8'
    assert_delegate_method_lines "$native" \
        '  unrelated stripped interface -> IDefaultKind/base' \
        '  selected stripped interface -> IChosenDefaultKind/chosen'
    assert_object_virtual_lines "$native" \
        '  object overriding level -> LibLabel.ToString/label' \
        '  object inherited override -> LibLabel.ToString/label' \
        '  object inherited body -> Object.ToString/TrimReflectLib.LibBare' \
        '  object hash override -> LibLabel.GetHashCode/7' \
        '  object reflected binding -> Object.ToString/label'
    assert_unrecorded_receiver_lines "$native" \
        '  instantiation interface binding -> LibGenericKind`1/generic-kind' \
        '  unrecorded generic virtual -> LibGvmShape/gvm-base'
    assert_reflected_unrecorded_lines "$native"
    assert_runtime_template_members "$native"
    assert_named_delegate_lines "$native" '  library name -> 42' \
        '  library missing soft name -> null' '  library static soft name -> null'
    before="$OUT/check-before-11.stdout"
    DN2CPP_BEFORE_DELEGATE_METHOD=1 gate_capture_ok "${before%.stdout}" run_bounded "./$OUT/$PROJECT"
    prefix="$native.prefix"
    gate_output select "$native" "$prefix" --before '== Delegate.Method over stripped receivers ==' --policy crlf
    gate_output compare "$prefix" "$before" --policy crlf
    gate_cache_commit
fi

fi

# ── Arm 2: --reflection-trim-level conservative — live diff ─────────────────────────────────────────
echo "== Trimmed aggregate: --reflection-trim-level conservative with native metadata, live diff vs real .NET =="
OUT=artifacts/trimreflect-trim
invoke_cli "$APP" --no-ildiet -r "$CORELIB" -r "$LIBDLL" --link-xml "$TEMPLATE_KEEP" --reflection-trim-level conservative \
    --reflection-metadata "$LIBNAME.LibWidget=native" -o "$OUT"
if gate_cache_check "$OUT" "trim-reflection-trim|no-ildiet|--reflection-metadata=$LIBNAME.LibWidget=native|$CORELIB$(_gate_ctx_extras)" \
        "$APP" "$LIBDLL" "${APP%.dll}.runtimeconfig.json" "${APP%.dll}.deps.json" "$TEMPLATE_KEEP"; then
    gate_cache_hit_msg
else
    grep -qw 'md_native_refl_ti_TrimReflectLib_LibWidget' "$OUT"/generated*.cpp \
        || { echo "FAIL: the selected LibWidget owner did not retain its selected native metadata layout" >&2; exit 1; }
    compile_console "$OUT" "$PROJECT"
    native="$OUT/check-native-12.stdout"
    gate_capture "${native%.stdout}" run_bounded "./$OUT/$PROJECT" || exit 1
    native_code=$(cat "${native%.stdout}.status")
    expected="$OUT/check-expected-13.stdout"
    gate_capture_ok "${expected%.stdout}" run_bounded dotnet "$APP"
    gate_output compare "$native" "$expected"
    gate_output status "$native_code" 0
    assert_delegate_method_lines "$native" \
        '  inherited slot -> LibShape/shape' \
        '  overriding level -> LibCircle/circle' \
        '  inherited override -> LibCircle/circle' \
        '  generic virtual -> LibGvmLeaf/gvm-leaf' \
        '  interface slot -> LibWidget/8' \
        '  unrelated stripped interface -> IDefaultKind/base' \
        '  selected stripped interface -> IChosenDefaultKind/chosen'
    assert_object_virtual_lines "$native" \
        '  object overriding level -> LibLabel.ToString/label' \
        '  object inherited override -> LibLabel.ToString/label' \
        '  object inherited body -> Object.ToString/TrimReflectLib.LibBare' \
        '  object hash override -> LibLabel.GetHashCode/7' \
        '  object reflected binding -> Object.ToString/label'
    assert_unrecorded_receiver_lines "$native" \
        '  instantiation interface binding -> LibGenericKind`1/generic-kind' \
        '  unrecorded generic virtual -> LibGvmShape/gvm-base'
    assert_reflected_unrecorded_lines "$native"
    assert_runtime_template_members "$native"
    assert_named_delegate_lines "$native" \
        '  library name -> 42' \
        '  library missing soft name -> null' \
        '  library static soft name -> null'
    gate_cache_commit
fi

if [ "$DN2CPP_TRIM_REFLECTION_FULL" = 1 ]; then
# ── Arm 3: --reflection-trim-level conservative with two roots — live diff ──────────────────────────
echo "== Arm 3/4: --reflection-root (exact + arity-stripped def name), live diff vs real .NET =="
OUT=artifacts/trimreflect-rooted
invoke_cli "$APP" --no-ildiet -r "$CORELIB" -r "$LIBDLL" --link-xml "$TEMPLATE_KEEP" --reflection-trim-level conservative \
    --reflection-root "$LIBNAME.LibWidget" --reflection-root "$LIBNAME.LibBox" -o "$OUT"
if gate_cache_check "$OUT" "trim-reflection-rooted|no-ildiet|$CORELIB$(_gate_ctx_extras)" \
        "$APP" "$LIBDLL" "${APP%.dll}.runtimeconfig.json" "${APP%.dll}.deps.json" "$TEMPLATE_KEEP"; then
    gate_cache_hit_msg
else
    compile_console "$OUT" "$PROJECT"
    native="$OUT/check-native-14.stdout"
    gate_capture "${native%.stdout}" run_bounded "./$OUT/$PROJECT" || exit 1
    native_code=$(cat "${native%.stdout}.status")
    expected="$OUT/check-expected-15.stdout"
    gate_capture_ok "${expected%.stdout}" run_bounded dotnet "$APP"
    gate_output compare "$native" "$expected"
    gate_output status "$native_code" 0
    assert_delegate_method_lines "$native" \
        '  inherited slot -> LibShape/shape' \
        '  overriding level -> LibCircle/circle' \
        '  inherited override -> LibCircle/circle' \
        '  generic virtual -> LibGvmLeaf/gvm-leaf' \
        '  interface slot -> LibWidget/8' \
        '  unrelated stripped interface -> IDefaultKind/base' \
        '  selected stripped interface -> IChosenDefaultKind/chosen'
    assert_object_virtual_lines "$native" \
        '  object overriding level -> LibLabel.ToString/label' \
        '  object inherited override -> LibLabel.ToString/label' \
        '  object inherited body -> Object.ToString/TrimReflectLib.LibBare' \
        '  object hash override -> LibLabel.GetHashCode/7' \
        '  object reflected binding -> Object.ToString/label'
    assert_unrecorded_receiver_lines "$native" \
        '  instantiation interface binding -> LibGenericKind`1/generic-kind' \
        '  unrecorded generic virtual -> LibGvmShape/gvm-base'
    assert_reflected_unrecorded_lines "$native"
    assert_runtime_template_members "$native"
    assert_named_delegate_lines "$native" '  library name -> 42' \
        '  library missing soft name -> null' '  library static soft name -> null'
    gate_cache_commit
fi

fi

# ── Arm 4: a root matching no loaded type is a hard error ──────────────────────
# Not cached: it is a ~1s transpile that must NOT produce output, so there is nothing to key
# a cache on, and re-running it every time is cheap insurance on the typo-is-loud contract.
echo "== Arm 4/4: --reflection-root naming no loaded type must FAIL the transpile =="
OUT=artifacts/trimreflect-typo
rm -rf "$OUT"
set +e
typo_err=$(invoke_cli "$APP" --no-ildiet -r "$CORELIB" -r "$LIBDLL" --reflection-trim-level conservative \
    --reflection-root "$LIBNAME.NoSuchType" -o "$OUT" 2>&1)
typo_code=$?
set -e
printf '%s\n' "$typo_err" | tail -3
if [ "$typo_code" -eq 0 ]; then
    echo "FAIL: a --reflection-root naming no loaded type exited 0 — a typo became a silent no-op" >&2
    exit 1
fi
grep -q "no loaded type is named $LIBNAME.NoSuchType" <<<"$typo_err" \
    || { echo "FAIL: the failure did not name the missing root ($LIBNAME.NoSuchType)" >&2; exit 1; }
# generated*, not generated.cpp: emission streams the body/metadata TUs out
# during compilation and writes generated.h/generated.cpp only at the end, so a
# probe on the last-written file cannot see a transpile that died mid-emission
# The rm -rf above makes any hit this run's own.
! compgen -G "$OUT/generated*" >/dev/null \
    || { echo "FAIL: the failed transpile still emitted C++: $(ls -1 "$OUT" | tr '\n' ' ')" >&2; exit 1; }
echo "hard-error OK: exit $typo_code, named the missing root, emitted nothing"

if [ "$DN2CPP_TRIM_REFLECTION_FULL" = 1 ]; then
echo "== ILDiet accepts generic roots and rejects missing roots before emission =="
for kind in definition constructed; do
    root="$LIBNAME.LibBox"
    if [ "$kind" = constructed ]; then
        root="$LIBNAME.LibBox\`1[System.Int32], $LIBNAME"
    fi
    OUT="artifacts/trimreflect-ildiet-$kind"
    invoke_cli "$APP" -r "$CORELIB" -r "$LIBDLL" --reflection-trim-level conservative \
        --reflection-root "$root" -o "$OUT"
    [ -f "$(ildiet_generation "$OUT/ildiet")/$LIBNAME.dll" ] && [ -f "$OUT/generated.h" ] \
        || { echo "FAIL: ILDiet root $root did not reach C++ emission" >&2; exit 1; }
    # An unknown MakeGenericType receiver gives this library definition a clone
    # source without selecting any constructor or body on that template.
    grep -Eq '^const Dn2CppTypeInfo ti_TrimReflectLib_LibTemplateRead__CnAny0 = .*DN2CPP_TF_RUNTIME_TEMPLATE' "$OUT"/generated*.cpp \
        && grep -Eqw '^static const Dn2CppRuntimeTemplate dn2cpp_runtime_template_rows\[\].*&ti_TrimReflectLib_LibTemplateRead__CnAny0' "$OUT/generated.cpp" \
        || { echo "FAIL: a bodyless library template has no emitted clone source: $root" >&2; exit 1; }
    grep -Fxq '// TrimReflectLib.LibWidget::.ctor' "$OUT"/generated*.cpp "$OUT/generated.h" \
        && grep -Eqw 'LibWidget__ctor_m[0-9]+' "$OUT"/generated*.cpp "$OUT/generated.h" \
        || { echo "FAIL: the allocated library constructor control is missing: $root" >&2; exit 1; }
    for member in .ctor Kind GenericKind; do
        if grep -Fwq -- '// TrimReflectLib.LibTemplateRead_$CnAny0::'"$member" "$OUT"/generated*.cpp "$OUT/generated.h"; then
            echo "FAIL: a bodyless library template retained $member: $root" >&2; exit 1
        fi
    done
    if grep -Eqw 'LibTemplateRead_[A-Za-z0-9_]+_m[0-9]+' "$OUT"/generated*.cpp "$OUT/generated.h"; then
        echo "FAIL: a bodyless library template retained a body symbol: $root" >&2; exit 1
    fi
done
fi
OUT=artifacts/trimreflect-ildiet-typo
rm -rf "$OUT"
set +e
diet_typo_err=$(invoke_cli "$APP" -r "$CORELIB" -r "$LIBDLL" \
    --reflection-root "$LIBNAME.NoSuchType" -o "$OUT" 2>&1)
diet_typo_code=$?
set -e
[ "$diet_typo_code" -ne 0 ] && grep -Fq "$LIBNAME.NoSuchType" <<<"$diet_typo_err" \
    || { echo "FAIL: missing ILDiet root did not fail naming the selector" >&2; exit 1; }
! compgen -G "$OUT/generated*" >/dev/null \
    || { echo "FAIL: invalid ILDiet root reached C++ emission" >&2; exit 1; }
echo "== Isolated member reads without selected delegate identities =="
dotnet build samples/dotnet/TrimReflect/StrippedMembersOnly.csproj -c "$CONFIG" --nologo -v q -m:1
strip_app="samples/dotnet/TrimReflect/bin/$CONFIG/$TFM/StrippedMembersOnly.dll"
strip_clr="$OUT/check-strip_clr-16.stdout"
gate_capture_ok "${strip_clr%.stdout}" run_bounded dotnet "$strip_app"
strip_modes=rooted
[ "$DN2CPP_TRIM_REFLECTION_FULL" != 1 ] || strip_modes="plain trimmed rooted conservative"
for mode in $strip_modes; do
    OUT="artifacts/trimreflect-stripped-members-$mode"
    # The preset's explicit switch wins even when the level is specified after it.
    case "$mode" in
        conservative) strip_flags=(--reflection-trim-level conservative) ;;
        plain) strip_flags=(--reflection-trim-level conservative --reflection-trim-level none --stripping-level high) ;;
        trimmed) strip_flags=(--reflection-metadata "$LIBNAME.LibWidget=native") ;;
        rooted) strip_flags=(--reflection-trim-level none --reflection-trim-level aggressive --stripping-level medium --reflection-root "$LIBNAME.LibWidget" --reflection-root "$LIBNAME.LibBox" --reflection-root "$LIBNAME.ILibKind") ;;
    esac
    invoke_cli "$strip_app" --no-ildiet -r "$CORELIB" -r "$LIBDLL" \
        --reflection-root "$LIBNAME.LibFeedHolder" --link-xml "samples/dotnet/$PROJECT/keep-signature-template.xml" \
        ${strip_flags[@]+"${strip_flags[@]}"} -o "$OUT"
    if [ "$mode" = rooted ]; then
        # The console frontend's default High also trims; both explicit roots
        # must keep their tables without disabling trimming for other owners.
        build_proj src/Dn2Cpp.Cli.Console/Dn2Cpp.Cli.Console.csproj
        console_out="$OUT/console"
        dotnet exec "src/Dn2Cpp.Cli.Console/bin/$CONFIG/$TFM/dn2cpp-console.dll" \
            "$strip_app" --no-ildiet -r "$CORELIB" -r "$LIBDLL" \
            --reflection-root "$LIBNAME.LibWidget" --reflection-root "$LIBNAME.LibBox" -o "$console_out"
        for owner in LibWidget LibBox_Int32; do
            if ! console_row=$(grep -hF "const Dn2CppTypeInfo ti_${LIBNAME}_$owner = " "$console_out"/generated*.cpp) ||
                [[ "$console_row" == *DN2CPP_TF_METADATA_STRIPPED* ]]; then
                echo "FAIL: the console frontend did not keep the rooted member table: $owner" >&2; exit 1
            fi
        done
        grep -Eq "^const Dn2CppTypeInfo ti_${LIBNAME}_LibGadget = .*DN2CPP_TF_METADATA_STRIPPED" "$console_out"/generated*.cpp \
            || { echo "FAIL: the console frontend kept an unrelated member table" >&2; exit 1; }
        echo "OK: console frontend preserved both reflection roots with default High"
    fi
    compile_console "$OUT" StrippedMembersOnly
    strip_native="$OUT/check-strip_native-17.stdout"
    gate_capture_ok "${strip_native%.stdout}" run_bounded "$OUT/StrippedMembersOnly$EXE_EXT"
    gate_output view "$strip_native" "$strip_native.records" --policy crlf
    for line in '== isolated stripped member metadata ==' 'direct interface=42/lib' \
        'isolated stripped member metadata end' \
        'gadget class constructor -> ran' 'enum base class constructor -> matches runtime=True'; do
        gate_output witness "$strip_native" "$line" --count 1 --policy crlf \
            || { echo "FAIL: isolated member metadata witness: $mode/$line" >&2; exit 1; }
    done
    gate_output witness "$strip_native" --count 1 --policy crlf \
        'used interface array -> 1/True/True/True' 'reflected closed field -> ILibFeed`1/Delegate/True' \
        'field and runtime template -> String/True/True/True' \
        'reflected closed class -> LibPart`1/True' 'trimmed attribute base -> False' 'starred receiver=True'
    [ "$mode" != conservative ] || continue
    if [ "$mode" = plain ]; then
        gate_output compare "$strip_native" "$strip_clr"
        continue
    fi
    for owner in LibWidget LibGadget LibBox_Int32; do
        if [ "$mode" = rooted ] && [ "$owner" != LibGadget ]; then
            continue
        fi
        grep -Eq "^const Dn2CppTypeInfo ti_TrimReflectLib_$owner = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp \
            || { echo "FAIL: unrelated member owner was kept: $mode/$owner" >&2; exit 1; }
        display_owner="$owner"
        [ "$owner" != LibBox_Int32 ] || display_owner='LibBox`1[System.Int32]'
        grep -Fq "PNSE: Reflection over the members of 'TrimReflectLib.$display_owner'" "$strip_native.records" \
            || { echo "FAIL: stripped member read did not name its owner: $mode/$owner" >&2; exit 1; }
    done
    grep -Fq "gadget nested types -> PNSE: Reflection over the members of 'TrimReflectLib.LibGadget'" "$strip_native.records" \
        || { echo "FAIL: GetMember answered a stripped type's nested types: $mode" >&2; exit 1; }
    grep -Fq "gadget constructors -> PNSE: Reflection over the constructors of 'TrimReflectLib.LibGadget'" "$strip_native.records" \
        || { echo "FAIL: a trimmed constructor table answered GetConstructors: $mode" >&2; exit 1; }
    grep -Fq "gadget activation -> PNSE: TrimReflectLib.LibGadget::.ctor in TrimReflectLib: its constructors were not retained" "$strip_native.records" \
        || { echo "FAIL: Activator argument binding answered a trimmed constructor table: $mode" >&2; exit 1; }
    if [ "$mode" = trimmed ]; then
        test "$(grep -Fc -- ' -> PNSE:' "$strip_native.records")" = 12
        grep -qw 'md_native_refl_ti_TrimReflectLib_LibWidget' "$OUT"/generated*.cpp
    else
        test "$(grep -Fc -- ' -> PNSE:' "$strip_native.records")" = 5
        for line in 'widget methods -> any=True' 'widget field -> found=True' \
            'widget property -> found=True' 'widget name bind -> 42' \
            'widget constructors -> any=True' \
            'box methods -> any=True' 'box field -> found=True' \
            'rooted interface -> instance=True' \
            'reflected interface array -> source=True/stored' \
            'reflected interface argument -> instance=True/stored'; do
            gate_output witness "$strip_native" "$line" --count any --policy crlf \
                || { echo "FAIL: rooted member read missing: $line" >&2; exit 1; }
        done
    fi
done

echo "== Recognized lookup owners, unrecognized-lookup warnings and roots without bodies =="
dotnet build samples/dotnet/TrimReflect/RecognizedLookupOnly.csproj -c "$CONFIG" --nologo -v q -m:1
lookup_app="samples/dotnet/TrimReflect/bin/$CONFIG/$TFM/RecognizedLookupOnly.dll"
lookup_clr="$OUT/check-lookup_clr-18.stdout"
gate_capture_ok "${lookup_clr%.stdout}" run_bounded dotnet "$lookup_app"
# The unrecognized site's owner is a factory result: no root or trim policy makes it
# known, so method lookup warns in every arm; field lookup warns only under trim.
lookup_row=$(printf '%s\t' Metadata RecognizedLookupOnly 'TrimReflectLookup.Program::Main(System.String[])')
lookup_tail=$(printf '\t%s\t%s\t%s' 'System.Type.GetField(String)' \
    'the reflected value comes from the result of TrimReflectLib.Factory::Make' '--reflection-root TYPE')
lookup_method_tail=$(printf '\t%s\t%s\t%s' 'System.Type.GetMethod(String)' \
    'the reflected value comes from the result of TrimReflectLib.Factory::Make' '--reflection-root TYPE')
lookup_bodies() { cat "$1"/generated*.cpp "$1"/generated.h | grep -E '^// ' | LC_ALL=C sort; }
lookup_modes=trimmed
[ "$DN2CPP_TRIM_REFLECTION_FULL" != 1 ] || lookup_modes="plain trimmed rooted"
for mode in $lookup_modes; do
    OUT="artifacts/trimreflect-recognized-lookup-$mode"
    # This driver exercises the default High profile plus explicit overrides.
    lookup_flags=()
    case "$mode" in
        plain) lookup_flags=(--stripping-level medium --reflection-trim-level none) ;;
        rooted) lookup_flags=(--reflection-trim-level aggressive --reflection-root "$LIBNAME.LibWidget" \
            --reflection-root TrimReflectLookup.IdentityOnly) ;;
    esac
    lookup_err=$(invoke_cli "$lookup_app" --no-ildiet -r "$CORELIB" -r "$LIBDLL" \
        ${lookup_flags[@]+"${lookup_flags[@]}"} -o "$OUT" 2>&1 >/dev/null) \
        || { printf '%s\n' "$lookup_err" >&2; exit 1; }
    lookup_err=$(strip_cr_win "$lookup_err")
    compile_console "$OUT" RecognizedLookupOnly
    lookup_native="$OUT/check-lookup_native-19.stdout"
    gate_capture_ok "${lookup_native%.stdout}" run_bounded "$OUT/RecognizedLookupOnly$EXE_EXT"
    gate_output view "$lookup_native" "$lookup_native.records" --policy crlf
    lookup_before="$OUT/check-lookup_before-20.stdout"
    DN2CPP_BEFORE_RECOGNIZED_LOOKUP=1 gate_capture_ok "${lookup_before%.stdout}" run_bounded "$OUT/RecognizedLookupOnly$EXE_EXT"
    gate_output prefix "$lookup_native" "$lookup_before" --before '== recognized lookup owners under trim ==' --policy crlf
    for line in 'field-type owner=Half:Int32' 'named type=TrimReflectLib.LibKept/Int32/Int32' \
            'assembly-named type=TrimReflectLib.LibBare/Object' 'recognized lookup owners under trim end'; do
        gate_output witness "$lookup_native" "$line" --count any --policy crlf \
            || { echo "FAIL: recognized lookup witness missing: $mode/$line" >&2; exit 1; }
    done
    # A constant type name hands over its type as a typeof would: identity and the rows
    # the program reads, no body, initializer or constructor. The factory's allocated
    # LibWidget shows both body shapes the absence checks look for.
    grep -Fxq '// TrimReflectLib.LibWidget::.ctor' "$OUT"/generated*.cpp "$OUT"/generated.h \
        && grep -Eqw 'LibWidget__ctor_m[0-9]+' "$OUT"/generated*.cpp "$OUT"/generated.h \
        || { echo "FAIL: the allocated LibWidget lost its constructor body: $mode" >&2; exit 1; }
    for named in LibKept LibBare; do
        grep -qw "ti_TrimReflectLib_$named" "$OUT"/generated*.cpp \
            || { echo "FAIL: a named type has no type info: $mode/$named" >&2; exit 1; }
        if grep -Eq "^// TrimReflectLib\\.$named::" "$OUT"/generated*.cpp "$OUT"/generated.h \
                || grep -Eqw "${named}_[A-Za-z0-9_]+_m[0-9]+" "$OUT"/generated*.cpp "$OUT"/generated.h; then
            echo "FAIL: a type named by a constant compiled a body: $mode/$named" >&2; exit 1
        fi
    done
    if grep -Eq "^const Dn2CppTypeInfo ti_TrimReflectLib_LibKept = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp \
            || ! grep -qw methtab_TrimReflectLib_LibKept "$OUT"/generated* \
            || ! grep -qw fldtab_TrimReflectLib_LibKept "$OUT"/generated*; then
        echo "FAIL: a named type lost the rows its lookups read: $mode" >&2; exit 1
    fi
    # A recognized lookup's owner keeps its member metadata with no root naming it.
    if grep -Eq "^const Dn2CppTypeInfo ti_TrimReflectLib_LibGadget = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp; then
        echo "FAIL: a recognized lookup's owner lost its member metadata: $mode" >&2; exit 1
    fi
    # The lookup lists Half's row; nothing calls it, so it has no body.
    grep -qw methtab_TrimReflectLib_LibGadget "$OUT"/generated* \
        || { echo "FAIL: a recognized lookup's owner lost its method table: $mode" >&2; exit 1; }
    if grep -Eq '^// TrimReflectLib\.LibGadget::Half( |$)' "$OUT"/generated*.cpp "$OUT"/generated.h \
            || grep -Eqw 'LibGadget_Half_m[0-9]+' "$OUT"/generated*.cpp "$OUT"/generated.h; then
        echo "FAIL: a lookup without invoke compiled its member: $mode" >&2; exit 1
    fi
    lookup_method_before="$OUT/lookup-method-before"
    DN2CPP_BEFORE_UNKNOWN_METHOD_LOOKUP=1 gate_capture_ok "$lookup_method_before" run_bounded "$OUT/RecognizedLookupOnly$EXE_EXT"
    gate_output prefix "$lookup_native" "$lookup_method_before.stdout" --before '== unknown method lookup ==' --policy crlf
    gate_output witness "$lookup_native" --count any --policy crlf 'known missing method=True' \
        'unknown method lookup end'
    DN2CPP_BEFORE_RUNTIME_LOOKUP_NAME=1 gate_capture_ok "$OUT/before-runtime-name" run_bounded "$OUT/RecognizedLookupOnly$EXE_EXT"
    gate_output prefix "$lookup_native" "$OUT/before-runtime-name.stdout" --before '== known owner with runtime member names ==' --policy crlf
    gate_output witness "$lookup_native" --count 1 --policy crlf 'runtime property found=True' \
        'runtime reads=17/19/23' 'runtime primitive=True' 'runtime private excluded=True' 'runtime shell methods=True/True' \
        'enum receiver=Int32' 'constructed receiver=True' 'signature receiver=2' 'method handle=True'
    if grep -Eq '^// TrimReflectLib\.(LibRuntimeNameFeedHolder::(get|set)_Feeds|LibLookupOperations::Hidden)( |$)|^// System\.Threading\.Tasks\.(Task|TaskCompletionSource)[^:]*::(get_Result|TrySetResult)( |$)' \
            "$OUT"/generated*.cpp "$OUT"/generated.h; then
        echo "FAIL: lookup alone or excluded binding flags retained a body: $mode" >&2; exit 1
    fi
    profile_type=TrimReflectLookup.IdentityOnly
    gate_capture_ok "$OUT/lookup-profile" run_bounded "$OUT/RecognizedLookupOnly$EXE_EXT" \
        "$profile_type, RecognizedLookupOnly"
    profile_output="$OUT/lookup-profile.stdout"
    gate_output witness "$profile_output" --count 1 --policy crlf \
        "profile typeof=$profile_type" 'profile direct=42' "profile type=$profile_type" \
        'profile box=42' 'profile reclose=True' 'profile invalid arity rejected' \
        'profile inherited direct=42/fixed' 'profile inherited generic=Echo' 'profile inherited fixed=FixedName'
    if [ "$mode" = trimmed ]; then
        grep -Eq "^const Dn2CppTypeInfo gendef_TrimReflectLib_LibBox_1 = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp \
            || { echo "FAIL: type formation kept the open Box member tables" >&2; exit 1; }
        grep -Fq "profile refused: Reflection over the members of '$profile_type'" "$profile_output" \
            && grep -Fq -- "--reflection-root '$profile_type, RecognizedLookupOnly'" "$profile_output" \
            && grep -Fq -- '--reflection-trim-level none' "$profile_output" \
            || { echo "FAIL: default Aggressive kept identity-only members or offered the wrong remedy" >&2; exit 1; }
        # Allocating the type and calling its constructor keep no constructor table either.
        grep -Fq "profile ctor refused: Reflection over the constructors of '$profile_type' is not available: reflection trimming removed this type's constructor metadata. Keep this type with --reflection-root '$profile_type, RecognizedLookupOnly', or transpile with --reflection-trim-level conservative." "$profile_output" \
            || { echo "FAIL: default Aggressive answered an identity-only type's constructors" >&2; exit 1; }
    else
        gate_output witness "$profile_output" --count 1 --policy crlf 'profile ctor=True' 'profile method=Marker'
    fi

    lookup_records="$OUT/lookup-diagnostics.records"
    gate_output view "$OUT/reflection-unrecognized.tsv" "$lookup_records" --policy crlf
    gate_python - "$lookup_records" "$mode" "$lookup_row" "$lookup_tail" "$lookup_method_tail" <<'PY'
from pathlib import Path
import re
import sys

path, mode, owner, field, method = sys.argv[1:]
prefix = owner.encode("utf-8")
rows = [row for row in Path(path).read_bytes().split(b"\n") if row.startswith(prefix)]
tails = (method,) if mode == "plain" else (field, method)
if len(rows) != len(tails) or any(
    re.fullmatch(re.escape(prefix) + rb"IL_[0-9a-f]+" + re.escape(tail.encode("utf-8")), row) is None
    for row, tail in zip(rows, tails)
):
    raise SystemExit(f"FAIL: the unrecognized lookup rows differ: {mode}/{rows!r}")
PY
    grep -Fxq -- "  fix: --reflection-root TYPE" <<< "$lookup_err" \
        && grep -Eq '^dn2cpp: warning: reflection target not recognized: RecognizedLookupOnly TrimReflectLookup\.Program::Main\(System\.String\[\]\) IL_[0-9a-f]{4} System\.Type\.GetMethod\(String\): ' <<< "$lookup_err" \
        || { echo "FAIL: the unrecognized method warning does not name its root remedy: $mode" >&2; exit 1; }
    if [ "$mode" = plain ]; then
        DN2CPP_BEFORE_UNKNOWN_METHOD_LOOKUP=1 gate_capture_ok "$OUT/lookup-method-clr-before" run_bounded dotnet "$lookup_app"
        gate_output compare "$lookup_method_before.stdout" "$OUT/lookup-method-clr-before.stdout"
        gate_output witness "$lookup_native" 'runtime method=False' --count any --policy crlf
        continue
    fi
    grep -Eq '^dn2cpp: warning: reflection target not recognized: RecognizedLookupOnly TrimReflectLookup\.Program::Main\(System\.String\[\]\) IL_[0-9a-f]{4} System\.Type\.GetField\(String\): ' <<< "$lookup_err" \
        || { echo "FAIL: the trimmed field warning is missing: $mode" >&2; exit 1; }
    if [ "$mode" = trimmed ]; then
        grep -Eq "^const Dn2CppTypeInfo ti_TrimReflectLib_LibWidget = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp \
            && grep -Fq "runtime owner refused: Reflection over the members of 'TrimReflectLib.LibWidget'" "$lookup_native.records" \
            && grep -Fq "runtime method refused: Reflection over the members of 'TrimReflectLib.LibWidget'" "$lookup_native.records" \
            || { echo "FAIL: the unrecognized lookup's owner was kept without a root" >&2; exit 1; }
        trimmed_bodies=$(lookup_bodies "$OUT")
        continue
    fi
    # The root keeps LibWidget's rows; its bodies stay those the program calls.
    gate_output compare "$lookup_native" "$lookup_clr"
    if grep -Eq "^const Dn2CppTypeInfo ti_TrimReflectLib_LibWidget = .*DN2CPP_TF_METADATA_STRIPPED" "$OUT"/generated*.cpp \
            || ! grep -qw fldtab_TrimReflectLib_LibWidget "$OUT"/generated*; then
        echo "FAIL: --reflection-root did not keep the named owner's metadata" >&2; exit 1
    fi
    grep -Fxq '// TrimReflectLib.LibWidget::.ctor' "$OUT"/generated*.cpp "$OUT"/generated.h \
        || { echo "FAIL: the rooted owner lost its allocated constructor body" >&2; exit 1; }
    for member in Twice get_Tag; do
        if grep -Eq "^// TrimReflectLib\\.LibWidget::$member( |\$)" "$OUT"/generated*.cpp "$OUT"/generated.h \
                || grep -Eqw "LibWidget_${member}_m[0-9]+" "$OUT"/generated*.cpp "$OUT"/generated.h; then
            echo "FAIL: --reflection-root compiled an uncalled body: LibWidget::$member" >&2; exit 1
        fi
    done
    assert_output "$(lookup_bodies "$OUT")" "$trimmed_bodies"
done
echo "OK"
