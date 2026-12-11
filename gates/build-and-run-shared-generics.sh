#!/usr/bin/env bash
# Canonical shared generics gate: transpile the consolidated SharedGenerics
# sample (enum-keyed Dictionary/HashSet/List/Sorted* side by side with int
# instantiations, reference-argument (CnRef) collapsing — Dictionary<int,string>
# and Dictionary<Hue,object> in ONE canonical group, string/record keys through
# the object-path comparers, List<ref> sharing with covariance and exact array
# identity, typeof(T) leak fallbacks, the alias-row collision policy — a user
# IEqualityComparer<TEnum>, generic statics, reflection identity, width-split
# enums) with shared generics on (the default; the explicit --shared-generics
# below also exercises the compat no-op) against the tree-shaken real CoreLib
# and diff the native output exactly vs real .NET — with the shared-body
# symbol backstop armed (DN2CPP_SHARED_ASSERT). The PrimitiveNameShadowSubset
# section's real subject is the ARG-MANGLE's injectivity across its kind and
# array-closure boundaries (CppNaming.MangleFragment): shadow
# classes named "Int32"/"Int32Arr"/"MangleElemArr" vs the primitive, escaped
# and named Arr closures, and a specialization's own Arr-suffixed name — not
# shared-generics sharing per se. Its sibling MangleKindShadowSubset carries the
# same subject over the type-CONSTRUCTOR kinds: MDArray by rank and
# element, Pointer (which is why this bucket's csproj enables AllowUnsafeBlocks),
# both nesting orders of the array closure over them, and a global-namespace
# `class T {}` — the token the mangle's old catch-all printed for every one of
# them. Both live here because this bucket owns the
# instantiation-cache surface those keys feed. Additionally asserts that the
# transpile is deterministic (two runs, byte-identical output), that the
# epic's original example genuinely shares one body set (no per-instantiation
# Dictionary bodies beyond the string-fastpath-tainted ctors; both vtables
# bind the canonical CnInt32/CnRef symbols), that generic-METHOD
# instantiations share canonically too (canonical NameSuffix bodies,
# per-method rgctx tables, per-real forwarders — and the List<ref> group's
# Contains/IndexOf/Remove stay shared instead of cascading through
# Array.IndexOf<T>), that non-async Task producers read each real closed identity
# through rgctx without forfeiting their shared reference-group bodies, and
# that sharing shrinks the method-body chunks, the whole C++ source including
# the header, and the header's method declaration count at default High. The
# untrimmed comparison also keeps the original aggregate generated*.cpp check.
#
# Sharing collapses instantiations that COINCIDE; it does not bound how many are
# created, and a generic that calls itself at an ever-deeper type argument creates
# them without end. That bound, and the transpiler's other resource limits, are
# asserted by gates/build-and-run-transpiler-limits.sh.
# Static synchronized prologues must taint even when the IL never mentions T;
# instance synchronized bodies remain shared and lock the real receiver.
# A forwarding caller cold for one real instantiation stays shared: that
# instantiation's class table still forwards the class and per-method tables.
# Fixed-type static operands remain direct while type-argument-dependent statics
# in the same shared body use per-instantiation storage through rgctx.
# Without reflective delegate binding or row invocation, a shared instance body
# reads its rgctx off the receiver with no null test, and abstract class and
# signature-only interface rows carry no invoker thunk.
# A class generic virtual hidden by a subclass `new virtual` (or plain `new`)
# dispatches a base-typed call to the base body, never to the hider's override.
# Same-name generic overloads with equal arity and parameter count keep distinct slots.
# Where substitution makes generic virtual overloads alike (Convert<U>(X) at
# X = object beside Convert<U>(object)), the generic definitions choose, on every
# level, the slot an override takes and the body that implements an interface
# method, whether the class, a base or a derived interface lists the interface
# or an explicit body names it. A shared body whose receiver or TSelf implements
# the interface only at its real instantiation binds per instantiation. These
# GvmHiderSubset cases print the `== generic virtual substitution collisions ==`
# section, which must reach its end line and leave the earlier output an
# unchanged prefix.
# An interface generic virtual called through an instantiation the receiver
# implements only through variance runs the implemented instantiation's body or
# default body, constrained on a struct or a class, through a box or a bound
# delegate. A constrained non-generic slot binds the first instantiation variance
# converts, never another one.
# Abandoned shared trials leave no unreferenced placeholder-method GVM dispatchers.
# Grouped concrete owners retain live dispatchers with their shared receiver ABI.
# string.Join<T>, string.Concat<T> and StringBuilder.AppendJoin<T> in a generic
# method called over int and an int-backed enum, or over uint and a uint-backed
# enum, format each element by its real type: the enum by name.
# Reference-element joins use fully canonical interfaces and keep distinct
# IEnumerable<string> and IEnumerable<object> views of one receiver.
#
# A shared body constructing a deeper instantiation of its own class runs only
# the levels reached by the program; planning cannot grow its contexts forever.
#
# The last section (GenericMethodSubset, folded from the retired
# build-and-run-generic-method-subset.sh) is NOT about sharing: it is the
# generic-method *pipeline* — Container<T>.Map<U> (a MethodSpec over a MemberRef
# with a TypeSpec parent, instantiated in a context binding both the class and
# the method type args), generic-interface dispatch, and static-virtual generic
# interface dispatch over a value-type TSelf reached through `constrained. call`.
# It lives here because this bucket is where the method dimension of
# monomorphization is asserted, and the move strengthened it twice: the retired
# gate passed no expected string (exit 0 only), so real .NET is a new oracle for
# it, and it now transpiles under --shared-generics with DN2CPP_SHARED_ASSERT
# armed, which it never did standalone.
source "$(dirname "$0")/_common.sh"
gate_python -c 'pass' >/dev/null || gate_skip "Python is required to inspect generated GVM references"

