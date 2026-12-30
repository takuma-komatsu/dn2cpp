#!/usr/bin/env bash
# Default coverage runs the aggregate patch through register and stack codecs
# using one native base. Filters search before finally and discard exceptions
# from the condition while preserving the original exception and trace.
# A patch override of the compiled method that implements an interface runs for
# calls through that interface, below a concrete and below an abstract class.
# Delegates over one patch method and target are equal and hash alike through every
# interface and class slot, and a compiled base-call binding stays distinct.
# DN2CPP_HOTUPDATE_FULL=1 selects the additional import,
# rejection, deployment and metadata matrices described below. Its runtime
# converter takes the same PE directly and closes retained IL on demand.
# The same image generates code with DynamicMethod, TypeBuilder and
# DispatchProxy as CoreCLR does, and refuses the definitions it cannot convert.
#
# Closed AOT generic virtual imports dispatch class and interface receivers,
# including patch receivers below an AOT override. A delegate over such a
# receiver, bound through the declaring row or by ldvirtftn, reports that
# override as Delegate.Method and equals a binding of the override.
# An Object virtual's method group and reflective binding report the nearest
# AOT override or Object's row with CoreLib alone or its framework closure.
# Non-virtual base method groups retain Object's own body and declaring row.
# Patch receivers that inherit renamed interface fillers retain the filler's
# method and delegate identity; replacing the interface body keeps it distinct.
# A renamed Object override needs its declaration even in a no-reference
# measurement. Its ToString and Finalize rows dispatch to the renamed bodies.
# Class generic virtual rows no AOT class callvirt names, one with a reached body
# and one abstract, both called by the base only through interfaces, bind to the
# dispatcher a --hotupdate-base build registers for them; an instantiation the
# base never reached refuses the whole image. Unavailable aggregate constructors
# also refuse rather than losing their collection; ordinary exception seeding
# retains its existing boundary. Aggregate and ordinary Exception Message virtual/base
# calls preserve override dispatch and nonvirtual stored/base getter behavior.
# Non-generic abstract class imports bind by their receiver slot. AOT and patch
# overrides run through callvirt; a non-virtual call refuses the missing body.
# AggregateException subclasses retain their inner snapshot beside user fields,
# through imported AOT constructors and directly interpreted base constructors.
# A real-CoreLib inspector also verifies cached InnerExceptions identity and order.
# A patch that enters a precise-init AOT type first, through a static-method, a
# constructor or a static-field import, runs its initializer there, as .NET does.
# A patch whose IL is rewritten after build (callvirt -> call) matches .NET
# running the same assembly in both code formats: a non-virtual call of an
# interface or class import runs the named row's own body, a default interface
# body included, for generic virtual and plain rows alike, while a callvirt of
# the same import dispatches. A call of an abstract interface or generic virtual
# row raises BadImageFormatException: each such call starts its method, so the
# interpreter, which raises it as the call executes, and .NET, which raises it
# as the JIT compiles the method, both raise it before any effect.
# A null receiver enters a named AOT body through call, and callvirt faults
# before entry. Field and generic-dictionary reads fault after preceding effects.
# Storage-kind Type predicates on a parameter or the declaring type fold through
# NOP-separated token/getter windows, plain calls
# and null-bound delegates, including generic value arguments and exception regions.
# Default interface bodies remain callable even when every implementer replaces them;
# a --cut default does not prevent retention from reaching a fixpoint.
# A preserved generic default can use an Object method group. Its NoAlloc
# closure includes the helpers Main calls, even if the image compiles them first.
# A metadata-only root must not make that default callable.
# Unloaded generic field owners import distinct closed static storage, lazy
# initializers and substituted static/instance field types in both metadata formats.
# Hot update (BPI interpretation): the base program is AOT-transpiled with
# --hotupdate-base (ABI-contract hash constant + base-abi.json sidecar), the
# patch assembly is baked into a Baked Patch Image by --emit-patch, and the
# native base binary loads the BPI at run time and executes its entry method in
# the runtime IL interpreter. The selfhost primitive gate separately covers
# the retained Gen2 allocation boundary in both codecs.
#
# What the patch exercises, in transcript order:
#   - the scalar-instruction surface (args/locals, branches, arithmetic,
#     comparisons, shifts, conversions, intra-patch calls)
#   - AOT base-image access: newobj on base types, instance/static calls, field
#     and static-field access, virtual dispatch through a base-typed variable
#   - patch-type inheritance, interpreted virtual overrides through the dynamic
#     vtable + N2M trampolines (incl. base.Describe() reaching the AOT body and
#     an override throw unwinding across an AOT frame into a patch handler)
#   - patch static state: lazy .cctor exactly once, re-entrant access from the
#     running initializer, and a THROWING initializer whose type stays
#     uninitialized (every later touch re-raises the recorded exception —
#     dn2cpp_cctor_run_once semantics)
#   - Object-inherited intrinsics imported through a DERIVED declaring type,
#     bound through the intrinsic table's base-chain fallback
#   - registry visibility: GetType().FullName/Name, default ToString,
#     isinst/castclass both directions, Type.GetType(string)
#   - patch-deriving-patch types, SZArrays over eight element kinds (incl.
#     catchable bounds/size faults and array covariance), interfaces, delegates,
#     base-image generics (type, delegate and method instantiations bound by
#     sigShape, which a method's type arguments lead), String.Concat lowering,
#     and exception handling
#   - an exception whose BCL parent is outside CoreLib and unloaded in the
#     primary base. The patch's interpreted `base(message, quota)` runs the
#     real emitted AOT ctor body
#   - the interpreter's eleven NULL checks, each caught by the interpreted code
#     that tripped it. They used to abort() rather than throw, so a regression
#     ends the process and the diff is the whole tail.
#   - four "fault:" lines for the type-name registry: a BPI catch clause is a
#     type IMPORT bound by name, so a runtime-raised exception type the registry
#     does not carry cannot be caught by interpreted code at all. The load does
#     not refuse such an image (an unresolved type import binds to null on
#     purpose), so eh_catch_matches fails the first time the clause is tested.
#     Arithmetic/MissingMethod/ObjectDisposed/PlatformNotSupportedException are
#     opaque, so the emitted-class loop never sees them and the well-known seed
#     is the only route.
#   - `ldftn` delegate construction, which bypasses the loops' receiver guards:
#     a null 'this' is refused with real .NET's catchable ArgumentException
#     (CoreCLR CtorClosed semantics, measured — NOT an NRE), while a closure over
#     a static PATCH method answers a catchable NRE from the body's own guards,
#     because the BPI method record carries no static bit.
#   - two import-relabelling refusals on the interpreter's own side: a relabelled
#     delegate TYPE import (arity is dgcall's only evidence of staticness, so a
#     captured receiver would reach a static frame) and a relabelled METHOD
#     import (bound signature vs the delegate's Invoke row). Both sit at the
#     `newobj` / frame boundary rather than at the dereference, because the
#     receiver tests presume a reference slot holds an object.
#   - an intrinsic Object.GetType capture retains its declared Type return:
#     relabelling its delegate to return ICloneable is refused before invocation.
#   - String.Concat rejects a null string[] and accepts empty arrays and null
#     elements. These patch cases run after the original transcript and match
#     a live managed oracle compiled from the same source, through both encodings.
#   - true and false filters, a null read, a throwing call, division by zero
#     and a HotUpdate.Load failure through an AOT import.
#     The shared oracle checks the selected handler and exception snapshots.
#
# The expected output is fixed (not a real-.NET diff): on real .NET,
# Dn2Cpp.Runtime.HotUpdate.Run has no interpreter to run a BPI against — the
# managed placeholder body throws. Re-derive the interpreted section with
#
#     DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 dotnet HotUpdatePatch.dll
#
# and NOT with a bare `dotnet HotUpdatePatch.dll`: the patch prints doubles with
# no provider, so a de-DE developer bakes commas into the fixture. The env var
# pins the ORACLE; what pins the GATE is the culture pin at the head of
# HotUpdateBase's Main, since the interpreted body's Console.WriteLine routes
# through this process's CurrentCulture. The patch itself cannot carry either —
# it is a patch body, not a driver.
#
# The default bake is the register code format (Header.flags bit0); a
# stack-format section re-bakes the same patch with --patch-stackcode and
# replays the identical transcript through the stack dispatch loop, which is
# the end-to-end equivalence proof for the two formats and also runs every null
# probe through both loops. Counter's imported fields use packed metadata here
# and native metadata in the conditional-default-reference base; both replay the
# transcript through both dispatch loops. A shadow-trace negative section reruns
# the same binary + BPI under --shadow-trace (the --shadow-stack freeze of that mode is
# in build-and-run-shadow-stack.sh): this base is built WITHOUT --shadow-stack,
# so the caught throw carries a kind-0 PC trace that must not name a single
# interpreted patch frame — interpreter PCs are dropped, never misattributed.
#
# Six negative sections assert the fences: a patch declaring a NEW virtual slot
# (newslot) is rejected by --emit-patch, so is one declaring an interface (a
# patch may implement a base-image interface, not declare one), so are a generic
# delegate binding (the missing-AOT-instantiation boundary) and a multicast
# delegate (`+=` — single-target only); a corrupted baseImageAbiHash makes the
# loader reject the stale patch (see docs/BPI-FORMAT.md); and an unknown header
# flag bit (bit31) makes it reject rather than silently run bytecode baked for a
# newer runtime.
#
# A conditional-default-reference section transpiles the same base against the
# real pinned CoreLib plus System.IO.Compression — a load-set TRIGGER the
# program never touches — so the base build injects the DnZlib shim while the
# patch converter (DefaultRefDir deliberately unset) does not. It asserts the
# sidecar records "DnZlib": "Injected", that the ABI hash and the baked BPI stay
# byte-identical to the untriggered build (the contract hashes EMITTED types,
# and an unreached shim emits none), and that the patch runs to the identical
# transcript. Its negative twin: a patch handed -r for a shim the base image
# does not carry is refused at bake, naming the shim, BEFORE the shim is loaded
# — load it first and the failure is an unrelated AOT-instantiation boundary.
#
# Two deployment sections drive HotUpdate.LoadDirectory / Load: a patch
# directory holding two same-FullName BPIs (deliberately misordered by filename
# so the asserted install order proves the patchVersion sort), a non-.bpi file
# (ignored), a stale BPI and an unknown-flags BPI (each header-skipped with a
# stderr diagnostic, never blocking the load) — asserting the loaded count, the
# newest-wins Describe line and the Type-identity probes; and an entry-less BPI
# that Load accepts as a registration-only image while Run rejects it.
#
# HotUpdateCoreLibBase explicitly retains interfaces whose invokers name a struct
# type the emit set never declared (Span<char> at ISpanFormattable.TryFormat; DictionaryEntry
# at IDictionaryEnumerator.get_Entry). The section asserts the base transpiles
# AND compiles+links, that the blocked rows carry trapping invmiss_ stubs
# (bindable row, catchable NotSupportedException naming the method and the
# missing layout), that a patch driving the marshallable surface binds and runs,
# and that a patch INVOKING a trapped row is refused loudly and catchably — today
# at the loader's one-shot bind pass, whose marshal surface (scalars +
# references) is strictly narrower than the invoker ABI; if that surface ever
# widens the call lands on the invmiss_ stub and raises the same exception.
# A patch binding of base.ToString, Object.GetType or a headerless-argument
# handler must invoke, compare and report Method like a compiled binding.
# Interpreted Console.WriteLine calls, of a file patch, an in-memory image or a
# DynamicMethod, reach the writer Console.SetOut installed, as compiled calls do.
source "$(dirname "$0")/_common.sh"

case "${DN2CPP_HOTUPDATE_FULL:-0}" in
    0|1) DN2CPP_HOTUPDATE_FULL=${DN2CPP_HOTUPDATE_FULL:-0} ;;
    *) echo 'DN2CPP_HOTUPDATE_FULL must be 0 or 1' >&2; exit 1 ;;
esac
DN2CPP_GATE_EXTRA_CONTEXT="${DN2CPP_GATE_EXTRA_CONTEXT:-}|hotupdate-full:$DN2CPP_HOTUPDATE_FULL"
if [ "$DN2CPP_HOTUPDATE_FULL" = 1 ]; then
    echo 'hotupdate coverage: full import, rejection and metadata matrix'
else
    echo 'hotupdate coverage: aggregate register/stack interpreter parity'
    echo 'hotupdate extended checks: skipped (not selected); not counted as passed'
fi
source "$(dirname "$0")/_hotupdate-signature-arguments.sh"
gate_python -c 'pass' >/dev/null || gate_skip "no working Python 3 interpreter for import fixtures"

OUT=artifacts/hotupdate-subset
# Each observation has a distinct raw artifact even when a later codec reuses a variable.
_hotupdate_capture_index=0
hotupdate_capture() {
    local output_name="$1" status_name="$2" stream="$3" capture_prefix capture_code
    shift 3
    local abort_diagnostic='' abort_stdout='' expected_abort=0
    if [ "${1:-}" = --expect-abort ]; then
        expected_abort=1
        abort_diagnostic="$2"
        abort_stdout="$3"
        shift 3
    fi
    _hotupdate_capture_index=$((_hotupdate_capture_index + 1))
    capture_prefix="$OUT/observations/$_hotupdate_capture_index-$output_name"
    if [ "$stream" = combined ]; then
        gate_capture "$capture_prefix" hotupdate_merged "$@" || exit 1
        stream=stdout
    else
        gate_capture "$capture_prefix" "$@" || exit 1
    fi
    capture_code=$(cat "$capture_prefix.status")
    if [ "$expected_abort" = 1 ]; then
        # Fatal callers declare exact diagnostics and execution evidence; only
        # that contract may distinguish a Windows abort from launch status 127.
        local abort_evidence=(--witness "$abort_stdout")
        [ "$abort_stdout" != --empty-stdout ] || abort_evidence=(--empty-stdout)
        if ! gate_output native-abort "$capture_prefix" --host "$DN2CPP_OS" \
            --diagnostic "$abort_diagnostic" "${abort_evidence[@]}"; then
            cat "$capture_prefix.stderr" >&2
            exit 1
        fi
    elif ! gate_output status "$capture_code" "$capture_code"; then
        cat "$capture_prefix.stderr" >&2
        exit 1
    fi
    printf -v "$output_name" '%s' "$capture_prefix.$stream"
    printf -v "$status_name" '%s' "$capture_code"
}

hotupdate_merged() { "$@" 2>&1; }

# Compose fixed record blocks and raw oracle spans without serializing their bytes.
hotupdate_fixture() {
    local fixture_name="$1" fixture_path
    shift
    _hotupdate_capture_index=$((_hotupdate_capture_index + 1))
    fixture_path="$OUT/observations/$_hotupdate_capture_index-$fixture_name.expected"
    mkdir -p "$(dirname "$fixture_path")" || return 1
    : > "$fixture_path" || return 1
    while [ "$#" -gt 0 ]; do
        case "$1" in
            --text) printf '%s\n' "$2" >> "$fixture_path" || return 1 ;;
            --file) cat "$2" >> "$fixture_path" || return 1 ;;
            *) echo 'FAIL: invalid hot-update fixture part' >&2; return 1 ;;
        esac
        shift 2
    done
    printf -v "$fixture_name" '%s' "$fixture_path"
}

hotupdate_before() {
    local selected
    selected=$(mktemp "$1.before.XXXXXX") || return 1
    gate_output select "$1" "$selected" --before "$2" --policy crlf || return 1
    printf '%s\n' "$selected"
}

patch_roots=samples/dotnet/HotUpdateBase/patch.xml
corelib_roots=samples/dotnet/HotUpdateCoreLibBase/patch.xml
corelib_imports=(--link-xml "$corelib_roots" --reflection-root System.Collections.IDictionaryEnumerator
    --reflection-root System.ISpanFormattable)
field_packed='HotUpdateBase.Counter=packed'
field_native='HotUpdateBase.Counter=native'

assert_derived_aggregate_prefix() {
    local native="$1" previous="$2" line
    gate_output compare "$(hotupdate_before "$native" '== AOT derived aggregates ==')" "$previous" --policy crlf
    gate_output witness "$native" --count any --policy crlf '== AOT derived aggregates ==' \
        'AOT derived aggregates end' '== interpreted derived aggregates ==' \
        'interpreted derived aggregates end' || return 1
}

# The little-endian flags word at offset 12 declares register code (bit 0)
# and the presence of filters (bit 1) independently.
assert_bpi_flags() {
    local actual
    actual=$(od -An -tx1 -j12 -N4 "$1" | tr -d ' ')
    [ "$actual" = "$2" ] || { echo "FAIL: $1 flags $actual, expected $2" >&2; return 1; }
}

echo "== 1/5 Building base + patch C# assemblies =="
build_proj samples/dotnet/HotUpdateBase/HotUpdateBase.csproj
if [ "$DN2CPP_HOTUPDATE_FULL" = 1 ]; then
build_proj samples/dotnet/HotUpdateBase/HotUpdateMetadataBase.csproj
fi
build_proj samples/dotnet/HotUpdatePatch/HotUpdatePatch.csproj
if [ "$DN2CPP_HOTUPDATE_FULL" = 1 ]; then
build_proj samples/dotnet/HotUpdateBase/NoCtorImportBase.csproj
build_proj samples/dotnet/HotUpdatePatch/NoCtorImportPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/NoCtorImportOracle.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmRowHitPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmRowMissPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmCallPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmCallReferenceBase.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmCallReferencePatch.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmCallLateLayout.csproj
build_proj samples/dotnet/HotUpdatePatch/GvmCallLateNoAlloc.csproj
build_proj samples/dotnet/HotUpdatePatch/RenamedSlotPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/AggregateCtorMissPatch.csproj
build_proj samples/dotnet/HotUpdatePatch/OrdinaryCtorMissPatch.csproj
fi
renamed_slot_base_state() {
    gate_python - "samples/dotnet/HotUpdateBase/bin/$CONFIG/$TFM/HotUpdateBase.dll" \
        "samples/dotnet/HotUpdateBase/obj/HotUpdateBase/$CONFIG/$TFM/HotUpdateBase.dll" <<'PY'
import hashlib
import pathlib
import sys
for name in sys.argv[1:]:
    path = pathlib.Path(name)
    print(hashlib.sha256(path.read_bytes()).hexdigest(), path.stat().st_mtime_ns)
PY
}
# This gate-owned build references the base even when suite prebuilds are
# skipped. Its no-op reference build must leave the shared input untouched.
renamed_slot_state_before=$(renamed_slot_base_state)
build_gate_proj gates/fixtures/interpreted-concat-oracle/InterpretedConcatOracle.csproj
signature_arguments_fixture=gates/fixtures/hotupdate-import-identity/signature-arguments
if [ "$DN2CPP_HOTUPDATE_FULL" = 1 ]; then
build_gate_proj "$signature_arguments_fixture/Patch/SignatureArgumentPatch.csproj"
build_gate_proj "$signature_arguments_fixture/Address/FieldAddressPatch.csproj"
fi
assert_output "$(renamed_slot_base_state)" "$renamed_slot_state_before"
cmp -s "samples/dotnet/HotUpdateBase/bin/$CONFIG/$TFM/HotUpdateBase.dll" \
    "samples/dotnet/HotUpdateBase/obj/HotUpdateBase/$CONFIG/$TFM/HotUpdateBase.dll" \
    || { echo "FAIL: rewritten base bin and intermediate assembly differ" >&2; exit 1; }
