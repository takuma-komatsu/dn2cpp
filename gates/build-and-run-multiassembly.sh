#!/usr/bin/env bash
# Multi-assembly pipeline: app + a separate library DLL (MiniCorlib) ->
# cross-assembly transpile -> native binary -> run.
#
# Also pins the -r half of the module-initializer policy: MiniCorlib carries a
# [ModuleInitializer] (MiniBcl.Boot) that nothing calls. A reference assembly's .cctor
# is not a root — it is pulled in by ALLOCATING its declaring type — and the `<Module>`
# pseudo-type that holds the initializer's .cctor is never allocated, so without an
# explicit cross-module root the library's initializer would silently never run. The
# app's Main asserts it did and exits non-zero if not.
#
# Also pins field closure for the full canonical-owner layout floated by an opaque
# referenced-only base chain. Its by-value field requires both size and alignment.
# Open-generic metadata keeps assembly identity in lookup, construction and
# explicit storage selectors, even when assemblies declare the same full name.
# Attribute storage policies resolve external ancestry and assembly scopes without
# adding retention roots, including when ILDiet removes unreachable code.
# Dynamic-code feature guards prune calls within the library and across assemblies.
# Same-name application and library types keep the defining assembly in calls,
# layouts, array elements and reflected signatures.
# AppDomain and the default AssemblyLoadContext enumerate distinct assemblies
# for type discovery. Each AppDomain query returns a fresh typed snapshot.
# GetReferencedAssemblies reports each manifest's own references in metadata order.
# Flag-backed attributes survive open and closed lookups, opaque library types,
# enum metadata and a library's field filter.
source "$(dirname "$0")/_common.sh"
case "${DN2CPP_MULTIASSEMBLY_FULL:-0}" in
    0|1) DN2CPP_MULTIASSEMBLY_FULL=${DN2CPP_MULTIASSEMBLY_FULL:-0} ;;
    *) echo 'DN2CPP_MULTIASSEMBLY_FULL must be 0 or 1' >&2; exit 1 ;;
esac
if [ "$DN2CPP_MULTIASSEMBLY_FULL" = 1 ]; then
    echo 'multi-assembly coverage: full preprocessing, metadata layout and reference-load matrix'
else
    echo 'multi-assembly coverage: aggregate, inference and combined packed metadata image'
    echo 'individual metadata selectors and copied-shim load isolation: skipped (not selected); not counted as passed'
fi
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} "
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|library-enum-prefix:${DN2CPP_BEFORE_LIBRARY_ENUM_ATTRIBUTE:-}|multiassembly-full:$DN2CPP_MULTIASSEMBLY_FULL"

descriptor=samples/dotnet/MultiAssembly/link.xml
app="samples/dotnet/MultiAssembly/bin/$CONFIG/$TFM/MultiAssembly.dll"
lib="samples/dotnet/MultiAssembly/bin/$CONFIG/$TFM/MiniCorlib.dll"
aliaslib="samples/dotnet/MultiAssembly/bin/$CONFIG/$TFM/MultiAssemblyAlias.dll"
corelib=$(locate_corelib)
DN2CPP_GATE_EXTRA_INPUTS="${DN2CPP_GATE_EXTRA_INPUTS:-} $aliaslib"
DN2CPP_CORELIB="$corelib" DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS $descriptor" \
    xasm_gate MultiAssembly MiniCorlib.dll artifacts/multiasm -r "$aliaslib" --link-xml "$descriptor"

# This lane infers every recognized reflection target; it preserves only the members
# reached through a helper's returned constructor, which no site resolves.
helper_results=samples/dotnet/MultiAssembly/keep-helper-results.xml
DN2CPP_CORELIB="$corelib" DN2CPP_SKIP_BUILD=1 DN2CPP_GATE_EXTRA_INPUTS="$DN2CPP_GATE_EXTRA_INPUTS $helper_results" \
    xasm_gate MultiAssembly MiniCorlib.dll artifacts/multiasm-inference -r "$aliaslib" --no-ildiet \
    --link-xml "$helper_results"