project=SharedGenerics
out="artifacts/sharedgenerics"
# The size check uses the ordinary method-body chunks, not the metadata TUs.
export DN2CPP_SPLIT_BYTES=1048576

echo "== 1/7 Locating the real CoreLib =="
corelib=$(locate_corelib)
bcl=$(dirname "$corelib")
echo "corlib: $corelib"

echo "== 2/7 Building app assembly =="
build_proj "samples/dotnet/$project/$project.csproj"
app="samples/dotnet/$project/bin/$CONFIG/$TFM/$project.dll"

# Much of this gate is transpiler BEHAVIOR (determinism across two runs, the
# sharing-evidence greps, the on/off size comparison), so the cache key stands
# in for the transpiler itself via _gate_cli_hash (see that helper's doc). The
# out dirs are EMPTIED — cleared and recreated — BEFORE the check, so the key's
# surface term is the stable `no-generated` marker; on a miss the sections below
# rewrite them all. The keyed dir has to EXIST: an absent one is unreadable
# rather than empty, and gate_cache_check answers that with a warning and no key
# which would leave this gate uncacheable since it clears the dirs on
# every run.
rm -rf "$out" "$out-again" "$out-off" "$out-full-on" "$out-full-off"; mkdir -p "$out"
if gate_cache_check "$out" "shared-generics|default-high:body,total-source,header-decls|untrimmed:cpp-only|cli:$(_gate_cli_hash)|$corelib|trial-dispatch-prefix-argv:before-trial-dispatch|interface-rows-prefix-argv:before-interface-rows" \
        "$app" "${app%.dll}.runtimeconfig.json" "${app%.dll}.deps.json" \
        gates/fixtures/check-packed-reflection-rows.py; then
    gate_cache_hit_msg
    exit 0
fi
refs=(-r "$corelib" -r "$bcl/System.Collections.dll" --cut "VirtualHiderSubset.CutAnimal::Speak")
# The packed-row check reads this abstract owner's table without a managed lookup.
# Root precisely that owner under High's default Aggressive policy.
shape_root=(--reflection-root GvmCanonicalSubset.ChainBase)

echo "== 3/7 Transpiling twice with --shared-generics (determinism) =="
export DN2CPP_SHARED_ASSERT=1
invoke_cli "$app" "${refs[@]}" "${shape_root[@]}" --shared-generics -o "$out"
invoke_cli "$app" "${refs[@]}" "${shape_root[@]}" --shared-generics -o "$out-again"
for f in "$out"/generated*; do
    diff "$f" "$out-again/$(basename "$f")"
done
echo "deterministic: OK"