if [ "$DN2CPP_HOTUPDATE_FULL" = 1 ]; then
build_proj samples/dotnet/HotUpdateBadPatch/HotUpdateBadPatch.csproj
build_proj samples/dotnet/HotUpdateBadPatch/GenericVirtualBad.csproj
build_proj samples/dotnet/HotUpdateBadPatchItf/HotUpdateBadPatchItf.csproj
build_proj samples/dotnet/HotUpdateBadPatchDelegate/HotUpdateBadPatchDelegate.csproj
build_proj samples/dotnet/HotUpdateBadPatchMulticast/HotUpdateBadPatchMulticast.csproj
build_proj samples/dotnet/HotUpdateDirPatch1/HotUpdateDirPatch1.csproj
build_proj samples/dotnet/HotUpdateDirPatch2/HotUpdateDirPatch2.csproj
build_proj samples/dotnet/HotUpdateRecvPatch/HotUpdateRecvPatch.csproj
build_proj samples/dotnet/HotUpdateArgPatch/HotUpdateArgPatch.csproj
build_proj samples/dotnet/HotUpdateInvokerPatch/HotUpdateInvokerPatch.csproj
build_proj samples/dotnet/HotUpdateFtnPatch/HotUpdateFtnPatch.csproj
build_proj samples/dotnet/HotUpdateDgRecvPatch/HotUpdateDgRecvPatch.csproj
build_proj samples/dotnet/HotUpdateDgSigPatch/HotUpdateDgSigPatch.csproj
build_proj samples/dotnet/HotUpdateCoreLibBase/HotUpdateCoreLibBase.csproj
build_proj samples/dotnet/HotUpdateCoreLibBadPatch/HotUpdateCoreLibBadPatch.csproj
build_proj samples/dotnet/HotUpdateCoreLibPatch/HotUpdateCoreLibPatch.csproj
fi
base_app="samples/dotnet/HotUpdateBase/bin/$CONFIG/$TFM/HotUpdateBase.dll"
patch_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/HotUpdatePatch.dll"
noctor_base_app="samples/dotnet/HotUpdateBase/bin/$CONFIG/$TFM/NoCtorImportBase.dll"
noctor_patch_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/NoCtorImportPatch.dll"
noctor_oracle_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/NoCtorImportOracle.dll"
gvmhit_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmRowHitPatch.dll"
gvmmiss_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmRowMissPatch.dll"
gvmcall_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallPatch.dll"
gvmcall_reference_base="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallReferenceBase.dll"
gvmcall_reference_patch="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallReferencePatch.dll"
gvmcall_late_layout_library="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallLateLayoutLibrary.dll"
gvmcall_late_layout_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallLateLayout.dll"
gvmcall_late_noalloc_library="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallLateNoAllocLibrary.dll"
gvmcall_late_noalloc_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/GvmCallLateNoAlloc.dll"
renamed_slot_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/RenamedSlotPatch.dll"
renamed_slot_fixture="gates/fixtures/hotupdate-renamed-slot/bin/$CONFIG/$TFM/HotUpdateRenamedSlot.dll"
aggregate_ctor_miss_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/AggregateCtorMissPatch.dll"
ordinary_ctor_miss_app="samples/dotnet/HotUpdatePatch/bin/$CONFIG/$TFM/OrdinaryCtorMissPatch.dll"
concat_oracle_app="gates/fixtures/interpreted-concat-oracle/bin/$CONFIG/$TFM/InterpretedConcatOracle.dll"
signature_arguments_base="$signature_arguments_fixture/Base/bin/$CONFIG/$TFM/SignatureArgumentBase.dll"
signature_arguments_patch="$signature_arguments_fixture/Patch/bin/$CONFIG/$TFM/SignatureArgumentPatch.dll"
signature_arguments_address="$signature_arguments_fixture/Address/bin/$CONFIG/$TFM/FieldAddressPatch.dll"
bad_app="samples/dotnet/HotUpdateBadPatch/bin/$CONFIG/$TFM/HotUpdateBadPatch.dll"
badgvm_app="samples/dotnet/HotUpdateBadPatch/bin/$CONFIG/$TFM/GenericVirtualBad.dll"
baditf_app="samples/dotnet/HotUpdateBadPatchItf/bin/$CONFIG/$TFM/HotUpdateBadPatchItf.dll"
baddg_app="samples/dotnet/HotUpdateBadPatchDelegate/bin/$CONFIG/$TFM/HotUpdateBadPatchDelegate.dll"
badmc_app="samples/dotnet/HotUpdateBadPatchMulticast/bin/$CONFIG/$TFM/HotUpdateBadPatchMulticast.dll"
dir1_app="samples/dotnet/HotUpdateDirPatch1/bin/$CONFIG/$TFM/HotUpdateDirPatch1.dll"
dir2_app="samples/dotnet/HotUpdateDirPatch2/bin/$CONFIG/$TFM/HotUpdateDirPatch2.dll"
recv_app="samples/dotnet/HotUpdateRecvPatch/bin/$CONFIG/$TFM/HotUpdateRecvPatch.dll"
arg_app="samples/dotnet/HotUpdateArgPatch/bin/$CONFIG/$TFM/HotUpdateArgPatch.dll"
inv_app="samples/dotnet/HotUpdateInvokerPatch/bin/$CONFIG/$TFM/HotUpdateInvokerPatch.dll"
ftn_app="samples/dotnet/HotUpdateFtnPatch/bin/$CONFIG/$TFM/HotUpdateFtnPatch.dll"
dgrecv_app="samples/dotnet/HotUpdateDgRecvPatch/bin/$CONFIG/$TFM/HotUpdateDgRecvPatch.dll"
dgsig_app="samples/dotnet/HotUpdateDgSigPatch/bin/$CONFIG/$TFM/HotUpdateDgSigPatch.dll"

echo "== 2/5 Transpiling the base with --hotupdate-base =="
# --hotupdate-refs force-emits the closed generic instantiations the patch binds
# but the base program never uses (the generic type Holder<string> and the generic
# method Counter.Echo<int>/<string>) — HybridCLR's AOTGenericReferences.
corelib=$(resolve_pinned_corelib)
invoke_cli "$base_app" -r "$corelib" --hotupdate-base \
    --reflection-metadata "$field_packed" \
    --link-xml "$patch_roots" --hotupdate-refs samples/dotnet/HotUpdatePatch/hotupdate-refs.txt -o "$OUT"
grep -qw 'md_record_fldtab_HotUpdateBase_Counter' "$OUT"/generated*.cpp \
    || { echo "FAIL: Counter field metadata was not emitted packed" >&2; exit 1; }
grep -Eq '^const Dn2CppTypeInfo ti_HotUpdateBase_Slate = \{[^,]+, &dn2cpp_object_type,' "$OUT"/generated*.cpp \
    || { echo "FAIL: intrinsic Object base type-info is missing" >&2; exit 1; }
if ! registry=$(grep -hF 'const Dn2CppAssemblyRegEntry dn2cpp_assembly_registry[] =' "$OUT"/generated*.cpp) ||
    ! grep -qwF '"System.Private.CoreLib"' <<< "$registry" ||
    grep -qwF '"System.ComponentModel.Primitives"' <<< "$registry"; then
    echo "FAIL: expected CoreLib without the external parent assembly" >&2
    printf '%s\n' "$registry" >&2
    exit 1
fi
grep -Eq '^const Dn2CppTypeInfo ti_HotUpdateBase_UnloadedComponentProbe = \{[^,]+, nullptr,' "$OUT"/generated*.cpp \
    || { echo "FAIL: the external-parent probe is missing or acquired a base type-info chain" >&2; exit 1; }
# This base cannot observe Console.Out, so an interpreted write needs no writer either.
grep -qF 'dn2cpp_interp_console_writeline_str(Dn2CppString* value) { dn2cpp_console_writeline_str(value); }' \
    "$OUT"/generated*.cpp || { echo "FAIL: interpreted console writes lost the direct path" >&2; exit 1; }
[ -f "$OUT/base-abi.json" ] || { echo "FAIL: base-abi.json sidecar missing" >&2; exit 1; }
grep -q dn2cpp_base_image_abi_hash "$OUT/generated.cpp" \
    || { echo "FAIL: dn2cpp_base_image_abi_hash constant missing from generated.cpp" >&2; exit 1; }

# Beyond the base's transpile surface, everything below is a function of the
# inputs keyed below (every assembly built above, both refs lists and the
# fixture scripts) and of transpiler BEHAVIOR: the bakes, their rejections and
# the later base transpiles. None of those outputs is in the key's surface, so
# _gate_cli_hash stands in for the transpiler (see that helper's doc).
# Every base uses the same CoreLib. Its contents and path are cache inputs.
if gate_cache_check "$OUT" "hotupdate-subset|full:$DN2CPP_HOTUPDATE_FULL|abort-host:$DN2CPP_OS|cli:$(_gate_cli_hash)|field-metadata:$field_packed/$field_native|corelib:$corelib|delegate-bindings:object/gettype/headerless-remove|before-derived-aggregate|before-aggregate-collection|before-aggregate-message|before-ordinary-exception-message|before-console-writer|oracle:--derived-aggregate/--aggregate-collection|unavailable-aggregate-ctor|type-getter-signature:--type-getter-signature/before-type-getter-signature/register/stack/HotUpdateBase.TypeGetterSignatureFixture::EmitSurface|patch-method-identities:private-rows/roundtrip/virtual-override/invoke/refusal-variant/compact-metadata|renamed-slots:--renamed-slot-prefix/before-renamed-slots/register/stack/corelib/framework-closure|renamed-object:--object/--finalize/--renamed-object-oracle/--renamed-finalize-oracle/--measure/corelib-loaded|instance-body-calls:call/callvirt/default/dictionary/folded-predicates/same-owner/predicate-nops/null-bound/try/method-context/register/stack/corelib/framework-closure/--no-shared-generics/--cut-HotUpdateBase.IOverriddenBin::Cold|late-default-layout:object-method-group/noalloc-constant/transitive-helper/normal/--hotupdate-base/--no-shared-generics|signature-generic-imports:packed/native/register/stack/fields/field-address-refusal|carried-attribute-type-infos" \
        "$corelib" "$base_app" "$patch_app" "$bad_app" "$badgvm_app" "$baditf_app" "$baddg_app" \
        "$concat_oracle_app" \
        "$signature_arguments_fixture/Base/patch.xml" "$signature_arguments_base" "$signature_arguments_patch" "$signature_arguments_address" gates/_hotupdate-signature-arguments.sh \
        "$badmc_app" "$dir1_app" "$dir2_app" "$dgrecv_app" "$dgsig_app" \
        "$recv_app" "$arg_app" "$inv_app" "$ftn_app" \
        samples/dotnet/HotUpdateCoreLibBase/bin/$CONFIG/$TFM/HotUpdateCoreLibBase.dll \
        samples/dotnet/HotUpdateCoreLibBase/bin/$CONFIG/$TFM/HotUpdateReflectionEmit.dll \
        samples/dotnet/HotUpdateCoreLibPatch/bin/$CONFIG/$TFM/HotUpdateCoreLibPatch.dll \
        samples/dotnet/HotUpdateCoreLibBadPatch/bin/$CONFIG/$TFM/HotUpdateCoreLibBadPatch.dll \
        samples/dotnet/HotUpdatePatch/reference.xml samples/dotnet/HotUpdatePatch/layout.xml \
        "$patch_roots" "$corelib_roots" samples/dotnet/HotUpdatePatch/hotupdate-refs.txt \
        samples/dotnet/HotUpdateCoreLibBase/hotupdate-refs.txt \
        "$noctor_base_app" "$noctor_patch_app" "$noctor_oracle_app" \
        "$gvmhit_app" "$gvmmiss_app" "$gvmcall_app" "$renamed_slot_app" \
        "$gvmcall_reference_base" "$gvmcall_reference_patch" \
        "$gvmcall_late_layout_library" "$gvmcall_late_layout_app" \
        "$gvmcall_late_noalloc_library" "$gvmcall_late_noalloc_app" \
        samples/dotnet/HotUpdateBase/RenamedSlotProbe.cs \
        samples/dotnet/HotUpdateBase/HotUpdateMetadataBase.csproj \
        samples/dotnet/HotUpdateBase/bin/metadata/$CONFIG/$TFM/HotUpdateBase.dll \
        samples/dotnet/HotUpdatePatch/RenamedSlotPatch.csproj \
        samples/dotnet/HotUpdatePatch/RenamedSlotProbe.cs \
        gates/fixtures/hotupdate-renamed-slot/HotUpdateRenamedSlot.csproj \
        gates/fixtures/hotupdate-renamed-slot/Program.cs \
        "$aggregate_ctor_miss_app" "$ordinary_ctor_miss_app" \
        samples/dotnet/HotUpdatePatch/noctor-import-refs.txt \
        gates/fixtures/hotupdate-import-identity/mutate-native-rows.py \
        gates/fixtures/hotupdate-import-identity/set-bpi-version.py \
        gates/fixtures/hotupdate-import-identity/mutate-method-metadata.py \
        gates/fixtures/hotupdate-import-identity/clear-aggregate-ctor-bodies.py; then
    gate_cache_hit_msg
    exit 0
fi

echo "== 3/5 Baking the patch BPI (--emit-patch) =="
invoke_cli --emit-patch "$patch_app" --base-abi "$OUT/base-abi.json" -o "$OUT"

echo "== 4/5 Compiling C++ =="
compile_console "$OUT" HotUpdateBase

echo "== 5/5 Running (AOT base + interpreted patch) =="
expected="base: start
warm:7
double counter:2
render double counter:2
16
2
4
6
via badge:base#9
12
base-each:1
base-each:2
base-each:3
base-greeting
HotUpdateBase.Counter
7
holder
21
base quota/none#7
True
outer/inner cause#-8
Hello, interpreted world
55
5050

8
14
6
-13
96
-128
536870784
True
False
True

1099511627776
366503875925
6294
-1099511627776
366503875925.3333
183251937962
2.5

0
1030301
patch methods can call each other
zero

81
12
3
24
patched
42
double counter:2
patched:24

before TaggedCounter
TaggedCounter ctor after base
44
first
10
13
counter
15
35
TaggedCounter.Describe intercepts
counter:35
TaggedCounter.Describe intercepts
render counter:35
TaggedCounter.Describe intercepts
counter:35
weight limit
8589934598
8589934602

before first Registry touch
Registry cctor: begin
registry
111
Registry cctor: end
112
113
updated
1024
1048
before first Gauge touch
Gauge cctor
41
51
before first Doomed touch
doomed cctor
doomed cctor
doomed cctor

HotUpdatePatch.TaggedCounter
TaggedCounter
HotUpdatePatch.TaggedCounter
True
False
False
first
Unable to cast object of type 'HotUpdatePatch.TaggedCounter' to type 'HotUpdateBase.DoubleCounter'.
True
HotUpdatePatch.TaggedCounter

TaggedCounter ctor after base
47
gold
8
9
7
GoldTagged.Describe adds a bonus
9
TaggedCounter.Describe intercepts
counter:7
GoldTagged.Describe adds a bonus
9
TaggedCounter.Describe intercepts
counter:7
GoldTagged.Describe adds a bonus
9
TaggedCounter.Describe intercepts
render counter:7
HotUpdatePatch.GoldTagged
True
True
TaggedCounter ctor after base
48
TaggedCounter.Describe intercepts
render counter:2
Silver

5
16
55
50
beta
3
True
3
gamma
TaggedCounter ctor after base
49
TaggedCounter ctor after base
50
2
TaggedCounter.Describe intercepts
counter:1
GoldTagged.Describe adds a bonus
3
TaggedCounter.Describe intercepts
render counter:2
True
False
lead
index out of range
negative array length
55
4
4
110
3435973836
3.375
2.5
False
True
False
218

interfaces
hello
7
via hello#7
badge:gold
via badge:gold#3
True
False
ticket
42
via ticket#42
True
False

delegates
21
40
18
5
6
7
105
9
30
18
patch-greeting

generics
42
holder
gen
20
7
gen2

strings
hello world
world-wide
greetings, world-wide
a-world-z
null is empty:!

exception ctors
io boom
13
plain boom
t

external-base exception
patch quota
patch quota/none#21
patch
patch outer/patch inner#-8

derived intrinsics
HotUpdatePatch.PatchIoEx: probe

patch says boom
body
finally A
finally B
7
finally on unwind
cross the finally
inner catch
rethrown
counter underflow
20
nre: patch call
nre: patch field load
nre: patch field store
nre: base call
nre: base field load
nre: base field store
nre: array length
nre: array load
nre: array store
nre: delegate invoke
nre: intrinsic call
fault: arithmetic
fault: missing method
fault: object disposed
fault: platform not supported
arg: delegate over null this (intrinsic)
arg: delegate over null this (aot)
arg: delegate over null this (patch)
nre: tostring on null
delegate GetType: HotUpdateBase.Counter
base caught: escaped to base
HotUpdatePatch.TaggedCounter
base: done"
hotupdate_fixture expected --text "$expected"
expected_prefix="$expected"
hotupdate_capture concat_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app"
gate_output status "$_hotupdate_status" 0
gate_output witness "$concat_oracle" 'null: ArgumentNullException' --count any --policy crlf \
    || { echo "FAIL: managed null Concat witness missing" >&2; exit 1; }
hotupdate_fixture expected_before_generic --file "$expected" --file "$concat_oracle"
generic_expected="== ordinary generic import identity ==
System.Int32
System.String
== ordinary generic import identity end =="
hotupdate_fixture expected --file "$expected_before_generic" --text "$generic_expected"
expected_before_virtual="$expected"
hotupdate_fixture expected --file "$expected_before_virtual" --text "== generic virtual import dispatch ==
glass:3
shelf:5
glass Int32
glass String
glass:6
sorted:4
== generic virtual import dispatch end =="
expected_before_rows="$expected"
hotupdate_fixture expected --file "$expected_before_rows" --text "== generic virtual import rows ==
crate:2
steel:3
ink:4
== generic virtual import rows end =="
expected_before_patch_reflection="$expected"
hotupdate_fixture expected --file "$expected_before_patch_reflection" --text "== generic virtual reflection over a patch receiver ==
Shelf.Label[Int32] glass:7
GlassShelf.Label[Int32] glass:8
True True False
GlassShelf.Label[Int32] glass:9
== generic virtual reflection over a patch receiver end =="
expected_before_object_virtuals="$expected"
hotupdate_fixture expected --file "$expected_before_object_virtuals" --text "== object virtuals over a patch receiver ==
System.Object.ToString plaque
HotUpdateBase.Plaque.ToString
== object virtuals over a patch receiver end =="
expected_before_inherited_object="$expected"
hotupdate_capture inherited_object_oracle _hotupdate_status stdout run_bounded dotnet "$base_app" --object-inheritance-oracle
gate_output status "$_hotupdate_status" 0
gate_output witness "$inherited_object_oracle" 'methods=System.Object.ToString/System.Object.Equals/System.Object.GetHashCode' --count any --policy crlf \
    || { echo "FAIL: inherited Object virtual identity witness is missing" >&2; exit 1; }
# The standalone oracle also checks the metadata-only child. The aggregate
# transcript still ends this block at the inherited Object virtuals marker.
external_parent_witness='external parent child=HotUpdateBase.UnloadedComponentProbe'
gate_output witness "$inherited_object_oracle" "$external_parent_witness" --count 1 --policy crlf
hotupdate_fixture expected --file "$expected" --file "$(hotupdate_before "$inherited_object_oracle" "$external_parent_witness")"
expected_before_object_groups="$expected"
hotupdate_capture object_groups_oracle _hotupdate_status stdout run_bounded dotnet "$base_app" --object-groups-oracle
gate_output status "$_hotupdate_status" 0
gate_output witness "$object_groups_oracle" --count any --policy crlf \
    'base-methods=System.Object.ToString/System.Object.Equals/System.Object.GetHashCode' \
    'base-calls=True/True/False/False/True' 'override-calls=override/True/91' 'only-calls=group-only/True/101' \
    'group-rows=False/False/False' 'group-rows=True/True/True' 'group-calls=True/True/False/True' \
    'group-calls=True/False/False/True' 'null text=NullReferenceException' \
    'null equals=NullReferenceException' 'null hash=NullReferenceException' || exit 1