shared_definition_layout() {
    local out="$1" format="$2" module="${3:-1}" other=record
    [ "$format" = record ] && other=native
    local symbol="refl_gendef_dn2cpp_scoped_m${module}_MetadataAssemblyCollision_Subject_1"
    grep -qw "md_${format}_$symbol" "$out"/generated*.cpp \
        || { echo "FAIL: $out did not emit $format assembly-scoped generic metadata" >&2; return 1; }
    if grep -qw "md_${other}_$symbol" "$out"/generated*.cpp; then
        echo "FAIL: $out emitted both formats for one generic definition" >&2
        return 1
    fi
}

oracle_out=artifacts/multiasm-oracle
gate_capture_ok "$oracle_out/full" run_bounded dotnet "$app"
gate_capture_ok "$oracle_out/before-type-scope" run_bounded dotnet "$app" before-type-scope
gate_capture_ok "$oracle_out/before-closed-types" run_bounded dotnet "$app" before-closed-types
gate_output witness "$oracle_out/full.stdout" 'feature-guard=True/True/True' \
    'assembly snapshot=True/True' 'assembly discovery=True/True' 'references System.Private.CoreLib 0 fresh=True' --policy crlf
gate_output witness "$oracle_out/full.stdout" --count any --policy crlf 'assembly-type-scope-begin' \
    'bodies=application/library' 'layouts=17/29/9000000000' 'tests=True/False/False/True/True/False' \
    'signature=True/True/True/True' 'scope-overloads=18/31/20/33' 'invoke-wrong=ArgumentException' \
    'assembly-type-scope-end' 'assembly-closed-types-begin' 'generic-bodies=application/library' \
    'generic-distinct=True/True/True' 'generic-owners=True/True' 'generic-tests=True/False' \
    'generic-statics=1/2/67' 'generic-attribute=True/True/True' 'assembly-closed-types-end' \
    'assembly-name-registry-begin' 'type-name-lookup=True/True' 'generic-definition-distinct=True' \
    'generic-definition-owners=True/True' 'generic-definition-lookup=True/True' \
    'generic-definition-closed=True/True' 'generic-name-lookup=True/True' \
    'generic-structural-lookup=True/True' 'generic-unqualified-argument=True/True' 'library-name-caller=True' \
    'generic-definition-attribute=True' 'assembly-name-registry-end' || exit 1
gate_output select "$oracle_out/full.stdout" "$oracle_out/frozen-prefix.stdout" --before 'metadata-policy-assembly-begin' --policy crlf
gate_output compare "$oracle_out/frozen-prefix.stdout" gates/expected/multiassembly-prefix.txt --policy crlf
gate_output select "$oracle_out/full.stdout" "$oracle_out/metadata.stdout" --from 'metadata-assembly-begin' --through 'metadata-assembly-end' --policy crlf
gate_output witness "$oracle_out/full.stdout" --count any --policy crlf 'qualified attribute assembly: True' \
    'qualified attribute argument: True' 'qualified attribute end' || exit 1
gate_output witness "$oracle_out/full.stdout" --policy crlf 'serialize fields=False/True/False flags=True/False' \
    'serializable=True/True/True/1' 'field attributes=cache/2/0' 'parameter flags=19 ordinary=0' \
    'parameter attribute=InAttribute' 'parameter attribute=OutAttribute' 'parameter attribute=OptionalAttribute' \
    'parameter data=InAttribute' 'parameter data=OutAttribute' 'parameter data=OptionalAttribute' \
    'library serializable=True/True/1' 'enum serializable=True/1/1' 'library definition=True serialize payload=False'