echo "== 4/7 Sharing evidence: Dictionary<int,string> == Dictionary<Hue,object> group =="
# Both instantiations must donate their bodies to the ONE canonical
# Dictionary<$CnInt32,$CnRef> world: no per-instantiation body definitions
# except the ctors (whose typeof(TKey)==typeof(string) comparer fast path is
# type-identity-tainted by design), and both vtables must bind the canonical
# symbols.
table_of() {
    awk -v type="ti_$1" '
        $1 == "const" && $2 == "Dn2CppTypeInfo" && $3 == type { sub(/,$/, "", $8); print $8 }
    ' "$out"/generated*.cpp
}
canonical_item=$(awk '
    $0 == "// System.Collections.Generic.Dictionary_$CnInt32_$CnRef::get_Item" {
        getline; sub(/\(.*/, "", $2); print $2
    }
' "$out"/generated*.cpp)
test -n "$canonical_item" || { echo "FAIL: missing shared Dictionary get_Item body" >&2; exit 1; }
for inst in Dictionary_Int32_String Dictionary_DictSharedSubset_Hue_Object; do
    bad=$(grep -h "^// System.Collections.Generic.${inst}::" \
        "$out"/generated*.cpp | grep -vE '::\.(c)?ctor$' || true)
    if [ -n "$bad" ]; then
        echo "FAIL: $inst emits per-instantiation bodies (expected shared canonical):" >&2
        echo "$bad" >&2
        exit 1
    fi
    # The instance may point at another type's identical table.
    table=$(table_of "System_Collections_Generic_${inst}")
    if [[ "$table" != vt_* ]] || ! grep -Eq " ${table}\[\].*&${canonical_item}[ ,]" "$out"/generated*.cpp; then
        echo "FAIL: vt_...${inst} does not bind the canonical CnInt32/CnRef bodies" >&2
        exit 1
    fi
done
if ! grep -q '^// System.Collections.Generic.Dictionary_\$CnInt32_\$CnRef::TryInsert$' "$out"/generated*.cpp; then
    echo "FAIL: no shared canonical Dictionary<\$CnInt32,\$CnRef> body set emitted" >&2
    exit 1
fi
echo "one shared canonical Dictionary group: OK"

# Object's four slots and Speak remain; the slot between them has no observer.
cut_table=$(table_of VirtualHiderSubset_CutAnimal)
cut_row=$(grep -hF " ${cut_table}[] = {" "$out"/generated*.cpp)
if [[ "$cut_table" != vt_* ]] || [ "$(grep -o '(const void\*)' <<< "$cut_row" | wc -l)" -ne 5 ]; then
    echo "FAIL: expected five retained class slots for CutAnimal" >&2
    exit 1
fi

echo "== 4b/7 Method-dimension sharing: canonical generic-method bodies =="
# The generic-method (NameSuffix) cascade is broken: the List<ref> group's
# Contains/IndexOf/Remove bind the one canonical body set (they fall through
# the Array.IndexOf<T> intrinsic, whose CnRef arm compares via
# dn2cpp_object_equals), user generic-method instantiations share canonical
# bodies keyed by canonicalized method arguments, and a context-needing
# instantiation leaves a forwarder that appends its per-method rgctx table.
# The statement qualifier prevents duplicating the shared body in that forwarder.
bad=$(grep -hE '^// System.Collections.Generic.List_(String|Object|RefListSubset_Widget)::(Contains|IndexOf|Remove)$' \
    "$out"/generated*.cpp || true)
if [ -n "$bad" ]; then
    echo "FAIL: reference List instantiations emit per-instantiation Contains/IndexOf/Remove:" >&2
    echo "$bad" >&2
    exit 1
fi
if ! grep -q '^// System.Collections.Generic.List_\$CnRef::IndexOf$' "$out"/generated*.cpp; then
    echo "FAIL: no canonical List<\$CnRef>.IndexOf body" >&2
    exit 1
fi
for sym in "Ops_ArrName_TisCnRef_m[0-9]+\(" \
           "rgctx_Ops_ArrName_TisString_m[0-9]+"; do
    if ! grep -qE "$sym" "$out"/generated*; then
        echo "FAIL: method-dimension sharing artifact missing: $sym" >&2
        exit 1
    fi
done
if ! grep -qE '^[[:space:]]+DN2CPP_NOINLINE_CALL return Ops_ArrName_TisCnRef_m[0-9]+\(a0, rgctx_Ops_ArrName_TisString_m[0-9]+\);[[:space:]]*$' <<<"$(
        grep -A 3 -hE "^[A-Za-z_][A-Za-z0-9_* ]* Ops_ArrName_TisString_m[0-9]+\(" \
            "$out"/generated*.cpp)"; then
    echo "FAIL: Ops.ArrName<string> must call the shared body with its per-method table and statement-level noinline" >&2
    exit 1
fi
echo "method-dimension sharing: OK"

echo "== 4c/7 Task producer identities stay shared through rgctx =="
# Each non-async producer runs for Alpha and Beta, which collapse to one CnRef
# method body. Async Task/ValueTask identity is covered by the runtime diff; its
# existing state-machine fallback also keeps each kickoff body concrete.
for method in FromResult ValueTaskResult Source; do
    if ! grep -qE "Ops_${method}_TisCnRef_m[0-9]+\(" "$out/generated.h"; then
        echo "FAIL: no canonical TaskRgctxSubset.Ops.$method<CnRef> body" >&2
        exit 1
    fi
    for arg in Alpha Beta; do
        sym="Ops_${method}_Tis${arg}_m[0-9]+"
        if ! grep -qE "rgctx_${sym}" "$out/generated.h"; then
            echo "FAIL: TaskRgctxSubset.Ops.$method<$arg> has no rgctx table" >&2
            exit 1
        fi
        if ! grep -A 3 -hE "^[A-Za-z_][A-Za-z0-9_* ]* ${sym}\(" \
                "$out/generated.h" | grep -qE "rgctx_${sym}"; then
            echo "FAIL: TaskRgctxSubset.Ops.$method<$arg> is not an rgctx forwarder" >&2
            exit 1
        fi
    done
done
echo "Task producer rgctx sharing: OK"

echo "== 4d/7 typeof(T)==typeof(X) fold prunes cross-product instantiations =="
# TypeofFoldSubset.Dispatch<T> chains `if (typeof(T) == typeof(X)) return
# Tag<T, X>();` over five X — folding the comparison at transpile time must
# leave only the DIAGONAL Tag instantiations reachable, so no Tag<int, not-int>
# body or declaration may exist anywhere in the output.
#
# Asserted in BOTH configs. This section used to run under Release only, on the
# claim that "a Debug build routes the comparison through a local, which the
# strict six-instruction window deliberately does not fold" — which made it a
# section that silently did nothing on every run of the Debug suite, announced
# by a lowercase `skipped` the runner's SKIP tripwire cannot see. Measured:
# a CONFIG=Debug transpile emits exactly the five diagonal
# Tag instantiations and no off-diagonal one, so both asserts below hold
# verbatim there and the carve-out was buying nothing. Retired rather than
# declared, for the reason the pinvoke-wasm Windows-ACP declaration was retired:
# a carve-out is evidence that somebody stopped, not that the hole is permanent.
bad=$(grep -hoE "Program_Tag_TisInt32_Tis[A-Za-z0-9_]+_m[0-9]+" "$out/generated.h" \
    | grep -vE "_TisInt32_TisInt32_m[0-9]+$" || true)
if [ -n "$bad" ]; then
    echo "FAIL: off-diagonal Tag<int,*> instantiations survived the typeof fold:" >&2
    echo "$bad" >&2
    exit 1
fi
if ! grep -qE "Program_Tag_TisInt32_TisInt32_m[0-9]+\(" "$out/generated.h"; then
    echo "FAIL: diagonal Tag<int,int> body missing (grep pattern rot?)" >&2
    exit 1
fi
echo "typeof fold prunes off-diagonal instantiations: OK"

echo "== 4e/7 Generic-virtual dispatch over a canonical group owner =="
# The emit-set invariant of the dn2cpp_gvm_* dispatcher, and the widest thing
# that walks the type-info funnel's refusal path. A generic virtual has no
# vtable slot, so a callvirt routes through a type-switch whose cases are the
# ALLOCATED implementing types — and under shared generics that set contains
# CANONICAL GROUP OWNERS, which carry no ti_ of their own. Emitting the branch
# anyway made the transpile report success and the C++ compile fail on an
# undeclared identifier. GvmCanonicalSubset builds that state out of the
# sample's own types; the header of that file records what each ingredient is
# for and how each was measured.
#
# The transpile above IS the assert (CppEmitter.TypeInfoRef throws on an
# undefined handle). These greps do two things a throw cannot: they report a
# regression as itself rather than as a clang error, and — more importantly —
# they pin that the SHAPE is still present, because every one of the three
# ingredients can dissolve silently under a refactor and leave a section that
# compiles a dispatcher and asserts nothing.
#
#   (a) the group owners exist and are shared     -> canonical Clone bodies
#   (b) the owners have no type-info of their own -> no ti_ ..._Row__Cn* anywhere
#   (c) the owners INHERIT a reachable GVM impl,
#       which is what keeps them in the case set  -> ChainBase<Row>.Then bodies
for sym in '^// GvmCanonicalSubset.Chain_GvmCanonicalSubset_Row_\$CnRef::Clone$' \
           '^// GvmCanonicalSubset.Chain_GvmCanonicalSubset_Row_\$CnInt32::Clone$' \
           'ChainBase_1_Then_TisString_m[0-9]+\(' \
           'dn2cpp_gvm_IChain_1_Then_TisInt32_m[0-9]+\('; do
    if ! grep -qE "$sym" "$out"/generated*; then
        echo "FAIL: the GVM/canonical-owner shape has dissolved — missing: $sym" >&2
        exit 1
    fi
done
bad=$(grep -hoE "ti_GvmCanonicalSubset_Chain_GvmCanonicalSubset_Row__Cn[A-Za-z0-9]+" \
    "$out/generated.h" "$out"/generated*.cpp | sort -u || true)
if [ -n "$bad" ]; then
    echo "FAIL: a canonical group owner grew a type-info — the section no longer" >&2
    echo "      tests what it exists to test (found: $bad)" >&2
    exit 1
fi
# The invariant itself, over the WHOLE corpus rather than this one dispatcher:
# every type-info a dispatcher case branches on must be header-declared.
syms=$(grep -hoE 'if \(__t == &ti_[A-Za-z0-9_]+\)' "$out"/generated*.cpp \
    | sed 's/.*&//; s/)$//' | sort -u)
if [ -z "$syms" ]; then
    echo "FAIL: no generic-virtual dispatcher case found in $out (grep pattern rot?)" >&2
    exit 1
fi
missing=""
for sym in $syms; do
    grep -q "^extern const Dn2CppTypeInfo $sym;\$" "$out/generated.h" || missing="$missing $sym"
done
if [ -n "$missing" ]; then
    echo "FAIL: generic-virtual dispatcher branches on undeclared type-info:$missing" >&2
    exit 1
fi
# ... and the REAL cases survive the filter: a dispatcher that dropped them
# along with the dead canonical branch would trap instead of dispatching.
for sym in ti_GvmCanonicalSubset_Chain_GvmCanonicalSubset_Row_String \
           ti_GvmCanonicalSubset_Chain_GvmCanonicalSubset_Row_Int32; do
    if ! grep -q "if (__t == &$sym)" "$out"/generated*.cpp; then
        echo "FAIL: real dispatcher case missing: $sym" >&2
        exit 1
    fi
done
echo "gvm dispatcher over a canonical group: shape present, all cases declared: OK"

for inst in Int32 Shade; do
    body=$(awk -v inst="$inst" '
        $0 ~ "^(inline )?int32_t Program_Convert_Tis" inst "_m[0-9]+\\(.*\\)$" { capture = 1 }
        capture { print }
        capture && /^}/ { exit }
    ' "$out/generated.h" "$out"/generated*.cpp)
    [ -n "$body" ] \
        || { echo "FAIL: constrained IConvertible<$inst> body missing" >&2; exit 1; }
    boxes=$(grep -oF 'dn2cpp_box(' <<< "$body" | wc -l | tr -d ' ' || true)
    [ "$boxes" -eq 1 ] && grep -Eq '^[[:space:]]+[A-Za-z_][A-Za-z0-9_]* = dn2cpp_box\(' <<< "$body" \
        && grep -Fq 'dn2cpp_resolve_interface' <<< "$body" \
        || { echo "FAIL: constrained IConvertible<$inst> must dispatch through one stored box" >&2; exit 1; }
done

for method in GetHashCode ToString Equals; do
    grep -qE "BareNames_ConstrainedObjectInterfaceSubset_IObjectNames_${method}_m[0-9]+" "$out/generated.h" \
        || { echo "FAIL: explicit IObjectNames.$method body not reached" >&2; exit 1; }
done
if grep -qE 'BareNames_.*__(vteq|vthash)' "$out/generated.h"; then
    echo "FAIL: interface-only BareNames call reached Object equality synthesis" >&2
    exit 1
fi

for inst in String Object; do
    grep -q "^// GenericStaticsSubset.SynchronizedOwner_${inst}::StaticProbe$" "$out"/generated*.cpp \
        || { echo "FAIL: static synchronized body lost its real type: $inst" >&2; exit 1; }
done
grep -q '^// GenericStaticsSubset.SynchronizedOwner_\$CnRef::InstanceProbe$' "$out"/generated*.cpp \
    || { echo "FAIL: instance synchronized body no longer shares" >&2; exit 1; }
if grep -q '^// GenericStaticsSubset.SynchronizedOwner_\$CnRef::StaticProbe$' "$out/generated.h" "$out"/generated*.cpp; then
    echo "FAIL: static synchronized prologue escaped the planning taint" >&2
    exit 1
fi

mixed_body=$(awk '
    /^\/\/ GenericStaticsSubset.MixedStaticOwner_\$CnRef::Exercise$/ { capture = 1 }
    capture { print }
    capture && /^}/ { exit }
' "$out"/generated*.cpp)
[ -n "$mixed_body" ] || { echo "FAIL: mixed static accesses lost their shared body" >&2; exit 1; }
for pattern in \
    '= sf_GenericStaticsSubset_StaticCell_Int32_Value;' \
    'sf_GenericStaticsSubset_StaticCell_Int32_Value =' \
    '= &sf_GenericStaticsSubset_StaticCell_Int32_Value;' \
    '__rgctx\[[0-9]+\]'; do
    grep -Eq "$pattern" <<< "$mixed_body" \
        || { echo "FAIL: mixed static routing witness missing: $pattern" >&2; exit 1; }
done
if grep -Eq 'sf_GenericStaticsSubset_StaticCell_(String|Object|_CnRef)_Value' <<< "$mixed_body"; then
    echo "FAIL: shared body hardcodes a type-dependent static field" >&2
    exit 1
fi

# Consumer<Cold> never reaches Forward/ForwardPair but shares their class table,
# so the bodies stay shared only if Cold's table forwards real callee tables.
for body in Forward ForwardPair; do
    grep -Fxq "// RgctxForwardingSubset.Consumer_\$CnRef::$body" "$out"/generated* \
        || { echo "FAIL: cold forwarding caller lost its shared body: $body" >&2; exit 1; }
    if grep -Fxq "// RgctxForwardingSubset.Consumer_RgctxForwardingSubset_Warm::$body" "$out"/generated*; then
        echo "FAIL: cold forwarding caller fell back to per-instantiation bodies: $body" >&2
        exit 1
    fi
done
cold_table=$(grep -h '^const void\* const rgctx_RgctxForwardingSubset_Consumer_RgctxForwardingSubset_Cold\[\] = ' \
    "$out"/generated* || true)
grep -Fq '(rgctx_RgctxForwardingSubset_Provider_RgctxForwardingSubset_Cold)' <<< "$cold_table" \
    || { echo "FAIL: Consumer<Cold> table does not forward Provider<Cold>'s table" >&2; exit 1; }
pair_table=$(grep -oE 'rgctx_PairProvider_1_Pair_TisCold_m[0-9]+' <<< "$cold_table" || true)
[ -n "$pair_table" ] \
    || { echo "FAIL: Consumer<Cold> table does not forward PairProvider<Cold>.Pair<Cold>'s table" >&2; exit 1; }
pair_def=$(grep -h "^const void\\* const ${pair_table}\\[\\] = " "$out"/generated* || true)
grep -Fq '(&sf_RgctxForwardingSubset_Tally_RgctxForwardingSubset_Cold_Count)' <<< "$pair_def" \
    || { echo "FAIL: forwarded per-method table $pair_table is not defined over Tally<Cold>" >&2; exit 1; }

# This image binds no delegate through reflection and invokes no method row, so
# a shared instance body derives its rgctx from the receiver without a null test
# (only a null-bound reflection delegate enters one without a receiver), and the
# abstract ChainBase<Row>.Render row carries no invoker thunk (only a late-bound
# entry calls an abstract row's invoker).
grep -Fq 'const void* const* __rgctx = dn2cpp_rgctx(((const Dn2CppObject*)a0)->type, &' \
        "$out"/generated* \
    || { echo "FAIL: no receiver-derived rgctx prologue left to check" >&2; exit 1; }
if grep -Fq 'dn2cpp_null_receiver_rgctx' "$out"/generated*; then
    echo "FAIL: a shared body tests for a null receiver no reflective binding can supply" >&2
    exit 1
fi
interface_row='^[[:space:]]*\{ md_name_[0-9]+, &ti_GvmCanonicalSubset_IChain_GvmCanonicalSubset_Row, &dn2cpp_string_type, parmpool_[0-9]+, 1LL, 2LL, 0LL, 0, '
gate_python gates/fixtures/check-packed-reflection-rows.py "$out" abstract

source_bytes() {
    cat "$@" | wc -c | tr -d ' '
}

body_bytes() {
    local chunks=("$1"/generated_b[0-9]*.cpp)
    [ -f "${chunks[0]}" ] || { echo "FAIL: no method-body chunks in $1" >&2; return 1; }
    source_bytes "${chunks[@]}"
}

echo "== 5/7 Sharing size regression checks =="
invoke_cli "$app" "${refs[@]}" "${shape_root[@]}" --no-shared-generics -o "$out-off"
on_bodies=$(body_bytes "$out")
off_bodies=$(body_bytes "$out-off")
on_cpp=$(source_bytes "$out"/generated*.cpp)
off_cpp=$(source_bytes "$out-off"/generated*.cpp)
on_header=$(source_bytes "$out/generated.h")
off_header=$(source_bytes "$out-off/generated.h")
on_total=$((on_cpp + on_header))
off_total=$((off_cpp + off_header))
on_decls=$(grep -cE ' [A-Za-z_][A-Za-z0-9_]*_m[0-9]+' "$out/generated.h")
off_decls=$(grep -cE ' [A-Za-z_][A-Za-z0-9_]*_m[0-9]+' "$out-off/generated.h")
echo "default High method-body chunk bytes: on=$on_bodies off=$off_bodies"
echo "default High remaining CPP bytes (includes metadata): on=$((on_cpp - on_bodies)) off=$((off_cpp - off_bodies))"
echo "default High header bytes: on=$on_header off=$off_header"
echo "default High CPP + header bytes: on=$on_total off=$off_total"
echo "default High method decls (generated.h): on=$on_decls off=$off_decls"
if [ "$on_bodies" -ge "$off_bodies" ] || [ "$on_total" -ge "$off_total" ]; then
    echo "FAIL: --shared-generics must reduce both method-body chunks and total source at default High" >&2
    exit 1
fi
if [ "$on_decls" -ge "$off_decls" ]; then
    echo "FAIL: --shared-generics emits no fewer method bodies ($on_decls >= $off_decls decls)" >&2
    exit 1
fi

# Full metadata can change the size balance. Preserve the original CPP-only
# guarantee on that policy without building or running two more executables.
invoke_cli "$app" "${refs[@]}" --reflection-trim-level none --shared-generics -o "$out-full-on"
invoke_cli "$app" "${refs[@]}" --reflection-trim-level none --no-shared-generics -o "$out-full-off"
full_on_cpp=$(source_bytes "$out-full-on"/generated*.cpp)
full_off_cpp=$(source_bytes "$out-full-off"/generated*.cpp)
echo "untrimmed generated*.cpp bytes: on=$full_on_cpp off=$full_off_cpp"
if [ "$full_on_cpp" -ge "$full_off_cpp" ]; then
    echo "FAIL: --shared-generics must reduce untrimmed CPP output ($full_on_cpp >= $full_off_cpp bytes)" >&2
    exit 1
fi

echo "== 6/7 Compiling C++ =="
compile_console "$out" "$project"

echo "== 7/7 Running (exact diff vs real .NET) =="
# Exit statuses captured explicitly (`$(...)` inline would swallow them) and
# compared: a binary aborting after printing everything must not pass.
native="$out/shared-native.stdout"
expected="$out/shared-oracle.stdout"
gate_capture_ok "${native%.stdout}" run_bounded "./$out/$project$EXE_EXT"
gate_capture_ok "${expected%.stdout}" run_bounded dotnet "$app"
gate_output witness "$native" --count any --policy crlf "virtual hider delegate=dog" || exit 1
gate_capture "$out/cut-class-slot" run_bounded "./$out/$project$EXE_EXT" cut-class-slot
if [ "$(cat "$out/cut-class-slot.status")" -eq 0 ] ||
    ! gate_output witness "$out/cut-class-slot.stderr" --count any --policy crlf \
        'dn2cpp fatal: virtual call on VirtualHiderSubset.CutAnimal through a slot with no emitted implementation'; then
    echo "FAIL: the compacted missing class slot did not retain its diagnostic" >&2
    cat "$out/cut-class-slot.stderr" >&2
    exit 1
fi
gate_output compare "$native" "$expected"
gate_output view "$native" "$native.records" --policy crlf
legacy="$out/shared-legacy-1.stdout"
gate_capture_ok "${legacy%.stdout}" run_bounded dotnet "$app" legacy
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before 'mixed statics first=1132' --policy crlf
gate_output compare "$prefix" "$legacy" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf 'mixed statics first=1132' \
    'mixed statics second=1363' 'mixed statics repeated=1706' 'mixed statics cells=19,100,16,13' \
    'mixed statics complete' 'sync static string own=False' 'sync static object own=False' \
    'sync static other=True' 'sync instance string own=False' 'sync instance object own=False' \
    'sync instance other=True' || exit 1
before_forwarding="$out/shared-before_forwarding-2.stdout"
gate_capture_ok "${before_forwarding%.stdout}" run_bounded dotnet "$app" before-forwarding
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before 'rgctx cold forwarding=1' --policy crlf
gate_output compare "$prefix" "$before_forwarding" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf 'rgctx cold forwarding=1' \
    'rgctx cold method forwarding=1' 'rgctx cold identity=Cold' || exit 1
before_gvm_hider="$out/shared-before_gvm_hider-3.stdout"
gate_capture_ok "${before_gvm_hider%.stdout}" run_bounded dotnet "$app" before-gvm-hider
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before 'gvm hider base=base:Int32' --policy crlf
gate_output compare "$prefix" "$before_gvm_hider" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf 'gvm hider base=base:Int32' \
    'gvm hider hider=leaf:Int32' 'gvm hider mid=mid:String' 'gvm hider midhider=midleaf:String' \
    'gvm hider plain=base:Int32' 'gvm hider plain direct=plain:Int32' 'gvm hider overload generic=generic' \
    'gvm hider overload object=derived object' 'gvm hider covariant=True' || exit 1
before_width_join="$out/shared-before_width_join-4.stdout"
gate_capture_ok "${before_width_join%.stdout}" run_bounded dotnet "$app" before-width-join
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before 'width join array=1,2/Red,Green,7' --policy crlf
gate_output compare "$prefix" "$before_width_join" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf 'width join array=1,2/Red,Green,7' \
    'width join uint=3,4000000000/On,Off' 'width join list=5|6/Blue|Red' 'width concat=78/GreenBlue' \
    'width append=[9]/[Red;Blue]' 'reference nested join=tag+tag/tag' 'reference join views=string/object' \
    'reference concat views=string/object' 'reference append views=[string]/[object]' || exit 1
# Constrained interface owners preserve the earlier shared-generic output.
before_default_comparison="$out/shared-before_default_comparison-5.stdout"
gate_capture_ok "${before_default_comparison%.stdout}" run_bounded dotnet "$app" before-default-comparison
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== default comparison validation ==' --policy crlf
gate_output compare "$prefix" "$before_default_comparison" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== default comparison validation ==' \
    'constrained interface=23/interface/True' 'constrained bare=31/bare interface/True/1' \
    'constrained object=11/object/False' 'constrained boxed primitive=42' 'constrained boxed enum=7' \
    'default comparison validation end' || exit 1
before_ordinary_interface="$out/shared-before_ordinary_interface-6.stdout"
gate_capture_ok "${before_ordinary_interface%.stdout}" run_bounded dotnet "$app" before-ordinary-interface-leaves
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== ordinary interface and virtual definitions ==' --policy crlf
gate_output compare "$prefix" "$before_ordinary_interface" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf \
    '== ordinary interface and virtual definitions ==' 'ordinary interface and virtual definitions end' || exit 1
for label in 'virtual hider base=' 'virtual collision base=' \
    'virtual collision interface=' 'virtual cross level class=' \
    'virtual cross level mirrored=' 'virtual constrained equals=' \
    'shared foreach any=' 'shared foreach all=' 'shared foreach views='; do
    grep -Fq "$label" "$native.records" \
        || { echo "FAIL: ordinary definition dispatch witness missing: $label" >&2; exit 1; }
done
before_self_nesting="$out/shared-before_self_nesting.stdout"
gate_capture_ok "${before_self_nesting%.stdout}" run_bounded dotnet "$app" before-self-nesting || exit $?
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before 'self nesting instance=Nester`1<String> Nester`1<Nester`1>' --policy crlf
gate_output compare "$prefix" "$before_self_nesting" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf \
    'self nesting instance=Nester`1<String> Nester`1<Nester`1>' 'self nesting static=Nester`1<String>' || exit 1
before_boolean="$out/shared-before_boolean.stdout"
gate_capture_ok "${before_boolean%.stdout}" run_bounded dotnet "$app" before-boolean-receivers || exit $?
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== constrained Boolean conversion ==' --policy crlf
gate_output compare "$prefix" "$before_boolean" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== constrained Boolean conversion ==' \
    'constrained boolean=False/True' 'constrained boolean siblings=False/True/False/True' \
    'constrained boolean reference=False/True/False/True' \
    'constrained boolean scalar-context=Int32/False/Int32/True/Shade/False/Shade/True' \
    'constrained boolean reference-context=String/False/String/True/Object/False/Object/True' \
    'constrained Boolean conversion end' || exit 1

before_width_typed="$out/shared-before_width_typed.stdout"
gate_capture_ok "${before_width_typed%.stdout}" run_bounded dotnet "$app" before-width-typed-slots || exit $?
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== same-width constrained interface slots ==' --policy crlf
gate_output compare "$prefix" "$before_width_typed" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== same-width constrained interface slots ==' \
    'width typed slots=True,True,False/1,-1' 'width typed comparer=True:3/True:40' \
    'same-width constrained interface slots end' || exit 1

before_collisions="$out/shared-before_collisions.stdout"
gate_capture_ok "${before_collisions%.stdout}" run_bounded dotnet "$app" before-substitution-collisions || exit $?
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== generic virtual substitution collisions ==' --policy crlf
gate_output compare "$prefix" "$before_collisions" --policy crlf
gate_output byte-witness "$native" 'generic virtual substitution collisions end' --count any --policy crlf \
    || { echo "FAIL: generic virtual substitution collisions did not finish" >&2; exit 1; }

before_variant_dispatch="$out/shared-before_variant_dispatch.stdout"
gate_capture_ok "${before_variant_dispatch%.stdout}" run_bounded dotnet "$app" before-variant-dispatch || exit $?
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== variant interface dispatch ==' --policy crlf
gate_output compare "$prefix" "$before_variant_dispatch" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== variant interface dispatch ==' \
    'gvm variant constrained struct in=struct4:Int32:x' 'gvm variant constrained class in=class:Int32:x' \
    'gvm variant constrained method arg in=struct7:String:g' 'gvm variant boxed struct in=struct5:Int64:y' \
    'gvm variant delegate in=struct5:Int32:q' 'gvm variant constrained struct out=struct6:Int32' \
    'gvm variant constrained struct default=default:Object:Int32:z' \
    'gvm variant class default=default:Object:Int16:w' 'gvm variant derived level first=3.4' \
    'plain variant constrained mixed in=object:p' 'plain variant constrained first of two=pair string' \
    'plain variant constrained struct default=plain default:Object:d' 'variant interface dispatch end' || exit 1
before_trial="$out/shared-before_trial-7.stdout"
gate_capture_ok "${before_trial%.stdout}" run_bounded dotnet "$app" before-trial-dispatch
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== shared trial generic virtual dispatch ==' --policy crlf
gate_output compare "$prefix" "$before_trial" --policy crlf
before_trial="$out/shared-before_trial-8.stdout"
gate_capture_ok "${before_trial%.stdout}" run_bounded "./$out/$project$EXE_EXT" before-trial-dispatch
gate_output compare "$prefix" "$before_trial" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== shared trial generic virtual dispatch ==' \
    'trial interface reference=interface:String/interface:Object' \
    'trial interface width=interface:Int32/interface:TrialWidth/interface:Int64' \
    'trial class reference=leaf:String/leaf:Object' 'trial class width=leaf:Int32/leaf:TrialWidth/leaf:Int64' \
    'trial bound reference=leaf:String/leaf:Object' 'trial bound width=leaf:Int32/leaf:Int64' \
    'trial nested=interface:String[]/interface:Int32[]' \
    'trial concrete method args=owned:String/Int32/owned:Object/Int32' \
    'shared trial generic virtual dispatch end' || exit 1

echo "== Shared-trial GVM dispatcher references =="
gate_python - "$out" <<'PY'
import collections
import pathlib
import re
import sys

symbol = r"dn2cpp_gvm_[A-Za-z0-9_]+"
signature = re.compile(r"^[A-Za-z_][\w:*& <>]*\s+(" + symbol + r")\([^;{}]*\)(;?)$")
reference = re.compile(r"\b(" + symbol + r")\s*\(|&\s*(" + symbol + r")\b")
canonical_arg = re.compile(r"_TisCn(?:Ref|Any[0-9]+|Boolean|SByte|Byte|Char|Int16|UInt16|Int32|UInt32|Int64|UInt64|IntPtr|UIntPtr|Single|Double)(?:U5B(?:U2C)*U5D|U2A|U26)*(?=_Tis|_m)")
non_code = re.compile(r'//|/\*|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'')

def code_line(line, in_comment):
    parts = []
    pos = 0
    while pos < len(line):
        if in_comment:
            end = line.find("*/", pos)
            if end < 0:
                return "".join(parts), True
            pos = end + 2
            in_comment = False
            continue
        match = non_code.search(line, pos)
        if match is None:
            parts.append(line[pos:])
            break
        parts.append(line[pos:match.start()])
        parts.append(" ")
        pos = match.end()
        if match.group() == "//":
            break
        if match.group() == "/*":
            in_comment = True
    return "".join(parts), in_comment

declarations = set()
definitions = {}
edges = collections.defaultdict(set)
roots = set()
for path in sorted(pathlib.Path(sys.argv[1]).glob("generated*")):
    if path.suffix not in (".h", ".cpp"):
        continue
    current = None
    depth = 0
    in_comment = False
    with path.open(encoding="utf-8") as source:
        for line in source:
            code, in_comment = code_line(line, in_comment)
            match = signature.fullmatch(code.rstrip())
            if match:
                name = match.group(1)
                if match.group(2):
                    declarations.add(name)
                else:
                    definitions[name] = code
                    current, depth = name, 0
                continue
            for match in reference.finditer(code):
                name = match.group(1) or match.group(2)
                if current is None:
                    roots.add(name)
                else:
                    edges[current].add(name)
            if current is not None:
                depth += code.count("{") - code.count("}")
                if depth == 0 and "}" in code:
                    current = None

# A binder/dispatcher cycle needs a consumer outside those generated helpers.
live = set(roots)
pending = list(roots)
while pending:
    for name in edges[pending.pop()] - live:
        live.add(name)
        pending.append(name)
dispatchers = {name for name in declarations | definitions.keys() if not name.startswith("dn2cpp_gvm_bind_")}
unused = sorted(dispatchers - live)
unreferenced_shared = [name for name in unused
    if canonical_arg.search(name) or "__Cn" in definitions.get(name, "").split("a0", 1)[0]]
for name in unreferenced_shared:
    print("unreferenced GVM dispatcher: " + name, file=sys.stderr)
controls = (
    "dn2cpp_gvm_ITrial_InterfaceVisit_TisString_",
    "dn2cpp_gvm_TrialBase_ClassVisit_TisInt32_",
    "dn2cpp_gvm_ITrial_InterfaceVisit_TisStringU5BU5D_",
    "dn2cpp_gvm_IOwnedTrial_1_Owned_TisInt32_",
)
for prefix in controls:
    matches = [name for name in dispatchers & live if name.startswith(prefix) and name in definitions]
    if not matches:
        sys.exit("FAIL: live GVM control missing: " + prefix)
    if "IOwnedTrial" in prefix and not any("__CnRef* a0" in definitions[name] for name in matches):
        sys.exit("FAIL: grouped concrete GVM owner does not use the shared receiver ABI")
if unreferenced_shared:
    sys.exit("FAIL: an unreferenced GVM dispatcher uses placeholder arguments or a shared receiver ABI")
print("shared-trial GVM dispatcher references: OK")
PY

before_interface_rows="$out/shared-before_interface_rows-9.stdout"
gate_capture_ok "${before_interface_rows%.stdout}" run_bounded dotnet "$app" before-interface-rows
prefix="$native.prefix"
gate_output select "$native" "$prefix" --before '== signature-only interface rows ==' --policy crlf
gate_output compare "$prefix" "$before_interface_rows" --policy crlf
before_interface_rows="$out/shared-before_interface_rows-10.stdout"
gate_capture_ok "${before_interface_rows%.stdout}" run_bounded "./$out/$project$EXE_EXT" before-interface-rows
gate_output compare "$prefix" "$before_interface_rows" --policy crlf
gate_output byte-witness "$native" --count any --policy crlf '== signature-only interface rows ==' \
    'interface row name=Render' 'interface row abstract=True' 'interface row owner=True' \
    'signature-only interface rows end' || exit 1
echo "== Signature-only interface row invokers =="
interface_rows=$(awk '
    /^extern const Dn2CppMethodInfo md_native_methtab_GvmCanonicalSubset_IChain_GvmCanonicalSubset_Row\[\] = \{[[:space:]]*$/ { in_table = 1; next }
    in_table && /^\};/ { in_table = 0 }
    in_table { print }
' "$out"/generated*.cpp)
grep -Eq "$interface_row" <<< "$interface_rows" \
    || { echo "FAIL: interface IChain<Row>.Render row missing or reshaped" >&2; exit 1; }
if grep -Eq "${interface_row}\(void\*\)&inv_" <<< "$interface_rows"; then
    echo "FAIL: an interface signature-only row carries an invoker nothing late-bound calls" >&2
    exit 1
fi
grep -Eq "${interface_row}0," <<< "$interface_rows" \
    || { echo "FAIL: interface IChain<Row>.Render row without an invoker missing or reshaped" >&2; exit 1; }
echo "signature-only interface row invokers: OK"
gate_cache_commit