hotupdate_fixture expected --file "$expected" --file "$object_groups_oracle"
expected_before_derived_aggregate="$expected"
hotupdate_capture derived_aggregate_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --derived-aggregate
gate_output status "$_hotupdate_status" 0
gate_output witness "$derived_aggregate_oracle" --count any --policy crlf '== AOT derived aggregates ==' \
    'AOT derived aggregates end' 'AOT snapshot=pair (first) (second)/first=True/41/after' \
    '== interpreted derived aggregates ==' \
    'patch below AOT=below AOT (first) (second)/first=True/31/derived/patch' \
    'patch direct=direct (first) (second)/first=True/23/array' \
    'patch rewritten=direct (first) (second)/first=True/43/after' \
    'patch further=further (first) (second)/first=True/47/further/9/patch' \
    'patch empty=One or more errors occurred./first=True/17/empty' 'interpreted derived aggregates end' \
    '== interpreted initializer imports ==' 'before imports=0/none' 'static method import=61/static' \
    'constructor import=62/static,constructed' 'static field import=63/static,constructed,field' \
    'interpreted initializer imports end' || exit 1
hotupdate_capture object_binding_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --object-delegate-binding
gate_output status "$_hotupdate_status" 0
gate_output witness "$object_binding_oracle" 'base.ToString=True/True/System.Object.ToString/True' \
    '== interpreted filters ==' 'null next InvalidOperationException/first same=True trace=True' \
    'call next InvalidOperationException/first same=True trace=True' \
    'true match InvalidOperationException/first same=True trace=True' \
    'false next InvalidOperationException/first same=True trace=True' \
    'divide outer InvalidOperationException/first same=True trace=True' \
    'load next InvalidOperationException/first same=True trace=True' \
    'interpreted filters end' '== interpreted interface overrides ==' 'via oak#1' 'via oak#12' \
    'via rack#21' 'via tall#21' 'via red pine#1' 'interpreted interface overrides end' \
    'one method True/True/True' 'two methods False/True/False' 'class slot True/True/True base False/True/False' \
    'override below True/True/True base False/True/False reflected True' \
    'made here True/True/True other method False/True/False other target False/True/False target True' \
    'delegates over interpreted methods end' --count 1 --policy crlf
hotupdate_fixture expected --file "$expected_before_derived_aggregate" --file "$derived_aggregate_oracle" --text "True/True" --file "$object_binding_oracle"
# Exit status captured explicitly (`$(...)` inline would swallow it): a base
# that aborts in teardown AFTER printing the full transcript must not pass.
set +e
hotupdate_capture hu_out hu_rc stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdatePatch.bpi"
set -e
gate_output compare "$hu_out" "$expected" --policy crlf
assert_exit_code "$hu_rc" 0
normalized="$hu_out"
assert_derived_aggregate_prefix "$normalized" "$expected_before_derived_aggregate"
hotupdate_capture derived_aggregate_before _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase$EXE_EXT" "$OUT/HotUpdatePatch.bpi" before-derived-aggregate
gate_output status "$_hotupdate_status" 0
gate_output compare "$derived_aggregate_before" "$expected_before_derived_aggregate" --policy crlf
prefix=$(hotupdate_before "$normalized" '== interpreted Concat arrays ==')
gate_output compare "$prefix" "$expected_prefix" --policy crlf
generic_prefix=$(hotupdate_before "$normalized" '== ordinary generic import identity ==')
gate_output compare "$generic_prefix" "$expected_before_generic" --policy crlf
virtual_prefix=$(hotupdate_before "$normalized" '== generic virtual import dispatch ==')
gate_output compare "$virtual_prefix" "$expected_before_virtual" --policy crlf
rows_prefix=$(hotupdate_before "$normalized" '== generic virtual import rows ==')
gate_output compare "$rows_prefix" "$expected_before_rows" --policy crlf
gate_output witness "$normalized" '== generic virtual import rows end ==' --count any --policy crlf \
    || { echo "FAIL: generic virtual import rows block did not complete" >&2; exit 1; }
patch_reflection_prefix=$(hotupdate_before "$normalized" '== generic virtual reflection over a patch receiver ==')
gate_output compare "$patch_reflection_prefix" "$expected_before_patch_reflection" --policy crlf
gate_output witness "$normalized" '== generic virtual reflection over a patch receiver end ==' --count any --policy crlf \
    || { echo "FAIL: generic virtual reflection over a patch receiver did not complete" >&2; exit 1; }
object_virtuals_prefix=$(hotupdate_before "$normalized" '== object virtuals over a patch receiver ==')
gate_output compare "$object_virtuals_prefix" "$expected_before_object_virtuals" --policy crlf
gate_output witness "$normalized" '== object virtuals over a patch receiver end ==' --count any --policy crlf \
    || { echo "FAIL: object virtuals over a patch receiver did not complete" >&2; exit 1; }
gate_output compare "$(hotupdate_before "$normalized" '== inherited Object virtuals ==')" "$expected_before_inherited_object" --policy crlf
gate_output witness "$normalized" '== inherited Object virtuals end ==' --count any --policy crlf \
    || { echo "FAIL: inherited Object virtuals over a patch receiver did not complete" >&2; exit 1; }
hotupdate_capture inherited_object_native _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" --object-inheritance-oracle
gate_output status "$_hotupdate_status" 0
gate_output compare "$inherited_object_native" "$inherited_object_oracle"
hotupdate_capture unavailable_parent _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" --unavailable-external-parent
gate_output status "$_hotupdate_status" 0
gate_output witness "$unavailable_parent" 'unavailable external parent=7/True/True/False/False' --count 1 --policy crlf
gate_output compare "$(hotupdate_before "$normalized" '== Object virtual method groups ==')" "$expected_before_object_groups" --policy crlf
gate_output witness "$normalized" '== Object virtual method groups end ==' --count any --policy crlf \
    || { echo "FAIL: Object virtual method groups over patch receivers did not complete" >&2; exit 1; }
hotupdate_capture object_groups_native _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" --object-groups-oracle
gate_output status "$_hotupdate_status" 0
gate_output compare "$object_groups_native" "$object_groups_oracle"
gate_output witness "$normalized" '== ordinary generic import identity end ==' --count any --policy crlf \
    || { echo "FAIL: ordinary generic import identity block did not complete" >&2; exit 1; }

echo "-- stack format: --patch-stackcode bake replays the identical transcript --"
# The same patch baked in the stack code format (Header.flags bit0 clear):
# the unchanged base binary selects the dispatch loop per image, so the full
# transcript above re-running identically is the end-to-end equivalence proof
# for the two encodings.
invoke_cli --emit-patch "$patch_app" --base-abi "$OUT/base-abi.json" --patch-stackcode -o "$OUT/stack"
assert_bpi_flags "$OUT/stack/HotUpdatePatch.bpi" 02000000
assert_bpi_flags "$OUT/HotUpdatePatch.bpi" 03000000
set +e
hotupdate_capture hu_out hu_rc stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/stack/HotUpdatePatch.bpi"
set -e
gate_output compare "$hu_out" "$expected" --policy crlf
assert_exit_code "$hu_rc" 0
assert_derived_aggregate_prefix "$hu_out" "$expected_before_derived_aggregate"
echo "OK (stack-format bake, identical transcript)"

if [ "$DN2CPP_HOTUPDATE_FULL" != 1 ]; then
    gate_cache_commit
    echo 'OK (aggregate register and stack codecs)'
    exit 0
fi

echo "-- conditional default refs: a base whose load set carries a TRIGGER --"
# --emit-patch is structurally outside the conditional default-reference
# injection: the BASE build goes through TranspileDriver and therefore injects a
# shipped shim whenever its trigger assembly is in the load set, while the patch
# converter leaves TranspileOptions.DefaultRefDir unset on purpose (its model must
# be a copy of the base's -r set). The two load sets are therefore asymmetric by
# exactly the injected shims, and this section is the measurement of what that
# does, frozen as a regression.
#
# The base here is the SAME HotUpdateBase program, transpiled against the real
# pinned CoreLib plus System.IO.Compression. The program touches no compression
# at all — the trigger is a LOAD-SET fact, not a reachability one — so DnZlib is
# injected, contributes an assembly-registry row and zero method bodies, and the
# converter never sees it. What is asserted:
#
#   1. the sidecar RECORDS the verdict ("DnZlib": "Injected"), which is the whole
#      point of the record: the asymmetry is now visible instead of ambient;
#   2. the ABI hash and the baked BPI are byte-identical to the same base built
#      WITHOUT the trigger. That is the load-bearing one. The contract hashes the
#      base's EMITTED types — exactly the surface a patch's name-based imports can
#      bind against — and an unreached shim emits none, so injecting it must not
#      move the hash. If it ever does, two provably interchangeable images start
#      rejecting each other's patches;
#   3. the patch LOADS AND RUNS against the trigger-carrying base, producing the
#      identical transcript. The measured answer to "succeeds / fails loud / binds
#      wrong" is SUCCEEDS, and the reason is structural: a patch reaches the base
#      only through name-based imports and never re-lowers a base body, so a shim
#      the base injected is invisible from the converter's side.
#
# (When the shim IS reached the base emits its types, they enter the contract as
# ordinary T/L/F/V lines and the hash moves on its own — so the dangerous
# direction is already covered by the existing staleness guard.)
trig_bcl=$(dirname "$corelib")
trig_comp="$trig_bcl/System.IO.Compression.dll"
[ -f "$trig_comp" ] || { echo "FAIL: real System.IO.Compression not found: $trig_comp" >&2; exit 1; }
# Interface-returning delegate metadata needs the loaded CoreLib in both arms.
trig_method_roots="$OUT/corelib-method-refs.txt"
cp samples/dotnet/HotUpdatePatch/hotupdate-refs.txt "$trig_method_roots"
printf '\nHotUpdateBase.TypeGetterSignatureFixture::EmitSurface\n' >> "$trig_method_roots"
for arm in trigger notrigger; do
    trig_refs=(-r "$corelib" -r "samples/dotnet/HotUpdateCoreLibBase/bin/$CONFIG/$TFM/HotUpdateCoreLibBase.dll")
    [ "$arm" = trigger ] && trig_refs+=(-r "$trig_comp")
    invoke_cli "$base_app" "${trig_refs[@]}" --auto-ref --hotupdate-base \
        --reflection-metadata "$field_native" \
        --link-xml "$patch_roots" --hotupdate-refs "$trig_method_roots" -o "$OUT/$arm"
    grep -qw 'md_native_fldtab_HotUpdateBase_Counter' "$OUT/$arm"/generated*.cpp \
        || { echo "FAIL: Counter field metadata was not emitted native" >&2; exit 1; }
    invoke_cli --emit-patch "$patch_app" --base-abi "$OUT/$arm/base-abi.json" -o "$OUT/$arm"
done
# 1. the verdict is recorded, and the two arms disagree about it — otherwise the
#    rest of this section would be comparing a base against itself.
grep -q '"DnZlib": "Injected"' "$OUT/trigger/base-abi.json" \
    || { echo "FAIL: the trigger arm's sidecar does not record DnZlib as Injected" >&2; exit 1; }
grep -q '"DnZlib": "TriggerAbsent"' "$OUT/notrigger/base-abi.json" \
    || { echo "FAIL: the no-trigger arm's sidecar does not record DnZlib as TriggerAbsent" >&2; exit 1; }
grep -q '"DnZlib"' "$OUT/trigger/generated.cpp" \
    || { echo "FAIL: the trigger arm emitted no DnZlib assembly-registry row — the shim was not injected" >&2; exit 1; }
# 2. the injected-but-unreached shim moved neither the ABI hash nor the BPI.
trig_hash=$(grep -o '"hash": "0x[0-9a-f]*"' "$OUT/trigger/base-abi.json")
notrig_hash=$(grep -o '"hash": "0x[0-9a-f]*"' "$OUT/notrigger/base-abi.json")
[ "$trig_hash" = "$notrig_hash" ] \
    || { echo "FAIL: injecting an unreached shim moved the ABI contract hash ($trig_hash vs $notrig_hash) — a patch baked against one of two interchangeable bases would now be rejected by the other" >&2; exit 1; }
cmp -s "$OUT/trigger/HotUpdatePatch.bpi" "$OUT/notrigger/HotUpdatePatch.bpi" \
    || { echo "FAIL: the baked BPI differs between the trigger and no-trigger bases" >&2; exit 1; }
# 3. and the patch loads, binds and runs against the trigger-carrying base.
compile_console "$OUT/trigger" HotUpdateBase
set +e
hotupdate_capture trig_out trig_rc stdout run_bounded "./$OUT/trigger/HotUpdateBase" "$OUT/trigger/HotUpdatePatch.bpi"
set -e
gate_output compare "$trig_out" "$expected" --policy crlf
assert_exit_code "$trig_rc" 0
assert_derived_aggregate_prefix "$trig_out" "$expected_before_derived_aggregate"
echo "OK (trigger-carrying base: shim injected + recorded, ABI hash and BPI unmoved, patch runs)"

echo "-- native field metadata: stack-format replay --"
invoke_cli --emit-patch "$patch_app" --base-abi "$OUT/trigger/base-abi.json" \
    --patch-stackcode -o "$OUT/trigger/stack"
set +e
hotupdate_capture trig_out trig_rc stdout run_bounded "./$OUT/trigger/HotUpdateBase" "$OUT/trigger/stack/HotUpdatePatch.bpi"
set -e
gate_output compare "$trig_out" "$expected" --policy crlf
assert_exit_code "$trig_rc" 0
assert_derived_aggregate_prefix "$trig_out" "$expected_before_derived_aggregate"
echo "OK (native field metadata: stack-format bake, identical transcript)"

echo "-- negative: a patch -r'ing a shim the base image does not carry --"
# The reverse direction, and the one that is NOT benign. A caller who hands
# --emit-patch a -r for a shim the base never loaded gets a patch model that can
# resolve names against classes existing nowhere in the base; the baked import
# then binds against nothing at load time, with the cause long gone. The
# converter refuses at bake instead, reading the base's own recorded verdict.
# Asserted against the no-trigger arm above, whose sidecar says TriggerAbsent.
#
# The check runs BEFORE the shim is loaded, and that placement is the assertion:
# load it first and Create dies on an AOT-instantiation boundary naming
# Span<Byte>, which says nothing about a shim. The grep below is what pins that
# down — it must be the shim diagnostic, not the boundary one.
cli_dir="${DN2CPP_CLI_DLL:+$(dirname "$DN2CPP_CLI_DLL")}"
cli_dir="${cli_dir:-src/Dn2Cpp.Cli/bin/$CONFIG/$TFM}"
[ -f "$cli_dir/DnZlib.dll" ] || { echo "FAIL: DnZlib.dll not found beside the CLI: $cli_dir" >&2; exit 1; }
dr_rc=0
dr_err=$(invoke_cli --emit-patch "$patch_app" -r "$cli_dir/DnZlib.dll" \
    --base-abi "$OUT/notrigger/base-abi.json" -o "$OUT/notrigger-neg" 2>&1 >/dev/null) || dr_rc=$?
if [ "$dr_rc" -ne 2 ]; then
    echo "FAIL: --emit-patch with a -r shim the base lacks exited $dr_rc (expected 2)" >&2
    echo "$dr_err" >&2
    exit 1
fi
if ! grep -q "carries the shim 'DnZlib', which the base image does not" <<<"$dr_err"; then
    echo "FAIL: the rejection did not name the shim (a load-first check reports an AOT-instantiation boundary instead):" >&2
    echo "$dr_err" >&2
    exit 1
fi
echo "OK (a shim the base lacks is refused at bake, naming the shim)"

echo "-- negative: --shadow-trace on a PLAIN base — kind-0 drops interp frames --"
# The same binary + BPI, in the mode build-and-run-shadow-stack.sh arm 3
# freezes under --shadow-stack. This base was built WITHOUT the flag, so no
# AOT guard is planted and the loader materializes no interpreter frame names
# (the image's frameNames stays null): the throw is stamped as a kind-0 PC
# trace. The chain still runs and the catch still lands — exit 0 and the
# verdict line — but the trace text is best-effort nearest-symbol resolution
# under -O2, so nothing is frozen here. The one hard assert on the
# trace: NO interpreted patch frame is ever named. The base binary carries no
# patch symbols, so an "at HotUpdatePatch." line could only be a
# misattribution — kind-0 must drop interpreter PCs, never mislabel them.
set +e
hotupdate_capture st_out st_rc stdout run_bounded "./$OUT/HotUpdateBase" --shadow-trace "$OUT/HotUpdatePatch.bpi"
set -e
if [ "$st_rc" -ne 0 ]; then
    echo "FAIL: --shadow-trace exited $st_rc (the throw is caught in the AOT base; expected 0)" >&2
    cat "$st_out" >&2
    exit 1
fi
gate_output view "$st_out" "$st_out.records" --policy crlf
if LC_ALL=C grep -q 'at HotUpdatePatch\.' "$st_out.records"; then
    echo "FAIL: plain-base kind-0 trace names an interpreted patch frame (kind-0 must drop interpreter PCs, never misattribute them):" >&2
    cat "$st_out" >&2
    exit 1
fi
if ! gate_output witness "$st_out" 'shadow-trace: caught in AOT base' --count any --policy crlf; then
    echo "FAIL: --shadow-trace verdict line missing — the mode did not complete:" >&2
    cat "$st_out" >&2
    exit 1
fi
echo "OK (plain base: interp frames dropped, never misattributed; verdict line present)"

echo "-- negative: a patch declaring a new virtual slot must be rejected --"
bad_rc=0
bad_err=$(invoke_cli --emit-patch "$bad_app" --base-abi "$OUT/base-abi.json" -o "$OUT" 2>&1 >/dev/null) || bad_rc=$?
if [ "$bad_rc" -ne 2 ]; then
    echo "FAIL: --emit-patch on a new-virtual-slot patch exited $bad_rc (expected 2)" >&2
    echo "$bad_err" >&2
    exit 1
fi
if ! grep -q "must not declare new virtual slots yet" <<<"$bad_err"; then
    echo "FAIL: --emit-patch rejection message missing the new-virtual-slot fence:" >&2
    echo "$bad_err" >&2
    exit 1
fi
echo "OK (new virtual slot rejected)"

echo "-- negative: an uncalled generic virtual definition must be rejected --"
run_bounded dotnet "$badgvm_app"
badgvm_rc=0
badgvm_err=$(invoke_cli --emit-patch "$badgvm_app" --base-abi "$OUT/base-abi.json" \
    -o "$OUT/generic-virtual-refused" 2>&1 >/dev/null) || badgvm_rc=$?
if [ "$badgvm_rc" -ne 2 ] \
    || ! grep -Fq 'must not declare generic virtual methods yet (Echo' <<< "$badgvm_err"; then
    echo "FAIL: the uncalled generic virtual definition was not refused: $badgvm_rc" >&2
    printf '%s\n' "$badgvm_err" >&2
    exit 1
fi
echo "OK (uncalled generic virtual definition rejected)"

echo "-- a generic virtual instantiation the base never reached refuses the load --"
# Twin patches from one source: the hit twin binds Crate.Tag<int>, which the
# base reaches; the miss twin binds Crate.Tag<long>, which it never reaches, so
# no row carries that sigShape. The hit twin is the positive control: Load runs
# its entry through the bound import, and its RowProbe then resolves by name.
invoke_cli --emit-patch "$gvmhit_app" --base-abi "$OUT/base-abi.json" -o "$OUT/gvm-row"
invoke_cli --emit-patch "$gvmmiss_app" --base-abi "$OUT/base-abi.json" -o "$OUT/gvm-row"
set +e
hotupdate_capture gvmrow_out gvmrow_rc stdout run_bounded "./$OUT/HotUpdateBase" --load-refused "$OUT/gvm-row/GvmRowHitPatch.bpi"
set -e
gate_assert_text "$gvmrow_out" "crate:5
loaded
published"
assert_exit_code "$gvmrow_rc" 0
set +e
hotupdate_capture gvmrow_out gvmrow_rc stdout run_bounded "./$OUT/HotUpdateBase" --load-refused "$OUT/gvm-row/GvmRowMissPatch.bpi"
set -e
gate_assert_text "$gvmrow_out" "refused:BPI bind: unresolved method import HotUpdateBase.Crate::Tag, check link.xml or --hotupdate-refs
published nothing"
assert_exit_code "$gvmrow_rc" 0
echo "OK (unreached generic virtual instantiation refused, nothing published)"