gate_output select "$oracle_out/full.stdout" "$oracle_out/policy.stdout" --from 'metadata-policy-assembly-begin' --through 'metadata-policy-assembly-end' --policy crlf
metadata_section_parity() {
    local out="$1"
    gate_capture_ok "$out/metadata-assembly.raw" run_bounded "$out/MultiAssembly$EXE_EXT"
    gate_output compare "$out/metadata-assembly.raw.stdout" "$oracle_out/full.stdout"
    gate_output select "$out/metadata-assembly.raw.stdout" "$out/metadata-section.stdout" --from 'metadata-assembly-begin' --through 'metadata-assembly-end' --policy crlf \
        --compare-exact "$oracle_out/metadata.stdout"
    gate_output select "$out/metadata-assembly.raw.stdout" "$out/policy-section.stdout" --from 'metadata-policy-assembly-begin' --through 'metadata-policy-assembly-end' --policy crlf \
        --compare-exact "$oracle_out/policy.stdout"
    gate_capture_ok "$out/before-type-scope.native" run_bounded "$out/MultiAssembly$EXE_EXT" before-type-scope
    gate_output compare "$out/before-type-scope.native.stdout" "$oracle_out/before-type-scope.stdout"
    gate_output select "$out/metadata-assembly.raw.stdout" "$out/type-scope-prefix.stdout" --before 'assembly-type-scope-begin' --policy crlf \
        --compare-exact "$oracle_out/before-type-scope.stdout"
    gate_capture_ok "$out/before-closed-types.native" run_bounded "$out/MultiAssembly$EXE_EXT" before-closed-types
    gate_output compare "$out/before-closed-types.native.stdout" "$oracle_out/before-closed-types.stdout"
    gate_output select "$out/metadata-assembly.raw.stdout" "$out/closed-types-prefix.stdout" --before 'assembly-closed-types-begin' --policy crlf \
        --compare-exact "$oracle_out/before-closed-types.stdout"
    for module in 0 2; do
        for argument in Int32 String; do
            grep -qw "ti_m${module}_AssemblyScopeCollision_Generic_$argument" "$out/generated.h" \
                || { echo "FAIL: $out lacks a distinct closed type handle for module $module" >&2; return 1; }
        done
    done
}

policy_layout() {
    local out="$1" symbol="$2" format="$3" other=record
    [ "$format" = record ] && other=native
    grep -qw "md_${format}_refl_$symbol" "$out"/generated*.cpp \
        || { echo "FAIL: $out did not emit $format metadata for $symbol" >&2; return 1; }
    if grep -qw "md_${other}_refl_$symbol" "$out"/generated*.cpp; then
        echo "FAIL: $out emitted the wrong metadata format for $symbol" >&2
        return 1
    fi
}
for out in artifacts/multiasm artifacts/multiasm-inference; do
    if grep -Eqw 'FeatureGuards_GenerateValue_m[0-9]+' "$out"/generated*.cpp "$out/generated.h"; then
        echo "FAIL: $out retained the call guarded by RequiresDynamicCodeAttribute" >&2
        exit 1
    fi
    shared_definition_layout "$out" record 1
    shared_definition_layout "$out" native 2
    metadata_section_parity "$out"
    policy_layout "$out" ti_MultiAssembly_MetadataExternalPolicy native
    policy_layout "$out" ti_MultiAssembly_MetadataDerived native
    policy_layout "$out" ti_MiniBcl_MetadataMiddle native
    policy_layout "$out" ti_MetadataCompressionCollision_UnmarkedSubject record
    policy_layout "$out" ti_MetadataCompressionCollision_MarkedSubject native
    policy_layout "$out" ti_MultiAssembly_MetadataScopeUnmarked record
    policy_layout "$out" ti_MultiAssembly_MetadataScopeMarked native
    policy_layout "$out" gendef_dn2cpp_scoped_m1_MetadataCompressionCollision_SharedSubject_1 record
    policy_layout "$out" gendef_dn2cpp_scoped_m2_MetadataCompressionCollision_SharedSubject_1 native
    policy_layout "$out" ti_m1_MetadataCompressionCollision_SharedSubject_Int32 record
    policy_layout "$out" ti_m2_MetadataCompressionCollision_SharedSubject_String native
done
if grep -Eq 'MetadataUnreachable|MustRemainUnreachable' artifacts/multiasm/generated*.cpp artifacts/multiasm/generated.h; then
    echo "FAIL: metadata storage attributes retained unused types or members" >&2
    exit 1
fi

