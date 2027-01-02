# Reflection dispatch design

This document describes reflection and generic virtual dispatch contracts.
It records their dependency boundaries and acceptance criteria; the storage
implementation is documented in [ARCHITECTURE.md](ARCHITECTURE.md#reflection-metadata-representation).
Open implementation work is tracked in
[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).

## Scope and baseline

Ordinary array operations, delegate invocation lists, argument validation,
field access, attribute queries and type identity keep the answers their
gate buckets pin; those buckets are the compatibility baseline.
Reflection discovery must retain only the additional types, boxes and bodies
that a runtime operation can actually select.

Ordinary virtual and generic virtual calls have call-site-driven
reachability and dispatch. Reflection extends this to method-definition
collisions, rows entered only through reflection, stripped implementations and
runtime-created generic receivers without weakening those existing calls.

The runtime supports native and packed metadata handles. Each native row, each
packed record inside a generated block's emitted method or constructor table and
each synthesized delta (a clone's method and constructor rows, and the rows a
clone level interns) publishes one immutable invoke plan, which every thread
reads in place; a local codec record is planned per call. Invocation descriptors
extend the information those rows carry and the bodies reflection can select,
and keep the lifetime rule published plans rely on: every row with a published
plan stays resident and unchanged for the life of the process.

Ordinary array provenance, delegate storage, the ordinary equality and ordering
predicates and global exception defaults are outside these contracts.
Runtime-created generic types, richer reflective binding and generic virtual
calls have separate capabilities with explicit support boundaries.

## Invariants

- A method's definition, closed declaring type, reflected type and selected
  dispatch row are separate identities. Shared code addresses do not identify
  methods or delegate bindings.
- Native rows, packed records and synthesized deltas must answer the same
  supported queries. A decoded temporary view cannot become a persistent handle.
- A stripped type or member must reach the existing metadata refusal path
  unless its backend-named rows prove an exact-name answer.
  A missing invoker cannot masquerade as an empty member set or a successful call.
- Executable code is the static dependencies of admitted bodies, the explicit
  entries (the entry point, backend contract roots, `[UnmanagedCallersOnly]`
  methods, non-framework module initializers and explicit patch import roots),
  what recognized reflection selects, and explicit preservation. A
  public member is not an entry, and any other `.cctor` enters only on a use of
  its type or through explicit preservation. An entry or a preserved member uses
  its own type as a call to it would.
- Recognition is method-local and finite: constants, `typeof`, locals, closure
  captures, variables of async methods and iterators, arrays the method fills,
  flags arithmetic, the results of earlier lookups and enumerations, and known
  generic definitions over known arguments.
  A lookup or enumeration selects metadata only. An operand selects per known
  alternative, and an unknown binding-flags alternative as every flag
  combination would; an unknown alternative yields a deterministic diagnostic
  with a remedy and never widens to every member of a type or an assembly. A
  method or constructor lookup given parameter types keeps the overload the
  default binder returns for each known tuple, and every candidate where the
  binder is ambiguous or the model cannot decide; a property lookup narrows by
  its index and return types the same way. The diagnostic describes the
  site and stays when a preservation rule covers the target.
- ILDiet's retained set contains every body `Compilation` admits. ILDiet
  classifies and summarizes reflection calls with the shared `ReflectionApis`
  and `ReflectionSummary`, derives each site's owners and member names from the
  same summary terms and over-approximates their selection; admitting a body
  ILDiet stubbed fails the transpile (`src/ILDiet/README.md`).
- Signature decoding and type materialization may grow the model. Discovery
  must close those dependencies before emission freezes them; emission streams
  completed translation units and never retains the complete generated program.
- Runtime-produced boxes are allocation facts even when no IL `box` names them.
  Their Object slots, interface maps and array type identities must be reached
  through the same rules as ordinary boxes. `Array.GetValue` is exempt for an
  array whose `Array.CreateInstance` call does not state the element type with
  `typeof` itself: keeping the overrides of every struct in the image would cost
  far more than it answers.
- Compiler and runtime schema changes land together. Preserve ordinary object
  headers, array graphs, typed interface owners, hot-update compatibility checks,
  deterministic pool indices and the supported self-host subset.

## Dependencies

| Contract | Covers | Depends on |
|----------|--------|------------|
| Row identity | Method definition keys, signature pass modes, generic-chain roots and selected class/interface row identity, which native and packed readers and the codec fixtures read alike. | The metadata handle API |
| Discovery closure | Reflection-created boxes, constructors, accessor bodies, delegate invokers and closed generic templates, closed with recognized-site selections, attribute rows and used/allocated dispatch in one bounded incremental fixpoint. | Row identity |
| Invocation contract | Target and argument validation, by-reference cells, value and pointer returns, copy-back by the declared pass mode and exception wrapping. Immutable plans hold no caller state. | Row identity and discovery closure |
| Generic virtual dispatch | Generic override and interface chains, and selection of the receiver's row with its closed context. Import identity and runtime dispatch agree across ordinary and hot-update calls. | Row identity and discovery closure |
| Reflective binding | Virtual methods and delegates bound by selected method identity, verified null-bound receivers and runtime-owned metadata answerers. | Invocation contract and selected dispatch |

An operation whose contract an image cannot meet is rejected explicitly; the
image never emits a placeholder that a runtime operation can bind.

## Discovery and termination

`Compilation` summarizes each reached method definition once and applies the
summary in every instantiation context reachability reaches, resolving generic
symbols through that context. Direct calls, method groups and method
specifications classify alike, in application and framework bodies. Invocation,
field access, construction, attribute and delegate-binding sites keep distinct
effects, and each selects only the members its known operands name; observing one
must not retain every member of a type or every framework body. Unknown generic
arguments report an unrecognized site without selecting existing instantiations
or executable template members, including instantiations formed later. A finite
known alternative still selects its tuple when another alternative is unknown.
Bodyless runtime-template identity registration remains available; it does not
authorize executable members. Unknown attribute owners likewise add no
constructors or named setters from otherwise unrelated providers. Ordinary
static reachability and explicit preservation retain their existing authority.

Attribute instance queries with `inherit=true` walk type bases and virtual method
override chains, stopping at a new slot. The static readers of `Attribute` and
`CustomAttributeExtensions` also walk from a property or event through the method
its getter (else setter) or add method overrides, and from a parameter to the same
position of the overridden method. The instance readers of those three kinds stop
at their own rows, as in .NET. As in NativeAOT, a walk inherits nothing from a
member whose row the image does not retain. Where the constructor of an inherited
attribute is not retained, a static read of those three kinds that names no
attribute type passes the attribute; any other read is refused. Rows carry the
concrete attribute type's declared `AttributeUsage`, or the CLR defaults when
absent. Derived rows suppress base rows of the same attribute type unless multiple
instances are allowed; non-inherited rows remain visible only on their declaring
element. Selection retains constructors and named setters only for admitted rows,
and the rows of the methods a walk passes. `IsDefined` never constructs an
attribute, and `CustomAttributeData` reads only declared rows.

A recognized `MakeGenericType` over a known closed argument tuple uses an existing
AOT instantiation, then the runtime template when a clone can run every member
the program's sites select on it, and otherwise instantiates the definition when
its constraints admit the arguments, as if the program named it;
`MakeGenericMethod` over known arguments instantiates the method the same way,
and the formed instance keeps its metadata row; a closed row that is dropped
never hides the definition row a lookup listed. A clone over a known tuple
passed as another such site's argument stands for its exact instantiation,
formed under the same rules, while a clone over unknown arguments is an unknown
argument. A clone resolves a template body's reflection only in the placeholder context, so
a body that reflects through the class type parameters is one no clone can run.
A tuple the constraints definitely reject selects nothing, and one whose
constraints cannot be decided, with no template to serve it, is a closed-generic
diagnostic. Forming a type admits no body: a template's constructors enter only
for a selected construction and its other members only for a selected
invocation or binding, reached on every placeholder level of the definition
because a clone may be built from any of them. A generic definition's
preservation rule applies to the instantiations the program mints, never to one
minted only by applying the rule, so preservation cannot expand a self-nesting
generic.

When a base opts into [retained IL](BPI-FORMAT.md#in-memory-conversion),
`MakeGenericType` and `MakeGenericMethod` check constraints before consulting
the retained definition. Existing closed rows, shared AOT bodies and eligible
runtime templates take precedence. A missing executable body can be filled
when an invocation plan or import is bound. That path keeps the existing
declaring type, field accessors, initializer and reflection identity.

A retained static generic method can reuse a reference-canonical body
when it needs no generic context and its invoker uses the ordinary
reference ABI. Invokers that wrap headerless culture data are ineligible.
The method interner substitutes the requested arguments in the definition
signature. If a parameter or return type would require a formal placeholder,
binding falls back to retained IL to resolve the executable type.

A new specialization is keyed by the source's defining type handle and
method token, the existing owner if any and ordered argument handles.
Reflection and in-memory TypeSpec and MethodSpec imports use the same
construction functions. A recursive lock serializes conversion and cache
publication. A composed type name can find an already published specialization
without causing conversion. Each complete entry roots the image, contextual method rows
and arguments. A new class owns its instance layout and static slots. Its
initializer uses the runtime once guard for reentry and failure replay.
The conversion lock is released before managed entry execution. The ordinary
direct call and cached invocation paths perform no IL lookup.

Field reads, constructor results, reflected method returns and delegate invokers
can introduce boxes. Discovery records those producer edges before applying
the existing Object equality and interface reach rules. It revisits only
selections, owners or types introduced since the last stable scan. Classes and
methods that may grow during signature decoding are walked through snapshots or
an explicit cursor.

Runtime generic templates need a declared depth and shape boundary. Recursive
expansion must terminate with a supported template or a diagnostic before the
metadata and generic-context tables freeze. Strict completion checks must prove
that row construction, invoker rendering and generic-context emission cannot add
an undiscovered layout or body.

Admission and structural boundaries leave a reflectable member without a
compiled body where .NET runs it. Invocation, construction, field access,
attribute instantiation and delegate binding refuse that missing body with one
shared `PlatformNotSupportedException` of the form
`<subject> in <assembly>: <reason>; fix: <remedy>`. The reason names what is
missing: the body of a member reflection found, the receiver's override, or the
closed generic instantiation's compiled code. An unretained attribute
constructor or named-argument setter, a static constructor a static field
access runs, including a static read-only field's `SetValue`, and an instance or
box of a user type the image never allocates refuse in the same form. Such a box
refuses only where reflection would hand it out: `Invoke` of a member that
returns or writes back the value type refuses, while a delegate bound to the same
member receives the value unboxed and runs. Argument-bearing activation retains
exact rows for parameterized constructors on ordinary library type and layout
roots, with null invokers for unretained bodies. The binder preserves ordinary
selection and binding errors, and refuses only a selected missing body.
Constructor parameter types extend the signature and layout closure without
starting further constructor scans. Omission markers describe only parameterless
constructors, whose visibility determines whether they bind.
The remedy is a `[Preserve]` or `link.xml` rule in the transpiler's warning form
for what is missing, or naming the closed instantiation statically, or, over a
definition the runtime models as one type for every instantiation, constructing
the closed type directly. A rule on a
generic definition's member also keeps that member on each placeholder level of
the definition's runtime-instantiation templates, one shared body per level and
no closed instantiation, so a bodiless template member or override that a clone
could run names the rule, and one it could not run names the static
instantiation. The
refusal is raised before any target runs, so it is not wrapped in
`TargetInvocationException`. A runtime template method whose body calls through
a function pointer over the template's type parameter is not shared with a
clone, since no clone can respell that signature per type argument, so the clone
has no body for it.

## Invocation and binding

Public signature Type queries use a cold recursive descriptor separate from
Invoke pass modes and delegate-binding evidence. Native and packed rows retain
the same descriptor, including on synthesized method and return-parameter rows.
Its concrete leaves name existing type-infos; a runtime-template class argument
resolves against the reflected clone. Missing leaves refuse explicitly.
Symbolic MethodDef queries resolve composed open forms using the typical method
parameters and actual declaring type arguments. Delegate binding resolves retained
location recipes lazily against the actual declaring level, using the same
compound, array and generic identity interners on both sides. A name without a
type-info proves inequality only; it cannot establish a matching signature.
Resolved identities do not validate an executable ABI: canonical by-ref and
pointer bodies may forward raw addresses, but unknown value access and reference
slot access remain refused. Invoke separately refuses canonical copy cells and
referent returns while preserving function-pointer boxing.

Formal parameter constraint queries resolve symbolic type and method parameter
references against the typical declaration. They return fresh arrays over
interned Type identities, with explicit base constraints and transitive interface
relations. Composed constraint types are metadata-only unless an existing AOT or
runtime-template instantiation supplies their layout. This internal recipe path
also interns public open signature and `Make*` compositions. Open constructed
methods have metadata-only rows, with independent definition and reflected
identities; signature answers do not supply invocation or delegate-binding evidence.

Pointer, by-reference and function-pointer companions are interned by shape and
actual child identities for the process lifetime. They share the ordinary
pinned Type-object interner with `typeof` and the `Make*Type` queries. Negative
`arrayRank` values distinguish these companions without adding hot type-info
fields or overlapping the array flags. Function pointers carry return and
parameter children, and have no element type. These handles describe signatures;
they supply no object layout or generic argument capability. Arrays over pointer
and function-pointer companions use the same interned element identity for
allocation, `typeof`, casts and reflection validation. Their immediate elements
use unscanned native-word storage; a jagged array still stores reference elements.
Boxed element access refuses these native words, while Copy compares exact
function signatures or the shared pointer assignability rule. Invocation and
field validation resolve an array's cold signature independently of its reference
ABI, including on a runtime-template clone.
The shared assignability rule compares matching pointer/byref kinds by immediate
primitive equivalence or reference assignability; nested signature levels and
array signature elements require identity.
Generic specialization keys retain function-pointer children and calling
conventions independently of their native pointer ABI. Address-taken wrappers,
direct calls and generic-body substitutions resolve the same structural array
identity. Closed type and method argument vectors use interned signature handles;
their dedicated mutable slots are filled after runtime registration and before
managed static constructors. Packed metadata and ordinary constant pools remain
immutable. A shared body requiring a signature-array type-info uses its closed
body when the generic-context table cannot represent that structural query.
Reflection-only collection materializations over signature-array arguments use
the same specialization keys and actual argument handles.
An explicit `Pointer.Box` can carry such a pointer Type. Invoke and field setters
compare its complete query signature before applying the existing ABI validation;
legacy result boxes retain their internal pointer identities.

A parameter's pass mode tells an ordinary value from a by-reference cell, an
unmanaged or function pointer and a by-ref-like value; `ref`, `in` and `out`
parameters share the by-reference mode. Runtime validation establishes target
compatibility and argument shape before entering generated code. Each
by-reference argument passes as a copy in its own cell. A call that returns
writes every cell back into the argument array, a value-type cell as a fresh
box and a reference cell as its reference; a call that throws writes nothing
back, and its exception reaches the caller wrapped in
`TargetInvocationException` unless the caller passed
`BindingFlags.DoNotWrapExceptions`.

`Type.InvokeMember` follows `RuntimeType`'s flag validation and dispatch and
binds arguments by the activation binder's rules; a `params` parameter binds
only an array argument, and generic method definitions are not candidates. A
custom `Type` receiver, a non-null `Binder`, named parameters and indexing an
array field refuse with `PlatformNotSupportedException` before any member runs.

An unmanaged pointer result, read through a by-reference result as well, returns
as a `System.Reflection.Pointer` of its pointer type, and a function pointer
result as an `IntPtr`. The compiler keeps the `Pointer` class only when a
reflectively invoked method or reflected field returns an unmanaged pointer. A pointer parameter
takes an `IntPtr`, or a `Pointer` of a type .NET passes to it: the same type,
a primitive pointee of the same width and kind one level deep, or any pointer
for `void*`. Pointer types differ at every level and function pointer types by
signature and calling convention. A function pointer type, and a pointer's levels
past those a return row's depth bits count, name a stand-in type-info that the
compiler interns per type and spells as .NET formats it.

Pointer field accessors use the same boxing and value validation, without wrapping
setter exceptions; a `void*` field also accepts `UIntPtr`. A static read-only field's
first store validates its value before refusal. Once its reflected getter has
read it successfully, later stores refuse before value conversion.

Immutable invoke plans may contain metadata, ABI descriptors and code pointers.
They must not retain a receiver, arguments, results or a receiver-dependent
interface implementation. Generated metadata images remain resident and immutable;
image replacement or unloading requires a separate invalidation contract.

Generic virtual dispatch selects by definition and closed-context identity,
never by a function pointer or display string. Hidden members, override chains,
interface implementation owners, boxed value receivers and hot-update patch
receivers must choose the same method under reflection and ordinary dispatch.
A hot-update import of a closed base-image generic virtual method binds the
call-site dispatcher the base image holds for that instantiation
([BPI-FORMAT.md](BPI-FORMAT.md#generic-methods)), and `--emit-patch` rejects a
patch type that declares a generic virtual method.

IL delegate equality compares the selected closed method, including its method
arguments, after matching the receiver. The callable address decides only between
bindings that do not dispatch or whose method is unknown: every class or interface
slot can enter one method by an address of its own. Emitted receiver
cases carry that key independently of reflection rows, so trimming and identical
code folding cannot merge distinct methods. Class slots, interface table order
and generic virtual branches choose the same declaration as ordinary dispatch;
runtime template owners normalize to the receiver's closed level. These equality
cases do not widen `Delegate.Method` metadata access or stripped-row refusals.
A reflection binding reports as `Delegate.Method` the row it was given, read
without any table of its receiver. It equals a compiled binding that runs the
same body or names the same row, except a binding of a static method closed
over its first argument, the shape of an extension-method group such as
`text.Decorate`, which equals no compiled binding. Its hash, like every
delegate's, folds the method `Delegate.Method` reports, so a binding through a
row its receiver overrides equals the override's method group while hashing
apart from it.
Existing String, Enum and intrinsic interface maps also supply selected keys.
Array interface keys use the real Array implementation for non-generic slots and
the existing closed wrapper's owner and method as a private SZArrayHelper identity
namespace for generic slots. That namespace follows the requested element argument,
including when native variance dispatch shares another element's callable body.
Runtime-created delegates without a static identity, patch receivers without a
recorded selection, and opaque owner bindings retain their existing compatibility
path.

Runtime-owned class method groups bind the same lowered callable as direct calls.
Array.GetEnumerator uses the receiver's non-generic IEnumerable slot; Enum's
format/value family uses its shared shim, with Object overrides retaining the
common Object helper address. A runtime-owned receiver uses its runtime ABI in
address-taken wrappers. A WaitHandle interface slot reuses its address-taken
Dispose wrapper so class and interface bindings agree before identity comparison.
SafeHandle lifetime method groups recognize the runtime SafeWaitHandle receiver
before reading an ordinary vtable. Class and interface bindings share the reached
SafeHandle body and its selected MethodDef identity; interface-only images keep
the small runtime thunk. Other SafeHandle receivers retain ordinary slot dispatch.
Final class bindings leave null rejection to the delegate constructor.

Array ICloneable dispatch uses the element-agnostic Clone row for every array
shape. Its explicit interface key admits Clone on an SZ array without enabling
other collection fallbacks. Class method groups share that callable and the real
Array.Clone declaration identity; a final null binding reaches delegate validation.
Clone-only demand does not add enumeration slots or reach unrelated MD invokers;
later MD demand upgrades enumeration through the same discovery fixpoint.

String interface method groups note the same receiver map as call coercions;
String.Clone calls its real managed body. Delegate.Clone retains a callable base
slot synthesized from the direct-call shallow-copy helper, preserving the delegate
type, target and invocation list while returning a distinct delegate object.
Delegate.Clone class method groups select the completed class slot for allocated
receivers admitted by their binding declarations, including the finite delegate sets
the reflection and native function-pointer binders can construct. Reflection
receivers come from the emitted layout closure, including field-only delegate types,
and reach Clone slots without rooting their Invoke boxing surfaces.
The selector does not read a runtime vtable. The callable and virtual identity use that same slot, independently of an explicit ICloneable
implementation. Unknown receiver selections refuse binding rather than assuming the
base body.

Task disposal uses the same completion-state check in direct calls, fast interface
calls and runtime interface slots. Its allocation routes note the map independently
of the static receiver type. Inherited WaitHandle and EventSource disposal bodies
remain callable under a shared body-replacement descriptor: the public wrapper
dispatches the protected bool slot, while a base cleanup call never redispatches.
User overrides and explicit interface implementations retain their normal slots.
Final Array and Enum method groups leave a null target for the delegate
constructor to reject; non-final virtual bindings keep their binding-time null check.

A null-bound instance delegate may run only when verified IL proves that the
selected body does not require a receiver. That proof must cover the closed
signature and generic context. It cannot borrow an unrelated receiver or reuse a
proof from another row. Trap state, where required, must remain scoped to the
invocation and thread. A normal CLR fault must remain a managed fault rather than
native memory access.

Runtime-owned Object and ValueType members answer through the common handle
API. Each descriptor carries its parameters, attributes, virtual identity and
invoker callback together: a lookup matches its row by parameter types,
`Invoke` runs what a call of the member runs, and a delegate bound to a virtual
member names the override its receiver runs. A gated descriptor, one a derived
level can override or hide, is inherited only through levels whose rows cover
every method they declare under an Object member name; past any other level it
answers null, never a wrong method.

## Verification

New cases belong in the closest themed bucket, with invariant culture and an
unchanged old-output prefix. Run the relevant CLI build and individual gates;
Debug is required for signature contexts, shared generics and emission changes.

The default `build-and-run-reflect-invoke.sh` runs the complete combined driver
against .NET and samples isolated entry paths and metadata, trimming, ILDiet and
sharing options. It retains section witnesses, boundary refusals and allocation
checks, but does not repeat every option for every fixture. Use
`DN2CPP_REFLECT_INVOKE_FULL=1 ./gates/build-and-run-reflect-invoke.sh` to run the
complete option matrix and historical prefix replays when extending a section
or investigating a combination omitted by the default profile. Keeping selected
entry paths isolated matters: roots from another section can mask a missing
reachability edge.

| Concern | Individual gates and evidence |
|---------|-------------------------------|
| Metadata and invocation | `build-and-run-reflect-invoke.sh`, `build-and-run-reflect-types.sh`; native/packed/explicit-format controls, codec boundaries, full exception fields and strict completion |
| Boxed and interface owners | `build-and-run-boxing-primitives.sh`, `build-and-run-shared-generics.sh`, `build-and-run-ambiguous-default-interface.sh`; isolated producer-only programs and closed value/reference contexts |
| Preservation and trimming | `build-and-run-preserve-control.sh`, `build-and-run-trim-reflection.sh`, `build-and-run-multiassembly.sh`; direct calls, method groups, attribute Type roots, constant-name lookups after ILDiet and stripped refusal paths |
| Hot update | `build-and-run-hotupdate-subset.sh`; import-shape and payload-version negatives, declaration fences and supported receiver/context controls |
| Allocation and self-hosting | `build-and-run-hotpath.sh`, `selfhost-emit-console.sh`; allocation refusal siblings, deterministic emitted output and console self-host emission |
| Host determinism | `verify-culture-invariance.sh`; pin both cultures and preserve complete build diagnostics |

Each new trigger needs an isolated fixture whose only producer is the operation
under test. A nearby IL box, `typeof`, direct call or unrelated attribute can hide
missing reachability. Delegate equality cases must include shared code with
distinct closed identities. Invocation cases must include native and packed rows,
throwing calls and positive siblings of every rejection.

Use .NET parity for behavior supported by the host. A host-unconditionally
unsupported shape needs an explicit structural boundary and native controls; a
skipped oracle is not a passing parity result. A change must not raise a
repeated-operation allocation budget in
`gates/expected/reflection-allocations.csv`; a first-lookup budget may grow only
with the descriptor that lookup allocates. Measure first and repeated operations
when changing plan construction.

A change to one of these contracts requires independent review of the selected
row and reach closure, passing relevant individual gates, and a regenerated
compiler/runtime pair. Source examples and metadata claims are evidence to
verify, not support promises to copy into the README. Existing limitations
remain open until their own behavior is implemented and verified.