echo "-- negative: a patch declaring an interface must be rejected --"
baditf_rc=0
baditf_err=$(invoke_cli --emit-patch "$baditf_app" --base-abi "$OUT/base-abi.json" -o "$OUT" 2>&1 >/dev/null) || baditf_rc=$?
if [ "$baditf_rc" -ne 2 ]; then
    echo "FAIL: --emit-patch on an interface-declaring patch exited $baditf_rc (expected 2)" >&2
    echo "$baditf_err" >&2
    exit 1
fi
if ! grep -q "must be a plain class" <<<"$baditf_err"; then
    echo "FAIL: --emit-patch rejection message missing the interface-declaration fence:" >&2
    echo "$baditf_err" >&2
    exit 1
fi
echo "OK (interface declaration rejected)"

echo "-- negative: a patch binding a method into a generic delegate must be rejected --"
baddg_rc=0
baddg_err=$(invoke_cli --emit-patch "$baddg_app" --base-abi "$OUT/base-abi.json" -o "$OUT" 2>&1 >/dev/null) || baddg_rc=$?
if [ "$baddg_rc" -ne 2 ]; then
    echo "FAIL: --emit-patch on a generic-delegate patch exited $baddg_rc (expected 2)" >&2
    echo "$baddg_err" >&2
    exit 1
fi
# A generic delegate (Func<>/Action<>) is a closed generic instantiation the AOT
# image must carry: rejected either at Compilation build (the external generic
# instantiation) or, if the instantiation is AOT-present, at the delegate newobj
# — both name Func and exit 2.
if ! grep -q "Func" <<<"$baddg_err"; then
    echo "FAIL: --emit-patch rejection message missing the generic-delegate fence:" >&2
    echo "$baddg_err" >&2
    exit 1
fi
echo "OK (generic delegate rejected)"

echo "-- negative: a patch building a multicast delegate (+=) must be rejected --"
badmc_rc=0
badmc_err=$(invoke_cli --emit-patch "$badmc_app" --base-abi "$OUT/base-abi.json" -o "$OUT" 2>&1 >/dev/null) || badmc_rc=$?
if [ "$badmc_rc" -ne 2 ]; then
    echo "FAIL: --emit-patch on a multicast-delegate patch exited $badmc_rc (expected 2)" >&2
    echo "$badmc_err" >&2
    exit 1
fi
if ! grep -q "combining delegates" <<<"$badmc_err"; then
    echo "FAIL: --emit-patch rejection message missing the multicast fence:" >&2
    echo "$badmc_err" >&2
    exit 1
fi
echo "OK (multicast delegate rejected)"

echo "-- negative: a stale BPI (baseImageAbiHash mismatch) must be rejected --"
cp "$OUT/HotUpdatePatch.bpi" "$OUT/stale.bpi"
# Flip one byte of the header's baseImageAbiHash (offset 16).
printf '\xFF' | dd of="$OUT/stale.bpi" bs=1 seek=16 count=1 conv=notrunc 2>/dev/null
hotupdate_capture stale_output stale_rc stdout --expect-abort \
    "Unhandled exception. System.NotSupportedException: BPI/base ABI mismatch: rebuild the patch against this base image" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/stale.bpi"
if [ "$stale_rc" -eq 0 ]; then
    echo "FAIL: a stale BPI (ABI hash mismatch) was accepted" >&2
    exit 1
fi
if ! grep -Fq 'BPI/base ABI mismatch: rebuild the patch against this base image' "${stale_output%.stdout}.stderr"; then
    echo "FAIL: stale BPI did not report the ABI mismatch:" >&2
    cat "${stale_output%.stdout}.stderr" >&2
    exit 1
fi
echo "OK (stale BPI rejected)"

echo "-- negative: a BPI with unknown header flag bits must be rejected --"
cp "$OUT/HotUpdatePatch.bpi" "$OUT/flagged.bpi"
# Set bit31 of the header's flags u32 (offset 12, little-endian: top byte at
# offset 15) — a bit outside DN2CPP_BPI_FLAGS_SUPPORTED that no runtime will
# ever claim, so this fence stays valid as flag bits are legalized.
printf '\x80' | dd of="$OUT/flagged.bpi" bs=1 seek=15 count=1 conv=notrunc 2>/dev/null
flag_rc=0
hotupdate_capture flag_err flag_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: BPI: unsupported header flags (patch baked for a newer runtime)" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/flagged.bpi"
if [ "$flag_rc" -eq 0 ]; then
    echo "FAIL: a BPI with unknown header flag bits was accepted" >&2
    exit 1
fi
if ! grep -q "unsupported header flags" "$flag_err"; then
    echo "FAIL: rejection message missing the unknown-flags fence:" >&2
    cat "$flag_err" >&2
    exit 1
fi
echo "OK (unknown header flags rejected)"

echo "-- a type-confused intrinsic import is refused, not dereferenced --"
# A method import binds by NAME alone — declaring type, method name, sigShape and
# staticness, every one of them a string out of the image's own pool — so a
# malformed .bpi can label a call site with a row of the interpreter's intrinsic
# table its receiver does not satisfy, and the kShapeRefRetObj helpers cast raw
# (dn2cpp_type_name reads ((Dn2CppType*)receiver)->typeInfo with no header test).
# Nothing signs a .bpi; hotupdate_read_file loads whatever is on disk.
#
# HotUpdateRecvPatch exists for this and for nothing else: its import table holds
# exactly ONE kShapeRefRetObj call (System.Object::ToString on a base-image
# Counter), and both pooled names rewritten below occur exactly once in the baked
# image — which is what lets the corruption be located by CONTENT instead of by a
# hardcoded record offset that the next sample edit would silently invalidate.
# The uniqueness is asserted before the writes, so a fixture that grows a second
# use fails here loudly rather than corrupting some unrelated bytes.
invoke_cli --emit-patch "$recv_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
# Positive control first: the receiver test must not reject the legitimate call.
# ToString on a RecvProbe is Object's, so it prints the instance's type FullName.
hotupdate_capture recv_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateRecvPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$recv_out" 'HotRecvPatch.RecvProbe' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted receiver fixture did not print its ToString:" >&2
         cat "$recv_out" >&2; exit 1; }
cp "$OUT/HotUpdateRecvPatch.bpi" "$OUT/confused.bpi"
recv_objoff=$(LC_ALL=C grep -abo -- 'System.Object' "$OUT/confused.bpi" | cut -d: -f1)
recv_tsoff=$(LC_ALL=C grep -abo -- 'ToString' "$OUT/confused.bpi" | cut -d: -f1)
[ "$(printf '%s\n' "$recv_objoff" | wc -l | tr -d ' ')" = "1" ] \
    && [ "$(printf '%s\n' "$recv_tsoff" | wc -l | tr -d ' ')" = "1" ] \
    || { echo "FAIL: HotUpdateRecvPatch no longer names System.Object/ToString exactly once — the corruption cannot be located by content" >&2; exit 1; }
# "System.Object" (13) -> "System.Type" (11): the u16 length prefix two bytes
# ahead moves too, and the two orphaned tail bytes stay as dead pool filler —
# pool offsets are absolute, so nothing downstream shifts. "ToString" (8) ->
# "get_Name" (8) needs no prefix write. Together they re-label that one import
# onto the System.Type::get_Name row, whose receiver is still a RecvProbe.
printf '\x0b\x00System.Type' | dd of="$OUT/confused.bpi" bs=1 seek=$((recv_objoff - 2)) conv=notrunc 2>/dev/null
printf 'get_Name' | dd of="$OUT/confused.bpi" bs=1 seek="$recv_tsoff" conv=notrunc 2>/dev/null
set +e
hotupdate_capture recv_err recv_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: intrinsic call receiver is not an instance of the import's declared type" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused.bpi"
set -e
# Measured with the receiver test removed, this exact image exits 139 (SIGSEGV)
# inside dn2cpp_type_name. Exit 0 would be worse still — a wrong answer.
if [ "$recv_rc" -eq 0 ]; then
    echo "FAIL: a type-confused intrinsic import was accepted" >&2
    exit 1
fi
if ! grep -q "receiver is not an instance of the import's declared type" "$recv_err"; then
    echo "FAIL: the type-confused import did not raise the receiver-type refusal:" >&2
    cat "$recv_err" >&2
    exit 1
fi
echo "OK (type-confused intrinsic receiver refused)"

echo "-- a type-confused intrinsic ARGUMENT is refused, not dereferenced --"
# The section above, one axis over. The same name-only bind puts an arbitrary
# object in an ARGUMENT position too, and the three reference-argument shapes'
# helpers cast their operands just as raw. The sharpest of them is
# String.Concat(string[]): it shares its C++ signature (Dn2CppObject*
# (*)(Dn2CppString*)) with Type.GetType(string) and reinterpret_casts the operand
# straight to a Dn2CppArrayRef — so the argument kinds have to be per ROW and per
# POSITION, not per shape, and this is the pair that proves it.
#
# HotUpdateArgPatch exists for this and nothing else: it holds exactly ONE
# String.Concat import, so the single pooled name rewritten below occurs exactly
# once in the baked image and the corruption is located by CONTENT rather than by
# a record offset the next sample edit would silently invalidate. Only the
# SIGNATURE SHAPE moves — the declaring type and method name are already the ones
# the target row wants — which makes this the minimal corruption of the two.
invoke_cli --emit-patch "$arg_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
# Positive control first: the argument test must not reject the legitimate call.
hotupdate_capture arg_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateArgPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$arg_out" 'arg-probe' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted argument fixture did not print its concatenation:" >&2
         cat "$arg_out" >&2; exit 1; }
cp "$OUT/HotUpdateArgPatch.bpi" "$OUT/confused-arg.bpi"
arg_shapeoff=$(LC_ALL=C grep -abo -- '(String,String):String' "$OUT/confused-arg.bpi" | cut -d: -f1)
[ "$(printf '%s\n' "$arg_shapeoff" | wc -l | tr -d ' ')" = "1" ] \
    || { echo "FAIL: HotUpdateArgPatch no longer names (String,String):String exactly once — the corruption cannot be located by content" >&2; exit 1; }
# "(String,String):String" (22) -> "(String[]):String" (17): the u16 length prefix
# two bytes ahead moves with it and the five orphaned tail bytes stay as dead pool
# filler, pool offsets being absolute. That re-labels the one import from the
# Concat(String,String) row onto the Concat(String[]) row, whose helper reads
# `length` out of the operand's array header — while the operand is still the
# string the patch's own code pushed.
printf '\x11\x00(String[]):String' | dd of="$OUT/confused-arg.bpi" bs=1 seek=$((arg_shapeoff - 2)) conv=notrunc 2>/dev/null
set +e
hotupdate_capture arg_err arg_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: intrinsic call argument is not an instance of the import's declared parameter type" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused-arg.bpi"
set -e
# Measured with intrinsic_arg_ok forced to true, this exact image exits 138
# (SIGBUS, thrice out of three) inside dn2cpp_string_concat_objects, which walks
# the string's char storage as an object array. Exit 0 would be worse still — a
# wrong answer.
if [ "$arg_rc" -eq 0 ]; then
    echo "FAIL: a type-confused intrinsic argument was accepted" >&2
    exit 1
fi
if ! grep -q "argument is not an instance of the import's declared parameter type" "$arg_err"; then
    echo "FAIL: the type-confused argument did not raise the parameter-type refusal:" >&2
    cat "$arg_err" >&2
    exit 1
fi
echo "OK (type-confused intrinsic argument refused)"

# The two sections below: same name-only bind, one axis further out — the
# shapes the intrinsic TABLE does not produce. Those are bound from the declaring
# type's own metadata, so the confusion is not "which row answers" but "which
# base-image method answers", and the receiver the patch's own baked code pushed
# is not an instance of its declaring type. Both fixtures are re-labelled by ONE
# in-place pooled write with no length prefix to move, "HotUpdateBase.QuotaEx"
# and "HotUpdateBase.Counter" both being 21 bytes:
#
#   "HotUpdateBase.QuotaEx"  ->  "HotUpdateBase.Counter"
#
# which moves the single `Describe` import from QuotaEx's non-virtual reader onto
# Counter's VIRTUAL Describe. Neither fixture may construct or catch a QuotaEx —
# a ctor import or an EH clause would follow the same pooled string and break the
# load before the confusion could fire — which is why both take the instance from
# Counter.SeedQuota, a well-known static on a different type. The uniqueness is
# asserted before each write, so a fixture that grows a second user of the name
# fails here loudly rather than corrupting unrelated bytes.
bpi_relabel() { # bpi_relabel SRC DST — the one pooled write, located by content
    cp "$1" "$2"
    local off
    off=$(LC_ALL=C grep -abo -- 'HotUpdateBase.QuotaEx' "$2" | cut -d: -f1)
    [ "$(printf '%s\n' "$off" | wc -l | tr -d ' ')" = "1" ] && [ -n "$off" ] \
        || { echo "FAIL: $(basename "$1") no longer names HotUpdateBase.QuotaEx exactly once — the corruption cannot be located by content" >&2; exit 1; }
    printf 'HotUpdateBase.Counter' | dd of="$2" bs=1 seek="$off" conv=notrunc 2>/dev/null
}

echo "-- a type-confused kShapeInvoker receiver is refused, not dispatched --"
# The metadata-bound call shape. A `callvirt` reads self->type->vtable[slot] at a
# slot index that came from the DECLARED type, so a receiver that is not one
# carries no length for it — an out-of-range read followed by a call through
# whatever it held, not merely a wrong answer.
invoke_cli --emit-patch "$inv_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
# Positive control first: the receiver test must not reject the legitimate call.
hotupdate_capture inv_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateInvokerPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$inv_out" 'seed/none#1' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted invoker fixture did not print QuotaEx.Describe:" >&2
         cat "$inv_out" >&2; exit 1; }
bpi_relabel "$OUT/HotUpdateInvokerPatch.bpi" "$OUT/confused-inv.bpi"
set +e
hotupdate_capture inv_err inv_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: call receiver is not an instance of the import's declared type" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused-inv.bpi"
set -e
# Measured with the receiver test forced true, this exact image exits 134 in the
# runtime's own missing-slot trap ("dn2cpp fatal: virtual call on
# HotUpdateBase.QuotaEx through a slot with no emitted implementation", three
# runs of three) — an UNCATCHABLE abort, and only because Counter's Describe slot
# happens to land inside QuotaEx's vtable at all. Nothing bounds it there: the
# index is the declared type's.
if [ "$inv_rc" -eq 0 ]; then
    echo "FAIL: a type-confused invoker receiver was accepted" >&2
    exit 1
fi
if ! grep -q "receiver is not an instance of the import's declared type" "$inv_err"; then
    echo "FAIL: the type-confused invoker receiver did not raise the receiver-type refusal:" >&2
    cat "$inv_err" >&2
    exit 1
fi
echo "OK (type-confused kShapeInvoker receiver refused)"

echo "-- a type-confused ldftn delegate capture is refused, not bound --"
# The OTHER mouth, and the reason this is a re-opening rather than a gap: an
# import's fnPtr becomes an AOT delegate's `method` and is called later with the
# captured `this`, never crossing a dispatch loop's call arm. The delegate
# `newobj` is the only point at which the interpreter ever sees that receiver —
# an Invoke re-enters through the delegate's own thunk, which knows nothing about
# the import — so the refusal has to be at construction, beside the null-'this'
# refusal. The fixture takes the method GROUP and nothing else.
invoke_cli --emit-patch "$ftn_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
hotupdate_capture ftn_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateFtnPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$ftn_out" 'seed/none#1' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted ldftn fixture did not print QuotaEx.Describe:" >&2
         cat "$ftn_out" >&2; exit 1; }
bpi_relabel "$OUT/HotUpdateFtnPatch.bpi" "$OUT/confused-ftn.bpi"
set +e
hotupdate_capture ftn_err ftn_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: call receiver is not an instance of the import's declared type" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused-ftn.bpi"
set -e
# Measured with the capture test forced true, this exact image exits 0 and prints
# ":-2146233088" where "seed/none#1" belongs — Counter.Describe reading the
# exception object's prefix as its own fields (a null Label, and COR_E_EXCEPTION
# read as _count). A silent wrong answer at exit 0 is the worst of the three
# outcomes these shapes can produce, and it is the one an untested mouth gives.
if [ "$ftn_rc" -eq 0 ]; then
    echo "FAIL: a type-confused ldftn delegate capture was accepted" >&2
    exit 1
fi
if ! grep -q "receiver is not an instance of the import's declared type" "$ftn_err"; then
    echo "FAIL: the type-confused delegate capture did not raise the receiver-type refusal:" >&2
    cat "$ftn_err" >&2
    exit 1
fi
echo "OK (type-confused ldftn delegate capture refused)"

# The two sections below. Everything above types what an import hands to
# BASE-IMAGE code; these type what the interpreter installs on its own side — the
# receiver a PATCH frame is entered with, and the signature an AOT delegate's
# target is called under. Both corruptions are pooled writes located by content,
# and both fixtures exist for this and nothing else.

echo "-- a delegate whose Invoke arity is not the capture's is refused --"
# A patch method bound into a base-image delegate carries its captured `this` in
# a loader-built closure, and dn2cpp_interp_dgcall derives instance-ness from
# ARITY alone: a MethodTable record carries no static bit, so a frame that wants
# exactly as many slots as the delegate passes reads as static and the captured
# receiver is dropped — while the thunk that called in packed one argument too
# many, so the frame's first slot is whatever the AOT caller's ABI left in the
# register. That is a receiver in a parameter's clothing, and the patch body
# ahead of it does `ldfld`/`stfld` at the DECLARING type's loader-assigned
# offsets.
#
# The corruption is one in-place pooled write with no length prefix to move,
# "HotUpdateBase.Describer" and "HotUpdateBase.Annotator" both being 23 bytes,
# which swaps a no-argument delegate type for a one-argument one AT THE `newobj`
# — so the thunk installed is the wrong one while the AOT side still invokes
# through Describer's ABI. The name occurs twice in the baked image: once as the
# delegate type import's own pooled entry and once inside Counter.Announce's
# sigShape. Only the first may move — rewriting the sigShape too would leave the
# Announce import unresolvable and the load would fail for the wrong reason — and
# it is identified as the occurrence preceded by its own u16 length prefix
# (23 = 0x17 0x00), the other being preceded by '('.
invoke_cli --emit-patch "$dgrecv_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
# Positive control first: the receiver tests must not reject the legitimate call.
hotupdate_capture dgrecv_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateDgRecvPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$dgrecv_out" 'probe#7' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted delegate-receiver fixture did not print its probe:" >&2
         cat "$dgrecv_out" >&2; exit 1; }
cp "$OUT/HotUpdateDgRecvPatch.bpi" "$OUT/confused-dgrecv.bpi"
dgrecv_off=""
for o in $(LC_ALL=C grep -abo -- 'HotUpdateBase.Describer' "$OUT/confused-dgrecv.bpi" | cut -d: -f1); do
    [ "$(od -An -tx1 -j $((o - 2)) -N2 "$OUT/confused-dgrecv.bpi" | tr -d ' ')" = "1700" ] || continue
    [ -z "$dgrecv_off" ] \
        || { echo "FAIL: HotUpdateDgRecvPatch names HotUpdateBase.Describer as a pooled entry more than once — the corruption cannot be located by content" >&2; exit 1; }
    dgrecv_off=$o
done
[ -n "$dgrecv_off" ] \
    || { echo "FAIL: HotUpdateDgRecvPatch no longer carries HotUpdateBase.Describer as a pooled entry — the corruption cannot be located by content" >&2; exit 1; }
printf 'HotUpdateBase.Annotator' | dd of="$OUT/confused-dgrecv.bpi" bs=1 seek="$dgrecv_off" conv=notrunc 2>/dev/null
set +e
hotupdate_capture dgrecv_err dgrecv_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: a delegate closure with a captured receiver reached a static patch frame" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused-dgrecv.bpi"
set -e
# Measured with the closure/frame contradiction test removed, this exact image
# exits 139 (SIGSEGV, three runs of three) — and it does so INSIDE the `call`
# arm's own receiver test, whose self->type read has the premise every receiver
# test in this interpreter has: that a slot in a reference position holds an
# object. A register the caller never wrote does not, which is why the
# contradiction is refused where it reads as one.
if [ "$dgrecv_rc" -eq 0 ]; then
    echo "FAIL: a delegate closure with a captured receiver was run as a static frame" >&2
    exit 1