echo "== qualified metadata formats for assembly-scoped generic definitions =="
metadata_emit_layout() {
    local name="$1" format="$2"
    shift 2
    local out="artifacts/multiasm-metadata-$name"
    invoke_cli "$app" -r "$lib" -r "$aliaslib" -r "$corelib" --no-ildiet --link-xml "$helper_results" -o "$out" "$@"
    shared_definition_layout "$out" "$format" 1
    shared_definition_layout "$out" native 2
}
if [ "$DN2CPP_MULTIASSEMBLY_FULL" = 1 ]; then
    metadata_emit_layout first-packed record \
        --reflection-metadata 'MiniCorlib::MetadataAssemblyCollision.Subject`1=packed'
    compile_console artifacts/multiasm-metadata-first-packed MultiAssembly
    metadata_section_parity artifacts/multiasm-metadata-first-packed
    metadata_emit_layout second-native record \
        --reflection-metadata 'MultiAssemblyAlias::MetadataAssemblyCollision.Subject`1=native'
    metadata_emit_layout both-native native \
        --reflection-metadata 'MiniCorlib::MetadataAssemblyCollision.Subject`1=native' \
        --reflection-metadata 'MultiAssemblyAlias::MetadataAssemblyCollision.Subject`1=native'
    metadata_emit_layout policy-packed record \
        --reflection-metadata 'MultiAssemblyAlias::MetadataCompressionCollision.SharedSubject`1=packed' \
        --reflection-metadata 'MultiAssembly.MetadataExternalPolicy=packed' \
        --reflection-metadata 'MiniBcl.MetadataMiddle=packed'
    packed_out=artifacts/multiasm-metadata-policy-packed
else
    # These storage selectors affect different types; their executable roots agree.
    metadata_emit_layout combined-packed record \
        --reflection-metadata 'MiniCorlib::MetadataAssemblyCollision.Subject`1=packed' \
        --reflection-metadata 'MultiAssemblyAlias::MetadataAssemblyCollision.Subject`1=native' \
        --reflection-metadata 'MultiAssemblyAlias::MetadataCompressionCollision.SharedSubject`1=packed' \
        --reflection-metadata 'MultiAssembly.MetadataExternalPolicy=packed' \
        --reflection-metadata 'MiniBcl.MetadataMiddle=packed'
    packed_out=artifacts/multiasm-metadata-combined-packed
fi
policy_layout "$packed_out" gendef_dn2cpp_scoped_m1_MetadataCompressionCollision_SharedSubject_1 record
policy_layout "$packed_out" gendef_dn2cpp_scoped_m2_MetadataCompressionCollision_SharedSubject_1 record
policy_layout "$packed_out" ti_MultiAssembly_MetadataExternalPolicy record
policy_layout "$packed_out" ti_MiniBcl_MetadataMiddle record
policy_layout "$packed_out" ti_MultiAssembly_MetadataDerived native
compile_console "$packed_out" MultiAssembly
metadata_section_parity "$packed_out"

metadata_reject_layout() {
    local name="$1" diagnostic="$2" status=0
    shift 2
    local out="artifacts/multiasm-metadata-$name"
    mkdir -p "$out"
    run_bounded invoke_cli "$app" -r "$lib" -r "$aliaslib" -r "$corelib" --no-ildiet -o "$out" "$@" \
        > "$out/diagnostic.log" 2>&1 || status=$?
    if [ "$status" -ne 2 ] || ! grep -Fq -- "$diagnostic" "$out/diagnostic.log"; then
        cat "$out/diagnostic.log" >&2
        echo "FAIL: assembly-scoped generic metadata policy $name was not rejected" >&2
        return 1
    fi
}
metadata_reject_layout ambiguous 'Ambiguous --reflection-metadata selector' \
    --reflection-metadata 'MetadataAssemblyCollision.Subject`1=native'

echo "== canonical owner's full layout declares its field types =="
hdr=artifacts/multiasm/generated.h
if ! grep -qw "struct t_MiniBcl_LayoutBase__CnRef : Dn2CppObject" "$hdr"; then
    echo "FAIL: the repro shape no longer materializes — no full layout for" >&2
    echo "t_MiniBcl_LayoutBase__CnRef in $hdr (the assertions below assert nothing)" >&2
    exit 1