fi
if ! grep -q "captured receiver reached a static patch frame" "$dgrecv_err"; then
    echo "FAIL: the arity-confused delegate closure did not raise the refusal:" >&2
    cat "$dgrecv_err" >&2
    exit 1
fi
echo "OK (arity-confused patch delegate closure refused)"

echo "-- an AOT delegate target of the wrong signature is refused --"
# The other side of the same install. The sections above gate the capture on the
# RECEIVER and on the call shape; this one compares the target's signature with
# the delegate's own. An AOT delegate's `method` is the bound import's raw function pointer and
# is invoked through the delegate's Invoke C++ ABI, so a target of a different
# shape is called with registers the caller never set — and a reference parameter
# left unset is a pointer forged out of whatever was live, not a wrong value.
#
# Two in-place pooled writes, both length-preserving: "Rate" -> "Warn" (4 bytes)
# and "(Single):String" -> "(String):String" (15). The bind then resolves
# QuotaEx.Warn(string) while the delegate stays a Tuner, whose Invoke passes its
# argument in the floating-point register. Each pooled string occurs exactly once
# in the baked image (the sigShape entry is shared with the Tuner::Invoke import,
# which binds by name and never reads it), and the uniqueness is asserted before
# the writes so a fixture that grows a second user fails here loudly.
invoke_cli --emit-patch "$dgsig_app" --base-abi "$OUT/base-abi.json" -o "$OUT"
# Positive control first: the signature test must not reject the legitimate one.
hotupdate_capture dgsig_out _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateDgSigPatch.bpi"
gate_output status "$_hotupdate_status" 0
gate_output witness "$dgsig_out" 'rate#3' --count any --policy crlf \
    || { echo "FAIL: the uncorrupted delegate-signature fixture did not print its rate:" >&2
         cat "$dgsig_out" >&2; exit 1; }
hotupdate_capture dgsig_before _hotupdate_status stdout run_bounded "./$OUT/HotUpdateBase" "$OUT/HotUpdateDgSigPatch.bpi" before-type-getter-signature
gate_output status "$_hotupdate_status" 0
gate_output compare "$(hotupdate_before "$dgsig_out" '== intrinsic Type getter signature ==')" "$dgsig_before"
cp "$OUT/HotUpdateDgSigPatch.bpi" "$OUT/confused-dgsig.bpi"
dgsig_nameoff=$(LC_ALL=C grep -abo -- 'Rate' "$OUT/confused-dgsig.bpi" | cut -d: -f1)
dgsig_shapeoff=$(LC_ALL=C grep -abo -- '(Single):String' "$OUT/confused-dgsig.bpi" | cut -d: -f1)
[ "$(printf '%s\n' "$dgsig_nameoff" | wc -l | tr -d ' ')" = "1" ] && [ -n "$dgsig_nameoff" ] \
    && [ "$(printf '%s\n' "$dgsig_shapeoff" | wc -l | tr -d ' ')" = "1" ] && [ -n "$dgsig_shapeoff" ] \
    || { echo "FAIL: HotUpdateDgSigPatch no longer names Rate/(Single):String exactly once — the corruption cannot be located by content" >&2; exit 1; }
printf 'Warn' | dd of="$OUT/confused-dgsig.bpi" bs=1 seek="$dgsig_nameoff" conv=notrunc 2>/dev/null
printf '(String):String' | dd of="$OUT/confused-dgsig.bpi" bs=1 seek="$dgsig_shapeoff" conv=notrunc 2>/dev/null
set +e
hotupdate_capture dgsig_err dgsig_rc stderr --expect-abort \
    "Unhandled exception. System.NotSupportedException: interp: the delegate target's signature is not the delegate's Invoke signature" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/confused-dgsig.bpi"
set -e
# Measured with dg_aot_signature_ok forced true, this exact image exits 134
# (three runs of three): Warn concatenates the string its pointer parameter names
# and the parameter is register residue, so the GC is asked for
# "18014398509260944 KiB" and aborts out of memory. Exit 0 would be worse still —
# a wrong answer built out of whatever those bytes were.
if [ "$dgsig_rc" -eq 0 ]; then
    echo "FAIL: an AOT delegate target of the wrong signature was accepted" >&2
    exit 1
fi
if ! grep -q "is not the delegate's Invoke signature" "$dgsig_err"; then
    echo "FAIL: the signature-confused delegate target did not raise the signature refusal:" >&2
    cat "$dgsig_err" >&2
    exit 1
fi
echo "OK (signature-confused AOT delegate target refused)"

echo "-- intrinsic GetType capture validates the declared return in both codecs --"
hotupdate_capture getter_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --type-getter-signature
gate_output status "$_hotupdate_status" 0
gate_output witness "$getter_oracle" --count any --policy crlf 'clone getter nonthrowing=True' \
    'clone getter throwing=ArgumentException' 'type getter signature oracle end' || exit 1
getter_expected="$(hotupdate_before "$getter_oracle" 'clone getter nonthrowing=True')"
getter_failed=0
for getter_codec in register stack; do
    getter_dir="$OUT/type-getter-$getter_codec"
    getter_flags=(--emit-patch "$dgsig_app" --base-abi "$OUT/trigger/base-abi.json" -o "$getter_dir")
    [ "$getter_codec" = stack ] && getter_flags+=(--patch-stackcode)
    invoke_cli "${getter_flags[@]}"
    if [ "$getter_codec" = stack ]; then
        assert_bpi_flags "$getter_dir/HotUpdateDgSigPatch.bpi" 00000000
    else
        assert_bpi_flags "$getter_dir/HotUpdateDgSigPatch.bpi" 01000000
    fi
    hotupdate_capture getter_control _hotupdate_status stdout run_bounded "./$OUT/trigger/HotUpdateBase" "$getter_dir/HotUpdateDgSigPatch.bpi"
    gate_output status "$_hotupdate_status" 0
    hotupdate_capture getter_before _hotupdate_status stdout run_bounded "./$OUT/trigger/HotUpdateBase" "$getter_dir/HotUpdateDgSigPatch.bpi" before-type-getter-signature
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$getter_before" "$dgsig_before"
    gate_output prefix "$getter_control" "$getter_before" --before '== intrinsic Type getter signature ==' --policy crlf
    gate_output select "$getter_control" "$getter_dir/signature.stdout" --from '== intrinsic Type getter signature ==' --policy crlf \
        --compare-exact "$getter_expected"

    cp "$getter_dir/HotUpdateDgSigPatch.bpi" "$getter_dir/confused-return.bpi"
    # The resolver may return an interpreter command with arguments.
    gate_python - "$getter_dir/confused-return.bpi" <<'PY'
from pathlib import Path
import sys

p = Path(sys.argv[1])
data = p.read_bytes()
old, new = b'HotUpdateBase.TypeGetter', b'HotUpdateBase.CloneThunk'
if len(old) != len(new) or data.count(old) != 1:
    raise SystemExit('GetType delegate name is not a unique length-preserving target')
offset = data.index(old)
if offset < 2 or int.from_bytes(data[offset - 2:offset], 'little') != len(old):
    raise SystemExit('GetType delegate name is not a pooled string entry')
p.write_bytes(data[:offset] + new + data[offset + len(old):])
PY
    hotupdate_capture getter_stdout getter_rc stdout --expect-abort \
        "Unhandled exception. System.NotSupportedException: interp: the delegate target's signature is not the delegate's Invoke signature" "== intrinsic Type getter signature ==" \
        run_bounded "./$OUT/trigger/HotUpdateBase" "$getter_dir/confused-return.bpi"
    getter_stderr="${getter_stdout%.stdout}.stderr"
    if [ "$getter_rc" -eq 0 ] \
        || ! grep -Fq "is not the delegate's Invoke signature" "$getter_stderr" \
        || ! gate_output witness "$getter_stdout" '== intrinsic Type getter signature ==' --count any --policy crlf \
        || ! gate_output witness "$getter_stdout" 'type getter captured' --count 0 --policy crlf; then
        echo "FAIL: $getter_codec GetType capture accepted an incompatible declared return or missed its capture refusal" >&2
        getter_failed=1
    fi
done
[ "$getter_failed" -eq 0 ] || exit 1
echo "OK (intrinsic GetType declared-return captures refused in both codecs)"

echo "-- deployment: a *.bpi directory loads version-ordered, newest wins --"
invoke_cli --emit-patch "$dir1_app" --base-abi "$OUT/base-abi.json" --patch-version 1 -o "$OUT"
invoke_cli --emit-patch "$dir2_app" --base-abi "$OUT/base-abi.json" --patch-version 2 -o "$OUT"
rm -rf "$OUT/patches"
mkdir -p "$OUT/patches"
# Deliberately misordered by filename: name order alone would apply version 2
# (a-newer) before version 1 (z-older), so asserting "install v1" before
# "install v2" proves the ascending-patchVersion sort. The non-.bpi file is
# ignored by enumeration; the stale BPI and the unknown-flags BPI are
# header-skipped with a stderr diagnostic — loaded:2 proves none blocked or
# counted.
cp "$OUT/HotUpdateDirPatch2.bpi" "$OUT/patches/a-newer.bpi"
cp "$OUT/HotUpdateDirPatch1.bpi" "$OUT/patches/z-older.bpi"
echo "not a patch" > "$OUT/patches/notes.txt"
cp "$OUT/stale.bpi" "$OUT/patches/stale.bpi"
cp "$OUT/flagged.bpi" "$OUT/patches/flagged.bpi"
# True: the last-installed probe (v2) is an instance of the registration
# Type.GetType now resolves; False: the first install keeps v1's type-info.
hotupdate_fixture expected --text "install v1
install v2
loaded:2
probe v2 describing
counter:22
True
False"
dir_err_file=$(gate_tmpfile)
set +e
hotupdate_capture dir_out dir_rc stdout run_bounded "./$OUT/HotUpdateBase" --load-dir "$OUT/patches"
cp "${dir_out%.stdout}.stderr" "$dir_err_file"
set -e
gate_output compare "$dir_out" "$expected" --policy crlf
assert_exit_code "$dir_rc" 0
if ! grep -q "unsupported BPI header flags" "$dir_err_file"; then
    echo "FAIL: directory load stderr missing the unknown-flags skip diagnostic:" >&2
    cat "$dir_err_file" >&2
    rm -f "$dir_err_file"
    exit 1
fi
rm -f "$dir_err_file"
echo "OK (directory deployment)"

echo "-- deployment: an entry-less BPI loads via Load, is rejected by Run --"
cp "$OUT/HotUpdateDirPatch1.bpi" "$OUT/noentry.bpi"
# Blank the header's entryMethodIdx (offset 40) to the 0xFFFFFFFF "none"
# sentinel: a registration-only image, as a converter for entry-less patch
# assemblies would produce.
printf '\xff\xff\xff\xff' | dd of="$OUT/noentry.bpi" bs=1 seek=40 count=4 conv=notrunc 2>/dev/null
set +e
hotupdate_capture noentry_out noentry_rc stdout run_bounded "./$OUT/HotUpdateBase" --load "$OUT/noentry.bpi"
set -e
gate_assert_text "$noentry_out" "registered"
assert_exit_code "$noentry_rc" 0
hotupdate_capture noentry_run_output noentry_run_rc stdout --expect-abort \
    "Unhandled exception. System.NotSupportedException: hotupdate: the BPI has no entry method" "base: start" \
    run_bounded "./$OUT/HotUpdateBase" "$OUT/noentry.bpi"
if [ "$noentry_run_rc" -eq 0 ]; then
    echo "FAIL: Run accepted a BPI with no entry method" >&2
    exit 1
fi
if ! grep -Fq 'hotupdate: the BPI has no entry method' "${noentry_run_output%.stdout}.stderr"; then
    echo "FAIL: Run did not report the missing entry method:" >&2
    cat "${noentry_run_output%.stdout}.stderr" >&2
    exit 1
fi
echo "OK (entry-less BPI)"

echo "-- a hot-update base over a real-CoreLib closure --"
# Every base above is intrinsic-BCL only; this one is transpiled against the
# real pinned CoreLib. The selected interface rows have invoker thunks naming
# struct types the emit set never declared (Span<char>/ReadOnlySpan<char> at
# ISpanFormattable.TryFormat, pulled in by System.Enum's real bodies;
# DictionaryEntry at IDictionaryEnumerator.get_Entry, pulled in by a
# Dictionary<string,bool> the base never enumerates to entry values). Such a row
# would otherwise emit a thunk over an undeclared t_ struct and fail the
# compile_console below with "unknown type name"; each carries a trapping
# invmiss_ stub instead, so the FIRST assert is simply that this base
# compiles and links at all. The greps pin the mechanism — the two staged rows
# really were blocked and really got the stub — so a future change that
# silently un-blocks or un-traps them is caught even while the compile stays
# green.
cl_base="samples/dotnet/HotUpdateCoreLibBase/bin/$CONFIG/$TFM/HotUpdateCoreLibBase.dll"
cl_emit="${cl_base%/*}/HotUpdateReflectionEmit.dll"
cl_patch="samples/dotnet/HotUpdateCoreLibPatch/bin/$CONFIG/$TFM/HotUpdateCoreLibPatch.dll"
cl_bad="samples/dotnet/HotUpdateCoreLibBadPatch/bin/$CONFIG/$TFM/HotUpdateCoreLibBadPatch.dll"
invoke_cli "$cl_base" -r "$corelib" --auto-ref --hotupdate-base "${corelib_imports[@]}" -o "$OUT/corelib"
grep -q 'System.ISpanFormattable.TryFormat: no reflection invoker in this image (the signature names t_System_Span_Char' \
        "$OUT/corelib"/generated_m*.cpp \
    || { echo "FAIL: the blocked ISpanFormattable.TryFormat row carries no invmiss_ trap" >&2; exit 1; }
grep -q 'System.Collections.IDictionaryEnumerator.get_Entry: no reflection invoker in this image (the signature names t_System_Collections_DictionaryEntry' \
        "$OUT/corelib"/generated_m*.cpp \
    || { echo "FAIL: the blocked IDictionaryEnumerator.get_Entry row carries no invmiss_ trap" >&2; exit 1; }
invoke_cli --emit-patch "$cl_patch" --base-abi "$OUT/corelib/base-abi.json" -o "$OUT/corelib"
invoke_cli --emit-patch "$cl_bad" --base-abi "$OUT/corelib/base-abi.json" -o "$OUT/corelib"
compile_console "$OUT/corelib" HotUpdateCoreLibBase

# The well-behaved patch binds (static imports + an interface-typed callvirt on
# the very CoreLib interface whose OTHER row is trapped) and runs to its fixed
# transcript. The interpreted lines' oracle is
# `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 dotnet HotUpdateCoreLibPatch.dll` run
# against the base's post-Main dictionary state (alpha/beta present) — the env
# var for the same reason the classic transcript's oracle carries it, see the
# header. This transcript happens to print no double today, which is exactly why
# the instruction belongs here: the first one somebody adds would otherwise be
# baked in whatever separator their machine uses.
cl_expected="base: start
-1
True
2
alpha=True
beta=False
patch: start
3
True
False
3
patch: done
base: done"
hotupdate_fixture cl_expected --text "$cl_expected"
cl_expected_before_object_virtuals="$cl_expected"
hotupdate_fixture cl_expected --file "$cl_expected_before_object_virtuals" --text "== object virtuals over a patch receiver ==
HotUpdateCoreLibBase.Plaque.ToString plaque
System.Object.ToString plaque
HotUpdateCoreLibBase.Plaque.ToString
System.Object.ToString HotUpdateCoreLibPatch.FrostSlate
System.Object.ToString HotUpdateCoreLibPatch.FrostSlate
System.Object.ToString
== object virtuals over a patch receiver end =="
cl_expected_before_aggregate="$cl_expected"
hotupdate_capture aggregate_collection_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --aggregate-collection
gate_output status "$_hotupdate_status" 0
gate_output witness "$aggregate_collection_oracle" --count any --policy crlf \
    '== interpreted aggregate collections ==' \
    'collection direct=count=2/cached=True/first=True/order=True/message=direct (first) (second)/31/direct' \
    'collection rewritten=count=2/cached=True/first=True/order=True/message=direct (first) (second)/43/after' \
    'collection below AOT=count=2/cached=True/first=True/order=True/message=below AOT (first) (second)/37/derived/patch' \
    'collection empty=count=0/cached=True/first=True/order=True/message=empty/31/direct' \
    'interpreted aggregate collections end' '== interpreted aggregate Message dispatch ==' \
    'patch Message base=base (inner)' 'patch Message base reads=0/reads' 'patch Message virtual=patch own' \
    'patch Message virtual reads=1/reads' 'patch Message base again=base (inner)' \
    'patch Message final reads=1/reads' 'interpreted aggregate Message dispatch end' \
    '== interpreted ordinary exception Message dispatch ==' 'ordinary Message base=ordinary base' \
    'ordinary Message base reads=0/reads' 'ordinary Message virtual=ordinary own' \
    'ordinary Message virtual reads=1/reads' 'ordinary Message base again=ordinary base' \
    'ordinary Message final reads=1/reads' 'interpreted ordinary exception Message dispatch end' \
    'object.GetType=True/True/System.Object.GetType/True' \
    'culture handler=True/True/ApplyCulture/removed=True/applied=True/returned=True' \
    '== console writer ==' 'captured compiled|interpreted||1|2|0.5|True|compiled|' 'console writer end' || exit 1
hotupdate_capture aggregate_collection_prefix_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --aggregate-collection before-aggregate-message
gate_output status "$_hotupdate_status" 0
gate_output compare "$(hotupdate_before "$aggregate_collection_oracle" '== interpreted aggregate Message dispatch ==')" "$aggregate_collection_prefix_oracle"
hotupdate_capture ordinary_message_prefix_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --aggregate-collection before-ordinary-exception-message
gate_output status "$_hotupdate_status" 0
gate_output compare "$(hotupdate_before "$aggregate_collection_oracle" '== interpreted ordinary exception Message dispatch ==')" "$ordinary_message_prefix_oracle"
hotupdate_capture console_writer_prefix_oracle _hotupdate_status stdout run_bounded dotnet "$concat_oracle_app" --aggregate-collection before-console-writer
gate_output status "$_hotupdate_status" 0
gate_output compare "$(hotupdate_before "$aggregate_collection_oracle" '== console writer ==')" "$console_writer_prefix_oracle"
hotupdate_fixture cl_expected --file "$cl_expected_before_aggregate" --file "$aggregate_collection_oracle"
set +e
hotupdate_capture cl_out cl_rc stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase" "$OUT/corelib/HotUpdateCoreLibPatch.bpi"
set -e
gate_output compare "$cl_out" "$cl_expected" --policy crlf
assert_exit_code "$cl_rc" 0
cl_normalized="$cl_out"
gate_output compare "$(hotupdate_before "$cl_normalized" '== interpreted aggregate collections ==')" "$cl_expected_before_aggregate" --policy crlf
hotupdate_capture cl_before _hotupdate_status stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase$EXE_EXT" \
    "$OUT/corelib/HotUpdateCoreLibPatch.bpi" before-aggregate-collection
gate_output status "$_hotupdate_status" 0
gate_output compare "$cl_before" "$cl_expected_before_aggregate" --policy crlf
gate_output witness "$cl_normalized" 'interpreted aggregate collections end' --count any --policy crlf \
    || { echo 'FAIL: interpreted aggregate collection block did not complete' >&2; exit 1; }
gate_output compare "$(hotupdate_before "$cl_normalized" '== object virtuals over a patch receiver ==')" "$cl_expected_before_object_virtuals" --policy crlf
gate_output witness "$cl_normalized" '== object virtuals over a patch receiver end ==' --count any --policy crlf \
    || { echo "FAIL: object virtuals over CoreLib-base patch receivers did not complete" >&2; exit 1; }
invoke_cli --emit-patch "$cl_patch" --base-abi "$OUT/corelib/base-abi.json" \
    --patch-stackcode -o "$OUT/corelib/stack"
set +e
hotupdate_capture cl_stack_out cl_stack_rc stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase$EXE_EXT" "$OUT/corelib/stack/HotUpdateCoreLibPatch.bpi"
set -e
cl_stack_normalized="$cl_stack_out"
gate_output compare "$cl_stack_normalized" "$cl_expected" --policy crlf
assert_exit_code "$cl_stack_rc" 0
gate_output compare "$(hotupdate_before "$cl_stack_normalized" '== interpreted aggregate collections ==')" "$cl_expected_before_aggregate" --policy crlf
hotupdate_capture cl_before_message _hotupdate_status stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase$EXE_EXT" \
    "$OUT/corelib/HotUpdateCoreLibPatch.bpi" before-aggregate-message
gate_output status "$_hotupdate_status" 0
hotupdate_fixture cl_before_message_expected --file "$cl_expected_before_aggregate" --file "$aggregate_collection_prefix_oracle"
gate_output compare "$cl_before_message" "$cl_before_message_expected" --policy crlf
hotupdate_capture cl_before_ordinary_message _hotupdate_status stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase$EXE_EXT" \
    "$OUT/corelib/HotUpdateCoreLibPatch.bpi" before-ordinary-exception-message
gate_output status "$_hotupdate_status" 0
hotupdate_fixture cl_before_ordinary_message_expected --file "$cl_expected_before_aggregate" --file "$ordinary_message_prefix_oracle"
gate_output compare "$cl_before_ordinary_message" "$cl_before_ordinary_message_expected" --policy crlf
for aggregate_message_output in "$cl_normalized" "$cl_stack_normalized"; do
    hotupdate_fixture aggregate_prefix_expected --file "$cl_expected_before_aggregate" --file "$aggregate_collection_prefix_oracle"
    gate_output compare "$(hotupdate_before "$aggregate_message_output" '== interpreted aggregate Message dispatch ==')" "$aggregate_prefix_expected" --policy crlf
    gate_output witness "$aggregate_message_output" 'interpreted aggregate Message dispatch end' --count any --policy crlf \
        || { echo 'FAIL: interpreted aggregate Message block did not complete' >&2; exit 1; }
    hotupdate_fixture aggregate_prefix_expected --file "$cl_expected_before_aggregate" --file "$ordinary_message_prefix_oracle"
    gate_output compare "$(hotupdate_before "$aggregate_message_output" '== interpreted ordinary exception Message dispatch ==')" "$aggregate_prefix_expected" --policy crlf
    gate_output witness "$aggregate_message_output" 'interpreted ordinary exception Message dispatch end' --count any --policy crlf \
        || { echo 'FAIL: interpreted ordinary Message block did not complete' >&2; exit 1; }
    hotupdate_fixture aggregate_prefix_expected --file "$cl_expected_before_aggregate" --file "$console_writer_prefix_oracle"
    gate_output compare "$(hotupdate_before "$aggregate_message_output" '== console writer ==')" "$aggregate_prefix_expected" --policy crlf
    gate_output witness "$aggregate_message_output" 'console writer end' --count any --policy crlf \
        || { echo 'FAIL: interpreted console writer block did not complete' >&2; exit 1; }
done
gate_output witness "$cl_stack_normalized" 'interpreted aggregate collections end' --count any --policy crlf \
    || { echo 'FAIL: stack-format aggregate collection block did not complete' >&2; exit 1; }

# Only the opt-in build may link the converter. Reuse the two managed
# inputs and the file-patch transcript, including the aggregate probes.
echo "-- in-memory PE, retained generic definitions and cold-path refusals --"
il_bytes=$(gate_python -c 'import base64, pathlib, sys; print(base64.b64encode(pathlib.Path(sys.argv[1]).read_bytes()).decode())' "$cl_patch")
hotupdate_capture il_off il_rc stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase$EXE_EXT" --il-main "$il_bytes"
gate_output status "$il_rc" 0
gate_output witness "$il_off" 'base caught: HotUpdate.RunIL requires --runtime-il' --count 1 --policy crlf
if grep -q 'dn2cpp_install_runtime_il' "$OUT/corelib"/generated*.cpp; then
    echo 'FAIL: runtime converter in a file-only base' >&2
    exit 1
fi
il_out="$OUT/runtime-il"
invoke_cli "$cl_base" -r "$corelib" -r "$cl_emit" --auto-ref --runtime-il "${corelib_imports[@]}" \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.RuntimeBox`1' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.ExternalBox`1' \
    --hotupdate-refs samples/dotnet/HotUpdateCoreLibBase/hotupdate-refs.txt \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.RuntimeILProbe::Vector' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.RuntimeILProbe::Pass' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.RuntimeILProbe::Relay' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.Ready::Relay' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.Faulted::Relay' \
    --retain-il 'HotUpdateCoreLibBase::HotUpdateCoreLibBase.RuntimeILProbe::Echo' -o "$il_out"
if grep -Eq 'HotUpdateCoreLibBase.RuntimeBox\[(String|Int32|Int64)\]' "$il_out/base-abi.json"; then
    echo 'FAIL: a runtime-only closed type was emitted ahead of time' >&2
    exit 1
fi
# The converter is a dependency, not a patch API. Its own table is unused.
if grep -Ewq '(md_record_)?methtab_Dn2Cpp_PatchConverter' "$il_out"/generated_m*.cpp; then
    echo 'FAIL: the converter retained its private method table' >&2
    exit 1
fi
compile_console "$il_out" RuntimeIL
il_base="./$il_out/RuntimeIL$EXE_EXT"
hotupdate_capture il_main il_rc stdout run_bounded "$il_base" --il-main "$il_bytes"
gate_output status "$il_rc" 0
gate_output compare "$il_main" "$cl_expected" --policy crlf
hotupdate_capture il_expected il_rc stdout run_bounded dotnet "$concat_oracle_app" --runtime-il
gate_output status "$il_rc" 0
DN2CPP_RUNTIME_IL_TRACE=1 hotupdate_capture il_native il_rc stdout run_bounded "$il_base" --runtime-il "$il_bytes"
gate_output status "$il_rc" 0
gate_output compare "$il_native" "$il_expected" --policy crlf
# Echo<String> can share the reference body with Object and RuntimeBase.
# Relay<String> has no donor. Pass<String> needs the interpreted box
# signature. The PE reuses the reflective closures.
il_trace="${il_native%.stdout}.stderr"
[ "$(grep -c '^RunIL: .* us, slots ' "$il_trace")" = 9 ] || { cat "$il_trace" >&2; exit 1; }
for arg in String Int32 Int64 Double; do
    grep -Fq "RuntimeBox\`1:: <System.$arg>" "$il_trace" || exit 1
done
grep -Fq 'RuntimeILProbe::Echo <System.String> shared AOT' "$il_trace" || exit 1
grep -Fq 'RuntimeILProbe::Vector <HotUpdateCoreLibBase.Plaque> shared AOT' "$il_trace" || exit 1
grep -Fq 'RuntimeILProbe::Pass <System.String>' "$il_trace" || exit 1
grep -Fq 'RuntimeILProbe::Relay <System.String>' "$il_trace" || exit 1
grep -Fq 'ExternalBox`1:: <System.Exception>' "$il_trace" || exit 1
hotupdate_capture il_race il_rc stdout run_bounded "$il_base" --il-race
gate_output status "$il_rc" 0
gate_output witness "$il_race" True --count 1 --policy crlf
hotupdate_capture il_errors il_rc stdout run_bounded "$il_base" --il-errors "$il_bytes"
gate_output status "$il_rc" 0
hotupdate_fixture il_refusals --text 'base ABI mismatch
missing entry
unsupported generic argument ABI
no compiled code
slots exhausted
slots exhausted
True
HotUpdateCoreLibBadPatch::HotUpdateCoreLibBase.RuntimeBase
HotUpdateCoreLibBadPatch::HotUpdateCoreLibBase.RuntimeBase
HotUpdateCoreLibBadPatch::HotUpdateCoreLibBase.RuntimeBase'
gate_output compare "$il_errors" "$il_refusals" --policy crlf
hotupdate_capture emit_expected il_rc stdout run_bounded dotnet "$concat_oracle_app" --reflection-emit
gate_output status "$il_rc" 0
gate_output witness "$emit_expected" '== DynamicMethod ==' '== TypeBuilder ==' '== dispatch ==' \
    '== DispatchProxy ==' '== values ==' 'enum Large HotUpdateReflectionEmit.Crate`1+Size[System.String]' \
    'reflection emit end' 'runtime-owned xxx outer inner 8' '== console writer ==' 'captured generated|compiled|' 'console writer end' --count 1 --policy crlf
hotupdate_capture emit_native il_rc stdout run_bounded "$il_base" --reflection-emit
gate_output status "$il_rc" 0
gate_output compare "$emit_native" "$emit_expected" --policy crlf
hotupdate_capture emit_refused il_rc stdout run_bounded "$il_base" --reflection-emit-refusals
gate_output status "$il_rc" 0
hotupdate_fixture emit_refusals --text 'generic type: NotSupportedException: Emitted type Emitted.Generic: a generic type is not supported yet
enum: NotSupportedException: ModuleBuilder.DefineEnum is not supported by the runtime converter
interface: NotSupportedException: emit-patch: patch type Emitted.IThing must be a plain class (declaring an interface in a patch is not supported — implement a base-image interface instead)
shared code: NotSupportedException: Shared generic code cannot call an emitted type through an interface it implements with several type arguments
attributes: PlatformNotSupportedException: Reflection: the custom attributes of an interpreted member are not recorded in the image'
gate_output compare "$emit_refused" "$emit_refusals" --policy crlf

# Invoking the trapped row: HotUpdateCoreLibBadPatch callvirts get_Entry. The
# refusal is LOUD and CATCHABLE — the loader's one-shot bind pass rejects the
# image with a NotSupportedException the base's own catch prints, because the
# interpreter's marshal surface (scalars + references) is strictly narrower
# than the invoker ABI and the import's signature names a layoutless value type. It
# must never be a silent bind, an abort, or a base that failed to compile in the
# first place. If the marshal surface ever widens,
# the call proceeds onto the invmiss_ stub and this transcript changes to that
# stub's message — same exception type, then naming the method and the layout;
# re-freeze deliberately when that happens.
cl_bad_expected="base: start
-1
True
2
alpha=True
beta=False
base caught: BPI bind: value types in import signatures need a later slice
base: done"
set +e
hotupdate_capture cl_bad_out cl_bad_rc stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase" "$OUT/corelib/HotUpdateCoreLibBadPatch.bpi"
set -e
gate_assert_text "$cl_bad_out" "$cl_bad_expected"
assert_exit_code "$cl_bad_rc" 0

# A missing type identity must also fail at bind, independently of the known
# value-type refusal. Relabel only the standalone type import pool entry; the
# method's signature shape and every offset remain unchanged.
cl_missing_patch="$OUT/corelib/HotUpdateCoreLibMissingTypePatch.bpi"
gate_python - "$OUT/corelib/HotUpdateCoreLibBadPatch.bpi" "$cl_missing_patch" <<'PY'
import pathlib
import struct
import sys

source, target = map(pathlib.Path, sys.argv[1:])
data = source.read_bytes()
name = b"System.Collections.DictionaryEntry"
missing = b"System.Collections.XictionaryEntry"
entry = struct.pack("<H", len(name)) + name
replacement = struct.pack("<H", len(missing)) + missing
if len(entry) != len(replacement) or data.count(entry) != 1:
    raise SystemExit("FAIL: missing-type mutation did not identify one standalone type import")
shape = b"():" + name
if data.count(shape) != 1:
    raise SystemExit("FAIL: trapped method signature shape changed")
mutated = data.replace(entry, replacement)
if mutated.count(shape) != 1:
    raise SystemExit("FAIL: missing-type mutation changed the method signature shape")
target.write_bytes(mutated)
PY
set +e
hotupdate_capture cl_missing_out cl_missing_rc stdout run_bounded "./$OUT/corelib/HotUpdateCoreLibBase" "$cl_missing_patch"
set -e
gate_assert_text "$cl_missing_out" \
    "${cl_bad_expected/value types in import signatures need a later slice/unresolved type import in a signature}"
assert_exit_code "$cl_missing_rc" 0
echo "OK (real-CoreLib base: blocked rows trapped; known value and missing type imports refused catchably)"

echo "-- constructor-free ordinary generic import identity --"
noctor_out="$OUT/noctor"
DN2CPP_STRICT_COMPLETION=1 invoke_cli "$noctor_base_app" -r "$corelib" --hotupdate-base \
    --no-metadata-compression \
    --hotupdate-refs samples/dotnet/HotUpdatePatch/noctor-import-refs.txt -o "$noctor_out/normal"
invoke_cli --emit-patch "$noctor_patch_app" --base-abi "$noctor_out/normal/base-abi.json" -o "$noctor_out"
noctor_bpi="$noctor_out/NoCtorImportPatch.bpi"
gate_python - "$noctor_bpi" runtime/core/dn2cpp_interp.h <<'PY'
import pathlib
import re
import struct
import sys
header = pathlib.Path(sys.argv[2]).read_text(encoding="utf-8")
version = int(re.search(r"^#define DN2CPP_BPI_VERSION ([0-9]+)u$", header, re.M).group(1))
image = pathlib.Path(sys.argv[1]).read_bytes()
if struct.unpack_from("<I", image, 8)[0] != version:
    raise SystemExit("FAIL: ordinary import BPI header does not name the current format")
PY
hotupdate_capture noctor_oracle _hotupdate_status stdout run_bounded dotnet "$noctor_oracle_app"
gate_output status "$_hotupdate_status" 0
gate_assert_text "$noctor_oracle" "== noctor generic import identity ==
System.Int32
System.String
7
echo
73
91
== noctor generic import identity end =="
hotupdate_fixture noctor_expected --text "noctor: start" --file "$noctor_oracle" --text "noctor: done"
compile_console "$noctor_out/normal" NoCtorImportBase
hotupdate_capture noctor_result _hotupdate_status stdout run_bounded "./$noctor_out/normal/NoCtorImportBase$EXE_EXT" "$noctor_bpi"
gate_output status "$_hotupdate_status" 0
gate_output compare "$noctor_result" "$noctor_expected" --policy crlf
# Each variant changes native method rows in the same emitted base and loads
# the original patch against its original ABI.
for noctor_axis in duplicate missing missing-shape; do
    mkdir -p "$noctor_out/$noctor_axis"
    rm -f "$noctor_out/$noctor_axis"/generated*
    cp "$noctor_out/normal"/generated* "$noctor_out/normal/base-abi.json" "$noctor_out/$noctor_axis/"
    gate_python gates/fixtures/hotupdate-import-identity/mutate-native-rows.py \
        "$noctor_out/$noctor_axis" "$noctor_axis"
    compile_console "$noctor_out/$noctor_axis" NoCtorImportBase
    hotupdate_capture noctor_result _hotupdate_status stdout run_bounded "./$noctor_out/$noctor_axis/NoCtorImportBase$EXE_EXT" "$noctor_bpi"
    gate_output status "$_hotupdate_status" 0
    case "$noctor_axis" in
        missing|missing-shape)
            missing_member=GenericImportSurface::TypeName
            [ "$noctor_axis" != missing-shape ] || missing_member=LegacyImportSurface::Name
            gate_assert_text "$noctor_result" "noctor: start
noctor rejected:BPI bind: unresolved method import HotUpdateNoCtor.$missing_member, check link.xml or --hotupdate-refs" ;;
        duplicate) gate_assert_text "$noctor_result" "noctor: start
noctor rejected:BPI bind: ambiguous method import (same-arity overloads share a sigShape)" ;;
    esac
done

echo "-- BPI format rejection at hard-load and directory-header mouths --"
mkdir -p "$noctor_out/wrong-current-formats"
for wrong_format in 4 2147483647; do
    wrong_bpi="$noctor_out/wrong-current-formats/format-$wrong_format.bpi"
    gate_python gates/fixtures/hotupdate-import-identity/set-bpi-version.py \
        "$noctor_bpi" "$wrong_bpi" "$wrong_format"
    hotupdate_capture noctor_result _hotupdate_status stdout run_bounded "./$noctor_out/normal/NoCtorImportBase$EXE_EXT" "$wrong_bpi"
    gate_output status "$_hotupdate_status" 0
    gate_assert_text "$noctor_result" "noctor: start
noctor rejected:BPI: unsupported format version"
done
hotupdate_capture noctor_result _hotupdate_status stdout run_bounded "./$noctor_out/normal/NoCtorImportBase$EXE_EXT" --load-dir \
    "$noctor_out/wrong-current-formats"
gate_output status "$_hotupdate_status" 0
cp "${noctor_result%.stdout}.stderr" "$noctor_out/wrong-formats.err"
gate_assert_text "$noctor_result" 'noctor directory:0'
[ "$(grep -c 'unsupported BPI format version' "$noctor_out/wrong-formats.err")" = 2 ] \
    || { echo "FAIL: directory header prevalidation did not reject all wrong formats" >&2; exit 1; }
echo "OK (ordinary generic import identity, ambiguity and format fences)"

echo "-- base manifest schema and nested keys --"
for manifest_case in nested-name version missing-map missing-verdict; do
    manifest_dir="$noctor_out/manifest-$manifest_case"
    mkdir -p "$manifest_dir"
    gate_python - "$noctor_out/normal/base-abi.json" "$manifest_dir/base-abi.json" "$manifest_case" <<'PYTEST'
import json
from pathlib import Path
import sys

source, target, mode = sys.argv[1:]
document = json.loads(Path(source).read_bytes())
if mode == "nested-name":
    # A valid type name is not a top-level property.
    document["vtables"]["interfaces"] = ["ToString():String"]
elif mode == "version":
    document["contractVersion"] = 1
elif mode == "missing-map":
    del document["defaultRefs"]
elif mode == "missing-verdict":
    del document["defaultRefs"]["DnZlib"]
Path(target).write_text(json.dumps(document), encoding="utf-8")
PYTEST
    if invoke_cli --emit-patch "$noctor_patch_app" --base-abi "$manifest_dir/base-abi.json" \
            -o "$manifest_dir" > "$manifest_dir/bake.log" 2>&1; then
        if [ "$manifest_case" = nested-name ]; then
            cmp "$noctor_bpi" "$manifest_dir/NoCtorImportPatch.bpi"
            continue
        fi
        echo "FAIL: patch converter accepted invalid manifest ($manifest_case)" >&2
        exit 1
    fi
    case "$manifest_case" in
        nested-name) cat "$manifest_dir/bake.log" >&2; exit 1 ;;
        version) manifest_error='base-abi.json contract version; rebuild the base image' ;;
        missing-map) manifest_error='base-abi.json is missing "defaultRefs"; rebuild the base image' ;;
        missing-verdict) manifest_error="base-abi.json has no default reference verdict for 'DnZlib'" ;;
    esac
    grep -Fq "$manifest_error" "$manifest_dir/bake.log" \
        || { cat "$manifest_dir/bake.log" >&2; exit 1; }
    [ ! -f "$manifest_dir/NoCtorImportPatch.bpi" ] \
        || { echo "FAIL: invalid manifest created a BPI ($manifest_case)" >&2; exit 1; }
done

echo "-- non-virtual calls of virtual imports match .NET on the same rewritten IL --"
# GvmCallPatch's NonVirtual bodies call through `call` (gates/fixtures/
# hotupdate-nonvirtual-call rewrites them after build), so the managed run of
# that assembly is the oracle. Only the rewrite makes .NET raise bad IL.
# The patch's own CultureInfo imports do not bind, so globalization pins the oracle.
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 hotupdate_capture gvmcall_oracle _hotupdate_status stdout run_bounded dotnet "$gvmcall_app"
gate_output status "$_hotupdate_status" 0
gate_output witness "$gvmcall_oracle" 'describe: System.BadImageFormatException' --count any --policy crlf \
    || { echo "FAIL: GvmCallPatch was not rewritten to non-virtual calls" >&2; exit 1; }