fi
for t in t_MiniBcl_LayoutBeh__CnRef t_MiniBcl_LayoutLeaf t_MiniBcl_LayoutAligned; do
    if ! grep -qw "struct $t" "$hdr"; then
        echo "FAIL: $hdr spells $t in a layout but never declares it" >&2
        exit 1
    fi
done
grep -qw "t_MiniBcl_LayoutAligned f__aligned" "$hdr" \
    || { echo "FAIL: canonical owner does not carry the aligned field by value" >&2; exit 1; }
grep -qw "struct alignas(8) t_MiniBcl_LayoutAligned" "$hdr" \
    || { echo "FAIL: opaque aligned field shell lost its 8-byte alignment" >&2; exit 1; }

# The Dn2Cpp.Runtime.dll auto-reference dedupes by FILE NAME, not full
# path — so `-r` pointing at a COPY of the shim under a different path must not
# load the CLI-sibling copy on top of it. The emitted output is a function of
# the LOAD SET (the assembly registry walks every module, reached or not), so a
# double load is a latent output divergence even when tree-shaking hides it.
# Transpile-only re-run against a copied shim; the baseline transpile above
# loads app + both libraries + CoreLib + auto shim, and the explicit copy
# must fold into that same count. Check the explicit reference every full-profile run,
# independently of whether the baseline binary was cached.
if [ "$DN2CPP_MULTIASSEMBLY_FULL" = 1 ]; then
    echo "== -r on a copied Dn2Cpp.Runtime.dll dedupes by file name =="
    cli_dir="src/Dn2Cpp.Cli/bin/$CONFIG/$TFM"
    [ -n "${DN2CPP_CLI_DLL:-}" ] && cli_dir="$(dirname "$DN2CPP_CLI_DLL")"
    shimcopy_dir=$(mktemp -d "artifacts/multiasm-shimcopy.XXXXXX")
    cp "$cli_dir/Dn2Cpp.Runtime.dll" "$shimcopy_dir/Dn2Cpp.Runtime.dll"
    dedupe_out=$(invoke_cli "$app" -r "$lib" -r "$aliaslib" -r "$corelib" -r "$shimcopy_dir/Dn2Cpp.Runtime.dll" \
        --link-xml "$descriptor" -o "$shimcopy_dir/out")
    echo "$dedupe_out"
    if ! grep -q "^dn2cpp: 5 assemblies," <<<"$dedupe_out"; then
        echo "FAIL: -r $shimcopy_dir/Dn2Cpp.Runtime.dll must dedupe against the" >&2
        echo "CLI-sibling shim by file name (expected '5 assemblies' in the line above)" >&2
        exit 1
    fi
fi

for enum_out in artifacts/multiasm artifacts/multiasm-inference; do
    gate_capture_ok "$enum_out/enum-full" run_bounded "$enum_out/MultiAssembly$EXE_EXT"
    DN2CPP_BEFORE_LIBRARY_ENUM_ATTRIBUTE=1 gate_capture_ok "$enum_out/enum-before" run_bounded "$enum_out/MultiAssembly$EXE_EXT"
    gate_output select "$enum_out/enum-full.stdout" "$enum_out/enum-prefix.stdout" --before 'lib enum attribute: 1 MiniBcl.TagShade enum=True underlying=Byte' --policy crlf \
        --compare-exact "$enum_out/enum-before.stdout"
    gate_output witness "$enum_out/enum-full.stdout" 'lib enum attribute: 1 MiniBcl.TagShade enum=True underlying=Byte' --count any --policy crlf \
        || { echo 'FAIL: library-only enum attribute identity was not emitted' >&2; exit 1; }
    gate_output witness "$enum_out/enum-full.stdout" 'library enum attribute end' --count any --policy crlf \
        || { echo 'FAIL: library enum attribute section did not run' >&2; exit 1; }
done