gate_output witness "$gvmcall_oracle" '== non-virtual calls of virtual imports end ==' --count any --policy crlf \
    || { echo "FAIL: the managed non-virtual call oracle did not complete" >&2; exit 1; }
gate_output witness "$gvmcall_oracle" --count any --policy crlf '== abstract class method imports ==' \
    'aot abstract count' '4294967399' 'patch abstract count' '4294967499' 'aot text=aot:value' \
    'patch text=patch:value' 'aot identity' 'patch identity' 'aot body' 'patch body' \
    'aot abstract direct: System.BadImageFormatException/8007000B' \
    'patch abstract direct: System.BadImageFormatException/8007000B' \
    'abstract null: System.NullReferenceException/80004003' \
    'abstract direct null: System.BadImageFormatException/8007000B' 'abstract class method imports end' || exit 1
gvmcall_prefix_oracle=$(hotupdate_before "$gvmcall_oracle" '== abstract class method imports ==')
# The complete transcript before the instance-body blocks must remain a prefix.
gvmcall_previous="== non-virtual calls of virtual imports ==
bin:5
bin:5
bin
glass bin:8
glass bin
tag: System.BadImageFormatException
mark: System.BadImageFormatException
describe: System.BadImageFormatException
== non-virtual calls of virtual imports end ==
== abstract class method imports ==
aot abstract count
4294967399
aot text=aot:value
aot identity
True
aot body
45
15
aot abstract direct: System.BadImageFormatException/8007000B
patch abstract count
4294967499
patch text=patch:value
patch identity
True
patch body
85
15
patch abstract direct: System.BadImageFormatException/8007000B
abstract null: System.NullReferenceException/80004003
abstract direct null: System.BadImageFormatException/8007000B
abstract class method imports end"
gvmcall_before_predicates="$gvmcall_previous
== null receivers of instance body calls ==
class call
15
interface call=bin
generic interface call=bin:5
class callvirt: System.NullReferenceException/80004003
interface callvirt: System.NullReferenceException/80004003
generic interface callvirt: System.NullReferenceException/80004003
field read
field read body entered
23
field read body entered
field read call: System.NullReferenceException/80004003
field read callvirt: System.NullReferenceException/80004003
null receivers of instance body calls end
== null receivers of shared generic bodies ==
generic shape=holder
int identity=System.Int32
string identity: System.NullReferenceException/80004003
object identity: System.NullReferenceException/80004003
generic forward body entered
forward identity: System.NullReferenceException/80004003
generic lookup body entered
entered identity: System.NullReferenceException/80004003
string array length
generic array body entered
1
object array length
generic array body entered
1
generic array body entered
string array: System.NullReferenceException/80004003
generic array body entered
object array: System.NullReferenceException/80004003
array callvirt: System.NullReferenceException/80004003
int null array length
generic array body entered
1
int null array lengths
generic array body entered
generic array body entered
2
mixed array lengths
mixed value array body entered
mixed reference array body entered
2
mixed value array body entered
mixed reference array body entered
mixed arrays: System.NullReferenceException/80004003
null receivers of shared generic bodies end
== overridden default interface bodies ==
plain call=cold default
generic call=cold default:9
plain callvirt=cold override
generic callvirt=cold override:9
plain null call=cold default
generic null call=cold default:9
overridden default interface bodies end
== context passed to static generic bodies ==
static string forward length
generic static forward body entered
static generic array body entered
1
generic static forward body entered
static string forward: System.NullReferenceException/80004003
static int null forward length
generic static forward body entered
static generic array body entered
1
static forward callvirt: System.NullReferenceException/80004003
context passed to static generic bodies end"
gvmcall_before_windows="$gvmcall_before_predicates
== folded generic type predicates ==
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
string positive=False/False/False/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
string null=False/False/False/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
object null=False/False/False/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
int null=True/True/False/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
cell null=True/False/False/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
enum null=True/False/True/False
value predicate body entered
primitive predicate body entered
enum predicate body entered
byref-like predicate body entered
null-bound predicates=False/False/False/False
try predicate body entered
try predicate finally entered
try false=False
try predicate body entered
try predicate branch entered
try predicate finally entered
try true=False
method predicate body entered
method string=False
method predicate body entered
method int=True
predicate callvirt: System.NullReferenceException/80004003
class predicate body entered
class predicate: System.NullReferenceException/80004003
byref predicate body entered
byref predicate: System.NullReferenceException/80004003
pointer predicate body entered
pointer predicate: System.NullReferenceException/80004003
folded generic type predicates end"
assert_gvmcall_body_witnesses() {
    local output="$1" line kind
    gate_assert_text "$(hotupdate_before "$output" '== null receivers of instance body calls ==')" "$gvmcall_previous"
    gate_assert_text "$(hotupdate_before "$output" '== folded generic type predicates ==')" "$gvmcall_before_predicates"
    gate_assert_text "$(hotupdate_before "$output" '== generic predicate operand windows ==')" "$gvmcall_before_windows"
    gate_output witness "$output" --policy crlf '== generic predicate operand windows ==' \
        'owner positive=False/False/False/False' 'owner null=False/False/False/False' \
        'null-bound owner=False/False/False/False' 'nop positive=False/False/False/False' \
        'nop null=False/False/False/False' 'null-bound nop=False' 'array positive=False' 'cell positive=True' \
        'nop callvirt: System.NullReferenceException/80004003' 'owner class body entered' \
        'owner class predicate: System.NullReferenceException/80004003' 'nop class body entered' \
        'nop class predicate: System.NullReferenceException/80004003' 'generic predicate operand windows end' || return 1
    gate_output witness "$output" --count 3 --policy crlf 'owner value body entered' \
        'owner primitive body entered' 'owner enum body entered' 'owner byref-like body entered' \
        'nop value body entered' || return 1
    gate_output witness "$output" --count 2 --policy crlf 'nop primitive body entered' 'nop enum body entered' \
        'nop byref-like body entered' || return 1
    gate_output witness "$output" --count 5 --policy crlf 'array predicate body entered' \
        'constructed cell body entered' || return 1
    for kind in 0 1 2 3; do
        for line in "array predicate $kind: System.NullReferenceException/80004003" \
            "cell predicate $kind: System.NullReferenceException/80004003"; do
            gate_output witness "$output" "$line" --count 1 --policy crlf \
                || { echo "FAIL: constructed type predicate must fault after entry: $line" >&2; return 1; }
        done
    done
    gate_output witness "$output" --policy crlf '== folded generic type predicates ==' \
        'string positive=False/False/False/False' 'string null=False/False/False/False' \
        'object null=False/False/False/False' 'int null=True/True/False/False' \
        'cell null=True/False/False/False' 'enum null=True/False/True/False' \
        'null-bound predicates=False/False/False/False' 'try false=False' 'try true=False' \
        'try predicate branch entered' 'method string=False' 'method int=True' \
        'predicate callvirt: System.NullReferenceException/80004003' 'class predicate body entered' \
        'class predicate: System.NullReferenceException/80004003' 'byref predicate body entered' \
        'byref predicate: System.NullReferenceException/80004003' 'pointer predicate body entered' \
        'pointer predicate: System.NullReferenceException/80004003' 'folded generic type predicates end' || return 1
    gate_output witness "$output" --count 7 --policy crlf 'value predicate body entered' \
        'primitive predicate body entered' 'enum predicate body entered' 'byref-like predicate body entered' || return 1
    gate_output witness "$output" --count 2 --policy crlf 'try predicate body entered' \
        'try predicate finally entered' 'method predicate body entered' || return 1
    gate_output witness "$output" --policy crlf '== null receivers of instance body calls ==' 'class call' \
        'interface call=bin' 'generic interface call=bin:5' \
        'class callvirt: System.NullReferenceException/80004003' \
        'interface callvirt: System.NullReferenceException/80004003' \
        'generic interface callvirt: System.NullReferenceException/80004003' \
        'field read call: System.NullReferenceException/80004003' \
        'field read callvirt: System.NullReferenceException/80004003' \
        'null receivers of instance body calls end' '== null receivers of shared generic bodies ==' \
        'generic shape=holder' 'int identity=System.Int32' \
        'string identity: System.NullReferenceException/80004003' \
        'object identity: System.NullReferenceException/80004003' 'generic forward body entered' \
        'forward identity: System.NullReferenceException/80004003' 'generic lookup body entered' \
        'entered identity: System.NullReferenceException/80004003' 'string array length' 'object array length' \
        'string array: System.NullReferenceException/80004003' \
        'object array: System.NullReferenceException/80004003' \
        'array callvirt: System.NullReferenceException/80004003' 'int null array length' \
        'int null array lengths' 'mixed array lengths' 'mixed arrays: System.NullReferenceException/80004003' \
        'null receivers of shared generic bodies end' '== overridden default interface bodies ==' \
        'plain call=cold default' 'generic call=cold default:9' 'plain callvirt=cold override' \
        'generic callvirt=cold override:9' 'plain null call=cold default' 'generic null call=cold default:9' \
        'overridden default interface bodies end' '== context passed to static generic bodies ==' \
        'static string forward length' 'static string forward: System.NullReferenceException/80004003' \
        'static int null forward length' 'static forward callvirt: System.NullReferenceException/80004003' \
        'context passed to static generic bodies end' || return 1
    gate_output witness "$output" 'field read body entered' --count 2 --policy crlf \
        || { echo 'FAIL: field read must enter through each call, and never through null callvirt' >&2; return 1; }
    gate_output witness "$output" 'generic array body entered' --count 7 --policy crlf \
        || { echo 'FAIL: shared array calls must enter before their lookup, never through null callvirt' >&2; return 1; }
    for line in 'mixed value array body entered' 'mixed reference array body entered'; do
        gate_output witness "$output" "$line" --count 2 --policy crlf \
            || { echo 'FAIL: mixed value/reference lookups must preserve body-entry order' >&2; return 1; }
    done
    gate_output witness "$output" 'generic static forward body entered' --count 3 --policy crlf \
        || { echo 'FAIL: static forwarding must enter each call, never null callvirt' >&2; return 1; }
    gate_output witness "$output" 'static generic array body entered' --count 2 --policy crlf \
        || { echo 'FAIL: null reference context must fault before the static generic callee' >&2; return 1; }
}
assert_gvmcall_body_witnesses "$gvmcall_oracle"
for gvmcall_base in "$OUT" "$OUT/trigger"; do
    invoke_cli --emit-patch "$gvmcall_app" --base-abi "$gvmcall_base/base-abi.json" -o "$gvmcall_base/gvm-call"
    invoke_cli --emit-patch "$gvmcall_app" --base-abi "$gvmcall_base/base-abi.json" --patch-stackcode \
        -o "$gvmcall_base/gvm-call/stack"
    for gvmcall_bpi in "$gvmcall_base/gvm-call/GvmCallPatch.bpi" "$gvmcall_base/gvm-call/stack/GvmCallPatch.bpi"; do
        set +e
        hotupdate_capture gvmcall_out gvmcall_rc stdout run_bounded "./$gvmcall_base/HotUpdateBase" --run "$gvmcall_bpi"
        set -e
        gate_output compare "$gvmcall_out" "$gvmcall_oracle"
        assert_exit_code "$gvmcall_rc" 0
        gvmcall_prefix=$(hotupdate_before "$gvmcall_out" '== abstract class method imports ==')
        gate_output compare "$gvmcall_prefix" "$gvmcall_prefix_oracle" --policy crlf
        assert_gvmcall_body_witnesses "$gvmcall_out"
    done
done
echo "OK (non-virtual instance bodies, null/dictionary faults and defaults, both formats and BCL load sets)"

# The same default row belongs to a reference assembly in this image; its type
# is retained by the implementation's interface list, without a direct body edge.
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 hotupdate_capture gvmcall_reference_oracle _hotupdate_status stdout run_bounded dotnet "$gvmcall_reference_patch"
gate_output status "$_hotupdate_status" 0
hotupdate_capture gvmcall_reference_prefix _hotupdate_status stdout run_bounded dotnet "$gvmcall_reference_base" --prefix
gate_output status "$_hotupdate_status" 0
gate_assert_text "$gvmcall_reference_oracle" "== referenced default interface body ==
library call=cold default
library null call=cold default
library callvirt=cold override
referenced default interface body end"
for gvmcall_reference_sharing in shared monomorphic; do
    gvmcall_reference_flags=()
    [ "$gvmcall_reference_sharing" = monomorphic ] && gvmcall_reference_flags+=(--no-shared-generics)
    gvmcall_reference_out="$OUT/gvm-reference/$gvmcall_reference_sharing"
    invoke_cli "$gvmcall_reference_base" -r "$corelib" -r "$base_app" --hotupdate-base --link-xml samples/dotnet/HotUpdatePatch/reference.xml \
        ${gvmcall_reference_flags[@]+"${gvmcall_reference_flags[@]}"} -o "$gvmcall_reference_out"
    compile_console "$gvmcall_reference_out" GvmCallReferenceBase
    for gvmcall_reference_codec in register stack; do
        gvmcall_reference_codec_flags=()
        [ "$gvmcall_reference_codec" = stack ] && gvmcall_reference_codec_flags+=(--patch-stackcode)
        invoke_cli --emit-patch "$gvmcall_reference_patch" --base-abi "$gvmcall_reference_out/base-abi.json" \
            ${gvmcall_reference_codec_flags[@]+"${gvmcall_reference_codec_flags[@]}"} \
            -o "$gvmcall_reference_out/$gvmcall_reference_codec"
        hotupdate_capture gvmcall_reference_native _hotupdate_status stdout run_bounded "./$gvmcall_reference_out/GvmCallReferenceBase$EXE_EXT" \
            "$gvmcall_reference_out/$gvmcall_reference_codec/GvmCallReferencePatch.bpi"
        gate_output status "$_hotupdate_status" 0
        hotupdate_fixture gvmcall_reference_expected --file "$gvmcall_reference_prefix" --file "$gvmcall_reference_oracle"
        gate_output compare "$gvmcall_reference_native" "$gvmcall_reference_expected"
        gate_output compare "$(hotupdate_before "$gvmcall_reference_native" '== referenced default interface body ==')" "$gvmcall_reference_prefix"
    done
    # Retention must terminate when Reach declines the named default. The base
    # prefix does not call it, and stays runnable with the same retained interface.
    gvmcall_reference_cut_out="$OUT/gvm-reference/cut-$gvmcall_reference_sharing"
    run_bounded dotnet exec "$DN2CPP_CLI_DLL" "$gvmcall_reference_base" -r "$corelib" -r "$base_app" \
        --hotupdate-base --link-xml samples/dotnet/HotUpdatePatch/reference.xml --cut HotUpdateBase.IOverriddenBin::Cold \
        ${gvmcall_reference_flags[@]+"${gvmcall_reference_flags[@]}"} -o "$gvmcall_reference_cut_out"
    compile_console "$gvmcall_reference_cut_out" GvmCallReferenceBase
    hotupdate_capture gvmcall_reference_cut_prefix _hotupdate_status stdout run_bounded "./$gvmcall_reference_cut_out/GvmCallReferenceBase$EXE_EXT" --prefix
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$gvmcall_reference_cut_prefix" "$gvmcall_reference_prefix"
done
echo "OK (referenced default bodies, cut retention and both codecs with and without shared generics)"

# isinst links the reference interface during discovery; the by-value local
# retains its field's full layout only after body compilation.
hotupdate_capture gvmcall_late_layout_prefix _hotupdate_status stdout run_bounded dotnet "$gvmcall_late_layout_app" --prefix
gate_output status "$_hotupdate_status" 0
hotupdate_capture gvmcall_late_layout_oracle _hotupdate_status stdout run_bounded dotnet "$gvmcall_late_layout_app"
gate_output status "$_hotupdate_status" 0
gate_assert_text "$gvmcall_late_layout_prefix" 'late layout base'
hotupdate_fixture gvmcall_late_layout_old --file "$gvmcall_late_layout_prefix" --text "== late retained default layout ==
False
ok
late retained default layout end"
gate_output compare "$(hotupdate_before "$gvmcall_late_layout_oracle" '== late NoAlloc closure ==')" "$gvmcall_late_layout_old" --policy crlf
hotupdate_fixture gvmcall_late_layout_expected --file "$gvmcall_late_layout_old" --text "== late NoAlloc closure ==
warm helper=1
late NoAlloc closure end"
gate_output compare "$gvmcall_late_layout_oracle" "$gvmcall_late_layout_expected" --policy crlf
for gvmcall_late_layout_mode in normal shared monomorphic; do
    gvmcall_late_layout_flags=()
    [ "$gvmcall_late_layout_mode" = normal ] || gvmcall_late_layout_flags+=(--hotupdate-base
        --link-xml samples/dotnet/HotUpdatePatch/layout.xml)
    [ "$gvmcall_late_layout_mode" = monomorphic ] && gvmcall_late_layout_flags+=(--no-shared-generics)
    gvmcall_late_layout_out="$OUT/gvm-late-layout/$gvmcall_late_layout_mode"
    run_bounded dotnet exec "$DN2CPP_CLI_DLL" "$gvmcall_late_layout_app" -r "$corelib" -r "$gvmcall_late_layout_library" \
        ${gvmcall_late_layout_flags[@]+"${gvmcall_late_layout_flags[@]}"} -o "$gvmcall_late_layout_out"
    compile_console "$gvmcall_late_layout_out" GvmCallLateLayout
    hotupdate_capture gvmcall_late_layout_native _hotupdate_status stdout run_bounded "./$gvmcall_late_layout_out/GvmCallLateLayout$EXE_EXT"
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$gvmcall_late_layout_native" "$gvmcall_late_layout_oracle"
    gate_output compare "$(hotupdate_before "$gvmcall_late_layout_native" '== late retained default layout ==')" "$gvmcall_late_layout_prefix"
    gate_output compare "$(hotupdate_before "$gvmcall_late_layout_native" '== late NoAlloc closure ==')" "$gvmcall_late_layout_old" --policy crlf
    hotupdate_capture gvmcall_late_layout_native_prefix _hotupdate_status stdout run_bounded "./$gvmcall_late_layout_out/GvmCallLateLayout$EXE_EXT" --prefix
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$gvmcall_late_layout_native_prefix" "$gvmcall_late_layout_prefix"
    # A Type argument of an attribute row gets a type-info only on a carried class: the
    # application class's row names LateLayoutCarriedTag, while the row of a library
    # class only a field type names leaves LateLayoutUnusedTag out of the base. ILDiet
    # drops the unrooted application class from the normal image.
    if [ "$gvmcall_late_layout_mode" != normal ]; then
        grep -qw ti_HotGvmCall_Library_LateLayoutCarriedTag \
            "$gvmcall_late_layout_out"/generated*.cpp "$gvmcall_late_layout_out/generated.h" \
            || { echo "FAIL: a carried class's attribute Type argument has no type-info ($gvmcall_late_layout_mode)" >&2; exit 1; }
        grep -qw ti_HotGvmCall_Library_LateLayoutUnusedCarrier \
            "$gvmcall_late_layout_out"/generated*.cpp "$gvmcall_late_layout_out/generated.h" \
            || { echo "FAIL: the field-named library carrier has no type-info ($gvmcall_late_layout_mode)" >&2; exit 1; }
        if grep -qw ti_HotGvmCall_Library_LateLayoutUnusedTag \
                "$gvmcall_late_layout_out"/generated*.cpp "$gvmcall_late_layout_out/generated.h"; then
            echo "FAIL: an uncarried library class's attribute Type argument minted a type-info ($gvmcall_late_layout_mode)" >&2
            exit 1
        fi
    fi
done
echo "OK (late retained generic default layouts and Object method groups, normal and both hotupdate sharing modes)"
echo "OK (attribute Type arguments mint type-infos only on carried classes, both hotupdate sharing modes)"

# Only the explicit method root below should admit the allocating default.
# The monomorphic base retains the interface table without requesting its body.
hotupdate_capture gvmcall_late_noalloc_oracle _hotupdate_status stdout run_bounded dotnet "$gvmcall_late_noalloc_app"
gate_output status "$_hotupdate_status" 0
gate_output compare "$gvmcall_late_noalloc_oracle" "$gvmcall_late_layout_oracle"
for gvmcall_late_noalloc_mode in normal monomorphic; do
    gvmcall_late_noalloc_flags=()
    [ "$gvmcall_late_noalloc_mode" = normal ] || gvmcall_late_noalloc_flags+=(--hotupdate-base --no-shared-generics
        --reflection-root HotGvmCall.Library.ILateLayoutBin)
    gvmcall_late_noalloc_out="$OUT/gvm-late-noalloc/$gvmcall_late_noalloc_mode"
    run_bounded dotnet exec "$DN2CPP_CLI_DLL" "$gvmcall_late_noalloc_app" -r "$corelib" -r "$gvmcall_late_noalloc_library" \
        ${gvmcall_late_noalloc_flags[@]+"${gvmcall_late_noalloc_flags[@]}"} -o "$gvmcall_late_noalloc_out"
    compile_console "$gvmcall_late_noalloc_out" GvmCallLateNoAlloc
    hotupdate_capture gvmcall_late_noalloc_native _hotupdate_status stdout run_bounded "./$gvmcall_late_noalloc_out/GvmCallLateNoAlloc$EXE_EXT"
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$gvmcall_late_noalloc_native" "$gvmcall_late_noalloc_oracle"
done
gvmcall_late_noalloc_rejected="$OUT/gvm-late-noalloc/shared"
set +e
run_bounded dotnet exec "$DN2CPP_CLI_DLL" "$gvmcall_late_noalloc_app" -r "$corelib" -r "$gvmcall_late_noalloc_library" \
    --hotupdate-base --link-xml samples/dotnet/HotUpdatePatch/layout.xml -o "$gvmcall_late_noalloc_rejected" > "$OUT/gvm-late-noalloc/shared.err" 2>&1
gvmcall_late_noalloc_rc=$?
set -e
assert_exit_code "$gvmcall_late_noalloc_rc" 2
grep -Fq '[HotPath(NoAlloc)] closure of HotGvmCall.Library.ILateLayoutBin_String::NoAllocConstant allocates:' \
    "$OUT/gvm-late-noalloc/shared.err" \
    || { echo 'FAIL: late NoAlloc root did not reject its allocating helper' >&2; exit 1; }
grep -Fq 'call chain: HotGvmCall.Library.ILateLayoutBin_String.NoAllocConstant -> HotGvmCall.Library.LateNoAllocHelper.Count -> HotGvmCall.Library.LateNoAllocHelper.Allocate' \
    "$OUT/gvm-late-noalloc/shared.err" \
    || { echo 'FAIL: late NoAlloc root lost earlier helper facts or transitive edges' >&2; exit 1; }
echo "OK (late NoAlloc constant and earlier transitive helper allocation facts)"

echo "-- unavailable aggregate constructors refuse without changing ordinary exception seeding --"
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 hotupdate_capture aggregate_ctor_clr _hotupdate_status stdout run_bounded dotnet "$aggregate_ctor_miss_app"
gate_output status "$_hotupdate_status" 0
DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 hotupdate_capture ordinary_ctor_clr _hotupdate_status stdout run_bounded dotnet "$ordinary_ctor_miss_app"
gate_output status "$_hotupdate_status" 0
gate_assert_text "$aggregate_ctor_clr" "aggregate ctor=seed (inner)
unavailable ctor fixture end"
gate_assert_text "$ordinary_ctor_clr" "ordinary ctor=changed:seed/91/field
unavailable ctor fixture end"
# Keep the primary image callable. Only this dedicated image loses the two bodies;
# constructor identities, signatures and its ABI contract remain unchanged.
aggregate_ctor_base="$OUT/aggregate-ctor/base"
invoke_cli "$base_app" -r "$corelib" --hotupdate-base \
    --reflection-metadata HotUpdateBase.UnavailableAggregateProbe=native \
    --reflection-metadata HotUpdateBase.UnavailableOrdinaryProbe=native \
    --link-xml "$patch_roots" --hotupdate-refs samples/dotnet/HotUpdatePatch/hotupdate-refs.txt -o "$aggregate_ctor_base"
aggregate_ctor_fixture=$(gate_python gates/fixtures/hotupdate-import-identity/clear-aggregate-ctor-bodies.py \
    "$aggregate_ctor_base")
assert_output "$(strip_cr_win "$aggregate_ctor_fixture")" \
    'native aggregate/ordinary constructor bodies unavailable:2'
compile_console "$aggregate_ctor_base" HotUpdateBase
for aggregate_ctor_format in register stack; do
    aggregate_ctor_flags=()
    if [ "$aggregate_ctor_format" = stack ]; then
        aggregate_ctor_flags+=(--patch-stackcode)
    fi
    aggregate_ctor_dir="$OUT/aggregate-ctor/$aggregate_ctor_format"
    invoke_cli --emit-patch "$ordinary_ctor_miss_app" --base-abi "$aggregate_ctor_base/base-abi.json" \
        ${aggregate_ctor_flags[@]+"${aggregate_ctor_flags[@]}"} -o "$aggregate_ctor_dir"
    invoke_cli --emit-patch "$aggregate_ctor_miss_app" --base-abi "$aggregate_ctor_base/base-abi.json" \
        ${aggregate_ctor_flags[@]+"${aggregate_ctor_flags[@]}"} -o "$aggregate_ctor_dir"
    # A missing ordinary ctor retains the documented positional seed-only behavior.
    hotupdate_capture ordinary_ctor_native _hotupdate_status stdout run_bounded "./$aggregate_ctor_base/HotUpdateBase$EXE_EXT" --run \
        "$aggregate_ctor_dir/OrdinaryCtorMissPatch.bpi"
    gate_output status "$_hotupdate_status" 0
    gate_assert_text "$ordinary_ctor_native" "ordinary ctor=seed/0/field
unavailable ctor fixture end"
    hotupdate_capture aggregate_ctor_native _hotupdate_status stdout run_bounded "./$aggregate_ctor_base/HotUpdateBase$EXE_EXT" --load-refused \
        "$aggregate_ctor_dir/AggregateCtorMissPatch.bpi"
    gate_output status "$_hotupdate_status" 0
    gate_assert_text "$aggregate_ctor_native" "refused:BPI bind: derived AggregateException constructor body was not compiled into the base image
published nothing"
done
echo "OK (unavailable aggregate ctor refused, ordinary seeding preserved in both formats)"

# A MethodImpl moves the explicit stub's slot to Weigh before either the managed
# oracle or the AOT build reads the base assembly. A replaced patch interface slot
# has no inherited filler, even while its class vtable still runs Weigh.
echo "-- inherited renamed fillers on patch receivers --"
hotupdate_capture renamed_slot_oracle _hotupdate_status stdout run_bounded dotnet "$renamed_slot_app"
gate_output status "$_hotupdate_status" 0
hotupdate_capture renamed_slot_prefix_oracle _hotupdate_status stdout run_bounded dotnet "$base_app" --renamed-slot-prefix
gate_output status "$_hotupdate_status" 0
renamed_slot_lines=(
    'aot methods=Weigh/Weigh/Measure/Weigh' 'aot values=31/31/31/31' 'aot equal=True/True/True/False'
    '== inherited renamed slots on patch receivers =='
    'patch methods=Weigh/Weigh/Measure/Weigh' 'patch values=31/31/31/31' 'patch equal=True/True/True/False'
    'patch child methods=Weigh/Weigh/Measure/Weigh' 'patch child values=31/31/31/31'
    'patch child equal=True/True/True/False' 'replacement values=47/31/47/31'
    'replacement equal=False/False/False/False' 'inherited renamed slots on patch receivers end'
)
for line in "${renamed_slot_lines[@]}"; do
    gate_output witness "$renamed_slot_oracle" "$line" --count 1 --policy crlf \
        || { echo "FAIL: CLR renamed-slot witness must run once: $line" >&2; exit 1; }
done
gate_output compare "$(hotupdate_before "$renamed_slot_oracle" '== inherited renamed slots on patch receivers ==')" "$renamed_slot_prefix_oracle"
gate_assert_text "$(hotupdate_before "$renamed_slot_oracle" '== patch interface method identities ==')" \
    "$(printf '%s\n' "${renamed_slot_lines[@]}")"
patch_method_lines=(
    '== patch interface method identities =='
    'replacement identity methods=Measure/Weigh/Measure/Weigh'
    'replacement rows=True/False/True/True' 'replacement invoke=47/47/True/True'
    'replacement parameter=HotUpdateBase.IPatchScore.Score/Replaced/amount/Int32/False/0/True'
    'replacement score=52/52/True' 'replacement wrong receiver refused'
    'replacement child rows=True/False/True/True' 'replacement child invoke=47/47/True/True'
    'replacement child score=52/52/True' 'replacement child wrong receiver refused'
    'explicit replacement rows=True/False/True/True' 'explicit replacement invoke=61/61/True/True'
    'explicit replacement parameter=Score/ExplicitReplacement/argument/Int32/False/0/True'
    'explicit replacement score=66/66/True' 'explicit replacement wrong receiver refused'
    'replacement virtual base=Weigh/RenamedMeasure'
    'replacement virtual rows=False/True/True/True' 'replacement virtual invoke=73/73'
    'replacement child virtual base=Weigh/RenamedMeasure'
    'replacement child virtual rows=False/True/True/True' 'replacement child virtual invoke=79/79'
    'patch virtual override rows=False/True/VirtualReplacement' 'patch virtual override invoke=79/79'
    'split virtual equal=False/False' 'split virtual invoke=83/83/89'
    'split reflective equal=False/False'
    'aot cross-route=True/True/True/False'
    'aot cross-route lists=True/True/2/True/8/8'
    'patch interface method identities end'
)
for line in "${patch_method_lines[@]}"; do
    gate_output witness "$renamed_slot_oracle" "$line" --count 1 --policy crlf \
        || { echo "FAIL: CLR patch method witness must run once: $line" >&2; exit 1; }
done
for renamed_slot_base in "$OUT" "$OUT/trigger"; do
    for renamed_slot_codec in register stack; do
        renamed_slot_dir="$renamed_slot_base/renamed-slots/$renamed_slot_codec"
        renamed_slot_flags=()
        [ "$renamed_slot_codec" = stack ] && renamed_slot_flags+=(--patch-stackcode)
        invoke_cli --emit-patch "$renamed_slot_app" --base-abi "$renamed_slot_base/base-abi.json" \
            ${renamed_slot_flags[@]+"${renamed_slot_flags[@]}"} -o "$renamed_slot_dir"
        hotupdate_capture renamed_slot_native _hotupdate_status stdout run_bounded "./$renamed_slot_base/HotUpdateBase$EXE_EXT" --run \
            "$renamed_slot_dir/RenamedSlotPatch.bpi"
        gate_output status "$_hotupdate_status" 0
        gate_output compare "$renamed_slot_native" "$renamed_slot_oracle"
        hotupdate_capture renamed_slot_before _hotupdate_status stdout run_bounded "./$renamed_slot_base/HotUpdateBase$EXE_EXT" --run \
            "$renamed_slot_dir/RenamedSlotPatch.bpi" before-renamed-slots
        gate_output status "$_hotupdate_status" 0
        gate_output compare "$renamed_slot_before" "$renamed_slot_prefix_oracle"
        gate_output compare "$(hotupdate_before "$renamed_slot_native" '== inherited renamed slots on patch receivers ==')" "$renamed_slot_prefix_oracle"
        gate_assert_text "$(hotupdate_before "$renamed_slot_native" '== patch interface method identities ==')" \
            "$(printf '%s\n' "${renamed_slot_lines[@]}")"
        for line in "${renamed_slot_lines[@]}" "${patch_method_lines[@]}"; do
            gate_output witness "$renamed_slot_native" "$line" --count 1 --policy crlf \
                || { echo "FAIL: renamed-slot witness must run once ($renamed_slot_codec): $line" >&2; exit 1; }
        done
    done
done
echo "OK (inherited and replaced interface identities, Invoke and delegate roundtrips, both formats and BCL load sets)"
# Attribute reads arm global attribute reachability. Keep their refusal witness in
# a separate base so the unreached-default-shim ABI comparison stays unchanged.
metadata_base="$OUT/patch-method-metadata"
invoke_cli "samples/dotnet/HotUpdateBase/bin/metadata/$CONFIG/$TFM/HotUpdateBase.dll" -r "$corelib" \
    --hotupdate-base --link-xml "$patch_roots" --hotupdate-refs samples/dotnet/HotUpdatePatch/hotupdate-refs.txt -o "$metadata_base"
compile_console "$metadata_base" HotUpdateBase
if grep -q 'RunUnavailablePatchMetadata' "$OUT"/generated*.cpp; then
    echo "FAIL: patch metadata refusal query leaked into the ordinary base" >&2
    exit 1
fi
for metadata_codec in register stack; do
    metadata_flags=()
    [ "$metadata_codec" = stack ] && metadata_flags+=(--patch-stackcode)
    invoke_cli --emit-patch "$renamed_slot_app" --base-abi "$metadata_base/base-abi.json" \
        ${metadata_flags[@]+"${metadata_flags[@]}"} -o "$metadata_base/$metadata_codec"
    hotupdate_capture metadata_refusals _hotupdate_status stdout run_bounded "./$metadata_base/HotUpdateBase$EXE_EXT" --run \
        "$metadata_base/$metadata_codec/RenamedSlotPatch.bpi" patch-metadata-refusals
    gate_output status "$_hotupdate_status" 0
    gate_assert_text "$(hotupdate_before "$metadata_refusals" '== patch interface method identities ==')" \
        "$(printf '%s\n' "${renamed_slot_lines[@]}")"
    for refusal in method-attributes parameter-attributes parameter-modifiers return-modifiers; do
        gate_output witness "$metadata_refusals" "patch ${refusal//-/ } refused" --count 3 --policy crlf \
            || { echo "FAIL: patch metadata did not refuse unknown $refusal ($metadata_codec)" >&2; exit 1; }
    done
    gate_output witness "$metadata_refusals" 'patch unrecorded override accepted' --count 1 --policy crlf \
        || { echo "FAIL: unrecorded patch override metadata was not accepted ($metadata_codec)" >&2; exit 1; }
    gate_output witness "$metadata_refusals" 'patch interface method identities end' --count 1 --policy crlf \
        || { echo "FAIL: patch metadata refusal block did not complete ($metadata_codec)" >&2; exit 1; }
done
echo "OK (unrecorded patch method metadata refused in both formats)"
for mutation in extent parameter-extent unknown-section parameter-count return-type ownership; do
    malformed="$OUT/renamed-slots/register/metadata-$mutation.bpi"
    gate_python gates/fixtures/hotupdate-import-identity/mutate-method-metadata.py \
        "$OUT/renamed-slots/register/RenamedSlotPatch.bpi" "$malformed" "$mutation"
    case "$mutation" in
        extent) malformed_diagnostic='BPI: method metadata section extent mismatch' ;;
        parameter-extent) malformed_diagnostic='BPI: parameter metadata section extent mismatch' ;;
        unknown-section) malformed_diagnostic='BPI: unknown section kind' ;;
        parameter-count) malformed_diagnostic='BPI: invalid method metadata identity or signature' ;;
        return-type) malformed_diagnostic='BPI: interface implementation metadata signature mismatch' ;;
        ownership) malformed_diagnostic='BPI: interface implementation method ownership mismatch' ;;
    esac
    set +e
    hotupdate_capture malformed_output malformed_rc stderr --expect-abort \
        "Unhandled exception. System.NotSupportedException: $malformed_diagnostic" --empty-stdout \
        run_bounded "./$OUT/HotUpdateBase$EXE_EXT" --run "$malformed"
    set -e
    [ "$malformed_rc" != 0 ] \
        || { echo "FAIL: malformed patch method metadata was accepted: $mutation" >&2; exit 1; }
    grep -Fq "$malformed_diagnostic" "$malformed_output" \
        || { echo "FAIL: wrong patch metadata refusal ($mutation): $malformed_output" >&2; exit 1; }
    if grep -Fq '== patch interface method identities ==' "$malformed_output" "${malformed_output%.stderr}.stdout"; then
        echo "FAIL: malformed patch metadata ran its entry point: $mutation" >&2
        exit 1
    fi
done
echo "OK (malformed patch method metadata refused before execution)"

# Rewrite copies only: the ordinary base keeps its same-name Object overrides.
echo "-- renamed Object declarations in measurement and the hot-update base --"
renamed_object_root="$OUT/renamed-object"
for renamed_object_case in object finalize loaded; do
    renamed_object_input="$renamed_object_root/$renamed_object_case/input"
    mkdir -p "$renamed_object_input"
    cp "$base_app" "${base_app%.dll}.deps.json" \
        "${base_app%.dll}.runtimeconfig.json" "$(dirname "$base_app")/Dn2Cpp.Runtime.dll" \
        "$renamed_object_input/"
    renamed_object_copy="$renamed_object_input/HotUpdateBase.dll"
    if [ "$renamed_object_case" = loaded ]; then
        run_bounded dotnet "$renamed_slot_fixture" "$renamed_object_copy" --object
        run_bounded dotnet "$renamed_slot_fixture" "$renamed_object_copy" --finalize
    else
        run_bounded dotnet "$renamed_slot_fixture" "$renamed_object_copy" "--$renamed_object_case"
        set +e
        invoke_cli "$renamed_object_copy" --measure \
            -o "$renamed_object_root/$renamed_object_case/refused" \
            > "$renamed_object_root/$renamed_object_case/refused.log" 2>&1
        renamed_object_rc=$?
        set -e
        assert_exit_code "$renamed_object_rc" 2
        renamed_object_body=Show
        renamed_object_declaration=ToString
        if [ "$renamed_object_case" = finalize ]; then
            renamed_object_body=Release
            renamed_object_declaration=Finalize
        fi
        grep -Fq "renamed MethodImpl body '$renamed_object_body' for System.Object::$renamed_object_declaration requires a CoreLib reference" \
            "$renamed_object_root/$renamed_object_case/refused.log" \
            || { echo "FAIL: measurement did not explain the missing CoreLib declaration" >&2; exit 1; }
    fi
done
renamed_object_loaded="$renamed_object_root/loaded/native"
invoke_cli "$renamed_object_copy" -r "$corelib" --auto-ref --hotupdate-base \
    -o "$renamed_object_loaded"
compile_console "$renamed_object_loaded" HotUpdateBase
for renamed_object_case in object finalize; do
    renamed_object_arg="--renamed-$renamed_object_case-oracle"
    hotupdate_capture renamed_object_clr _hotupdate_status stdout run_bounded dotnet "$renamed_object_copy" "$renamed_object_arg"
    gate_output status "$_hotupdate_status" 0
    hotupdate_capture renamed_object_native _hotupdate_status stdout run_bounded "./$renamed_object_loaded/HotUpdateBase$EXE_EXT" "$renamed_object_arg"
    gate_output status "$_hotupdate_status" 0
    gate_output compare "$renamed_object_native" "$renamed_object_clr"
    renamed_object_lines=('renamed Object methods=ToString/Show' 'renamed Object values=measure/measure'
        'renamed Object equal=True/True')
    if [ "$renamed_object_case" = finalize ]; then
        renamed_object_lines=('renamed Finalize methods=Finalize/Release' 'renamed Finalize equal=True/True'
            'renamed Finalize first=1' 'renamed Finalize second=2')
    fi
    for line in "${renamed_object_lines[@]}"; do
        gate_output witness "$renamed_object_clr" "$line" --count 1 --policy crlf \
            && gate_output witness "$renamed_object_native" "$line" --count 1 --policy crlf \
            || { echo "FAIL: renamed Object witness must run once: $line" >&2; exit 1; }
    done
done
echo "OK (renamed Object and Finalize measurement refusals, method identity and bodies)"

# Provider imports retain the managed parameter/return/field ABI with loaded CoreLib.
hotupdate_signature_argument_roundtrip "$signature_arguments_base" "$signature_arguments_patch" \
    "$OUT/signature-arguments" "$signature_arguments_address" "$corelib"

gate_cache_commit
