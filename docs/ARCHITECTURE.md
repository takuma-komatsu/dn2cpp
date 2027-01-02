# ARCHITECTURE — dn2cpp internals and extension points

A contributor-facing document showing **where to add what**. For the big picture
see `README.md`, for working conventions `AGENTS.md`, for the open backlog
[GitHub Issues](https://github.com/takuma-komatsu/dn2cpp/issues?q=is%3Aissue%20is%3Aopen).

---

The CoreLib `RuntimeHelpers.IsKnownConstant` family retains its exact managed
fallbacks rather than claiming JIT constant knowledge. Declaration constraints,
raw references and closed value arguments are checked before admitting those
bodies on the mapped owner. Ordinary calls, addresses and retained reflection
share the same bodies, preserving argument effects and exceptions. A false hint
selects the caller's normal algorithm; it is not a claim that a value is mutable.

The exact private `Thread.ThreadNameChanged(string)` wrapper requires CoreCLR's
native thread-name notification and throws `PlatformNotSupportedException` in
dn2cpp, after checking its receiver. Direct calls, addresses and retained
reflection share this boundary. It does not update the managed `Thread.Name`
property; that public property retains the runtime's own name storage. The raw
QCall notification import keeps its independent native-binding policy.
The private `Lock.ShouldStopPreemptingWaiters` getter and its
`ResetWaiterStartTime` / `RecordWaiterStartTime` helpers likewise check their
receivers and throw: the native mutex table has no managed Lock waiter-aging timestamp.
Public Lock acquisition and ownership continue through that table.
Retained private boundary rows attach to the runtime-owned identities for named
lookup and invocation; they do not claim a complete `GetMethods()` catalog.

ResourceManager's exact CoreLib `MagicNumber` and `HeaderVersionNumber` readonly
fields lower to their resource-header values without introducing managed static
storage on the runtime-owned type. Its reflection rows expose the same values.
Field addresses, writes and instance access are explicitly unsupported; public
ResourceReader header parsing otherwise retains the original CoreLib IL.

## 1. Pipeline

```
input .NET assembly (+ reference assemblies via -r)
  └─ AssemblyLoadSet     … ordered reference closure and default shim resolution
  └─ ILDiet             … managed DLL stripping and preservation remapping
  │                        (--no-ildiet bypasses this stage)
  └─ Compilation        … metadata loading, type/method model construction,
  │                        generic specialization, reachability tree-shake
  └─ MethodCompiler      … IL → C++ function body for each reachable method
  └─ CppEmitter          … structs/vtables/type infos/string literals + all bodies
  │     └─ IEmitBackend  … emits the tail (main or the GDExtension registration table)
  └─ generated.h  (type layouts + external-linkage declarations)
     + generated.cpp  (shared initialization, backend entry point and remaining globals)
     [ + generated_bN.cpp / generated_mN.cpp / generated_data_N.cpp ]
       (method bodies, class metadata, and global data grouped with its private helpers)
        └─ clang++ + runtime/core (+ runtime/godot) → native binary / .dylib
```

Data chunks hold array and assembly metadata, shared reflection strings, managed
string literals, the virtual method index, the type name registry, static fields,
generic context tables, and RVA blobs. The string initializer shares a translation
unit with a UTF-16 backing array, a length table, and an image-local pointer table.
The type name registry stores byte offsets into the image's name pool, or indices
into a private table for literal keys.
In standalone console AOT images (without HotUpdate), named rows resolve
ordinary types and generic definitions. A constructed type with retained shape
needs no name string or string-index entry; its handle sits in a pointer-only
identity index beside the named rows. The runtime resolves it using its
definition and ordered type arguments, or its element type, rank and SZ/MD
kind. Reflection, stack and failure displays can assemble a name from that
shape when needed. The keys used for module/patch binding and generated C++
symbols are independent of this representation.

For C++ emission, including a hot-update base, `TranspileDriver` requires
`AssemblyLoadSet.CoreLibPath` after reference resolution and before ILDiet or
output changes. The assembly manifest identifies `System.Private.CoreLib`.
`--measure` and `--dump-isa-surface` can inspect a partial reference set.
`--emit-patch` uses the base ABI and the patch's own references.

`TranspileOptions.FloatingPointMode` records `strict` or `precise` in
`generated-fp-mode.txt`. CMake consumes it for the MSVC application target;
the runtime libraries keep their own options, and FastMath translation units
keep their per-source override. The sidecar is rewritten on each successful
emission and removed with incomplete generated sources. Missing sidecars use
strict mode for compatibility with older generated outputs. CMake tracks both
the file's contents and presence so an incremental native build cannot retain
a previous selection. Non-MSVC compilers retain their existing options.

`TranspileOptions.StrippingLevel` selects the retention policy independently of
`UseILDiet`. **High and Medium** select the same member-level body reachability
in ILDiet and in the transpiler. The separate reflection member-table policy
defaults to Aggressive for High, Conservative for Medium, and None for Low.
`--reflection-trim-level <none|conservative|aggressive>` overrides only that
policy. The last explicit value wins, including on a hot-update base.

**Low** roots all declared types in the primary non-framework input and
retains every declared member of a statically used non-framework type. The
reference list is not a blanket root; an open definition does not choose type
arguments. Verified BCL assemblies of the selected target pack use member-level
reachability. Installed .NET 11 packs use their runtime catalogue and managed
identity/version. A packaged ref directory carries `dn2cpp-bcl-v1.tsv`,
binding member basenames to SHA-256 hashes. ILDiet verifies membership of
the original load set before pruning; the compiler retains it across the
validated projection. A framework-like name or a copied file is not authority.
GodotSharp is an ordinary non-framework reference for this rule.
Normal calls, runtime and virtual dispatch, and explicit preservation still
apply; for example, a framework generic still carries its application argument
types into the ordinary type-wide closure.

Low starts at executable method owners and executable/runtime type roots. It
follows reachable body operands (including calls, construction and type tokens),
local-variable and exception-handler types, and retained type structure:
base types, interfaces, fields, property/event types, method return/parameter
types, generic arguments and constraints, attribute types and their type-valued
arguments. Each admitted type keeps its declared public and non-public fields,
constructors, methods and property/event accessors and their reflection metadata.
Retained bodies and member structure add further demands until the queue drains.
A nested type's declaring owner and custom-modifier marker types keep their
metadata identity without acquiring type-wide authority. The wrapped signature
type still participates. The CoreLib `DebuggerTypeProxyAttribute(System.Type)`
constructor names a debugger view, not an executable dependency. On a
Low-retained owner its fixed argument keeps the view's type identity, even
for an open generic with no closed use. Its named arguments and independently
called or explicitly preserved view members follow their usual rules. An
attribute with that same name in another assembly is an ordinary attribute.
Existing intrinsic and explicit-cut boundaries govern body analysis.
Member-specific cuts retain callable wrappers from the same lowering used by
address-taken calls; retention never restores their replaced IL bodies.
Native storage ownership is explicit and shared by both retention stages; an
intrinsic type is not automatically field-opaque. ThreadLocal replaces its managed
slot and ID fields. SystemTimeProviderTimer replaces its instance storage with the
native timer's callback, state and scheduling data; its static fields remain ordinary
retention edges. These field signatures retain metadata without introducing Low
executable dependencies on the replaced CoreLib storage helpers. Independent executable
or explicit reflection/preservation demands still follow the ordinary retention paths; the helpers are not replaced by no-op bodies.
ThreadPool's `s_workQueue` singleton likewise retains its metadata without adding
an executable dependency on the managed ThreadPoolWorkQueue. State-machine attributes
on native ThreadPool methods retain their type identities without reviving the
managed iterator or async bodies. Other attribute arguments retain their usual demands.
Native enqueue roots the submitted work, starts the worker pool and signals its
queue; other fields and
independent demands for the managed queue keep their ordinary retention behavior.
Method signatures on native ThreadPool and the existing no-op framework EventSource
providers retain metadata identities without introducing executable type-wide demands
for unused return types or discarded tracing payloads. Independently constructed or
explicitly preserved payload types keep their normal executable retention.
The Low sweep keeps sealed internal providers that directly derive from the
selected CoreLib's EventSource metadata-only. Other framework-provider methods use
callable wrappers of the existing no-listener lowering when it can supply a result.
Independent executable demands still use the existing lowering and refuse unsupported
members explicitly. Retention never restores managed tracing bodies. User-defined
providers keep their ordinary managed behavior.
In invariant globalization, public Rune casing follows the existing scalar casing
path. Type-wide retention keeps the private non-invariant casing helper's metadata,
not its executable body; an independent request to run it still fails explicitly.
The CoreLib UTF-7 and UTF-32 `GetString(byte[], int, int)` overrides likewise
keep their metadata under type-wide retention alone. Calls reach the managed
overrides. UTF-7 lookup and the code-page 65000 opt-in policy are unchanged.

`Encoding.GetString` preserves virtual dispatch for both array overloads.
The span and pointer overloads use CoreLib's `String.CreateStringFromEncoding`,
which calls the receiver's `GetCharCount` and `GetChars`. A call can bypass
these bodies only for an exact built-in UTF-8, ASCII, little-endian UTF-16
or little-endian UTF-32 receiver with its default replacement. The check
reads the current fallback because a clone can change it between calls.

The internal CoreLib `CSTRMarshaler.ConvertFixedToManaged(IntPtr, int)` also
keeps metadata under type-wide retention alone. `ByValTStr` remains modeled
for unmanaged layout only; this does not add a native conversion path or make
independent execution of the helper supported.
The obsolete `Marshal.Read*` and `Marshal.Write*` overloads taking `object`
keep their metadata without retaining executable AsAny marshalling through a
type sweep. Open-body traversal of their private generic helpers does not root
the marshaller either. Taking an obsolete overload's address is unsupported;
it does not name a missing native symbol. Direct calls and named reflection
follow their ordinary paths. The `IntPtr` overloads and typed `StringBuilder`
P/Invoke still use their existing native support.
The internal CoreLib `Marshal.IsPinnable(object)` retains its metadata, not a
callable body, under the Low sweep. Independent execution still requires
the unsupported CoreCLR object-layout predicate. Native `GCHandle` allocation
and retargeting keep their existing non-moving-heap behavior, without adding
CoreCLR payload validation.
The private, bodyless `MarshalNative_GetExceptionForHR` QCall import retains
its signature under the Low sweep without a callable wrapper. The managed
two-argument HRESULT worker still uses its numeric exception mapping; the
Guid overloads and independent demands for the QCall keep their existing paths.
The exact CoreLib `Marshal.GenerateGuidForType(Type)` and
`Marshal.GenerateProgIdForType(Type)` declarations remain in metadata under
the Low sweep without pulling in the unsupported `Type.GUID` and
`Type.IsImport` body paths. Independent executable demands still follow the
normal managed paths; neither identifier is synthesized.

The native image has no CoreCLR binder tracing provider. A verified trace-only
branch in the CoreLib load-context event or satellite helpers can be elided
without replacing the surrounding resolver, handler, or probe. The trace
wrappers retain their metadata under the Low type sweep. Standalone
tracing calls and unrecognized trace bodies are not given a fallback result;
the `Assembly.LoadFrom` resolver's lock and exception handling are untouched.

Closed generic types carry their known arguments through this closure. Open
definitions are traversed symbolically; they do not imply every possible type or
method specialization. A recursively expanding closed-generic demand fails
through the existing expansion guard rather than silently narrowing retention.
Reflection metadata discovery alone does not promote unrelated types to the
Low queue. `--reflection-root` remains a metadata-only request at every
level; it needs an independent static or executable preservation edge to admit
bodies. Runtime-only targets still require explicit preservation.

At Low, a live type token in application or library IL can also
retain the public parameterless constructor of the concrete framework class
it names, with a callable reflection row. This covers a closed generic type
passed through opaque library storage. Open types, framework-internal tokens
and mere signature references do not trigger this rule. The rule does not
recurse through type arguments or members, and does not add late demands to
framework assemblies rewritten by ILDiet.

Bodies retained by Low follow normal reachability. Low retention
schedules no initializer at startup: the startup pass runs the same module
initializers at all levels, and every other initializer runs at its first
trigger, as under High. `--no-ildiet` bypasses rewriting only. High and Medium use
the same integrated ILDiet request; only Low needs framework membership. Reflection table trimming is a C++ emission decision.

ILDiet runs in a companion process over the original metadata, before
`Compilation` exists. Its definition graph distinguishes metadata, runtime,
member and explicit-root type states from metadata and body method states.
Signatures and original bodies decode once per definition. A metadata-to-body
promotion applies only body dependencies and executable state-machine attribute
arguments; every IL operand participates, including dead branches.
Generic-parameter demands flow through bindings without
constructing closed caller-depth contexts. Binding identities preserve declaring
scopes through nested generic and array shapes. Explicit MethodImpl edges connect
slot and implementation parameters independently of method names. Runtime and
boxing demands follow those bindings as well. Structural reflection defers
finite projections over symbolic types until existing or later bindings supply
targets. Generic-argument vectors preserve positions and repeated arguments;
interface enumeration follows the base and inherited-interface closure.
Symbolic assembly enumeration stays within each bound owner's module. Deferred
nested and interface lookups conservatively cover the owner's original nested
or inherited-interface definitions without narrowing by the requested name.

The shared `ReflectionApis` and `ReflectionSummary` select each site's metadata
rows and bodies. Unknown type selection keeps all stripped types' metadata and
member rows. Unknown member selection keeps rows on all metadata-reached owners,
including owners discovered later through signatures. Neither scope adds bodies
or runtime state. ILDiet's retained bodies must contain every body `Compilation`
admits. In a body that instantiations share, `Compilation` knows nothing that comes
out of a type parameter, so ILDiet narrows an attribute filter, or overloads by their
number of parameters, only by types that tokens name without one. A metadata-only
method becomes a marked throwing stub; admitting it is
an `InvalidOperationException` naming the method. Property rows retain their
independent accessor selection, including an intentionally accessorless row;
replayed preservation cannot invent an executable accessor. On ordinary,
open generic and closed generic types, `TypeInitializer` and constructor or
member lookups can expose the declared static initializer as a `ConstructorInfo`
whose `IsConstructor` is false. A metadata-only selection retains its declaration.
The target-taking `Invoke` overload initializes a closed owner once and returns
null. Invoking an open owner's initializer or using the allocating overload throws
`MemberAccessException`.

Reflection-produced boxes from fields, invocation results and by-reference
arguments normalize nullable and by-reference payloads before requesting runtime
dispatch. Summary object types also unwrap nullable boxes before member lookup,
including generic payloads forwarded through symbolic bindings. Non-generic
array searches request dispatch for recorded element types.
Runtime array factories, whose arrays the shared collection wrapper reads as boxes,
and runtime-handle boxing also cover metadata-retained value layouts. `new T[n]` in
a generic type whose methods reflection runs is such a factory, and so is an
`Array.CreateInstance` that a lookup can select. `Compilation.ImpliedReceivers`
decides that per instantiation, so ILDiet applies a constant name to System.Array
for every receiver but a `typeof` without type arguments. The conservative closure
promotes value types without widening reference-script registration.

Analysis is monotone and never mutates Cecil IL. After closure, a frozen plan
validates retention and registry decisions before applying changes. Writes go to
an immutable generation; atomic replacement of `ildiet-result.xml` publishes it.
The versioned protocol carries ordered assembly paths, modes, content hashes,
contract digest, fallback and deterministic counters. The driver validates
identities, order, hashes and publication state before loading only that output
set. Reference discovery cannot reintroduce original DLLs afterward.

ILDiet shares `PreservationReader` with the transpiler. Its effective descriptor
exports original attribute and linker rules as signatures; backend and reflection
roots remain contract entries rather than synthetic preservation. The expansion of
a member-wide rule marks the `[ConstEval]` methods it lists as declaration-only, so
only a rule naming one fails. Cut selectors
requiring generic specialization retain original bytes and defer validation to
`Compilation`. A deterministic graph-budget exhaustion copies the complete
resolved set byte for byte. Invalid input and broken invariants fail instead of
publishing a partial analysis. Cecil is confined to the companion.

The backend receives original paths and project options through
`ConfigureILDiet`. Its policy declares rewritable assemblies, type and method
roots, conditional member roots, suppressed seeds, registration attributes and
constructor registries. The protocol carries these declarations without engine
names or resource parsing in the transpiler or ILDiet. Verified per-assembly
registry modes and fallback enter `TranspileOptions` and backend diagnostics;
these states never control emission decisions.

For the .NET-module backend, `GodotProjectScripts` matches `ScriptPathAttribute`
metadata to project resources before stripping. It scans all project scenes and
resources, resolves autoloads and UIDs, recognizes static GDScript C# references,
and reads uncompressed binary dependency tables without decoding payloads.
Static path literals also contribute roots through GDScript constants, including
raw and triple-quoted strings. Ordinary and triple-quoted strings share decoding
of control escapes, Unicode escapes and backslash line continuations before path
and UID resolution. Unicode decoding validates hexadecimal digits, code-point
range and surrogate pairing; raw strings leave Unicode escapes literal. Unknown
resource formats, unresolved dependencies (including UID literals), invalid
escapes or unterminated strings retain scripts associated with the affected
project with a diagnostic. Missing project information retains all user Godot
types. Ignored and generated directories cannot contribute roots.

User Godot descendants do not inherit ILDiet's default public-member or
static-constructor seeds. The backend nominates compiler-generated nested helpers
and the SDK's `MethodName`, `PropertyName` and `SignalName` helpers by their
metadata and helper-base ancestry. Handwritten nested .NET types retain the usual
seeds; keeping such a type also keeps its enclosing script. A surviving descendant
retains its own
engine-callable members. Script-registration type arrays are filtered after
reachability to runtime-used types. Metadata and reflection roots alone do not
add script registrations. The GodotSharp constructor registry defers recognized
factory edges until runtime or explicit roots establish retained wrappers. It
keeps factories without compatible retained ancestors and drains their new
dependencies to a fixpoint. A frozen plan redirects eligible entries while
preserving engine class-name keys. Unknown factory shapes remain conservative.
The backend shares its native bootstrap root declarations between ILDiet and
emission, including synchronization, exception reporting and interop layouts.
When `--trim-godot-classes` is enabled, emission-stage reachability evaluates the
actual type constructed by each factory, including factories already redirected
by ILDiet. A further redirect preserves the registration key and selects a
retained ancestor factory. Explicit reflection roots and preservation rules
retain concrete wrapper factories as well as their requested metadata. ILDiet
does not enable or suppress this pass. Reflection trimming and shared
generics likewise depend on their own options, not the ILDiet result.

With High, `Compilation` admits bodies from explicit roots: the entry point,
preservation rules, non-framework `<Module>` initializers, `[UnmanagedCallersOnly]` methods,
patch import roots, and the backend's `AdditionalRootMethods`,
`ExternallyAllocatedClasses` and attribute-read owners. From there a body enters
only through a static edge, the used-slot and allocated-type dispatch closure,
the bounded runtime-support closures below, or a recognized reflection site. A
public member is not a root, and any other `.cctor` enters only through
preservation or through `ReachCctor` on a use of its type. For a precise-init
(non-`beforefieldinit`) type the uses include every call trigger
`ResolveInitializerTriggerClass` sorts out of a call token (a static method, an
instance constructor, a value type's instance method), a constrained call that
runs a value type's own method, an `Object` override included, or a static
virtual implementation, a pointer to a static method, and a root or preserved
member declared on the type (`ReachRootInitializer`). The interface a constrained
static call names is not a use: the body that runs, the implementation or the
interface's default, triggers its own type. Reaching any member that
`Compilation.IsInitializerTrigger` holds for (those shapes and an interface's
default method) reaches its type's `.cctor`, because the member's compiled body
runs the `__ensure` guard at entry: every route into the body, a continuation,
runtime slot or lowered call included, triggers. A reached `.cctor` also runs
behind the guards that call and static-field sites emit. Taking a method address or
binding a delegate retains its initializer but does not run it: the callable entry
guards it when invoked, including synthesized P/Invoke forwarders and cut stubs.
A call site's guard follows its argument evaluation, so the arguments' side effects precede the
initializer as in .NET, and a shared body that would need a placeholder owner's
guard taints.
An entry with no IL call site (the entry point, an emitted construction, a
reflection row's initializer hook) guards the initializer it triggers before
entering, and `CppEmitter.InitializerGuard` asserts that reachability reached it. Only
non-framework module initializers run in the startup pass, ordered by
assembly-reference depth. A failed initializer caches a `TypeInitializationException`
whose `TypeName` identifies its TypeDef and whose `InnerException` retains the
original failure. Compiled and interpreted guards throw the same cached wrapper on
the first and later triggers; reflection invocation adds `TargetInvocationException`.
Console startup runs that pass inside main's
unhandled-exception handler: a failed initializer prevents Main from running, and a
shared-library entry returns failure to its host. Hosted backends instead report each
failed module and continue, including the .NET-module backend's deferred pass.
Unhandled diagnostics include inner exceptions and any captured managed traces.
Reflection
admission lives in `Compilation.ReflectionTargets.cs`: `ScanBodyForGenerics`
resolves each reached method's `ReflectionSummary` in that method's own
instantiation, and each live site selects what its known operands name, per
alternative of a joined operand. A resolved value keeps its alternatives
distinct, so a chain of lookups grows only with the distinct members it names,
and a value or an application whose alternatives pass their bound becomes
unknown with a reason, as any operand admission cannot follow does. Each finite
argument-array alternative contributes its tuples beside an unknown remainder;
null arrays and elements contribute no tuple. An unknown binding-flags
alternative selects under every visibility, storage, `FlattenHierarchy` and
`IgnoreCase`; a method
or constructor lookup with a `Type[]` operand keeps, for each known tuple, the
overload `DefaultBinder.SelectMethod` returns, or every candidate when the
binder finds the tuple ambiguous or the model cannot rank it; a property lookup
narrows by its index types and return type to what `GetProperty` returns for
some alternative (`KeepPropertyChoices`). Those filters also constrain template
eligibility, executable selection and static fallback. `GetMember`,
`GetDefaultMembers` and `InvokeMember` read a trailing `*` in a name as a
prefix, as .NET does, and `GetMember` keeps only the member kinds its
`MemberTypes` operand names. An accessor read without `nonPublic`, such as
`GetSetMethod()` or `GetAccessors(false)`, selects only public accessors. Lookups
with a known receiver but a runtime member name consider every name of the
requested kind and binding flags, narrowed by a supplied signature. A runtime-backed
generic type can supply eligible method rows from its declarations even if no call
has yet named the method. A lookup alone keeps descriptions, not executable bodies;
a later invocation or access selects from those candidates. Lookups and enumerations
keep the rows they list, generic method definitions included, however their result is
consumed. The keep-set always includes the owners of
recognized member lookups, enumerations and attribute reads. It also includes
explicit roots, delegate binding requirements, runtime generic templates used
by the program, and the kept owners' bases and interfaces. Conservative adds
application types, broadly referenced types, and owners seen only in type
identity queries; Aggressive leaves those out unless another rule keeps them.
At any level, a kept table answers from retained rows, as IL2CPP does:
outside the application a method nothing reaches can be absent, also from
inherited walks. This keeps libraries reflecting over run-time types working.
A backend can also name static fields its runtime looks up by exact name
(`BackendAllocationRoots.NamedStaticFields`). An owner outside the keep-set then
keeps, of its field rows, only those declared under those names, and the
initializer that reading one runs stays reachable.
Already-retained open definitions can still expose member rows. Known open
member queries also retain their definition's ancestry; known type formation
retains the constraints it needs, not the whole member table.
`InvokeMember` records each owner because its runtime binder searches their
metadata; an empty
or `[DISPID=0]` name selects the owner's `[DefaultMember]` name, or `ToString`
when none is declared. A property or event found on a base of the reflected
type associates none of its private accessors, as `RuntimeType` does. A resolved constant
`Type.GetType` or `Assembly.GetType` name emits the type's identity, never its
bodies or initializer. The reflection trim level controls its member tables;
a closed generic name forms as
`MakeGenericType` does. A nested generic argument name served by a runtime
template closes to its exact identity only after its constraints are proved.
A qualified name searches its assembly by simple name
and then where that assembly forwards the name, a framework facade the load set
omits standing for CoreLib, and array modifiers of any rank apply. Nested lookups and listings retain
selected definition identities, including non-public and generic declarations,
without retaining their executable bodies. Nested tables carry those existing
handles; visibility and arity come from their metadata. Closed generic owners
list the same nested definitions as their open owner, and the public declaring-type
query recovers that retained owner from its nested table. An
assembly-scoped `ignoreCase` lookup of an ASCII name without generic arguments
folds ASCII case; any other `ignoreCase` name, a name matching several types and
a by-ref or pointer modifier are unknown. Each known assembly receiver is a
separate search scope, with unknown remainders kept beside known targets.
Unscoped lookup keeps the ordered caller/CoreLib fallback. An array type
projects its element type's assembly. An assembly listing hands out each generic
definition as `typeof(G<>)` does, and a runtime-instantiated type's
generic arguments, definition, base type and assembly project from its template
and argument tuple. For ordinary attribute rows, an instance read reaches
constructors and named setters only on known owners. An unknown owner reports
an unrecognized site without selecting new providers. Metadata and identity
retained through ordinary inventory, copied-IL closure or explicit preservation
remain available. In a program that reads attributes, a user type that the image
only names keeps its rows too: a data read answers from them, and an instance
read refuses one whose constructor is not retained. A data read reaches no
constructor or setter.

The Serializable, NonSerialized, In, Out and Optional flags supply argument-free
attribute rows on retained user metadata. A type's Serializable marker needs
only its identity, including for opaque library types and enums. A known
provider selects its markers through the query's filter. On an unknown
provider, an exact marker filter identifies the CoreLib marker directly.
An unfiltered read, a forwarded filter or an Attribute or Object filter in
user code can also select markers named by reachable user code. Such instance
reads in any assembly require factories for all selected markers, including
those first selected by data reads. No provider scan is needed.

Named delegate binding and a method group's `Delegate.Method` share selection
for known receivers, including objects and runtime templates. They search the
full base chain at every visibility, bounded only by name, case and delegate
`Invoke` arity. A known `Type` target passed to `Delegate.CreateDelegate` by
name also carries the CoreLib `AllMethods` parameter contract, including
private base methods. Attribute reads use the selected member identity. A delegate
bound to a `MethodInfo` reports that row, normalized to its declaring type,
whatever override its receiver runs.
`MethodBase.GetMethodFromHandle` and `FieldInfo.GetFieldFromHandle` read the
member that the `ldtoken` before the call names, as C# writes for each member of
an expression tree, and return the handle a lookup by name returns. The token is
exact, and the tree can carry the member to code that no analysis follows, so the
site keeps that one member callable whatever its body does with the result; an
accessor also keeps the property that owns it. A body whose token depends on a
type parameter is not shared. Any other member handle is null and refuses, and so
does a member whose row the image cannot carry, both with
`PlatformNotSupportedException`.
Invocation, field and property access, event subscription, delegate binding,
construction and attribute instantiation reach the selected bodies, boxes and
type initializers; a constant field's access reaches no initializer, and a
construction whose flags set no lookup bit (`0xFF`) selects as
`Public | Instance`. The argument-array overloads of `Activator.CreateInstance`
that take no flags supply `CreateInstance | Public | Instance`. Constructor
binding through `Activator`, `Type.InvokeMember` and `Assembly.CreateInstance`
uses the invocation flags when the supplied and formal argument counts differ.
`OptionalParamBinding` allows omitted trailing parameters with defaults. A
trailing parameter array accepts a compatible array by identity or packs the
remaining arguments into an array of its declared element type. Passing
arguments to a selected vararg constructor with no fixed parameters throws
`NotSupportedException`.
A `DynamicallyAccessedMembers` annotation on a `System.Type` or `TypeInfo`
parameter applies its member mask to each statically known closed type passed
at a reachable call. For recognized CoreLib `Activator.CreateInstance(Type, ...)`
overloads, the construction site supplies the constructor demand using the
binding flags and argument count. ILDiet retains the definitions and bodies
needed by the transpiler. Both match the attribute by namespace and name, including
compatibility definitions in libraries. Unknown type arguments add no roots.
The same selection applies to a statically known closed type returned from
an annotated method or stored in an annotated field. A Type property annotation
supplies the getter return and setter value contracts and applies to stores to
its compiler-generated backing field. Like ILLink, an explicit nonempty mask
on any of those slots takes precedence over the property mask. A value not
resolved at the write site adds no roots. Reading an annotated Type field does
not prove its stored value reached a member mask. Execution diagnostics for a
member obtained from that field keep the warning and point to the store's
contract instead of asserting that the method body was stripped.
The mask selects constructors, methods, fields, properties, events, nested
types and implemented interfaces with ILLink's visibility and inheritance
rules. `PublicParameterlessConstructor` selects only the public default
constructor. The `WithInherited` flags extend selection to the declaring
base types, including their private members where requested. Selected
properties and events keep their accessors. A selected nested type keeps
all its members. `All` recurses through nested types, base types and
implemented interfaces. Each selected nonliteral static field keeps its
declaring type's initializer under the first-use guard.
Constructing a custom attribute applies the same mask to closed `Type`
values in annotated constructor parameters and named properties, including
inherited setters. Reading an attribute row as metadata does not apply its
constructor or setter contracts. `TypeDescriptor.GetConverter(Type)` on a
known type admits its selected Type-valued framework converter attribute
without admitting other framework attributes. In ILDiet, a symbolic generic
instance can select that row because the row belongs to its type definition.
`RuntimeHelpers.GetUninitializedObject` allocates a known type without invoking
an instance constructor. It reaches the precise-init initializers on the base
chain. Its annotated `Type` parameter keeps instance constructors callable
through reflection. An unknown operand reports with a constructor remedy.
Generic type and method parameter annotations apply the same masks to the
concrete arguments of reachable uses, including method and field signatures
and their base types and interfaces. A recognized `MakeGenericMethod`
applies the mask when it forms a closed method. A runtime template applies
the masks to a known argument tuple at each projected base. Canonical
sharing keeps the obligations of each concrete user. A placeholder or an
unused definition supplies no concrete use.
A class or interface annotated with `DynamicallyAccessedMembers` contributes
its mask to each reachable, statically known type assignable to it, including
itself. Masks from the base classes and implemented interfaces combine, so
reflection through `GetType()` can use the selected members on the runtime type.
A constant-name `GetNestedType` on a known owner applies the selected nested
type's mask. For a closed nested type identified by a constant type name or a
`typeof` token, `DeclaringType` exposes the members its declaring type requests.
An image that reads `DeclaringType` or `ReflectedType` has a handle for the type
around each of its nested types. Where nothing else uses that type, the handle
carries its identity, formal parameters and ancestry, and a query for its members
refuses. A nested type whose enclosing type is unknown refuses `DeclaringType`.
A `DynamicDependency` on an application or library constructor, method or
field is followed only when its source is reached. Both the transpiler and
ILDiet decode the attribute by namespace and name, including library-local
definitions. A dependency selects a relative documentation signature on the
declaring type or the specified target, or reuses the member-mask rules on
that target. A selected nested type uses the full member-mask closure, and
selected members keep their owners' reflection metadata even when tables are
trimmed. Reading the attribute as metadata does not activate the dependency.
Unresolved targets issue diagnostics without adding roots;
framework annotations are outside this contract.

A static, getter-only `bool` property without index parameters folds to
`false` when annotated with `[FeatureGuard(typeof(RequiresDynamicCodeAttribute))]`.
A `FeatureSwitchDefinitionAttribute` on the same property gives the named
switch precedence, so the getter keeps its implementation.
The annotation and its type argument match by namespace and name, including
compatibility definitions in libraries. Reachability and C++ emission use the
same verdict when a call to the getter directly controls a branch, including
calls across assemblies.

The input assembly and reachable libraries outside the target framework activate
their `ILLink.Descriptors.xml` manifest resource. Its direct type and namespace
selectors refer to the containing assembly. An explicit assembly selector matches
a loaded assembly's simple name case-insensitively. Type selectors use full names
and follow type forwarders. Method signatures use ILLink's spelling for array
bounds and custom modifiers. An exact namespace selector keeps its types and
their nested types. Without an ILLink feature setting, an element with a feature
condition applies only when it specifies `featuredefault="true"`.

ILDiet records each active descriptor's resolved targets under its owning
assembly. Replaying those targets preserves their full names and requires the
owner to be reachable. A selected target in another assembly can activate that
assembly's descriptor in turn. Raw compilation applies the same rule to the
embedded resources. External `link.xml` retains its own schema and feature
switches.

Native tracing replaces the manifest generator for CoreLib's
`System.Diagnostics.Tracing.EventSource`, so retention skips the mask declared
on that type. Annotations declared on application event sources still apply.
Selections over generic definitions re-apply as new instantiations appear,
inside the discovery fixpoint and each compile round. `ReflectionSummary.cs`
interprets one method body over SRM and `ILDecoder`, and `ReflectionApis.cs`
classifies the API and its operand slots. Both are free of model types
and linked into ILDiet, so ILDiet and
emission classify the same overloads. A `box` whose token may name a reference
type passes the object through, so its `GetType` is the token's type only when
no type derives from it, and a box of `Nullable<T>` holds a `T`. An `isinst`
retains its operand alternatives, including unknown remainders, alongside a
possible null; `castclass` preserves its operand on normal continuation. A
`GetType` receiver whose value leaves its type open has its static type when that
is sealed. An invocation, construction or delegate binding lets its instance
escape and may write any element of its argument array back. `Object.GetType` on a
new SZ array keeps the allocation's element type independently of stores and
escapes.
`AsEnumerable` and `Cast` return their source; `Where` and `OfType` may also return
a list of any length with its elements at any position; `Delegate.Method` over an
`ldvirtftn` target a derived type may override is unknown; and folding `int32`
operands to a result outside the `int32` range is unknown. A summary renders
each shared term once, so its canonical text grows with its distinct terms.
Implicit `FirstOrDefault`, `LastOrDefault`, `SingleOrDefault` and
`ElementAtOrDefault` retain the generic element type's default alongside possible
elements. Raw signatures prove modeled CLI zero or null defaults; other defaults
remain unknown. Explicit defaults retain their supplied operand.
A variable that a lambda captures, or that lives across `await` or `yield`, is a
field of a compiler-generated type and holds the union of every store to it.
A union that passes a limit, or that mixes kinds such as a type and a string in an
`object` variable, is unknown, so a value that the body names itself is lost with it.
Where that happens with variables across `await` or `yield`, and wherever a list is
filtered, the sites of a second interpretation, which leaves those variables unknown
and the list whole, therefore select as well.
Captured fields retain their raw signature's modeled zero or null alongside
finite writes, including null array references. A later store does not prove
the field was initialized before an earlier read; unmodeled defaults remain
unknown.
A fresh array's unproven element default remains
explicitly unknown; an integral or reference element load proves that default
is zero or null.
Defaults published through a captured array retain their element tokens so a
later typed load can make the same proof without changing other alternatives.
Integral array and captured-field stores truncate to their storage width;
loads apply the instruction's or field type's sign or zero extension.
Captured arrays retain their semantic element type, and sequence reads and
copies observe normalized stored values. Unproved conversions remain unknown.
An allocation site that may repeat can represent several live arrays. Stores
at such a site retain possible defaults, including those published through
fields; a write to one instance cannot initialize another. Sites proved not
to repeat keep exact values when every path writes the slot before use.
Sourced and copied arrays follow the same non-repeating write rule, tracking
Call/Callvirt repetition alongside Newarr and retaining per-slot and wildcard
writes over their base sequence. Consumers prune elements whose slot every path
since allocation overwrote while preserving unstructured or unknown bases and
layered symbolic generic-argument writes up to the target arity.
Repeated sites snapshot element values instead of layering write histories, so
copy loops do not exhaust the alternative budget through historical nesting.

A `MakeGenericType` over a known tuple takes an existing instantiation. A
type-level member contract requires a static instantiation when the tuple
satisfies the constraints. Other known tuples use the
definition's runtime template while `TemplateMayServe` finds that a clone can run
what the sites select on it, else a static instantiation when the constraints
admit the tuple, else a ClosedGeneric diagnostic. Definitions with a type
initializer cannot supply a runtime template. A known tuple for such a definition
uses a closed static instantiation; invoking a precise-init static member retains
that type's initializer and enters its first-use guard. For unknown arguments
outside the template surface, supply a closed AOT instantiation with the
selected body or explicitly retain a supported definition for interpretation.
A body that runs, binds, constructs or instantiates through an operand depending on the class type
parameters cannot serve a clone, which applies the body's sites only in the
placeholder context, so such a request takes the static instantiation, whose
exact context resolves them; a template body's sites report from the placeholder
context while planning retains the body. A clone may be built from any
placeholder level row of an eligible template, so a base definition with no
template of its own is served too. Lookups and member enumerations on a clone
select on every placeholder level, with the selected fields' types and members'
attribute rows; field type effects obey the metadata selection's visibility,
`DeclaredOnly` and hiding rules. Template metadata, eligibility, executable
selection and static fallback share singular lookup hiding rules, including
after `MakeGenericMethod` projection. Parameter listings follow the selected
method or constructor.
Its interfaces, its nested types and a known tuple's arguments list too, and
any other listing of a clone or of its members is unknown.
Member type projections retain fixed types through the selected metadata views.
`GetInterface` and `GetInterfaces` on an open definition project fixed interfaces
without forming an executable owner; interfaces depending on the definition's
type parameters remain unknown. Each owner, name and `ignoreCase` alternative
is a separate interface lookup, and a definitely ambiguous lookup selects no
interface. An undecidable match remains unknown.
`MakeGenericMethod` on an open declaring type retains detached method metadata
for attribute and signature reads without forming an executable owner or body.
Any projected signature containing a detached generic view remains unknown to
executable admission.
Finite known argument alternatives keep their ordinary selection even when another
alternative is unknown. Unknown arguments add no executable candidates from
existing instantiations or runtime-template members; bodyless template identity
planning remains available. Independently reached or explicitly preserved bodies
remain usable. A receiver the summary cannot name as a definition, or one only
the runtime models, reports ClosedGeneric at the site.
Every eligible template level enters the emitter's identity and layout closure,
including a metadata-only library level used as a clone source. Registering that
metadata, including types named only by member signatures, does not allocate a
receiver or reach its used virtual slots. A selected or preserved instance
constructor admits that level's allocation and dispatch.
Forming a type admits no body: a template's constructors are reached only for a
construction a site selects, and its other members only for a selected
invocation or binding, on every placeholder level of the definition, a virtual
row reaching each deriving template's override (`ReachAskedTemplateMembers`). A
preservation rule on a generic definition's member joins the same reach, one
shared body per level and no closed instantiation, in a library definition as
in an application one; a bodiless template row a clone could run sets its
method row's `preservable` field, so its refusal names that rule, and an
override row a clone cannot run refuses with the closed-generic remedy.

A live site with an unknown operand selects only what is known, an unknown flags
value standing for the flags superset above, and records one diagnostic, as does
a generic instantiation that no template serves and whose constraints cannot be
decided ahead of time; the driver prints each with its remedy and writes it to
`reflection-unrecognized.tsv`. A site several instantiation contexts report is
one row merged from what each asks, with the least kind, the reasons in ordinal
order and a fix that preserves every owner, and rows sort on every printed
column, so neither reach order nor the first context decides the report. A
diagnostic describes the site, so a preservation
rule that covers its target leaves it in place. `ReflectionFixText` names the
member when the lookup names it exactly and the whole type only when the member
is unknown, XML-escaping every name it splices; a closed-generic remedy names
the instantiation statically, since a definition's preservation rule never mints
a closed instantiation, and one over a definition the runtime models as one type
for every instantiation constructs the closed type directly instead. The
reflection capability bits switch on emission machinery (invoker thunks,
constructor signature rows, delegate-invoke rows, late-bound dispatchers and
rgctx prologues) and never admit a member body by themselves.

Core invariants:

- **Explicit vtables** (no C++ `virtual`): dispatch goes through the
  `Dn2CppTypeInfo` at the head of every object. Outside shared bodies, a
  `callvirt` to a `final` method or on a sealed type calls the slot's reachable
  body directly after the null check, since no type, a hot-update patch's
  included, can put another body there.
- **The evaluation stack is single-assignment temporaries**, spilled to per-depth
  normalized variables at basic-block boundaries so control-flow joins agree.
  Promoted narrow-enum arguments normalize to their CLI storage width on real-IL
  body entry, and local/argument stores use the same narrowing rule; the
  normalization happens in the body, not in the native ABI.
- **Generation is deterministic**: same input, same output. Nothing in the
  environment may change the C++ a successful transpile emits — the self-host
  fixpoint depends on it.
- **Non-generic array equality, reads of an array whose element type only the
  run time knows, and runtime-handle boxing retain conservative type sets**,
  without following call contexts or aliases. Array elements,
  boxed allocations and type tokens contribute candidates; runtime type factories
  also include closed value types discovered by emitted layout and metadata
  closure, while unemitted definitions remain deferred.
  This can retain bodies for types a search never selects. An unsupported value
  equality keeps its slot empty, and the runtime array-search guard reports
  `NotSupportedException` if that equality is actually needed. A read alone leaves
  out a struct with a field that has no comparison, such as a `ValueTask`, because
  the `Equals` that C# generates for a record struct does not convert over it.
- **Default value equality walks the declared instance fields** without
  retaining reflection metadata. It checks boxed type identity before unboxing,
  then checks the fields in order. A field's Object equality is used, not its
  typed `IEquatable<T>` implementation. Value fields are copied before invoking
  overrides; reference fields keep their reference, and nullable fields use
  null-or-value boxing semantics. Pointer fields compare addresses.
- **Explicit layouts use the same field walk.** Reads copy each field from its
  declared offset into typed storage, so unaligned reads and inactive C++ union
  members are not accessed as typed lvalues. Aliases count as distinct fields;
  padding does not count. Existing layout constraints, including the refusal
  of overlapping GC-reference storage, still apply. Equality does not require
  a hash body, and synthesized hashes use the corresponding member semantics
  without promising the CLR's numeric hash.
- **GC policy stays in CoreLib IL.** Collection overload validation, logical
  generation queries, memory-query stabilization, pause-duration wrappers and
  full-GC notification validation retain their managed bodies. Their native
  leaves use the collector's whole-heap collection, accounting and pause clock.
  Boehm has a single logical generation; full-GC notifications are unavailable.
  The private CoreCLR `RunFinalizers` worker retains a callable signature but
  throws `PlatformNotSupportedException`, including reflection invocation.
  It cannot become a second consumer of dn2cpp's finalizer queue.
- **Unsupported allocation capability is independent of retention.** The exact
  sealed CoreLib `Gen2GcCallback` type carries a permanent activation refusal
  bit in full metadata and minimal type handles. Reflective construction,
  uninitialized allocation and imported interpreter `newobj` refuse before
  allocating the target or registering its finalizer. Static `newobj` refuses
  during transpilation. Retained constructors and finalizer have explicit
  throwing bodies; `Register` remains a no-op, not Gen2 notification support.
- **Publishing a managed reference orders the referent's initialization.**
  Heap and static assignments use release ordering, including stores through
  byrefs and copies of reference-bearing structs. The release follows any
  conversion that constructs a managed wrapper. A collector write barrier
  dirties the destination after the store and can disappear when incremental
  collection is disabled, so publication ordering is independent of it.
- **Private Buffer reference moves use the collector's write barrier.**
  `BulkMoveWithWriteBarrierInternal` and its batching sibling accept only the
  CoreLib byref-byte and native-unsigned byte-count signature. Both lower to
  `dn2cpp_gc_memmove_refs`, preserving overlap and reference publication without
  adopting CoreCLR's batching/polling protocol.
- **Non-generic CoreLib GCHandle equality uses its opaque handle-cell identity**,
  including comparer and structural-field paths. Copies compare equally; separate
  handles to the same target do not. Equality and hashing use the existing token
  conversion without reading the target or managed field layout. Hashing matches
  the existing native GCHandle hash operation, not CLR numeric hash values.
  Allocation, freeing, lifetime policy, generic handles and ordering are outside
  this contract.
- **Typed CoreLib GCHandle<T> uses the existing strong handle cell.** Constructors,
  Target, IsAllocated, Dispose and token conversions lower at call sites; direct,
  constrained and boxed equality compare the cell identity. Boxed IDisposable and
  IEquatable calls use typed interface thunks, and disposal clears the receiver's
  own copy. The zero token is an unallocated typed handle: disposal is a no-op and
  Target throws NullReferenceException. Tokens remain opaque, caller-managed
  lifetime values. Taking a typed member's address is refused; a lambda can call
  it instead. No managed field layout or new runtime ABI is involved.

### Compile-time method evaluation

`[Dn2Cpp.Runtime.ConstExpr]` and `[Dn2Cpp.Runtime.ConstEval]` opt direct calls
into evaluation during the reachability scan. Arguments must come from adjacent
literal loads, integer conversions or earlier folds. If control can enter between
an argument load and the call, the preceding literal alone cannot prove the
argument value. A successful fold replaces the argument loads and call with an
integer constant. Emission must apply the same replacement at the same IL offsets
so the call contributes neither a body edge nor a string literal load.
Dependency annotations on the folded method and any evaluated helpers still
retain their targets.

`Compilation.TryEvaluateConstant` interprets a bounded subset of IL without
running application code on the host. Integer arithmetic uses CLI stack widths
and string access reads UTF-16 code units. Marked static helpers share the
evaluation budget. A call that must run a type initializer or acquire a monitor
cannot be folded. Unsupported operations, exceptions and exhausted budgets leave
a `[ConstExpr]` call intact. A `[ConstEval]` call requires a result, and the
method has no runtime body. Requesting one through a delegate or a preservation
rule naming the method is an error. Reflection and member-wide retention,
including link.xml type rules and Godot binds, keep
only its declaration. Invoking it reflectively throws.

BPI patch conversion (`--emit-patch`) shares `ILDecoder` branch normalization and
offset indexing with the AOT evaluator. It emits ordinary patch code for supported
`[ConstExpr]` methods and rejects `[ConstEval]` methods and calls in the patch
assembly. Referenced assemblies run natively in the base, which folded their calls.

### Runtime IL conversion

`--runtime-il` roots `PatchConverter.ConvertRuntime` in the base. The CLI adds
the matching transpiler assembly to the load set. The converter's own static
dependencies follow ordinary reachability. File and in-memory patches bind to
the same retained metadata and invokers. Preserve imported members with
`link.xml` or `[Preserve]`. For `--hotupdate-refs`, ILDiet keeps the named
definitions and argument types, then the transpiler roots the selected AOT
specializations. A type root includes its members. A method root selects a
name and, for generic methods, its method arguments.

After ILDiet, each `--retain-il` selector projects a single definition into
a PE with the signatures, constraints, locals, exception regions and scoped
references needed for substitution. The source table pairs those bytes with
the base module's definition handle and member tokens. A retained source
carries no request to instantiate a particular closed tuple.

`Compilation.ReadPatch` builds the ordinary model from PE bytes in a closed
context and follows local calls. The CLI and the AOT converter share
`PatchConverter.Bake`, `AbiContract` and `BpiWriter`. Only the CLI drives file
I/O. The generated initialization code registers a typed conversion callback
and the part of the ABI manifest that the converter can consume. Both modes emit dispatch
layouts and N2M trampolines for retained non-generic interfaces and unsealed
non-generic base classes.
Closed generic types can be import targets, but a patch cannot derive from
or implement them. The ABI hash covers the emitted base. The native loader
binds and validates the concrete image before publishing a patch or attaching
private rows to a closed definition. See [the BPI contract](BPI-FORMAT.md#in-memory-conversion).

### Reflection.Emit

`--runtime-il` also makes `AssemblyBuilder`, `TypeBuilder` and `DynamicMethod`
run. The managed engine behind `PersistedAssemblyBuilder` records the
definitions and encodes their IL. `CoreIntrinsics.s_runtimeEmitBodies` routes
the CoreLib members that would enter the CoreCLR VM to `RuntimeEmit` in the
converter's assembly. Every other image keeps this surface cut.

A type is usable as soon as `CreateType()` returns, so each top-level type, with
its nested types, is an image of its own, and so is each `DynamicMethod`.
Creating the enclosing type therefore completes the builders nested in it.
`TypeBuilder.Module` is the private module of that image, and a second type
defined on it is refused. Members are looked up on the type that `CreateType()`
returns: a completed builder still answers with builders, and invoking one
throws. Emitted IL binds its operands by the live `Type`, `MethodInfo`,
`ConstructorInfo` and `FieldInfo` that the program passed to the generator, not
by name. A type that is still a builder binds a handle that `CreateType()`
completes in place, and a member of one resolves when an instruction first uses
it. An image is never unloaded, so `RunAndCollect` behaves like `Run`.

Builders are managed classes derived from `Type`, `MethodInfo` and the other
reflection classes, while a compiled type or member is a runtime handle without
a vtable. In an image that allocates such a class, a reflection member tests its
receiver for a vtable first (`CoreIntrinsics.ManagedReflection.cs`).

What generated code calls is what its generator looked up, and no analysis
follows a member from the lookup into the IL. A module outside the framework
that references `ILGenerator`, `DynamicMethod` or `TypeBuilder` therefore keeps
callable every member that its recognized reflection calls select, and `typeof`
of an interface there keeps all of its members. A type known only at run time
needs `link.xml` or `[Preserve]`, as for `MethodInfo.Invoke`, and a member
without compiled code throws what `Invoke` throws for it.

Emitted types are non-generic classes, whose code holds the structs and enums of
the image as values. Defining a generic type or method, a value type, an enum,
an interface or a delegate type throws `NotSupportedException`. So do literal
fields, `calli`, varargs, P/Invoke, `localloc`, unmanaged pointers, `cpblk` and
`initblk`, by-ref-like values, creating or indexing a multi-dimensional array,
`ldtoken` without the `Type.GetTypeFromHandle` or
`MethodBase.GetMethodFromHandle` that consumes it, reading the custom
attributes, modifiers or parameter defaults of an emitted member that has some,
and emitted code that calls a reflection member on a builder or on a reflection
class of the program, that calls `IFormatProvider.GetFormat` on a culture or a
number format, or that uses a generic method or a member of a generic type
closed over a builder. A type can implement one generic interface with several
type arguments, but generic code that some of them share (reference types, or an
enum and its underlying type) cannot tell the implementations apart, so that
call throws too. `CreateType()` refuses a type that inherits several default
implementations of one member, where .NET throws at the call. The managed
generator refuses a constructor as the operand of `ldtoken`.
`Expression.Compile()` and the DLR stay cut.

The runtime identifies an assembly by its simple name. Dynamic assemblies of one
name are therefore one `Type.Assembly`: its `GetTypes` lists the types of all of
them, and its `GetType` refuses a name that two of them define.

## 2. Modules and the core⇄target contract

| C# project | Role |
|------------|------|
| `src/Dn2Cpp.Transpiler` | Pure-.NET core: `Compilation` / `MethodCompiler` / `CppEmitter` / `Model` / `ILDecoder` / `SignatureProvider` / `CppTypes`. Ships `ConsoleBackend` |
| `src/Dn2Cpp.Godot` | GDExtension backend: `GodotBackend : IEmitBackend`, `GodotCallIntrinsics : ICallIntrinsics` |
| `src/Dn2Cpp.DotnetModule` | Godot mono-module backend: transpiles a real Godot.NET.Sdk game against the **real** `GodotSharp.dll` and emits the `godotsharp_game_main_init` export the engine loads as a NativeAOT-style drop-in |
| `src/Dn2Cpp.Cli` | Composition root. `--gdextension` → `GodotBackend`, `--dotnet-module` → `DotnetModuleBackend`, else `ConsoleBackend` |
| `src/GodotSharpShim` | The "fake GodotSharp": a **reference assembly that gets transpiled**, generated from `extension_api.json` by `BindingGenerator`, API-compatible with Godot.NET.Sdk. (`System.Linq` needs no stand-in; the real BCL assembly transpiles as-is) |

The core knows nothing about Godot: no `Godot.*` name appears in
`src/Dn2Cpp.Transpiler`. Target-specific behavior enters through **two hooks**.

### `IEmitBackend` (`src/Dn2Cpp.Transpiler/IEmitBackend.cs`)

Four required members; the rest default to "none", so a new backend overrides
only what it needs.

- `RuntimeHeader` — the header generated TUs include.
- `CallIntrinsics` — the `ICallIntrinsics` instance, or null.
- `EmitEpilogue(CppEmitter, StringBuilder, IReadOnlyList<MethodInfo> cctors)` —
  the tail (`main`, the registration tables, the mono-module entry export);
  `cctors` are the module initializers to run at startup, in dependency order;
  an engine entry the backend emits guards the initializer it triggers
  (`CppEmitter.InitializerGuard`).
- `ShouldSkipMethodBody(ClassInfo, MethodInfo)` — emit no body, for an engine
  shim whose calls the intrinsics replace inline.

Optional, with the invariant each exists for:

- `ConfigureILDiet` — declares managed stripping and external entry-point policy
  before model construction. GDExtension retains script descendants and public
  application exports; the .NET-module backend uses project resource roots and
  conditional script members while allowing GodotSharp wrapper removal.

- `WantsSyntheticBody` — hot-update base only: give a skipped-body method a real,
  invoker-compatible body rendered from the intrinsic's own call lowering.
- `HasPlaceholderBody` — body emitted but dead (every call site lowered inline);
  a hot-update base excludes such methods from the reflection fnPtr/invoker
  wiring, so a patch import fails loudly instead of binding the placeholder.
- `ExternallyAllocatedClasses` — types the target instantiates outside the C#
  call graph (Godot's ClassDB create-instance path runs no `newobj`), so their
  dispatch and ToString/Equals/Finalize wiring is not silently unwired.
- `AdditionalRootMethods` — methods the epilogue calls directly or the target
  enters by its own contract (GDExtension exports, script constructors), seeded
  as reachability roots; nothing else in an application is a root by being
  public. Called once, before the first reachability drain and so before
  `EmitEpilogue`: a backend may resolve and cache what its epilogue names, and
  the epilogue must not export a body this set omits.
- `AttributeReadClasses` / `AttributeReadAssemblies` — owners whose attribute
  rows the target's runtime reads in a registration walk no site names; their
  rows are constructed as a recognized attribute read would construct them.
- `AllocatedTypeRoots` — methods, attribute owners and static fields the target's
  runtime reads when an allocated receiver enters its bridge. An allocation cursor
  drains these demands after the initial seeds. The .NET-module backend uses this for
  code-created Godot objects and their user base classes, including nested types
  outside assembly script registration; unallocated siblings gain no bodies.
  Its bridge roots include the generated static-method dispatcher on each user
  level, which `ScriptManagerBridge.CallStatic` binds through `CreateDelegate`.
  It also names the `NativeName` field of each engine-class type argument of an
  allocated typed `Godot.Collections.Array` or `Dictionary`, which GodotSharp
  reads by reflection to type the collection.
- `CoversReflectionSite` — true when the backend's contract already retains what
  a reflection site in that caller can reach. It only reports an unrecognized
  site there as backend-covered; it changes no admission.
- `AdditionalBoundedMethods` — merged with the core BCL set by
  `Compilation.IsBoundedMethod`: subtree cut, call/`ldftn`/`ldvirtftn` sites
  neutralized. The address-of stub's shape is its **consumer's**, never the
  callee's parameter list — a delegate calls it `(target, <Invoke's params>)`, a
  vtable/interface slot `(receiver, <params>)`. Wrong is invisible on a flat
  native ABI and traps on wasm, where `call_indirect` carries a type immediate.
  See `MethodCompiler.FtnStubShape`.
- `CompactStaticDelegateRegistry` — nominates a generated constructor for
  straight-line registry compaction. The .NET-module backend nominates the
  GodotSharp wrapper registry. Only the exact dictionary-and-delegate shape
  is compacted, after ILDiet and wrapper redirection have selected each
  effective factory. The first addition keeps its initializer trigger;
  subsequent additions use the same delegate allocation, checks, GC work,
  and call lowering in source order.
- `CalliAbiType` — overrides a `calli` return's C++ ABI type when a target's
  native declaration is narrower than its managed signature. DotnetModule uses it
  for 4.7 GodotSharp core-enum returns; 4.8 uses the declared width.
- `DirectStaticDelegatePointerHelper` — permits a known SDK's generated
  collector to get the raw managed address of a static callback. Only a complete
  `Delegate.Method.MethodHandle.GetFunctionPointer()` chain with an unaliased
  temporary is folded. No general CoreCLR method handle is manufactured.

### `ICallIntrinsics` (`src/Dn2Cpp.Transpiler/ICallIntrinsics.cs`)

- `ResolveCall(MethodInfo callee, bool isCallvirt)` — select the C++ lowering of
  a call, or null for a normal managed call. Selecting neither emits nor throws:
  reachability also asks it for every method whose own symbol an address, a
  delegate, a reflection invoker or a retention sweep names, and a selected
  lowering becomes that method's body (`CompileIntrinsicCallWrapper`).
- `RefuseCall(MethodInfo callee)` — why a direct call is rejected (default null).
  An address of the member fails with the same reason; reflection leaves it
  without an invoker.
- `TryEmitCall(MethodCompiler, MethodInfo callee, bool isCallvirt)` — emits the
  selected lowering (arguments consumed, result pushed) or throws the refusal;
  false falls through to a normal managed call.
- `TryEmitNewobj(MethodCompiler, MethodInfo ctor)` — the same for `newobj`.

`TryEmitCall` gets **first refusal**, ahead of every core lowering including the
bounded-method neutralization, so the hooks compose: a backend can cut a body
with `AdditionalBoundedMethods` and still lower its call sites to something real.

> **Changing these two interfaces affects all three lanes.** Say so explicitly in
> the commit message.

The `MethodCompiler` API an intrinsic may use: `Pop` / `Push` / `Emit` /
`NewLocal` / `NewLocalArray` / `NoteReferencedType` / `NoteArrayElementType` /
`static Cast` / `static Signature`, plus the shared GCHandle lowering
(`EmitGCHandleAlloc` / `GCHVal`) so a backend forwarding its own handle wrapper
cannot drift from the core's `GCHandle` intrinsic. The backend-facing
`CppEmitter` surface is `EntryPoint`, `Classes`, `IsAppModuleClass`, `IsEmitted`,
`TypeInfoRef`, `SigProvider`, `ArrayElementTypes`, `HotUpdateBase`,
`EmitInitCalls` — checkable with `grep -o 'emitter\.[A-Za-z]*'` over the two
backend projects and `ConsoleBackend.cs`; run it when you widen the surface.

## 3. Key data structures (`src/Dn2Cpp.Transpiler/Model.cs`)

- `TypeDesc` — a type (Primitive / Class / External / SZArray / MDArray / ByRef /
  Pointer / GenericVar / Template). `Substitute(GenericContext)` substitutes type
  arguments, including function-signature children. Function pointers retain their
  convention, return and parameter types for structural generic identity while
  layout, native spelling and hot-update method ABI remain one unmanaged pointer.
- `ClassInfo` — a type definition: `Module`, `BaseClass`, `Interfaces`, `Fields`,
  `Methods`, `Vtable`, `GenericArity` / `Context` / `Completed`.
- `MethodInfo` — a method: `Module`, `Signature`, `Context`, `VtableSlot`, `Rva`.
  `MethodInfo.Emittable` is the single funnel from a method to the C++ symbol
  representing it.
- `Module` — one assembly, owning its `Reader` and handle maps (handles are
  unique only within a reader).

Members, signatures and field types are decoded **on demand**; read
*Transpiler invariants* in `AGENTS.md` before writing any walk over
`Compilation.Classes` that reads them.

## 4. Extension recipes (common changes)

### A. Adding an IL opcode — core lane

1. `ILDecoder` — register the opcode's operand kind (None/Token/Branch/…).
2. `MethodCompiler.Translate` — add a `case ILOpCode.Xxx:`, lower with
   `Pop`/`Push`/`Emit`.
3. If a runtime helper is needed, add a `dn2cpp_*` function under `runtime/core`
   and declare it in `runtime/core/dn2cpp.h`.
4. Add a minimal case to `samples/dotnet/HelloWorld`; green
   `./gates/build-and-run-sample.sh`.

Lowered intrinsics check the canonical `dn2cpp_type_type` object header before
reading `Dn2CppType::typeInfo` from a receiver or a `Type` argument, including
elements of `Type[]`. Managed `Type` subclasses have their own field layouts.
An intrinsic that needs the native payload throws `PlatformNotSupportedException`
for those objects.

The virtual `Type.GetNullableUnderlyingType()` returns the underlying argument on
a runtime Nullable type, including its interned formal on the open definition.
Managed Type subclasses use their own virtual slot. The CoreLib static
`Nullable.GetUnderlyingType(Type)` first checks the virtual
`Type.IsGenericTypeDefinition` and returns null for a generic definition.

The retained internal `Activator.CreateInstance(Type, bool, bool)` factory shares
parameterless constructor selection with the public native factory. Its booleans
remain `nonPublic` and `wrapExceptions`; constructor discovery does not depend on
the wrapping choice. Null Type arguments keep their named argument exception;
custom Type objects are refused before interpreting the native Type payload.
Default value creation uses normal Nullable boxing, while raw internal Nullable
reboxing retains its separate object representation.

When `Activator.CreateInstance` binds an empty argument list, `Static` includes
a declared type initializer of the requested visibility. Selecting a constructor
with no formal parameters uses normal parameterless instance construction, even
when only the initializer matched. Ambiguity between parameterless declarations
names the first match in metadata order. ILDiet records constructor declarations
before stripping so lookup can count them independently of their retained bodies.
An omitted instance constructor with an IL body can be preserved. A constructor
declared without an IL body reports that fact at invocation.

Loading a type token or resolving a type name checks initializer declarations
on the definition, its base types, array elements and generic arguments. A
malformed declaration raises `TypeLoadException` with the failing declaration
in `TypeName`. The class diagnostic includes its defining assembly, and an enum
reports `Method in an Enum.`. A constructed type checks base declarations
before its own declaration and type arguments. A name lookup fully loads the
open definition before resolving the supplied arguments. `Assembly.GetType`
propagates a load failure for either value of `throwOnError`.

The retained `RuntimeType.CreateInstanceDefaultCtor(bool, bool)` adapter checks
the instance for null before using that same factory with inverted `publicOnly`.
It never reads a custom Type payload or enters CoreCLR activation-cache machinery.
Receiver-based planning selects only parameterless constructors; an unknown
visibility flag conservatively retains both accessibilities, without changing
the runtime visibility check or rooting other constructor arities.
The nongeneric `RuntimeType.CreateInstanceOfT()` body uses the same instance
adapter with public-only selection and constructor exception wrapping fixed on.
Its receiver-based planning retains only public parameterless constructors;
value/Nullable boxed return policies remain separate from the public generic
caller's struct-construction path.
The retained `RuntimeType.CallDefaultStructConstructor(ref byte)` instead invokes
a public parameterless value constructor on caller-owned storage, without boxing,
zeroing or copying. An implicit constructor leaves that storage unchanged, including
ref-like values. Private default-constructor metadata survives stripping so absence
is never confused with inaccessibility. Receiver planning reaches execution and
initialization, not a box; unresolved value-type templates retain existing refusal.
The caller must provide sufficient storage. Null storage for an explicit constructor
is refused before dispatch as a native safety boundary; implicit no-op initialization
does not inspect it. This dynamic constructor dispatch is not an allocation primitive
and remains an opaque-dispatch boundary for NoAlloc.

The managed `RuntimeTypeHandle.GetActivationInfo` bridge requires CoreCLR-owned
allocator and constructor function-pointer ABIs. Its exact raw nested signature
routes to a catchable `PlatformNotSupportedException`, without checking arguments
or writing output references. The separate raw QCall overload keeps native import
binding authority. ActivatorCache and generic cache bodies remain real IL; this
boundary does not provide a working activation cache or fabricated VM pointers.
Supported public construction uses the native adapters above. Reflection's existing
byref-pointer invocation restrictions and exception-only NoAlloc policy remain.

The managed `RuntimeTypeHandle.ConstructName(TypeNameFormatFlags)` adapter first
validates the handle, then composes existing Name/ToString/FullName/AssemblyQualifiedName
helpers for modes 0/1/3/7. Unsupported flags and a null FullName/AQN result are explicit
native capability refusals, not claims about private CLR flag behavior. Public getters
keep their separate open/formal/function-pointer null contract. Existing metadata and
name-formatting limits remain; compound open generic definitions are not newly promised
for modes 3/7. The raw QCall overload retains its import policy. String construction
remains allocating for NoAlloc; boxed handles use the existing unbox/invoker ABI.


The retained `RuntimeTypeHandle.GetDeclaringType(RuntimeType)` bridge requires a
canonical Type object before reading its payload. Recorded formal parameters return
their typical declaring type; outer arrays and signature types have no enclosing type.
Ordinary nested types explicitly refuse because general enclosing-owner identity is
not represented. The hot nested flag, not absence of a cold nested table, distinguishes
this boundary from top-level null. Missing formal provenance also refuses. The public
MemberInfo declaring-type helper is outside this boundary; this is not nested-type parity. Returning
an interned Type follows the existing NoAlloc policy for cached reflection handles,
which does not promise zero cold initialization allocation.

The exact managed `RuntimeTypeHandle.GetIntroducedMethods(RuntimeType)` factory keeps
its real IL and nested value-type return. Its real constructor still enters the existing
GetFirstIntroducedMethod unsupported-VM boundary before any iterator is returned;
GetNextIntroducedMethod retains the same separate refusal. The copied-body traversal
preserves constructor and field dependencies. No null guard or empty iterator is
substituted for the factory, and public reflection rows are not CLR MethodDesc handles.
This enables transpilation through the factory, not private VM enumeration at runtime.

The retained RuntimeTypeCache generic-definition local helper reads its actual managed
owner field and requires a canonical Type header before payload access. Definitions
return the same owner; constructed types use the existing native definition identity.
Only successful lookup updates the real cache field, using the ordinary managed
reference-store barrier. The outer getter retains its existing-value shortcut, while
a direct local-helper call recomputes and overwrites even a populated cache. Null cache
and owner throw before writes; unsupported custom owners refuse. Invalid nongeneric
owners follow the native helper's safety policy, not claimed private CLR VM parity.
This does not implement CoreCLR cache construction or admit raw QCall handles. Returning
interned identities follows the existing NoAlloc policy, not a zero-cold-allocation claim.

The retained `CustomAttributeData.GetCustomAttributes(MemberInfo)` wrapper accepts
canonical native Type, method, constructor, field, property and event handles. Null
throws ArgumentNullException for `target`; custom MemberInfo headers explicitly refuse
before payload access rather than silently losing a virtual override. Existing row-data
materialization supplies AttributeType without running attribute constructors. A managed
ReadOnlyCollection wraps nonempty rows so IList mutation remains unsupported; empty
results retain the array representation and its index-bound checks.
`RuntimeModule.GetCustomAttributesData()` reads the defining module's attribute
rows with the same collection behavior. `Module.CustomAttributes` and
`CustomAttributeData.GetCustomAttributes(Module)` use their CoreLib bodies to
dispatch to the receiver's override. On a retained row, `ConstructorArguments`
caches a read-only list of typed positional values. Enums expose their underlying
primitive as the value, and an encoded array exposes a read-only list of its
elements. Reading the list does not invoke the attribute constructor.
`NamedArguments` remains unsupported on native rows.

A reachable CoreLib `NullabilityInfoContext.Create(FieldInfo)` reads the
compiler's nullability annotations on fields, declaring types and type
parameters, the module's public-only policy, and the field's null-analysis
attributes. An enclosing type that supplies the nullable context retains its
identity. The CoreLib method computes the read and write states from the
encoded attribute data.

The retained CustomAttributeData.Constructor base body remains ordinary managed IL:
nonvirtual calls and addresses return null without reading the receiver. Virtual calls
and virtual addresses use a bounded slot selector: ldvirtftn fixes the selected
implementation at acquisition, not on a later calli receiver. Canonical row handles
refuse with PlatformNotSupportedException because exact constructor identity is not
stored; their selected address is an unconditional refusal thunk. Managed subclasses
retain their actual registered virtual slot. Unknown or stripped
implementations refuse before payload access. Reflection invokes the same virtual
policy, while permitted closed-null delegate bindings enter the actual base body.
A virtual delegate on a canonical row refuses Delegate.Method rather than report the
base method as a fabricated runtime override identity. Taking the exact base getter
address also retains this virtual slot on allocated subclasses, because the resulting
MethodInfo can be invoked virtually; a direct base call alone does not add that demand.
This does not infer constructors from attribute types or factories, extend metadata
layout, or parse attribute blobs. NoAlloc accepts the base body but conservatively
refuses the virtual helper, which can call arbitrary managed overrides.

### B. A BCL intrinsic (a `System.*` call) — core lane

A generated operation that needs an exact type identity must diagnose its
absence instead of substituting a different type. Optional reflection rows may
retain names and other metadata without materializing unreachable signatures;
an operation that needs their unavailable signature type reports the error
rather than treating it as `System.Object`. An unloaded base likewise stays
unknown: allocations requiring its layout fail at generation, and metadata-only
types diagnose base or assignability queries whose answers depend on that
missing base.

The exact CoreLib `Math.ThrowNegateTwosCompOverflow` declaration retains its
metadata when selected by reflection; lookup alone retains no body. Invocation
uses the existing Math call lowering. `RuntimeFieldHandle` FieldDesc operations
likewise reuse their call intercept when invoked by reflection, so their explicit
CoreCLR descriptor boundary is not mistaken for an unretained body.

An intrinsic-mapped primitive's CoreLib `GetTypeCode()` uses the static type
classification for direct and reflection calls. A selected reflection row
retains the declared `System.TypeCode` return identity and boxes it as that enum.
Primitives whose own IL already serves the call keep that body.

1. Add a case to the `switch (declType, name)` in
   `MethodCompiler.TranslateIntrinsic`.
2. Implement any `dn2cpp_*` helper in `runtime/core`.
3. For value-type receivers see `DerefReceiver` (dereferences the `ldloca`
   pointer).

Primitive `BigMul` on Int32, UInt32, Int64, UInt64, IntPtr and UIntPtr retains
an exact CoreLib callable replacement. Direct, address-taken and type-retained
routes use that same body; native owners are not globally intrinsic. Fixed-width
products reuse Math arithmetic and named Int128/UInt128 fields. Native products
split at the target pointer width, restore unsigned native operands before
widening and write only native-sized output storage. The host CoreLib native IL
is not a target-independent implementation. Other signatures and the separate
Int128/UInt128 full-width family are not intercepted. These replacements do not
alter runtime-owned primitive reflection catalogs.

CoreLib specializes the scratch integer used by `System.Number` for the word
size of its runtime pack. When compiling a wide pack for wasm32, the C++
target selects the narrow block capacity, arithmetic and decimal chunk size.
Dragon4's exact narrow division needs no divisor normalization. Wide targets retain
the pack's managed arithmetic and packed powers of ten. Decimal128 parsing
uses the CoreLib significand body on both widths.

The genuine CoreLib `DefaultInterpolatedStringHandler.HasCustomFormatter` and
`GetDefaultLength` static helpers keep their field-free managed bodies across
calls, retention, reflection-bound delegates and function addresses. They do not expose the
intrinsic handler's instance layout. Formatter detection preserves the exact
CultureInfo type shortcut and otherwise asks `IFormatProvider.GetFormat` for
ICustomFormatter, testing only whether the returned object is nonnull. It does
not cast, cache the callback, or change existing handler/provider policies.
The length helper preserves unchecked Int32 arithmetic before the signed floor.
`MethodInfo.Invoke` refuses a by-ref-like declaring type before receiver or
argument validation; this does not prohibit binding its static methods to delegates.

`Int128.CreateChecked<T>` has a bounded closed adapter for signed and unsigned
integer primitives, including Char and target-width native integers, plus Int128
identity. Concrete calls, constrained `INumberBase<Int128>` calls and retained
function targets share the exact CoreLib signature authority. The checked adapter
validates the ordinary Int128 layout and writes its named UInt64 fields; signed
sources sign-extend, unsigned sources zero-extend, and identity uses a typed value
copy. It does not admit UInt128, floating-point or custom numeric conversions,
open generic factories, or a general `TryConvert*` implementation. Existing
truncating and primitive checked conversions retain their separate policies.

`UInt128.CreateChecked<T>` admits the corresponding finite integer source family
and UInt128 identity, but no Int128 cross-conversion. Signed sources restore
their declared width and throw managed overflow when negative, before writing
either named UInt64 field. Successful widening zero-extends; identity preserves
the full value. Direct, constrained and retained callable routes share exact
signature and layout admission. Raw MethodSpec arguments and owner TypeSpecs
reject modifiers, pinned wrappers and malformed spelling before decoded types
can authorize replacement. The genuine `INumberBase.CreateChecked` owner must
have exactly one declared and supplied type argument before ordinary dispatch.
ILDiet consumes original retained method and TypeSpec signatures completely
rather than normalizing trailing bytes away, including retained constrained
operands whose original tokens Cecil otherwise erases. Native integers use
target-width storage. Successful
conversion allocates nothing; overflow retains the ordinary exception-only
allocation policy. This adapter does not expand reflection discovery.

**When does a method earn an intrinsic?** The default is to transpile the real
BCL IL — Regex/Guid/Crypto coverage landed by removing transpile blockers, not by
adding intrinsics. Add one only when:

1. the real body is untranspilable — InternalCall / QCall / unmodeled runtime
   state (object headers, string interning, reflection caches);
2. it is a hot path where a C++ helper clearly beats transpiled IL
   (`System.Math` → `<cmath>`, primitive `ToString`, the main `String` API);
3. the runtime itself calls it (trap helpers, exception plumbing).

**Sibling-overload rule.** When intrinsifying one overload of a family
(`IndexOf`/`LastIndexOf`/`StartsWith`/`EndsWith`, the `StringComparison`-taking
variants), cover the siblings in the same change — a lone overload leaves its
siblings falling through to real IL, or to a loud `NotSupportedException`, with
divergent behavior.

#### Intercepts: the sibling rule made structural

An intercept has two askers — the emit route (`MethodCompiler.TranslateCall`) and
the reachability cut (`Compilation.ResolveCallTarget`) — which must agree on
*which overloads* are lowered. The invariant is **`cut ⟹ route`**: if
reachability deleted the edge to a body, no emitted body may name that body's
symbol. Cutting by NAME while the lowering table matches the SIGNATURE puts every
unmodeled overload in the gap; the failure is a green transpile and a C++ link
that dies on a mangled name.

So add **one descriptor row** in
`src/Dn2Cpp.Transpiler/CoreIntrinsics.Intercepts.cs` and reference it from every
asker — **(pure predicate, cut kind, emit arm, scan effect)**, one list, nothing
to drift.

An address, a delegate, a reflection invoker or a retention sweep names a
method's own symbol without a call token, so the invariant extends to
**`cut ⟹ route ⟹ callable`**. `Compilation.NoteCallableBody` is the one resolver
they ask. It replays under that symbol the lowering a direct call gets: the
backend's `ICallIntrinsics.ResolveCall`, an intrinsic-mapped owner's dispatch, or
the row `CoreIntrinsics.TryFindCallableRow` selects from the tables the call's
token would ask — MethodDefinition and MemberReference rows for a definition,
MethodSpecification rows for a closed generic instantiation. A virtual member
takes a MemberReference row only where its callvirt lowers through the row
whatever the receiver: the row cuts the call, or a runtime-owned receiver carries
no slot. A route-only row is replayed like a cut one, so only a member no row
routes keeps its real IL. A new row therefore needs no address or reflection code.
The replay also applies the reach effects the call token gives its target. A
backend lowering or a route-only row leaves the real body reachable, so the scan
claims an address's symbol for the replay before the emitter selects ordinary
bodies. A canonical member claims none: a shared body taking its address falls
back to its instantiations. Bodies reached while methods compile are drained at
once, because the emit fixpoint compiles reachable bodies without scanning them. A
lowering that cannot be replayed fails an address at transpile time; a member only
a binding names throws `PlatformNotSupportedException` when invoked. A binding that
keeps every member of an owner replays each one, so a lowering declines an overload
it does not model instead of emitting for it. A recognized lookup or a binding
by name that selects a member of an intrinsic-mapped type lists a reflection
row whose invoker runs the same replay. A runtime-owned type-info, or an opaque
exception's, takes no emitted member table, so it lists such a row through the
runtime's named-lookup hook, which only a lookup or a binding by name reads
(`CoreIntrinsics.ListsMembersByName`). The hook lists each type's rows in
declaration order, which a binding by name checks in reverse, as it checks a
type's own table. Its constructor rows answer `GetConstructor` and `GetMember`.
The runtime allocates the reference types there, as it does a closed `Task<T>`,
`TaskCompletionSource<T>`, `ThreadLocal<T>` or `BlockingCollection<T>`, so such
a constructor's body replays the `newobj` and stores the object through its
receiver argument; the row's `DN2CPP_MTHB_OWN_OBJECT` bit tells the invoke to
allocate nothing. A non-public constructor there traps, because no user
`newobj` states its lowering. The same bit on a virtual member's row says that
its body replays a callvirt, which picks the receiver's implementation: the
invoke reads no slot, and no slot holds that body. Emitted IL enters such a
body through `newobj` and `callvirt` alone. A `call` that names it on an
existing object is refused, as is the base constructor call of an emitted class
directly over such an exception. A member selected by name stays listed when
its lowering cannot be replayed, because null would deny the member; using it
throws. An explicit preservation root binds the replay as an invoke does, so a
row an untraced invoke reaches runs it. A selected generic method lists its
definition, or the closed instantiations a site names in its place. A row
brings the types of its signature into the image; one whose parameter type
still has no type-info is not listed, because the System.Object handle it would
name would answer a lookup for the overload that takes Object. A constant name
also selects properties, fields and events of such a type. Where no row lists
the selected member, such as a field of the runtime's own layout, the lookup
throws a `PlatformNotSupportedException` that names it, so null from a lookup
whose type and name the conversion knows means that .NET has no such member
(`Compilation.NamedIntrinsicMembers`). Only the fields of a closed generic type of
the runtime, none of them public, are not in the model, and their lookup answers
null.

A constant name also selects where the conversion does not know the receiver: on each
public runtime-owned type in the image that the static type of the receiver admits, and
on System.Enum, whose members every enum inherits (`Compilation.ImpliedReceivers`). The
constant parameter types of a constructor select in the same way. An internal class
answers through its public bases, because its IL reads fields that the runtime's object
lacks. An array finds the members of System.Array. A type-info that lists only selected
members cannot say whether the type overrides an Object or ValueType member, so the
emitter names the ones a lookup finds inherited (`Compilation.InheritedObjectMembers`).
A name only the running program knows selects nothing. A listing without a name reads no
row of the hook, so it can lack the members that a name finds.

A member whose callable differs from that replay — its own IL inside an
intrinsic-mapped type, a lowering wrapper that reachability registers without
scanning the IL, a P/Invoke forwarder, a vector guard, a refused address — or that
`ldvirtftn` binds outside a vtable slot, or whose slot a runtime reflection class
overrides, or whose reflection row the runtime's member catalog or named-lookup
hook supplies, or that a retention sweep keeps by signature only, is named by one
`CallableIntercept` row in
`CoreIntrinsics.CallableIntercepts`. Reachability, `NoteCallableBody`, reflected
invokes, delegate metadata, the `ldvirtftn` chain, the wrapper compiler and the
body emitter each
walk the rows carrying the facet they ask about, so a new callable rule is one
row, not an edit to each asker.

CoreLib's `Interop.Globalization` imports have no ICU PAL in the native runtime.
Their native-import descriptor keeps managed wrappers and retained signatures,
but routes execution to a catchable `PlatformNotSupportedException` through the
same P/Invoke mouth used by direct calls and address-taken wrappers. A registered
`NativeImplementation` or explicit `--direct-pinvoke` binding supplies the import
instead; application imports are unaffected.

CoreLib imports of the private `QCall` module follow the same refusal rule:
the standalone runtime has no CoreCLR entry points. Existing member-specific
lowerings retain ownership of direct calls and address-taken wrappers. This is
selected from the input declaration, never the transpiler host. In particular,
a CoreLib import of `kernel32.dll` keeps its normal native binding even when a corresponding
CoreLib flavour declares a `QCall` import with the same entry-point name.
The exact `RuntimeTypeHandle.IsCollectible(QCallTypeHandle)` import keeps this
binding authority even though its declaring type is intrinsic-mapped. Its raw
handle query is not the public reflection API's noncollectible-image policy.

The exact managed `RuntimeTypeHandle.IsSZArray(RuntimeType)` helper uses the
existing native SZ-array predicate with a null Type guard. Its retained getter,
direct calls and address-taken wrappers share that lowering; neither CoreCLR
element codes nor rank alone define native array identity.

The exact managed `RuntimeTypeHandle.IsByRef(RuntimeType)` helper uses the
existing outer signature-kind predicate with a null Type guard. Arrays, pointers,
function pointers and byref-like types are not themselves by-reference types;
a by-reference wrapper is, independently of element metadata precision. The
protected override on sealed RuntimeType keeps its IL and exact call/address
bindings, without adding CoreCLR element codes or custom Type dispatch.

The exact managed `RuntimeTypeHandle.IsPrimitive(RuntimeType)` helper uses the
existing native primitive flag with a null Type guard. It does not inherit an
element or enum underlying type's flags; native integers are primitive, while
void, decimal and compound handles are not. The protected sealed RuntimeType
override retains its IL and exact call/address bindings, without exposing
CoreCLR handles or widening custom Type dispatch. The pure element-code helper
`RuntimeHelpers.IsPrimitiveType` remains independent of this Type query.

The exact managed `RuntimeTypeHandle.IsPointer(RuntimeType)` helper uses the
existing outer signature-kind predicate with a null Type guard. Native integers,
arrays, byrefs and function pointers themselves are not pointers; an outer
pointer wrapper is, regardless of its element. The real protected RuntimeType
override retains its IL and exact call/address bindings. This neither exposes
CoreCLR handles nor widens custom Type dispatch.

The exact `RuntimeTypeHandle.IsFunctionPointer(RuntimeType)` managed predicate
and `IsUnmanagedFunctionPointer(RuntimeType)` InternalCall share the existing
native signature predicates. Only the queried type counts: pointer, by-reference
and array wrappers do not inherit their element's function-pointer flags.
Retained public getters keep their managed bodies. Their exact sealed bindings
avoid CoreCLR virtual slots across calls and address loads. Direct calls, address
bindings and retained reflection rows use the same lowering. The native null Type
guard also applies to the raw unmanaged predicate, whose CoreCLR contract requires a
nonnull RuntimeType. This does not extend custom Type dispatch or open
function-pointer construction.

The exact `RuntimeTypeHandle.IsGenericVariable(RuntimeType)` InternalCall reads
only the native formal-parameter flag. Definitions, constructed types and
compound wrappers do not inherit generic-parameter identity. Its retained public
RuntimeType getter keeps its managed body; exact sealed calls and address bindings
avoid CoreCLR-only virtual slots. Direct calls, delegates and explicitly retained
helper reflection rows share that lowering. Raw null arguments use the native
Type safety guard, not a claimed CoreCLR private-call exception contract. This
does not extend custom Type dispatch or the separate raw index/contains helpers.

The exact managed `RuntimeTypeHandle.GetAssembly(RuntimeType)` helper returns
the same interned RuntimeAssembly object as the public Assembly getter.
Managed fields, byrefs, delegates and reflection invocation pass that reference
directly. RuntimeModule is interned separately for the same defining assembly.
The retained sealed public getter keeps its IL and its address uses the same
managed-reference ABI. Its standalone delegate metadata row does not add named
lookup to the runtime-owned RuntimeType catalog. Helper null arguments use
CoreLib's invalid-handle ArgumentNullException; public virtual receiver checks
still raise NullReferenceException. Private assembly-cache
InternalCalls and QCall imports keep their separate binding authority. Under the
native image's noncollectible policy, function-pointer assembly identity follows
its return signature recursively without changing its element-type predicates.

The exact public `Assembly.GetAssembly(Type)` retains its managed body, including
the named null-argument check and the call through `Type.Module` to `Module.Assembly`.
Runtime-backed results use the existing interned Assembly identity; the public
method does not call the private RuntimeTypeHandle validator.

Linked RuntimeAssembly instances report `IsCollectible == false` for the
lifetime of the image. Managed Assembly subclasses use normal virtual dispatch,
and the default CoreLib implementation of `Assembly.IsCollectible` returns true.

The exact managed `RuntimeTypeHandle.GetInstantiationInternal` and
`GetInstantiationPublic` wrappers read native formal or constructed type arguments.
They validate default handles and return null at zero arity. Nonempty results are
fresh arrays carrying the declared RuntimeType[] or Type[] identity; public getter
normalization stays in its managed body. Raw handles are not rooted through array
or pointer elements, and the raw QCall keeps native-import binding authority.

The exact managed `RuntimeTypeHandle.GetGenericVariableIndex()` wrapper and public
`RuntimeType.GenericParameterPosition` getter read native formal contexts. A
position is the parameter's identity index in its defining type or method vector,
not its index in a constructed use. The lookup verifies an interned formal under
the existing context lock without completing constraints. Missing context refuses
explicitly. Default handles, null public receivers and non-parameters preserve
their distinct managed validation. Retained calls, function pointers, delegates
and reflection share the same lowering; the raw private InternalCall is not an
alias for the managed wrapper.

The exact managed `RuntimeTypeHandle.ContainsGenericVariables()` wrapper validates
its handle and shares the native `ContainsGenericParameters` predicate. Formal
parameters and open definitions are terminal positives; constructed arguments and
element types recurse without inspecting constraints or declaring contexts. The
public getter keeps its managed body. Retained calls, function pointers, delegates
and reflection share this wrapper. The exact static InternalCall accepts a
canonical native Type object and reuses the same predicate after header validation;
null fails with native NullReferenceException, while custom Type headers refuse
before payload access. This native safety policy is not a private CLR null-call
contract. The instance wrapper retains its checked default-handle validation,
and open function-pointer construction keeps its existing refusal.

The retained `RuntimeTypeHandle.GetArgumentTypesFromFunctionPointer(RuntimeType)`
uses existing immutable native signature children to return a fresh precise Type[]:
return type first, followed by parameters in order, with interned Type identities.
The zero-parameter case still owns an array containing its return type. Public
parameter/return helpers and managed cache storage keep their existing behavior.
Null, custom headers and non-function-pointer input have explicit native safety
policies (NullReferenceException, PlatformNotSupportedException and
InvalidOperationException), not private CLR invalid-input parity. Canonical header
validation precedes payload access; no function pointer is invoked and no new
signature substitution or raw QCall capability is introduced.

The retained `RuntimeTypeHandle.GetUtf8Name(RuntimeType)` validates the canonical
Type header before payload access. Null throws NullReferenceException; formal,
signature and array types preserve the managed Arg_InvalidHandle ArgumentException
with no parameter name. Ordinary types explicitly refuse unavailable CoreCLR
metadata-name pointers. Native display names are not raw TypeDef simple-name
provenance, so no borrowed pointer or successful MdUtf8String is fabricated. The
real managed value-return ABI remains intact for calls, addresses and reflection;
public naming and the raw GetUtf8NameInternal leaf keep their existing policies.

The exact managed `RuntimeTypeHandle.GetConstraints()` wrapper reads the existing
native formal-constraint metadata. Default handles and non-parameter handles keep
their distinct validation. Zero constraints return null; nonempty results are
fresh, precisely typed Type[] arrays over interned constraint identities. The
retained public RuntimeType getter keeps its managed non-parameter validation and
Type.EmptyTypes normalization. Direct calls, address bindings and reflection rows
share the wrapper, while its raw QCall keeps native-import binding authority.
This does not change the separate Type intrinsic's existing unsupported-receiver
policy or the formal context, completion and missing-metadata rules.

The exact managed `RuntimeTypeHandle.MakePointer()` and `MakeByRef()` wrappers
validate their handles, then share the existing native compound-type factory.
Pointer and by-reference identities are interned with static signature types;
a by-reference element remains invalid for either construction. Their public
RuntimeType overrides keep their managed bodies, including the distinction
between a null virtual receiver and a nonvirtual body's default-handle check.
Sealed public calls and virtual-address bindings enter those same real bodies
without indexing CoreCLR virtual slots. Direct calls, address bindings and
reflection-only rows share the handle wrapper; the separate raw QCalls retain
native-import binding authority. This does not
extend the public Type policy or supported function-pointer construction.

The exact managed `RuntimeTypeHandle.MakeSZArray()` and `MakeArray(int)` wrappers
validate their handles before using the existing native array-type policy.
Concrete SZ and ranked arrays require an emitted registry identity, with rank-one
non-SZ arrays distinct from SZ arrays. Recognized MakeArrayType sites retain the
finite valid element/rank shapes they name, without element bodies. Unknown
operands reuse retained shapes and otherwise throw PlatformNotSupportedException
with an exact static-shape remedy. Open and signature
array types use their existing interning and rank limits. These wrappers do not
expand the native array factory or implement CoreCLR's private loader ABI.
Constructor reflection on a closed ranked array synthesizes its length and
lower-bound/length overloads on demand. Invoking either overload uses the array
factory and returns an SZ array for rank one with a zero lower bound.
A direct private MakeArray call with a nonpositive rank throws
PlatformNotSupportedException after handle validation. Its public RuntimeType
overload keeps the real managed rank check before handle construction, and a
virtual null receiver still faults before entry. Both public overloads retain
real IL across calls and address bindings; the raw QCalls remain independent
native-import boundaries.

The exact retained `RuntimeType.IsAssignableFrom(Type)` override reuses the
existing native relation engine, including its metadata and nullable handling.
Raw calls return false for a null source before observing the receiver;
`callvirt` validates the receiver first. Non-null sources must carry the native
RuntimeType object header: custom Type objects are rejected with
`PlatformNotSupportedException` before accessing a native Type payload, even
when the raw receiver is null. This boundary does not implement custom
`UnderlyingSystemType` or TypeBuilder dispatch, change existing relation limits,
or intercept the TypeInfo overload or arbitrary Type overrides.
`selfhost-prim-subset` diffs the shared relation engine's class, interface and
array answers against the CLR through public `IsAssignableFrom` calls.

The exact `RuntimeType.IsEnumDefined(object)` override reuses the native enum
lookup with strict boxed enum/underlying-type compatibility and literal name
aliases. A raw retained call checks null value before dereferencing its receiver;
callvirt and virtual address binding check the receiver before entry. This
adapter does not widen custom Type dispatch or CoreCLR enum table support.

The exact internal `RuntimeType.IsActualEnum` getter reads the native enum flag.
Only an enum type answers true; `System.Enum`, `System.ValueType`, element-bearing
types, Nullable wrappers and formal parameters constrained to `System.Enum` answer
false. Its replaced body serves direct calls, address bindings and reflection
invocation, so CoreCLR's MethodTable parent comparison is never scanned.

The exact public `RuntimeType.MakeGenericType(Type[])` override shares the existing
native `Type.MakeGenericType` AOT, open-type and template policy. Its retained body,
direct calls and address bindings never enter CoreCLR's instantiating loader.
The reflection planner recognizes that exact supplied CoreLib declaration and
signature through the same assembly-identity resolver as normal type references,
including supplied forwarders and the signed-facade fallback. Known call arguments
retain the same closed types as the public Type route without an independent
closed-type root.
A virtual call checks its receiver before entry; a nonvirtual body validates the
argument array first. The two managed `RuntimeTypeHandle.Instantiate` wrappers
instead preserve their pre-QCall null-element and default-handle checks, then
refuse CoreCLR-owned type construction and constraint validation. Their raw QCall
keeps native-import binding authority. This does not extend generic constraint
validation or the public API's supported runtime-instantiation subset.

The exact public `RuntimeType.DeclaringMethod` getter uses native formal-owner
metadata and preserves its non-parameter validation text. RuntimeType is sealed;
its address and virtual-address bindings use that same wrapper, never a CoreCLR
vtable slot. The separate managed `GetDeclaringMethodForGenericParameter` bridge
returns CoreCLR's `IRuntimeMethodInfo` and refuses execution rather than inventing
a MethodDesc. Its raw QCall sibling retains native-import binding authority.

Public `Type.IsTypeDefinition` distinguishes metadata definitions from closed
generic, formal-parameter and element-bearing types. `IsGenericTypeParameter`
uses the formal parameter's declaring owner, keeping method parameters distinct.
The field-free `IsGenericTypeParameter`, `IsGenericMethodParameter`,
`Attributes`, `IsAutoLayout`, `IsLayoutSequential` and `IsExplicitLayout` bodies
retain their CoreLib IL. `Type.Attributes` and the layout predicates dispatch
through `Type.GetAttributeFlagsImpl`, reading native `ilAttrs` on runtime
handles and generated subclass vtable slots on managed `Type` subclasses;
runtime-owned handles stamp their ECMA `TypeAttributes` word where the handle's
flags do not give it, as for sequential value types. `BaseType` of `Timer` and
`WaitHandle` is `Object` in an image that does not define `MarshalByRefObject`.
`MemberInfo`'s protected constructor likewise retains its managed body for user
subclasses; its abstract identity getters dispatch through those subclasses'
ordinary virtual slots as well as native member handles.

The exact managed `RuntimeHelpers.IsPrimitiveType(CorElementType)` and
`CanPrimitiveWiden(CorElementType, CorElementType)` helpers retain their real IL.
They classify element codes, not Type identities. Undefined codes keep the input
body's masked shifts and widening-table identity fallback; the widening table
comes from the input RVA field. Direct calls, address bindings, retained
reflection rows and copied-body traversal share this same boundary. Other
RuntimeHelpers members remain mapped, and public primitive/conversion policies
are outside this boundary.

The managed `ThrowHelper.GetAmbiguousMatchException` factories retain their real
IL for both `MemberInfo` and `Attribute` inputs. They return an exception instead
of throwing it, preserving the declaring-type getter and object-based `SR.Format`
evaluation before construction. Direct calls, address-taken calls and retained
reflection entries use that same body; other ThrowHelper members remain mapped.
This does not extend the shared formatter's custom `IFormattable` or
`ISpanFormattable` support.

The private-protected `Type.CreateGetMemberWithSameMetadataDefinitionAsNotFoundException`
factory also retains its real IL. It reads the input member's name, formats the
input CoreLib resource and returns a fresh `ArgumentException` with parameter
name `member`; the caller owns the throw. The factory's null dereference is
separate from the public lookup's null-argument validation. Its call, address
and retained reflection routes share the same managed body. A named-only entry
registers its ordinary emitted row without mutating the runtime-owned Type
handle or adding a partial member enumeration. Delegate metadata and named lookup
reuse that row identity.

`MemberInfo.HasSameMetadataDefinitionAs` keeps its managed base body for explicit
nonvirtual calls and `ldftn`: it throws `NotImplementedException`, including for
a null argument. Virtual calls and `ldvirtftn` use the native reflection handle's
runtime kind, validate `other`, and compare definition identity rather than
object equality. Ordinary managed receivers retain their existing virtual slot.
Recorded tokens use the image's defining-assembly identity; closed generic owners
and methods normalize to their definitions. Canonical builtin rows, synthetic
method descriptors with their defining owner, registered formal parameters, and
element-bearing types have separate proven identities. Module-dependent comparisons
require a recorded assembly or an exact known CoreLib primitive/Object/String handle;
canonical registry membership alone does not prove a defining module. Unknown modules
and unrecorded tokenless rows refuse with `PlatformNotSupportedException`, even when the same handle is supplied.
The module model remains one defining module per assembly simple name, not a new
AssemblyLoadContext or netmodule loader. This does not add a named reflection
catalog for the base method; address-retained metadata must refuse invocation
rather than run its nonvirtual base body on a native reflection receiver.

The private CoreLib `GC.RunFinalizers(): UInt32` callback belongs to CoreCLR's
native finalizer worker, including its thread reset and queue ownership. dn2cpp
owns finalization through its dedicated consumer or manual-drain mode. The exact
private, static, nongeneric, zero-argument callback retains a callable signature
but throws `PlatformNotSupportedException` when invoked, including by reflection
or an address-taken wrapper. It does not return a fabricated count, reset caller
threads, or introduce a second queue consumer. Public `GC.Collect`,
`GC.WaitForPendingFinalizers`, suppression and re-registration keep their runtime
implementations. This is a private runtime boundary, not CLR callback parity or a
general fallback for retained methods.

- **Predicate**: the member set only — names, and behind a name gate a thunked
  signature. Never Compilation state.
- **Table**, by what the (type, member) pair *means*: `MethodDefIntercepts`
  (in-module MethodDefinition), `MemberRefIntercepts` (cross-assembly
  MemberReference), `MethodSpecIntercepts` (a MethodSpecification token, before
  resolution), `ConstrainedVirtualIntercepts` (the resolved impl a dispatch bound
  to), `ScanIntercepts` (the raw token `ScanBodyForGenerics` sees),
  `BoundedIntercepts` (the resolved method the reachability drain sees).
- **Cut kind**: `Cut` (edge deleted), `BodyReplace` (still reachable, vtable slot
  a real pointer, IL never scanned, emitter synthesizes the body), `Bounded`
  (subtree cut, call site neutralized), `None` (route without cut — bloat, never
  a link error).
- **Emit arm** (`InterceptEmitArm`): the emit funnels switch on it with a
  throwing default, so an armless row fails the first transpile that matches it
  instead of naming a deleted body. A mouth outside the funnels — a synthesized
  body, an arm inside `EmitManagedCall`, a position that is itself semantics —
  takes a **documentary** arm and no case.
- **Scan effect**, if `ScanBodyForGenerics` acts on the token: `MarkThenResolve`
  or `EffectThenSkipResolve`.
- **Position**: reference the row at each asker's own chain position. The tables
  are registries, not chains, and the chains' differing test order decides which
  line answers a token, hence the emitted bytes.

**`[InlineCpp]` is a BodyReplace row whose body the user writes.**
`CoreIntrinsics.BrInlineCpp` tests `MethodInfo.InlineCppBody`, a lookup in the
map pass 2 fills from every method definition carrying the attribute, generic
ones included, so a reachable generic or otherwise ineligible method is refused
by `Compilation.ValidateInlineCpp` instead of compiling its IL. Reachability
admits the method without scanning its IL and roots the precise initializer its
entry guard runs. The method keeps its own symbol, so direct calls, addresses,
delegate adapters and reflection rows reach the C++ body with no route of their
own. Nothing a caller learns may come from the replaced IL: the trivial-constant
fold and the inlining decision treat the callee as opaque, and the body never
enters `generated.h`, a body chunk or a `[HotPath]` unit. `CppEmitter` holds the
bodies until emission ends, then writes them in metadata order to
`generated_inlinecpp.cpp` after `generated.h` and their preambles: the
assembly's, each enclosing type's from the outermost, then the method's, each
text once. That unit exists only when such a method is reachable, and the
driver deletes a stale one before emitting. `--emit-patch` refuses to bake such
a method, since the interpreter would run the IL; a patch calls a base-image
one through its method row like any AOT method.

**What cannot be a row** stays at its call site with a comment naming its
counterpart, sharing the *predicate call* at both sites: a non-pure predicate
(needs the `ClassInfo`, module or Compilation); a route-without-cut tested on the
receiving side rather than the callee (`TextWriter.Write`, `SafeHandle`, the
`[HotPath]` span indexer); one that rewrites arguments instead of replacing the
call; a per-instance set (the bounded set unions a backend's
`AdditionalBoundedMethods` and the CLI's `--cut` specs, so the row carries the
core half and `Compilation.IsBoundedMethod` / `IsDynamicCodegenMember` stay the
merge point — *not* the same-named `CoreIntrinsics` predicates); an asymmetric
set, where a row would assert an agreement that does not hold; and the
`RuntimeHelpers.RunClassConstructor` MemberRef mouth, which neither cuts nor
routes but reaches the named type's `.cctor` — it rides in
`CoreIntrinsics.ScanNeedsParentTypeName` as a hand-written residue beside the
scan rows' names, and deriving it away makes emission reject such a call
whose named type's initializer nothing else retains. Reflection APIs are not
intercepts: `ReflectionApis.Classify` names their operand slots, and the
per-method summary decides what each site selects.

When a `constrained.` interface call binds a concrete managed implementation,
call-site lowering checks that resolved target against the bounded set before
folding or calling its body. It preserves the initializer guard and uses the
call-site signature for the default result.

**The backstop.** `CppEmitter.AssertCalledBodiesEmitted` diffs, after the emit
fixpoint, the symbols emitted bodies **name** against those they **define**
(`{m.CppName : m ∈ compiledMethods}`), failing with callee, caller and reach
chain. It is unconditional and decode-free, and records at
`MethodInfo.Emittable` — the funnel every mouth passes — so it does not care how
a symbol was named. It is a net, not a proof. A backend **epilogue** is emitted
text rather than a compiled body, so ask `CppEmitter.RequireDefinedBodySymbol`
there: an engine entry point has no C# caller by construction, so degrading it to
a null slot ships a game whose callback never runs.

**Which remedy is right turns on whether the real body is transpilable**, and the
arm decides it:

- **MemberReference arm — public BCL surface** (`System.IO.Path` / `File`,
  `Environment`, `MemoryExtensions`, the sub-word integers), where an unmodeled
  overload usually has a transpilable real body. → **Fall through**, and make the
  cut see the shape too.
- **MethodDefinition arm — private runtime plumbing, without exception**:
  bodyless InternalCall/QCall, machinery dn2cpp replaces, or a body whose
  emission the optimizer would erase (`GC.KeepAlive`). An overload upstream adds
  is more of the same, so its fall-through *is* the cascade the cut deletes. →
  **An unmodeled shape throws, always.** Cut by NAME, lower by SHAPE, end the
  table in a throw.

**The debugger-logging surface is NativeAOT's**: `Debugger.IsLogging` const-folds
false and `Debugger.LogInternal` is `Bounded` `Silent`, so `DebugProvider` keeps
only its `Interop.Sys.SysLog` arm and a `Trace`/`Debug` write goes to syslog
(stderr on wasm), never to stdout — asserted by the misc-intrinsics section of
`gates/build-and-run-selfhost-prim-subset.sh`.

The sub-word integers sit in both arms and take the loud side in both: their
`ToString`/`Parse`/`TryParse`/`TryFormat` reach the number-formatting cascade, so
falling through trades a loud failure for silent bloat. .NET gives all eight
integer widths the identical overload shape — verify against the ref assembly.

**A name-gated route may decline a shape; it may never pop one.** Popping a fixed
operand count after a name match corrupts the evaluation stack on a
differently-shaped overload and emits C++ that compiles and misbehaves —
invisible to the backstop, since it is not a disagreement between askers.

Predicate traps: take the signature as a **thunk**, so a foreign token pays for
no decode; where the remedy is "always throw", key on the **name alone** and
leave the shape test to the emitter, which has already paid for the signature;
**decline generic members outright**, which makes the askers' differing
`GenericContext` irrelevant. When a cut cannot see what the emit guard sees (the
receiver's static type, say), make the cut agree or **delete the cut** and let
the real body be reachable — never approximate it.

#### Headerless managed references

Typed `CultureInfo` and `NumberFormatInfo` values use raw runtime payloads.
Fields and SZ array elements hold managed wrappers. Locals and arguments use
the same representation when their address is taken, so typed and shared
generic code can alias the same cell. Multidimensional array elements retain
their raw payload ABI. Each payload caches its wrappers by CLR type for object
and interface conversions. Clones start with empty wrapper caches.

`IFormatProvider` uses the managed reference ABI.
Numeric intrinsics extract a known provider's number-format payload only when
formatting or parsing consumes it. Composite formatting defers extraction until
a numeric hole needs provider data, including empty and default formats.
Culture identity and missing numeric data are separate payload state. Writable
constructor results own a lazy number-format slot independently of culture-data
and readonly lookup caches. Assignments preserve the supplied NFI reference;
clones copy initialized NFI data into a writable instance without forcing a lazy
getter. Readonly wrapping freezes an initialized NFI only for specific cultures;
neutral cultures retain its reference. `CultureInfo` and `TextInfo` compare immutable
names, including alternate sorts. Number-format wrappers retain reference equality.
Current-culture assignment and wrapper caching preserve missing-data state
without forcing the number-format getter. Effective formatting and UI cultures
independently choose the explicit process-wide override, the corresponding
nullable `DefaultThreadCurrent*` slot, then the host locale. Assigning null to
either thread default clears only that slot. `InstalledUICulture` bypasses
both managed layers. Culture publication uses scanned atomic roots; explicit
current overrides do not acquire per-thread or ExecutionContext semantics.
Numeric consumers enforce it when provider data are needed; positive integer decimal and hexadecimal fast paths do not need them.
Consuming a custom numeric provider reaches
its `GetFormat(Type)` implementation and accepts only a `NumberFormatInfo` result;
other results fall back to the current culture. Allocation, identity conversion,
and unrelated known-provider formatting do not retain unused provider bodies.

The exact DateTimeFormatInfo and CultureInfo CompareInfo getters share a genuine
managed CompareInfo under the native invariant-comparison policy. A single linked
typed factory initializes its actual name fields to the rooted empty string and
publishes only the complete object through a mutex-protected scanned pinned root.
It neither invokes the managed constructor/InitSort nor re-enters the CompareInfo
type initializer. Ordinary type initialization and the real Name, Equals and
GetHashCode bodies remain intact. Null receivers fail before cache access; cold
allocation is conservatively classified even for warmed callers. This does not
initialize ICU/NLS handles or add arbitrary linguistic comparison capabilities.

TextInfo is a separate managed object cached lazily by its CultureInfo instance;
it never aliases number-format data. The cache belongs to the culture payload
and is separate from NumberFormatInfo's layout. CultureInfo.Clone copies a
materialized TextInfo as writable, and CultureInfo.ReadOnly preserves its separator in a
read-only TextInfo. The TextInfo Clone and ReadOnly operations also preserve
the selected separator and follow their normal reference-identity rules.

The invariant TextInfo supports char, Rune, string and title casing, direction,
default separator and code-page queries. String and Rune casing reuse the input
CoreLib's scalar casing bodies, and title casing uses its own word-breaking body;
no locale casing table is added. Named cultures retain their modeled TextInfo
name, display, LCID, equality and custom separator state, but named-culture
casing, direction, code pages and default separators throw
`PlatformNotSupportedException`. The explicit deserialization callback throws
the same exception as the reference CoreLib. Full locale data and
serialization are not provided by this model.

Native CultureInfo values have a headerless representation distinct from managed
subclasses. Calls to the public string- and LCID-based base constructors,
including their user-override overloads, throw a catchable
PlatformNotSupportedException before initializing a managed subclass. Ordinary
`new CultureInfo` construction still creates the native representation.
An exact getter virtual/address/reflection demand combined with an
actually allocated descendant overriding that slot is diagnosed as unsupported,
not silently redirected to the invariant base result. A directly proven native
InvariantCulture producer and explicit nonvirtual base getter calls remain valid. Merely
loading or preserving subtype/getter metadata does not establish dispatch demand.
Opaque reflection conservatively considers available getter rows when invocation
or delegate binding is used; it does not infer which runtime method is selected.
No general CultureInfo subclass ABI or virtual-dispatch framework is introduced.

A body that spells CultureInfo or NumberFormatInfo passes the headerless
pointer. Shared generic bodies, object positions, delegates and task results
hold its interned managed wrapper instead. The definition that opened a virtual
or interface slot decides which form the slot carries (`Compilation.SlotIsRaw`):
the pointer only where it spells the type itself, the wrapper where it spells a
type parameter, `object` or an interface. Callers pass what the slot carries,
and a body that differs is entered through a converting table entry. A call
whose own signature spells the type unwraps the result, so an entry may always
return the wrapper.

DateTimeFormatInfo name lookup, public array cloning and pattern composition
retain their CoreLib IL above frozen invariant-data leaves. Shared precise
String[] backing arrays use mutex-protected scanned pinned roots; public name
arrays, including DayNames, MonthNames and MonthGenitiveNames, remain detached
clones for invariant and cloned format providers. First use can allocate. Pattern
setters remain unsupported. Ordinary DateTime formatting stays invariant. The Char/Byte TChar
accessors read the existing mutable DateSeparator; other text stays invariant. Char spans
borrow string storage, while Byte spans use GC-managed UTF-8 buffers, without
promising CoreCLR cache identity.
The exact full positive and negative TimeSpan pattern getters use the same
invariant data boundary, including its decimal separator. Direct calls and
callable wrappers check the receiver without constructing CultureData state.

`Convert.ToString` for DateTime and boxed `IConvertible.ToString` for DateTime
use the explicit culture or CurrentCulture for the Gregorian general format.
`tools/gen-culture-table/gen-convert-dates.cs` freezes patterns for the culture
candidates, supplemental identifiers and legacy aliases without user overrides.
Variants use the existing culture resource lookup. Missing patterns and
non-Gregorian defaults throw PlatformNotSupportedException. A custom provider
receives `GetFormat(typeof(DateTimeFormatInfo))`. A missing or incompatible
result selects CurrentCulture. Detached DateTimeFormatInfo instances, including
those from CultureInfo.DateTimeFormat, retain only the invariant pattern and
mutable DateSeparator for conversion.

Native DateTimeFormatInfo values do not construct CultureData or Calendar state.
Calendar access refuses explicitly; its setter preserves receiver, read-only and
null-value checks before refusing a nonnull change. Tokenize is a capability
boundary: it throws PlatformNotSupportedException without reading parser state
or changing output references. Ordinary callvirt still checks its receiver.
Retaining that callable body does not make token-table parsing functional.

DateTime constructors taking a Calendar call that instance's managed conversion
and apply the constructor's Kind to the result. DateTime.GetDateTimeFormats uses
the native invariant patterns. For both DateTime and DateTimeOffset, ParseExact
and TryParseExact with a format array try invariant formats in order for string
and character-span inputs. The first match wins. A null or empty candidate
before a match ends the search. ParseExact throws FormatException and
TryParseExact returns false with a default result. General DateTimeOffset Parse
and TryParse accept the same invariant text from a string or a character span.
Their styles overloads validate the flags before parsing and apply the requested
local/UTC assumption and UTC adjustment; this is not a culture-data parser.

DateOnly.Deconstruct and the selected private DateTime arithmetic helpers retain
their original IL over the mapped day-number and date-data value fields.
The native date model does not represent leap seconds. Its Windows CoreLib
capability leaf is false, leaving the OS-dependent leap-second branch unreachable.
CultureInfo.VerifyCultureName(String, Boolean) likewise retains its field-free
managed body; its CultureInfo overload depends on unmodeled inheritance state.
Only the exact retained DateOnly, DateTime and CultureInfo rows are attached to
named lookup on their runtime-owned type identities. This does not expose an
unmodeled reflection surface or imply general member enumeration support.

Numeric culture data are frozen CLR/ICU snapshots in `runtime/core/intrinsics/`.
Native binaries never discover or load the deployment host's ICU. Reference
versions are explicit and checked by `gates/check-culture-reference.sh` in CI.
The Linux numbering-extension snapshot is selected separately from Windows and
Apple, without changing the shared named-culture and fallback tables. Android
and Web retain the existing standard numbering snapshot; the Linux selection
excludes Android even though its compiler defines `__linux__`.
A separate PAL locale name selects undefined-language fallback profiles: managed
current cultures do not change ICU resource fallback. The selector keeps only a
frozen host index and never constructs a culture, preventing recursive default
culture initialization. Fallback profiles preserve the requested region's
localized currency and resolve numbering aliases against the host. Their host
and region inventory follows the modeled culture candidates; known resource
languages outside that inventory retain the existing unmodeled numeric fallback.
Apple and standard ICU resource-language inventories remain separate.
Internal format-spec callbacks retain their raw number-format payload ABI.
Named and managed-default culture identities sort accepted BCP47 variants before
discarding an invalid tail. Accepted ICU keywords enable the original managed
u/t suffix; collation and private-use legacy variants retain their identity.
Undefined-language spelling follows the fixed target reference; an empty custom name
retains its LCID, neutral state and missing numeric data independently of the
invariant culture and participates in the resolved-name wrapper cache.
An empty BCP47 locale conversion retries the original legacy name before
extlang promotion can replace its country identity. Nonempty converted root
locales omit a promoted undefined-language prefix.
The legacy locale path preserves variant order; raw host numeric-resource
selection remains separate from managed identity.

Multidimensional array slots retain the typed raw payload ABI exposed by
`Address`. Erased loads/stores and reflection convert using the actual element
type, including covariant access and copies between MD and SZ representations.
SZ reference slots contain managed wrappers. Type and bounds checks precede
conversion and mutation in each entry's CLR order.
Writable MD `Address` checks null and exact element identity before bounds;
SZ `ldelema` checks null and bounds before exact element identity, while its
`Address` method checks type before bounds. Bounds opt-outs retain the element
contract, and `readonly.` access permits covariance. Shared MD allocations and writable
addresses resolve their precise array identity through the existing type-info
context slots. A raw headerless MD element requires a typed body rather than a
canonical managed-reference byref ABI.
Readonly covariance keeps the original cell address. Erased indirect reference
loads read the slot in place until the first raw MD allocation sets a flag. From
then on they recover raw MD owners from a dedicated scanned GC allocation kind
before reading their headers, then intern the current payload's managed wrapper.
The calloc fallback indexes its never-freed raw MD allocations instead. Neither
path copies the cell or retains an extra GC root, so saved and returned aliases
remain live across writes and collections. Exact typed headerless reads keep
their raw ABI.
An erased indirect read can materialize an identity wrapper; pending objects and managed byrefs
on the IL evaluation stack therefore stay live across `ldind.ref` and `ldobj` on Web.
Runtime argument-exception helpers likewise keep earlier managed operands live
while constructing later message, parameter-name and boxed-value operands.

#### Portable vector lowering

Portable-vector `IsSupported` describes the element type independently of the
Highway or scalar backend. At every portable vector width,
`IsHardwareAccelerated` is true with Highway and false with scalar emulation.
Native-integer lane counts, sequences and copy bounds use target storage size,
not the transpiler host width; emitted source stays target-independent.
Copy destinations are measured in their own elements, so a byte span must hold
the complete vector byte width even when the source has wider lanes.
Direct, boxed and interpolated vector formatting use the managed lane
signedness, including for `nuint`. Mapped `bool` and `char` vectors throw
`NotSupportedException` before formatting any lanes.

Floating-point to integer conversions truncate toward zero, clamp overflow
and map NaN to zero. On x64 the signed `Native` forms return the destination
minimum for NaN and overflow on both backends. The other `Native` paths use
the saturating conversion. `NarrowWithSaturation` clamps integer lanes and
preserves IEEE floating-point narrowing, including overflow to infinity.
`Round` preserves the sign of a zero result and validates `MidpointRounding`
before processing any lanes.

Shift counts are masked to the lane width, including negative counts.
Floating-point shifts operate on the IEEE bits, with arithmetic right shift
extending the sign bit. For a signed minimum and a nonnegative sign operand,
`CopySign` retains the minimum with Highway, including for `Vector64`.
The scalar backend throws `OverflowException`.

Floating-point arithmetic sequences round the product before adding the start
value, even at index zero. Harmonic sequences take the reciprocal of each
term. For floating-point `Vector256` and `Vector512` harmonic sequences, the
scalar backend recursively splits the vector in half. Each upper half starts
at `start + halfLaneCount * step`, with separate rounding after multiplication
and addition. Highway uses full-width indices.
Floating-point geometric sequences compute each power independently
before scaling by the initial value. `Zip` interleaves corresponding lanes
across the full vector width and `Unzip` gathers even and odd lanes from
the left input followed by the right. For single-lane vectors both zip
results and the even unzip result take the left input. The odd result is
zero. Concatenation always selects halves of the byte storage.

The `Vector4` length, distance and normalization operations retain CoreLib's
managed `Vector128<float>` helpers. Sign-bit extraction and stores use the
named components of `Vector2`, `Vector3` and `Vector4`. CoreLib's pointer
and by-ref stores copy exactly the component bytes, with `StoreUnsafe`
offsets measured in elements. Aligned loads and
stores, including non-temporal variants, retain CoreLib's alignment checks
and throw `AccessViolationException` before accessing a misaligned address.

The public floating-point portable-vector `MultiplyAddEstimate` overloads use
an explicit nonfused software profile: each lane's product rounds in its declared
precision before addition, independently of the Highway backend. This is one
permitted estimate, not bit parity with a CLR that selects fused hardware
instructions. NaN payloads are not contractual. Ordinary IEEE compilation is
required; an explicit `HotPath(FastMath = true)` retains its relaxed contract.
The strict `FusedMultiplyAdd` and existing scalar routes remain independent.
Exact CoreLib declaration and raw-reference authority guards the finite public
family. Generic member references and method specifications are unsupported and
cannot gain concrete overload authority through caller substitution or address
resolution; internal
generic declarations remain outside this intrinsic cut.
Calls, addresses and retained wrappers share the same lane implementation.

Public floating-point portable-vector `Lerp` uses the same nonfused estimate
profile and exact declaration authority. Its composition is
`MultiplyAddEstimate(left, One - amount, right * amount)`, with each intermediate
rounded to the lane type. It neither clamps the amount nor shortcuts endpoints;
exceptional operands still participate. Scalar Lerp and internal generic vector
Lerp remain separate. Concrete Vector2/3/4 callers keep their managed wrappers.

Public floating-point portable-vector `Log` and `Log2` use the corresponding
typed scalar C++ operation independently for each lane. The scalar library's
platform-dependent accuracy applies; accelerated CLR polynomial results need
not be bit-identical. Ordinary IEEE semantics are required, including gradual
underflow and domain classification; NaN payloads are not contractual. `Log2`
is not computed by dividing `Log` by a rounded constant. Exact CoreLib unary
declarations and raw references guard both direct and callable routes before
cache reuse. Internal generic logarithms remain excluded. Concrete Vector2/3/4
callers keep their managed wrappers, including positive-one padding.

Portable-vector magnitude selection admits only exact public generic CoreLib
`MaxMagnitude`, `MinMagnitude` and their `Number` declarations closed over
supported numeric elements. Floating-point lanes reuse the scalar selection
helper; NaN propagation versus numeric selection and signed-zero magnitude ties
remain distinct. Integer magnitudes use unsigned arithmetic so a signed minimum
does not overflow; equal magnitudes select the larger signed value for maximum
and the smaller for minimum. Unsigned lanes use ordinary numeric ordering.
Operands are evaluated once, and concrete Vector2/3/4 callers retain their IL.
Original generic signatures and method arguments are checked before cache reuse;
other element types cannot fall through to a fabricated default result.
For positively admitted unsupported managed value types, magnitude methods
preserve the genuine managed Count/ThrowHelper path. The hardware and
software prefixes must both reach that guard before any lane operation; the
hardware prefix is checked through its exact VectorMath/Abs dispatch. This
route neither enables unsupported arithmetic nor invents a vector result.
Fixed-width paths authenticate lower-half descent to the actual Vector64 Count
guard on both branches; an outer-width Count is not substituted.


Portable-vector `MaxNumber` and `MinNumber` reuse the scalar numeric-selection
helpers for exact public generic declarations closed over supported numeric
elements. Integer lanes use ordinary signed or unsigned ordering. Their signed
numeric ordering is distinct from magnitude selection. One NaN
selects the number; signed-zero ties select positive zero for maximum and
negative zero for minimum. Direct and callable routes validate original
signatures before cache reuse and evaluate operands once. Unsupported
managed-value routes validate both hardware and software branches before calling
the genuine Count guard. The hardware proof follows MaxNumber through Max and
GreaterThan, or MinNumber through Min and LessThan; comparison guards precede
selection. Fixed-width branches authenticate strict lower-half descent to the
closed Vector64 Count guard, including the comparison dependencies. Raw bridge
and half-call arguments remain distinct, and cached models cannot replace their
declaration or inner-body authority. These proof dependencies do not admit
unsupported Max, Min or comparison arithmetic.

Portable-vector division broadcasts a scalar divisor and uses the same lane
operation as vector division. Integer lanes apply the scalar division checks
in lane order. Narrow signed operands divide as Int32 before truncation.

Numerics `Vector.SquareRoot<T>` and fixed-width `Sqrt<T>` share a lane helper.
Floating-point lanes use Highway when enabled and typed scalar square roots
otherwise. Integer lanes follow CoreLib's `Scalar<T>.Sqrt` rounding through
`MathF` for byte and short widths and `Math` for wider lanes. Negative integer
inputs yield zero without a native NaN-to-integer cast.

The concrete `Vector.GetElement`, `WithElement` and `ToScalar` overloads over
Vector2, Vector3 and Vector4 use exact CoreLib declarations and named Single
fields. `ToScalar` reads X directly. Indexed access checks bounds before field
selection and copies component bits without mutating the source. Direct calls
and retained callable targets share this adapter. As in the managed software
body, an invalid index throws ArgumentOutOfRangeException with parameter
`index` and no actual value.
The CLR JIT's hardware Vector4 intrinsic instead omits the parameter name. This
bounded divergence is independent of the native Highway setting; strict software
CLR comparisons disable hardware intrinsics, while separate hardware-oracle
results retain the differing exception text.

`Vector.As<TFrom,TTo>` keeps a bounded callable guard when either element is an
admitted unsupported managed value. Exact declarations, raw MethodSpecs and
caller contexts bind both elements before cache reuse. A scan may defer exact
scoped numeric-width placeholders without constructing a callable; call and
address taint requires a concrete body before emission. Strict resolution still
rejects placeholders and malformed signatures cannot use this deferral. The
original body must call the source guard before the destination guard; both calls
must target the same genuine helper with their original generic argument. Its resource-bearing
throw and pure supported-element whitelist are validated. The first unsupported
guard is retained; a preceding known-supported guard has no effects, and later
conversion code cannot execute. No unsupported vector layout, bit reinterpret or
synthetic default result is produced. Numeric-to-numeric reinterpretation copies
the vector bits for direct calls and callable method groups. Calls, stored
addresses and retained callable bodies share this authority without expanding
reflection discovery.

The finite Numerics `Vector<T>.op_Explicit` and `Vector.AsVector{numeric}<T>`
forwarding families retain their ordinary managed IL for admitted unsupported
managed sources, reusing this `As` guard. Exact owner, raw signature and caller
context checks precede cache reuse; this adds no vector layout or numeric operation.

#### Numeric vector value semantics

Closed supported numeric `System.Numerics.Vector<T>` and
`System.Runtime.Intrinsics.Vector64/128/256/512<T>` values share lane-value
equality and hashing across direct calls, constrained calls, default comparers and boxed
object hooks. Typed `Equals` accepts paired NaNs and signed zeros; numeric
operators, equality masks and reductions retain numeric floating comparison.
Floating hashes reuse the scalar normalization policy. Lane count follows target
storage width within the existing vector ABI, not the host CLR's SIMD width.

Metadata admission validates the original owner and signature before legacy
vector dispatch or context-insensitive reference caches. Box hooks check exact
managed type identity before reading payloads; boxed `IEquatable` dispatch has
its own exact interface adapter. A typed method-group delegate binds the exact
intrinsic wrapper through the existing boxed-receiver adapter, not a nonexistent
managed vtable slot. Unsupported closures do not acquire numeric value
semantics from a shared native representation. Fixed families have independent
owner identity and width authority; a native alias does not establish managed
family identity. Runtime helpers, comparator casts and interface/delegate
arguments carry the admitted width together.

Box payloads need not meet an over-aligned value's native alignment.
`unbox.any` copies into aligned storage after the existing type/null checks;
nullable copies use an underlying-value temporary before field assignment.
`unbox` remains an alias to the original payload. Vector value-method receivers
and box hooks likewise copy payload bytes rather than forming aligned loads.
The VectorProbe gates cover value/numeric distinctions, boxed identities,
callable routes and alignment-sensitive tuple/nullable copies.
Non-intrinsic field accesses in ordinary emitted fixed-vector-bearing containers
use byte-offset copies through managed pointers, including companion fields. Field
addresses remain aliases to original storage; boxed methods do not run on a
detached receiver copy. Indirect value copies and constrained boxing likewise
use aligned temporaries without changing receiver mutation or GC barriers.
This storage rule does not admit unsupported elements as numeric values or
change intrinsic vector half-field and arithmetic pointer lowering.

Fixed vector owners and containing inline layouts preserve the boundary between
unmapped and intrinsic storage during canonical substitution. A fixed value
operation on canonical elements specializes through its own shared-trial taint;
its placeholder is never admitted as a supported numeric element. Speculative
boxed interface resolution defers concrete admission, and real caller contexts
validate raw references before cache hits. Numeric-only operation bodies may
therefore specialize, while ordinary scalar/enum sharing and compatible numeric
layouts remain available. Genuine unmapped fixed closures over closed,
non-generic, non-byref-like value elements use separately validated CoreLib
value-method bodies, not numeric lane helpers. Their Count and unsupported-element guards retain the
real managed exception path; object equality still checks the boxed type before
calling typed equality. Fixed owner and facade operations taint canonical element
trials so an unsupported enum cannot borrow a numeric guard or representation.
Mapped unsupported primitives, reference elements and generic value elements
remain outside this bounded managed-body policy. Numeric operators and hardware
capability reporting retain their existing policies.

#### SIMD alignment defaults

Ordinary constrained calls to `ISimdVector<TSelf,T>.get_Alignment` resolve the
slot only for authenticated closed numeric vector owners. The exact private
`MethodImpl` body is materialized without opening the mapped owner's full method
catalog. Fixed widths execute their installed constants; `Vector<T>` retains the
existing target-profile `Vector.get_Alignment` to `Vector<byte>.Count` route.
Raw slot, receiver, bridge and dependency authority is checked before cache reuse.
Canonical trials specialize rather than borrowing a numeric closure. Unsupported
element closures cannot fall through to ordinary static-interface resolution.
The default body's alignment check and genuine `ThrowAccessViolationException`
body remain managed IL, preserving exception type, argument order and memory
effects without substituting the public aligned-memory facades.

For `Vector<decimal>` and fixed-width vectors over `char`, `Int128` or `UInt128`,
the retained aligned load/store default executes its CoreLib alignment branch.
Only its two authenticated constrained calls may use the concrete alignment
getter and the unsupported-element exception. The terminal call follows the
exact unsafe slot, its vector implementation and the facade's leading type
guard to the CoreLib resource-bearing exception. It cannot read or write the
pointee. Fixed-width alignment comes from the installed getter, including
images that cap a wide vector's required alignment below its size.

The remaining authenticated aligned defaults over `decimal`, `char`, `Int128`
and `UInt128` raise `PlatformNotSupportedException`. Callers evaluate their
arguments before entering either body. Public facades, other default methods
and direct calls to the alignment slot retain their existing admission rules.

#### Unmapped vector value methods

Genuine unmapped `System.Numerics.Vector<T>` closures over nongeneric,
non-byref-like value types retain their managed `Equals`, `GetHashCode` and
`Count` bodies. This is not numeric-lane support. Object equality first checks
the exact boxed type, returning false for null or a different type. Typed
equality and hashing reach `Count` before accessing elements. Its exact generic
unsupported-type guard retains real IL and uses the existing resource-bearing
`NotSupportedException` sink; it is not an unconditional `ThrowHelper` sink.
Constructor bodies retain their own argument-validation order.
The retained unsupported `GetElementUnsafe` fallback is not a lane-access
implementation: the value-method loops must reach throwing `Count` before
entering their lane bodies. No arithmetic or reinterpretation support follows
from retaining this family.

The numeric intrinsic predicates and box/address adapters remain separate from
managed-body admission. Raw declarations, receiver types and references are
validated before normal managed dispatch, including the installed owner's and
interface's distinct generic-parameter attributes. Reference, nullable,
generic-struct and byref-like arguments are outside this bounded fallback;
that exclusion does not assert that the unconstrained vector owner forbids all
such instantiations. Boolean and Char use their own mappings, not this fallback.

An unmapped vector keeps its identity during canonical argument substitution.
A containing type cannot share a canonical layout if an inline vector field
would change between managed storage and the intrinsic representation. The
check follows nested value storage and base storage, not arbitrary reference
graphs. Canonical value arguments and generic-method return/value/byref
signatures use the same storage boundary; ordinary enum and supported
numeric-vector layouts can still share. Bodies performing Numerics vector
operations on canonical element arguments specialize through shared-trial
taint: an integer-width placeholder can also denote an unsupported enum. This
conservatively specializes numeric-vector operation bodies too, without
disabling ordinary scalar/enum sharing or changing constructor bodies.

#### Platform ISA contract

The `System.Runtime.Intrinsics.X86` / `.Arm` / `.Wasm` families are one
capability contract, not a set of independent constants:

- **One token macro per family.** `runtime/core/isa/dn2cpp_isa_tokens.g.h`
  defines `DN2CPP_ISA_<Arch>_<Type>` from the target macro
  (`DN2CPP_TARGET_X64` / `ARM64` / `WASM32`, `runtime/core/dn2cpp_cpu_features.h`)
  and the run-time feature word. The transpiler emits the **token**, never a
  host-derived constant: the self-host fixpoint requires the emitted text to be
  a function of the inputs alone, and the machine running the transpiler is
  not one of them.
- **Non-lowered getters const-fold to 0.** `BranchLiveness` then prunes the
  guarded arms, so their icalls never enter the reachability tree, and a call
  to one of the family's instructions routes to a `PlatformNotSupportedException`
  throw — what .NET does when `IsSupported` is false. Lowered getters read the
  token at run time, and every lowered helper re-reads it before executing
  (`dn2cpp_isa_require`): a call made while the token is false — the CPU lacks
  the ISA, or `DN2CPP_CPU_FEATURES` masked it — throws
  `PlatformNotSupportedException` as .NET does, never the instruction.
  `X86Base.CpuId` is the target-capability exception: .NET implements it as
  an x86 QCall, so disabling hardware intrinsics makes `X86Base.IsSupported`
  false without disabling `CpuId`. Its generated helper omits the token check
  on x86 and retains the foreign-target throwing stub.
- **Cut ⟹ route via the `MdPlatformIsa` row.** Its predicate is the
  `ClassInfo.PlatformIsa` stamp rather than a name table: the nested types
  (`X64`, `Arm64`, `VL`, `V256`, `V512`) have bare names, so only a stamp made
  when the class is classified can tell `Sse2.X64` from any other `X64`.
- **Lowered is a proof, not a flag.** `tools/gen-isa-map` writes a family as
  Lowered into `src/Dn2Cpp.Transpiler/CoreIntrinsics.PlatformIsa.g.cs` only
  when every public static method of it has a helper
  (`dn2cpp_isa_<arch>_<type>_<method>_<argsig>`) under `runtime/core/isa/`, and
  every family it implies is Lowered too — the families whose feature bits lie
  in the implication closure of its own (`DN2CPP_CPU_FEATURE_TABLE` parents),
  which covers the enclosing family and .NET's instruction-set implications
  (`Dp` ⟹ `AdvSimd`, `Popcnt` ⟹ `Sse42`). A child true beside a parent folded
  to 0 is a state .NET never has, and BCL code guarded by the child would reach
  the parent's throwing calls. `gates/build-and-run-platform-isa-surface.sh`
  re-derives both rules from the csv and the header.
- **Every Lowered helper is exercised.** `Exercises.g.cs` in the probe, written
  by the same generator, calls each mapped method with fixed inputs and prints
  the bytes. By default the native gate builds a shared X86 and Arm image
  (`native`) and runs each architecture's contract separately. It reports the
  independent reachability checks as skipped. `DN2CPP_PLATFORM_ISA_FULL=1`
  builds separate shards for the X86 family groups and for Arm, each with its
  own table and exercise roots. Both profiles check that every native row,
  top-level exercise and invalid-immediate witness is assigned exactly once,
  and that each image contains only its assigned exercise bodies. For each
  architecture the gate compares the combined contract output and exit status
  with the corresponding .NET runs on the same host.
  `Wasm.PackedSimd` has no such oracle (no host .NET answers true for it), so
  its run is frozen in `gates/expected/platform-isa-wasm-simd.txt` and every
  row with a portable equivalent carries a `@ref` cross-check against the
  `Vector128` layer, an independent implementation; the gate refuses a mismatch.
- **wasm SIMD is a build axis.** A module either carries SIMD instructions or
  loads on an engine without them, so the wasm detector answers from
  `__wasm_simd128__` and the CMake option `DN2CPP_WASM_SIMD` (`-msimd128`,
  PUBLIC on the runtime so every TU agrees with the detector) is what makes
  `PackedSimd.IsSupported` true. The helpers' real bodies exist only under that
  macro; a scalar wasm build compiles their throwing stubs.
- **AVX10.2 needs a positive policy decision.** Raw CPUID detection retains the
  hardware fact, but `Avx10v2` and the V512 `AvxVnniInt8` / `AvxVnniInt16`
  surface enter the effective set only under `DN2CPP_ENABLE_AVX10V2=1`, matching
  .NET's default-off policy. The compiler-capability guard is an independent
  requirement, so the opt-in cannot expose helpers the compiler cannot build.
- **AvxVnni has two encodings.** The AVX-VNNI (VEX) instruction set is
  preferred. When only the AVX512v3 set is usable, its EVEX instructions serve
  the same narrow vectors. `V512` uses only EVEX. On Windows, each route
  requires the corresponding OS-enabled XState as well as XCR0 support.
  Masking `AvxVnni` disables the family; masking an AVX-512 prerequisite
  disables only its EVEX route.
- **The mask intersects policy.** `DN2CPP_CPU_FEATURES` narrows the post-policy
  detected set (the effective set is the implication closure of policy ∩ allowed)
  and can never opt into AVX10.2 or make a getter true that detection left false.

#### Task creation options

Native tasks retain public creation-option bits independently of their lifecycle.
Task.Run delegate tasks carry DenyChildAttach. Its unwrapping promises carry None.
Constructors, completion sources and StartNew retain their supplied public bits,
while continuations exclude condition and synchronous-execution flags. Forwarding
operations preserve the original task and its options. A cancellable delay adds
RunContinuationsAsynchronously when cancellation invokes its callback. Completion
unregisters the callback so later cancellation leaves the options unchanged. A
registration detached by Cancel can still be disarmed until its callback is claimed.
The options word is atomic because cancellation can update it concurrently with reads.
Creation flags describe the task while scheduling follows the existing native
contract for parent attachment, cancellation and scheduler selection.

#### Task scheduling state

A protected start is a single claim, independent of a task's origin and terminal
state: cancellation or a previous start prevents it, but successful or faulted
promises need not have been scheduled. The claim alone neither queues nor invokes
a delegate. Cold starts, queued delegate work and eligible continuations publish
their scheduling phase; unwrapping promises do not inherit the delegate's phase.
A settled status takes precedence over WaitingToRun or Running. Await registration
leaves the awaited task's start claim alone.

`Task.Run` unwraps a pending inner task through a native completion callback.
The delegate releases its worker after registering the callback. The inner
task keeps the proxy reachable and forwards its result, fault or cancellation.
`Task.Factory.StartNew` returns the inner task as its result immediately.
Only work that can make progress counts toward the blocking wait's deadlock
check. A pending proxy adds no claim of its own.

A pool worker shares uncaptured awaits and yields with other pool workers.
The continuation stays on the registering worker's queue until a worker
claims it under the queue lock. This also lets a synchronous wait on that
worker run the continuation when all other workers are busy. The shared
clock offers elapsed pool timers to the same fixed pool. A worker and a
local wait compete for the same timer entry. A synchronous `Post` or scheduler
hook can wait on a later timer in any queue the publisher has reserved.
While a pool queue is reserved, the pool submits these hooks to their
captured targets after native joins finish. This includes local timers in
a mixed batch and nested publications. Host-only batches retain inline
submission. Host frame queues and blocking wait wake-ups keep their affinity.

While a console entry or a user thread blocks outside the task pump, the pool
can claim its ready and newly posted unbound continuations. The shared clock
offers timers due during the wait to the pool. The waiting thread never runs
those callbacks, so it cannot reenter an application lock it holds. Returning
from the wait withdraws unclaimed work from the pool. Task waits alone keep
their cooperative execution order.

A blocking task wait counts another thread executing a console entry, a native
callback or an engine callback as a possible settler. Nested callbacks share
the thread's existing participation. A timed `Thread.Join` can return control
to the entry, so it still counts. An indefinite managed wait withdraws the
entry while parked, and the thread that signals the wait restores it before
returning to managed code. A task wait can still run its entry scheduler's
queued work before parking. Returning to the host ends participation even if
the thread stays registered with the collector.

On threaded targets, a positive `Task.Delay` counts elapsed time from
registration on the steady clock. A blocking wait or idle pool worker
publishes local timers in deadline order, with registration order breaking
ties. When no work is runnable it sleeps until the earliest deadline or a
notification. The host frame pump checks elapsed time without sleeping.
On threadless Web, blocking waits can advance cooperative delays in logical
time once the run queue is empty.

A zero-duration `Task.Wait(TimeSpan)` probes the task without running queued work.
Finite waits publish elapsed local timers, including timeouts and joins. When
the task is a delay on another thread, the wait observes both timer queues in
wall-deadline order, with registration order breaking ties.
A positive wait drives owner-local delays against its steady-clock deadline.
On a threaded target it lets the pool run context-free continuations, so a
callback blocking on the caller cannot prevent the timeout. Delays created by
those resumptions retain their wall deadlines. `ConfigureAwait(false)` and
continuations on the default task scheduler can run on the pool. Host-thread
callbacks stay on their owner.

`Task.Yield` and pending `Task` awaits that request capture use the derived
managed `SynchronizationContext` installed at suspension. Its virtual `Post`
runs outside the task lock. With a null or base context, a visible managed
`TaskScheduler` receives a separate task whose delegate resumes the await.
Yield queues that task with `PreferFairness`. A pending Task await can offer
inline execution when its completion permits it and runs on the captured
scheduler or a pool thread. A refusal queues the task on the same scheduler.
Native joins drain before managed scheduling callbacks can reenter user code.
Native host-installed contexts retain their owner's pump.

Direct Task, configured Task and Yield awaiter registrations use the same
capture rules. `ConfigureAwait(false)` uses the context-free path.
`ForceYielding` makes an already-complete task suspend and, without a captured
scheduler or context on a threaded target, queues its resumption on the pool.
Non-generic `SuppressThrowing` observes a failure without raising it.
Source-backed ValueTasks use their own registration protocol.

`Task.Factory` and each closed `Task<TResult>.Factory` keep one GC-rooted
instance of their declared factory type. The default constructor leaves the
cancellation token, scheduler and options at their zero values.
`FromAsync` with a Begin delegate taking only the callback and state retains
CoreLib's Begin/End bridge. The returned `IAsyncResult.CompletedSynchronously`
selects whether the caller or the callback runs End. Both complete the same
typed promise, including the exception and token of a canceled End.

A reflected constructor handle has the CoreLib type `RuntimeConstructorInfo`.
Its native payload identifies the declaring method row and the reflected owner.
It has no CoreCLR invocation state: `MethodInvoker` and `ConstructorInvoker`
over it raise `PlatformNotSupportedException`, while `ConstructorInfo.Invoke`
remains supported.
The handle and the pool scheduler take their TypeDef attributes, tokens and
retained member rows from their defining CoreLib module. Application and
reference assemblies can declare the same internal names with their own
identities and layouts.

The default scheduler has the CoreLib type `ThreadPoolTaskScheduler`.
Its internal constructor creates another scheduler using the same native worker
pool. Each task keeps its assigned scheduler, so `TaskScheduler.Current` observes
that specific instance inside the delegate unless `HideScheduler` is set.
Pool schedulers and generated subclasses share the `TaskScheduler.Id` field and
counter, independent of task IDs. Each pool scheduler claims its ID during
construction. The default instance is constructed when scheduler statics
initialize. The protected parameterless base constructor leaves the derived
instance's ID unassigned. Its CoreLib debugger registration is inactive under
dn2cpp, where `Debugger.IsAttached` is false.

`Task.Start(customScheduler)` hands the started task to the scheduler's virtual
`QueueTask` on the calling thread. Cancellation asks the assigned scheduler to
remove pending work through `TryDequeue`. If the queue rejects a pending task,
`Start` rethrows the `TaskSchedulerException` stored on the faulted task. If the
queue completes the task before rejecting it, `Start` raises `InvalidCastException`
and the task records the rejection alongside any delegate fault. If rejection
wins while another thread runs the delegate, its later finish raises
`InvalidCastException` and appends any delegate fault after the rejection.
The task signals its continuations once.

`Task.Factory.StartNew` assigns the task's closed result type and its scheduler
before handing it to managed `QueueTask`. A factory task observes cancellation
when the scheduler executes it, including when its token was already canceled.
`ContinueWith` waits for its antecedent and applies its outcome filter before
dispatch. Cancellation withdraws an eager continuation from a pending antecedent.
`LazyCancellation` defers cancellation until the antecedent settles. Pool
continuations check their token before invoking the delegate. The assigned
scheduler receives eligible continuations. A queue rejection faults the
continuation. Cancellation can withdraw work from a managed scheduler via
`TryDequeue`. With `ExecuteSynchronously`, the scheduler first receives an inline
offer unless the pending antecedent required asynchronous continuations.
`RunSynchronously` also offers inline execution. After a refusal it queues the
task and waits directly for completion.

An indefinite wait on a single task offers its pending delegate to the assigned
managed scheduler through `TryExecuteTaskInline(task, true)`. `Task<TResult>.Result`
and synchronous Task awaiter reads share this path. A refusal leaves the queued
task available to its scheduler. A failing inline hook raises
`TaskSchedulerException` on the waiting thread. The task keeps its own outcome.
Finite waits observe their deadline without an inline offer.

CoreLib's protected `TaskScheduler.TryExecuteTask(Task)` checks the assigned
scheduler before claiming its delegate. A managed scheduler runs its queued task
once on the calling thread. A canceled task returns true to its owner even on
subsequent calls. During execution, `Task.CurrentId` identifies the task and
`TaskScheduler.Current` supplies the scheduler for a nested `Task.Start()`.
`HideScheduler` exposes the default scheduler. Nested execution restores both
values when the delegate returns.

A direct call to `TaskScheduler.TryDequeue(Task)` runs the CoreLib base body and
returns false. Virtual calls on generated schedulers use the receiver's override.
Pool schedulers throw `PlatformNotSupportedException` for this operation because
the native worker pool does not expose a worker-local queue.

The retained CoreLib `TaskScheduler.TryRunInline` helper rejects native promises,
actionless precompleted tasks, unassigned cold tasks and continuations, invoked
delegates, and canceled tasks without running work. A protected start alone does
not assign a scheduler to a continuation waiting on its antecedent.
A cold task whose scheduler was assigned after a separate protected start keeps
its unqueued work. The default scheduler can invoke that work once when it is not
claimed to be queued; claiming it was queued returns false without consuming it.
Cold delegate execution acknowledges a caught cancellation
exception only when its token matches the task's requested, non-default token.
It retains that exception's identity; other delegate exceptions fault the task.
Other pending inline work throws `PlatformNotSupportedException`: native queues do not
expose the managed scheduler's queue-removal and virtual inline-dispatch protocol.
This boundary does not replace public native task scheduling or silently decline
eligible work whose dispatch is not represented.

The retained `TaskScheduler.InternalQueueTask` submits an undispatched cold
delegate to the default native worker pool. It neither assigns the task's
scheduler nor takes its protected start. A worker can therefore be running or
finished when the first start claim succeeds. A cancellation requested before
dispatch settles an unstarted cold task at the queue boundary; when a protected
start already won, the worker observes the request. A custom queue or assigned
scheduler, a dedicated `LongRunning` thread, or a task
without a reusable work descriptor requires scheduling capabilities this
helper does not implement; it throws rather than using a different queue or
pretending to enqueue the task. The threadless Web target also refuses it.

#### Task cancellation identity

A native task stores its associated cancellation source independently of callback
registrations. Delegate tasks retain their supplied token after success or failure.
Promise tasks start without an associated token and publish one only when a
cancellation transition wins. Losing completion attempts cannot change that token.
The internal Task token getter exposes this state to ordinary CoreLib callers,
including TaskCanceledException(Task), without pruning debugger proxies or their
attribute metadata.

Cancellation propagates through the winning Delay, WaitAsync and unwrapping paths.
Non-generic WhenAll selects the first canceled completion, while generic WhenAll
selects the first canceled input. Faults still take precedence over cancellation.
Native cancellation exceptions use the emitted OperationCanceledException token
field offset, so caught exceptions and task-associated tokens preserve the same
source identity without assuming a managed field layout. The shared image
initialization registers that layout before managed entry points run. Cancellation
without a captured exception stores only its token and creates a fresh exception
when awaited. An actual captured OCE or TCE retains its identity across task
transfers, independently of its runtime exception type. The internal
Task.FromCanceled(OCE) factories retain that captured exception and its token,
including an unrequested token. Their lowering is distinct from the public
CancellationToken factories used by Task and ValueTask.

Cold tasks and unwrapping Run calls handle tokens that were already canceled at
construction. Queued delegate tasks check their associated token before invoking
the delegate. This does not add cancellation registrations to those tasks or
interrupt work after its delegate starts. Existing explicit unsupported scheduling
and parent-attachment boundaries remain in force.

#### Recording task faults

CoreLib `Task.AddException` appends to a lazily rooted managed
`TaskExceptionHolder`; it does not complete the task or signal its continuations.
The holder monitor orders records and observations without executing managed
enumeration under the task mutex. Delegate completion and the winning promise
fault transition publish the recorded fault list; direct promise success and
cancellation do not consult that list. Faults outrank a delegate's cancellation
acknowledgement. An empty initialized list is distinct from an absent list.
Promise cancellation replaces a recorded cancellation cause only when supplied a
new captured exception; it does not promote previously recorded faults.
Public completion-source setters that lose a fault reservation wait until the
winner publishes a terminal status, without holding the task mutex.

Await observes the holder and replays the first dispatch record. Blocking waits,
`Task.Exception`, and fault joins observe ordered snapshots. A canceled task
still exposes any recorded faults before its cancellation exception to a blocking
wait, without reporting a fault from `Task.Exception` or await. Joins and proxy
tasks transfer dispatch records rather than recapturing their source exceptions.
`TaskCompletionSource.SetFromTask` and `TrySetFromTask` require a completed
source. The generic destination copies its result slot on success. A fault
transfer observes the source even when the destination has already settled.
Awaiting a transferred cancellation preserves a captured exception or creates
a fresh `TaskCanceledException` referring to the destination task.
An already faulted task keeps its original first fault and exposes later records
without changing its published status or refiring continuations. Its first
managed holder starts with the settled native fault set and its prior observation
state, so rearming the holder does not lose earlier faults.

The internal `Task.Finish(bool)` settles a pending task without invoking its
delegate. It uses the same recorded-fault arbitration and release publication as
delegate completion: waiters see the terminal state, and the completion handle is
signaled before continuations dispatch. Recording a cancellation exception or
requesting cancellation alone does not acknowledge it. An undispatched action is
released; the task's public async state is retained. Where a struct payload
was never returned, result readers and generic joins expose its zero-initialized
value rather than interpreting the empty slot as a boxed address.

Finishing before delegate execution does not wait for children. Finishing after
execution can require child countdown and fault collection; either path can
also require parent notification. Native delegate scopes distinguish an actual
attachment from an `AttachedToParent` option with no eligible current parent.
The runtime does not own that parent/child completion protocol and explicitly
refuses this entry on tasks that participated in one. It also refuses to take
completion away from already dispatched native work, or to finish an already
reserved or terminal task. Ordinary native task scheduling is unchanged.

#### CoreLib promise task subclasses

A managed subclass of `Task` or `Task<T>` has the same `Dn2CppTask` prefix as
ordinary native tasks. Its internal promise constructor initializes that prefix
in place, preserving the allocating subtype's identity and trailing fields.
Generic promise constructors retain their CoreLib forwarding IL; the non-generic
constructors and `TrySetResult` enter the native task lifecycle. Only those
method declarations are modeled on the otherwise opaque generic task owner.
The state object is retained, and completion and await dispatch use the same
rules as other native tasks. Private promise construction accepts
`AttachedToParent` when there is no eligible parent. An active parent that
allows attachment requires child-completion tracking and raises
`PlatformNotSupportedException`. Public delegate constructors and
completion-source options keep their independent contracts. Stripping levels
change retention, not this layout.

SemaphoreSlim's retained private async-waiter add/remove helpers operate on the
native semaphore's queue and actual TaskNode links. The scanned semaphore keeps
pending nodes alive only for its own lifetime. Release detaches nodes and publishes
their completed status in FIFO order under the semaphore lock, then dispatches
continuations outside that lock. Synchronous waiters retain their reserved permits.
The public WaitAsync(Int32) overload uses the same queue: a zero timeout polls,
-1 waits indefinitely, and a finite positive timeout removes its node if its
timeout callback wins the semaphore lock before Release. On threaded hosts,
Release grants the permit to any still-queued waiter, even when the timer
was due but has not removed the waiter yet. Native waits share one on-demand
clock. Both timeout and Release publish task results and native joins directly.
For a pending finite wait, reusable workers submit managed Post and QueueTask
callbacks and run unbound continuations. A synchronous override can block
the registering thread while waiting for a sibling using ConfigureAwait(false).
Host-affine work and wake-ups for blocking waits stay on the original scheduler.
WhenAll retains each pending input's dispatch requirements regardless of which
input completes the join. Once native joins drain, all worker submissions
precede synchronous posts in the batch. Direct indefinite waits keep their
usual dispatch and relative order.

Completion publishes the dispatch requirements with the result. Even a
registration that loses the race with completion can run an unbound callback
without the owner's pump. Unwrapping a Task.Run result, forwarding a completed
task and joining settled inputs preserve that requirement across success,
fault and cancellation. Only the winning completion changes the destination.
Ordinary captured hooks can still run inline on the publishing worker.

Deadline callbacks use wall time for subsequent delays, including after a
managed Post, QueueTask or Yield. The execution mode travels with scheduled
work. An async delegate that awaits an already completed input picks up its
mode while reading the result. Restoring the previous mode on return keeps
unrelated work on a reused thread independent.

Host quiesce drains active callbacks, detaches
abandoned timed waiters without completing them, and joins the workers.
A retained semaphore can then grant permits to new waiters after restart.
Threadless Web has no concurrent clock worker: it uses the same wall
deadline in its task pump, and Release itself checks for an overdue waiter
after a long frame with no pump. This does not expose the other managed
SemaphoreSlim fields or grant support to other cancellation overloads.

#### Execution context

`AsyncLocal<T>` values live in CoreLib's `ExecutionContext`, whose bodies compile
from their IL. The runtime keeps each thread's current context in a slot that the
collector scans, null for the default context, and CoreLib's accesses to
`Thread._executionContext` go to that slot.

Only an image that can assign an `AsyncLocal` has any of this
(`Compilation.ExecutionContextFlows`: discovery reached
`ExecutionContext.SetLocalValue`). Every thread of another image stays in the
default context, so intrinsic rows answer for it and no lowering captures anything.

The flow is generated code over `runtime/core/dn2cpp_exec_ctx.h`. Where .NET
captures, `MethodCompiler.Flowed` binds the delegate that the runtime is to run,
and an await registers its resumption bound to the context of the suspension.
Both run in a `Dn2CppExecCtxScope`, which puts the thread's own context back also
when the callback throws, and so does the start of an async method. The `Unsafe`
twins, and every API while the flow is suppressed, hand the delegate over as it
is, and a thread of the runtime returns to the default context after each
callback. A run queue stands in for the pool: a continuation on it starts from the
default context, and a thread that runs it while it waits gets its own back.
`Parallel` binds every iteration, so none sees what another one assigned. An adopted
third-party async type flows no context. The thread that completes a pending
`IValueTaskSource` reads its result, under its own context. The current culture is
not part of the context.

An `AsyncLocal` with a change callback also brings in `OnValuesChanged`, which every
switch between two contexts then calls.

#### Runtime-async bodies

A method flagged `MethodImplAttributes.Async` carries synchronous IL whose `ret`
holds the unwrapped result and whose awaits are calls into
`System.Runtime.CompilerServices.AsyncHelpers`. `AsyncHelpers` is an intrinsic
type: `MethodCompiler.RuntimeAsync.cs` lowers every call into it, and none of
its CoreCLR continuation machinery is transpiled.

- **The method keeps its signature and ABI.** A body with no suspension site is
  one function. A body with sites keeps the signature as a wrapper forwarding
  to the resumable function `M__async`, emitted beside its frame
  `M__AsyncFrame` and the trampoline `M__resume`. Call sites, vtable slots and
  delegates bind the wrapper. The group is several definitions, so such a body
  is never emitted inline.
- **Completion goes through the native task.** The body allocates its task at
  entry and settles it instead of returning: `ret` sets the result, and a
  managed exception escaping the body settles the task faulted or canceled
  instead of reaching the caller. These are the transitions the state-machine
  builders make.
- **The frame exists only after a suspension.** The first suspension of an
  activation allocates the frame on the GC heap and saves the arguments, IL
  locals and residual evaluation stack; later suspensions reuse it. Byref and
  byref-like arguments and locals may point into the stack the activation is
  leaving, so they are not saved and read as default after a resumption.
- **A resumption re-enters `M__async` with the frame** and dispatches on the
  saved state. C++ cannot jump into a `try` block, so a site inside try bodies
  is reached through them: the jump lands on a label before the outermost
  enclosing `try {`, and each enclosing block opens with a switch forwarding
  the state one level in. A suspension leaves its try blocks by `goto`, which
  runs no handler. No site lies in a handler, so the exception-region
  bookkeeping is idle at every site.
- **The caller's value is settled before the resumption is registered.** The
  resumption may run on another thread as soon as it is registered, so the
  suspending activation reads nothing but its return value afterwards.
- **Awaits lower over tasks and `Task.Yield`.** An await on a `Task`, a
  `ValueTask` or a configured form of either registers the resumption on the
  native task. Plain and configured Task awaits and `Task.Yield` use the same
  context and scheduler routing as state-machine awaits. A literal
  `ForceYielding` can dispatch an already-ready Task without the submitting
  thread pumping its scheduler, and non-generic `SuppressThrowing` observes a
  fault without raising it. ValueTask keeps its separate source bridge. A body
  that awaits a custom awaiter is refused with `NotSupportedException`.
- **A shared generic body is not lowered.** The frame layout and the
  trampoline are spelled per closed body, so a runtime-async generic method
  compiles per instantiation.

Shapes outside this contract throw `NotSupportedException` naming the method;
README's *Language & IL* lists them.
`gates/build-and-run-async-combinators.sh` asserts opted-in user bodies.

#### Adopting a third-party async task type

`Compilation.AdoptCustomAsyncTaskTypes` is the one place a non-BCL type is
intrinsic-mapped, and it is automatic — nothing to add per library. A type
carrying `[AsyncMethodBuilder(typeof(B))]` is registered with its builder and the
awaiter its `GetAwaiter()` returns, and the three lower to the same runtime
structs the BCL Task family does; the member names are the BCL's by mandate, so
every existing Task/ValueTask intrinsic case fires unchanged. A struct task is
modeled on ValueTask and a reference one on Task, and the kind drives the
task/builder/awaiter keys together. Discovery never throws: `-r`-ing an assembly
must not fail on a task type the program never touches.

Adoption applies only while every cross-assembly reference stays inside the
mapped member-name and signature-shape contract: a metadata-only MemberRef pre-scan
(`RawAsyncAdoption.DeclineOutOfContractAdoptions`) declines the adoption of any
assembly whose task/builder/awaiter is referenced outside it (`UniTask.Yield()`'s
shape), so that library's real IL transpiles through the general pipeline — no
flag, one stderr notice naming the member.
`gates/build-and-run-custom-async-task.sh` asserts both directions. The scan
cannot see a same-assembly call (a MethodDef has no MemberRef row), so that one
still fails loud at emit, naming the adoption and the manual override.

`--no-adopt-async <assembly-simple-name>` (repeatable) is that override: it
declines adoption by hand, for exactly the same real-IL route. Per assembly,
not per type — sibling task types' promises interlock — and an unmatched name is
a hard error. `gates/build-and-run-gdtask.sh` proves the automatic decline on
the real GDTask end to end; `gates/build-and-run-unitask.sh` proves it on the
real NuGet UniTask, console lane.
`--cut "DeclType::Method"` (same hard-error rule and bounded semantics as
`AdditionalBoundedMethods`) is the carve-out lever for a genuinely untranspilable
corner, with its regression test in
`gates/build-and-run-transpiler-limits.sh`; nothing in the tree uses it, because
a per-library cut does not scale — ask first whether the wall is general.

#### Degrade or fail loud? (deciding an AOT boundary)

> **A DIAGNOSTIC API degrades. A LOAD-BEARING one fails loud.**

Ask what the *caller* does with the result.

- **Load-bearing → fail loud.** `Expression.Compile()`, and `DynamicMethod` and
  `Reflection.Emit` [without Runtime IL](#reflectionemit): the caller wants a
  delegate and cannot proceed without one, so any value handed back is a lie it
  then executes. Cut at reachability; call sites throw a catchable
  `PlatformNotSupportedException` naming the member
  (`Compilation.IsDynamicCodegenMember`).
- **Diagnostic → degrade, and say so.** `System.Diagnostics.StackTrace` /
  `StackFrame`: every caller proceeds regardless of what it finds. Under
  `--shadow-stack` the current-stack ctors materialize the live shadow stack's
  frame names; `StackTrace(Exception)` reuses the trace stamped at throw in every
  build; flag-off, a capture reports zero frames.

A degradation must **name itself** — a zero-frame trace's `ToString()` returns
`"   at <stack trace unavailable in AOT>"`, never `""`, since an empty string is
indistinguishable from an empty stack. Three corollaries: degrade only what is
actually unavailable (a caller-supplied `new StackFrame(file, line)` is not a
capture, and `StackTrace(IEnumerable<StackFrame>)` asks for a specific trace, so
it throws); where the degradation is a value the caller must handle, be sure they
can (a zero-frame trace's `GetFrame(i)` is null for every `i`, so those accessors
are null-tolerant); and a materialized frame is a rendered STRING, not metadata,
so `GetMethod()` stays null by design (argument at the intrinsic site,
`src/Dn2Cpp.Transpiler/MethodCompiler.EmitIntrinsic.Reflection.cs`).

**Before either verdict, ask whether the thing is unavailable at all.**
`System.Diagnostics.Tracing.EventSource`'s *delivery* surface no-ops, which is
not a degrade and needs no self-naming: every .NET write path opens with
`if (!IsEnabled()) return;` and no listener can attach in a native build. Its
*identity* surface (`Name`, `Guid`, `Settings`, `CurrentThreadActivityId`) is
answered for real from the type and the base ctor's arguments — "cannot be faked"
is a claim about the surface, not about the feature. Genuinely absent is
*observation*: `EventListener`'s member set is a loud transpile abort with a
named refusal, because a listener that constructs happily and receives nothing
forever cannot detect its own failure.

**And ask whether the runtime METADATA already holds the answer.** A member whose
result is a *function of the runtime type metadata* needs neither a compiled body
nor a statically reached instantiation, so reflection can answer it exactly for
type arguments no call site named (`Unsafe.SizeOf<T>` static,
`Object.MemberwiseClone` instance). Add a row to `g_meta_members` in
`runtime/core/intrinsics/dn2cpp_system_reflection.cpp`, which the *named* lookup
consults after the type's own rows miss. Four rules: partial intrinsic catalogs stay out of
`GetMethods()`, while Object's complete family and its ValueType/Exception
replacements share the named-lookup handles and override rules; the answer
comes from layout reasoning, never from `instanceSize`
raw (that field is the box-payload width); a row carries its own `attrs`, since
the lookup's `BindingFlags` filter and the row must not disagree; the lookup
walks the **base chain**, with the row still naming the declaring type.

Two limits. A type reached by a **type token alone** has no emitted field layout,
so where the layout model cannot compute an extent the emitter stamps
`DN2CPP_TF_LAYOUT_UNKNOWN` and the size/stride readers throw naming the type. And
an **intrinsic-represented** value type stamps its hand-written C++ struct's
`sizeof`; should one diverge from .NET, fix the *representation*, never
`dn2cpp_layout_size` — a static `Unsafe.SizeOf<T>`, an IL `sizeof` and the
array/`Unsafe.Add` stride are emit-time `sizeof` expressions no runtime override
reaches, so an override splits one question into two answers.

Gate placement follows the verdict: a degraded API can never sit in a
`corelib_diff_gate` (real .NET does the real thing) and goes in a
`corelib_freeze_gate`; a metadata-answered member matches real .NET, so its
section belongs in a `corelib_diff_gate` (`samples/dotnet/ReflectInvoke`).

#### Reflection metadata representation

The reflection and generic virtual dispatch contracts are in
[REFLECTION-DISPATCH-DESIGN.md](REFLECTION-DISPATCH-DESIGN.md).

`Dn2CppTypeInfo` keeps type identity, layout, inheritance, dispatch, generic
arguments and array classification directly addressable. The enum bit selects
whether a shared slot holds the enum's underlying type or a class finalizer.
The typed accessors never read the other member. Open generic definitions
are keyed by their defining assembly and full name; their member, constraint and
runtime-template metadata never shares an identity merely because names match.
Name lookup retains that assembly through structural generic resolution.
A direct `ldtoken`/GetTypeFromHandle can take the address of its immutable
embedded `System.Type`; the metadata emitter verifies that the handle owns
that object. Runtime-owned, lazy and dynamically resolved handles keep the
runtime conversion and its existing identity rules.
Reflection-only fields
are read through `reflection()`. Member handles and tables use the common
`Dn2CppMetadataHandle` / `Dn2CppMetadataTable` API in
`runtime/core/dn2cpp_metadata.h`; consumers must not assume a native row array.
Sequential scans advance from the current handle and preserve row identity.
Indexing a packed table starts at its first record.

`TranspileOptions.CompressMetadata` defaults to `true`. Setting it to `false`
through `--no-metadata-compression` forces native rows across all generated
metadata, overriding automatic and explicit packed selections. Selector
validation still runs. This changes representation without retaining stripped
types or members.

The producer is `CppEmitter.MetadataEncoding.cs` with row construction in
`CppEmitter.MetadataRecords.cs`. Its field order and integer signedness must
match the schemas in `runtime/core/dn2cpp_metadata.cpp`. Records carry a block
index, their padded byte extent and a presence mask as unsigned variable-length
integers; signed values use zigzag encoding. Pointer indices refer to constant
symbol pools. The codec's reserved local-block marker and backward offset
support records with an adjacent pool. Runtime-owned metadata uses native
constant rows, so retaining one builtin does not retain unrelated builtins
through a global pointer array. An omitted derived member flag uses
the recorded ECMA attributes; an explicitly recorded zero stays zero. Parameter
modifier knowledge remains separate from the modifier vectors and counts.
Parameter defaults use nullable factory pointers: a factory returning null records
a null default, while an absent factory leaves Invoke to the optional/no-default
rule. Factories retain constant bits and UTF-16 strings, including Decimal and
DateTime attribute constants. Invoke substitutes the canonical Missing singleton
before conversion and applies default/by-ref copy-back only after target success.

Return-parameter custom attributes come from ECMA parameter sequence zero and
follow the method owner's metadata format, including symbolic generic definitions.
The shared reflection summary preserves that parameter identity: data reads retain
rows only, while instance reads select attribute constructors and named setters
without retaining the declaring method's body.
ILDiet selects parameter provider metadata before lookup closure and constructs attributes
after bindings settle. A parameter's ordinary attribute roots follow its method's
execution root, including later body promotion, not a token for its declaring type.

Packed static records are aligned and identified by the low address bit in a
pointer-sized handle. Native static and dynamic rows retain untagged real
pointers; dynamic rows keep their existing GC roots. Native views read those
rows directly. Packed views decode onto the stack, and a temporary view's
address must not escape its expression. Member interning uses the original row
identity together with the reflected type, never the temporary decoded address.
A synthesized generic type's constructor and method rows, and a clone level's
interned method rows, store their original handle and replacement declaring type
in a delta descriptor.

Event rows retain original add/remove/raise method handles and an ordered vector
of other method handles. Event handles intern the row and reflected owner;
handler recipes substitute the actual declaring context. Inherited lookup drops
private declarations, then hides exact names before applying binding flags.
Accessor queries share method handles with ordinary lookup, including runtime
generic clones. Subscription uses the existing invocation guards; a recognized
subscription reaches the selected accessors, and metadata lookup alone does not
retain accessor bodies. Preservation retains all
accessor roles through both attributes and link descriptors.

Generic parameter constraints use immutable cold recipes on method descriptors
and type reflection rows. Within a generated translation unit, identical
signature nodes and ordered vectors share storage within their use. Recipes carry
no resolved generic context; each consumer still supplies its own arguments.
Identical method-definition signature records share storage in the same
translation unit. They do not identify their containing MethodDefs.
Formal method parameters are interned by the typical MethodDef, and formal type
parameters by the generic definition. `DeclaringMethod` returns that typical
definition through the shared method-handle interner,
independent of closed or inherited lookup contexts and constraint availability.
Type formals return null; nonparameters refuse the query. Recursive
initialization publishes identity and immutable parameter contexts under a cold
lock before relation queries resolve dependent parameters and F-bounds.
Reflection assignability completes nested formal relations before the shared
cast predicate caches an answer. Unloaded named recipes cannot resolve against
another assembly's matching name.
Stripped definitions expose formal identity, but constraint and relation queries
guard the declaring definition through `dn2cpp_require_metadata`.

Generic definitions project interface recipes against their own formal parameter
identities for public interface lookup and enumeration. The immutable reflected
closure includes inherited and fixed interfaces without changing executable
interface dispatch tables or retaining owner bodies.

Constraint recipes reuse existing array and compound interning. Constructed
constraints reuse an AOT or runtime-template identity when available; otherwise
they receive an interned metadata-only descriptor with no layout or dispatch.
Open compositions and closed descriptors without a runtime layout cannot enter
allocation or invocation. `ContainsGenericParameters` follows elements and
generic arguments, never constraints or ancestry. This cold representation does
not change generic-context slots, hot flag widths or the baked patch wire format.

Generic MethodDef signature recipes resolve type parameters against the actual
declaring context and method parameters against the typical definition.
Public signature queries and open `Make*` compositions share the constraint
interners without eagerly resolving parameter constraints. Constructed method
views retain their original definition, argument vector and reflected owner in
immutable cold rows; they never reuse a callable row's invoker. Public composition
validates declared constraints before publishing a handle. Closed method and
type arguments use the same recipes before AOT resolution. A closed method
binds its declaring type and method arguments separately, and reports the
offending argument, MethodDef signature and formal parameter on a constraint
violation. Its constructor and ancestry checks use defining type metadata even
when the image omits constructor bodies or interface dispatch rows. Open method
arguments participate in `ContainsGenericParameters` and the invocation and
delegate guards.
Runtime-template array member signatures retain structural recipes instead of
static array handles containing canonical placeholders. Their element arguments
resolve against the clone's declaring context, including metadata-only generic
elements without an executable layout. Metadata queries do not admit additional
executable members.

Runtime-template delegate binding resolves full location recipes after clone
publication, against the actual declaring level. Both sides share structural
interners; unknown names cannot establish equality. Raw address forwarding does
not permit canonical value or reference-slot access, and Invoke retains its
independent boxing and copy-cell checks.

Formal array covariance and generic variance require reference-type evidence;
an unconstrained or dependent parameter alone cannot establish a reference layout.

Generic definitions retain declared member rows decoded from their TypeDefs,
without a class specialization, object layout or executable thunk. The same
symbolic recipes describe methods, constructors, fields and property/event accessors.
Inherited lookup substitutes the actual declaring level while handles preserve
their reflected owner; method formals still belong to the typical MethodDef.
Open base compositions share these immutable tables and interned type identities.
Cold assignability completes a symbolic base before following its relations.
Member operations guard the actual declaring type before accessing storage or
calling an invoker. Literal values remain readable, and a closed declaring base
remains callable when reflected through an open derived type. Metadata retention
and packed/native storage use the same policy across definition emission paths.

`Compilation.ReflectionMetadata.cs` selects native storage for exact types
named by surviving `ldtoken`/`GetTypeFromHandle` pairs in reached IL. It uses
each closed scan context and excludes canonical placeholders, dead code and
folded-away type comparisons. Branch entries inside the pair prevent the
inference. The selection freezes before metadata emission; adding a choice
afterward is an invariant failure. Serialized attribute arguments and handle
values flowing through locals are outside this inference. Explicit
`ReflectionMetadataFormats` selectors override it without changing reachability
or reflection preservation. The CLI syntax is documented in the README.

The same policy recognizes the exact metadata name
`Dn2Cpp.Runtime.NoCompressMetadataAttribute` and custom attributes derived from
it. It walks attribute ancestry and the target's base-class chain through raw
metadata, resolving assembly scopes, nested definitions and generic base types
without materializing classes or adding reachability roots. Cycle guards and
definition-level caches bound those walks. A generic definition's marker applies
to every emitted constructed type. Containment, array elements, generic arguments
and implemented interfaces do not propagate the choice.

Storage precedence is global compression disable, explicit per-type selector,
attribute selection (including inherited selection), then automatic inference.
The CLI's exact-type selectors do not inherit. Runtime-owned storage restrictions
and selector validation remain in force. Attributes change representation only;
`[Preserve]` and the existing retention mechanisms still control which rows exist.

Open generic definitions retain the existing CLR-name-keyed runtime identity.
The emitter collects their concrete and token-site module owners before writing
rows. Native selection is the union of those owners' attribute policies and
surviving `typeof` sites. A qualified explicit format overrides that shared row;
conflicting explicit formats for the same physical row are rejected. This
aggregation does not merge closed-type metadata identities.

The selected format applies to the type's cold row and its own fields,
methods, constructors, properties, events, parameters, custom attributes and enum
members. Automatic and explicit choices do not propagate along inheritance;
only the attribute policy inherits. Generic arguments and array components
never inherit a format choice.
Empty cold metadata stays absent. Parameter and attribute interning includes
the format in its key; both formats retain stable original row identities and
constant initialization. Emission retains only the method- and constructor-table
symbols and extents of each completed pointer block, so completed block contents
can be released.

Method invocation reads an immutable dispatch plan. Each native row, each packed
record inside a generated block's method or constructor table and each
synthesized delta row publishes one plan, which every thread reads in place; a
local codec record is planned per call. Plans contain metadata and code
pointers, never receivers, arguments, results or resolved interface
implementations. Virtual dispatch remains receiver-dependent. Method and
parameter descriptors carry generic definition identity, generic virtual chain
roots and ABI pass modes.
Invocation validates arguments before entering a generated thunk, copies back
by-reference cells, boxes an unmanaged pointer result as
`System.Reflection.Pointer` and wraps callee exceptions. Reflective delegates retain
the selected row and closed signature; plans never retain invocation state.
`gates/build-and-run-reflect-invoke.sh` checks each operation's first and
repeated allocation budget. A published plan is keyed by its row's address
and never freed, which relies on generated images staying loaded, interned
native rows and synthesized delta rows never being freed or reused, and all of
them staying immutable; unloading, collecting or mutating them requires a new
plan lifetime contract.

Names remain directly comparable UTF-8 strings with exact and suffix sharing.
Static type registry keys reuse already pooled plain ASCII names; other keys
retain explicit UTF-8 literals. Type lookup encodes managed names as UTF-8
before comparing them, folding only ASCII case when requested.
In generated packed rows the schema distinguishes name fields from
executable and object pointers. A one-based image-wide name ID indexes a
32-bit UTF-8 pool offset, not a relocated pointer per type. These names are
resolved without startup work. Other packed pointers stay in their owning
block; builtin adjacent blocks and native rows keep real pointers. This does
not change the hot type header or row identity.
At every stripping level, packed method and constructor records on static
closed generic types share repeated name, token, flag, slot and arity values.
An odd zigzag value in the nonnegative MethodDef token slot indexes an image-wide
pointer-free descriptor. Declaring types, callable targets, closed
signatures and row addresses remain local. Native, runtime-created and
hot-update layouts do not use this encoding. Every generated image references
its reflection row-layout symbol so a stale runtime library fails to link.

Static closed types of the same generic definition and storage format share
identical cold type-reflection records that contain no per-type pointers.
Width-dependent records and records with member, attribute or layout references
stay local. A shared packed record uses the image's root block; an owner that
emits no local packed records does not allocate a block. Type handles, members,
and dispatch are not shared by this optimization.

Member and parameter `ToString()` format names and retained signature information
on demand. The formatter can read symbolic signature recipes without resolving
them to new runtime types; if the available signature is incomplete, it prints
the name. There are no preformatted display strings or roots introduced just
for formatting. Reflection search, type and member identity, and invocation do
not use these displays. `CustomAttributeData.ToString()` displays only the
attribute type; the argument data, order and factories are still retained
under the same rules. Sharing attribute metadata does not share the attribute
instances returned to callers.

Object and ValueType fallback rows answer named lookups through the common
handle API; member enumeration does not append those fallback rows. Reflection
discovery closes boxes produced by field reads, constructors, invocation results
and by-reference write-back before freezing layouts. Delegate invoker
declarations remain bounded by the finite signature closure.

Delegate method identities use a private catalog for runtime-owned and opaque
owners, registered before managed code runs. These rows do not enter named
lookup or member enumeration. Interface dispatch rows retain the selected
declaring method independently of its callable adapter; array identities retain
the CLR helper's requested generic arguments even when variance shares an
execution row. Reflection trimming preserves known selected declaring rows.
An unknown stripped level still refuses through `dn2cpp_require_metadata`.
A stripped level's backend-named field rows hold, for each name kept, every field
the level declares under it. Only `Type.GetField` answers from them, for an
exact-name, case-sensitive request on that level. `GetConstructor`,
`GetConstructors` and a `GetMember` over constructors read the constructor
table, which trimming keeps; other queries over the level's trimmed member
tables still refuse.

Retained delegate value members, multicast factories, operations and accessors
use callable bodies over the uniform invocation chain. Exact CoreLib declarations
and raw references share the same boundary with ILDiet; retention never scans
the replaced CoreCLR field or invoke-stub implementation. Named constructors use
the ordinary named binder and keep its invocation rows. `Delegate` declares the
value, operation and accessor bodies and `MulticastDelegate` only the named
constructors; direct calls, virtual calls, virtual addresses and reflection
enter the same body without a native vtable.
Reinitialization refuses
a multicast receiver or a binding already snapshotted into another chain. The
private multicast factory and CoreCLR VM constructor stubs throw without
interpreting CLR-owned storage or pointers. Their signatures alone do not root
invocation-list wrapper operations. When explicitly requested by reflection,
the wrapper is an ordinary managed value type containing a delegate reference.

Enum instance body replacement is declaration- and signature-specific; a static
helper with the same name does not acquire a boxed-receiver ABI. Closed integer
`Enum.ToString<TUnderlying,TStorage>` helpers read the raw underlying width and
share the existing native formatter. Their names/flags branches, scalar name
lookup and element/underlying-type queries read native enum metadata rather than
CoreCLR MethodTables or RuntimeType caches. Canonical width placeholders
specialize before selecting a primitive identity; other managed Enum bodies
remain outside this replacement family. Callable private leaves and RuntimeType enum query delegates use the same
native contracts as direct calls; stripping changes retention, not representation.

A recognized site that selects a virtual member marks its slot used, so every
allocated receiver's override is reached as for a call site. Through any other
reflective entry, a receiver's override runs only when a call site, a recognized
site or a preservation rule retained it; once reflection can enter rows
late-bound, each kept closed generic virtual row gets a dispatcher whose missing
cases refuse. An unretained override or body is a catchable
`PlatformNotSupportedException` naming the member, its assembly and a
preservation remedy, or the closed-generic remedy for a runtime instantiation's
override that no preservation rule can admit. Refusals for class vtable slots,
interface slots and generic virtual dispatch use the exact selected declaring
owner and metadata name, even when member metadata is stripped. Recording these
identities forms no closed methods and admits no member metadata or executable
bodies. Known preservation capability selects the remedy; unknown capability on
a runtime template gives both preservation and static-instantiation guidance.
Without a confirmed implementation identity, refusals give general guidance to
preserve the receiver's implementation. Reflection makes no instance of a user
type the image never allocates, whose overrides and interface slots are not
wired, and refuses the same way. `Invoke` of a member that returns such a value
type, directly or through a by-ref return, or writes
one back through a by-ref parameter refuses before the target runs, since it
would hand out the box; a
`CreateDelegate` binding of the same member passes the value unboxed and runs.
Ordinary compiled dispatch keeps its trap behavior.

`Marshal.PtrToStructure(IntPtr, Type)` admits boxed dispatch for finite known
value types. A runtime Type may use an already prepared box; creating an
unprepared box refuses before reading native memory into it.

This is an internal generated-code/runtime ABI: regenerate the C++ and rebuild
the runtime together. Changes must preserve streaming output, deterministic
pool indices, trim refusals and the direct type-test/dispatch paths.
`gates/build-and-run-reflect-invoke.sh` combines .NET parity with a native
codec boundary fixture and always runs the program's
`DN2CPP_REFLECTION_MEASURE` mode, which records per-operation first and
repeated allocations and clock ticks.
`gates/measure-reflection-metadata.py` compares those captures and measures
linked Mach-O sections and fixup payloads; retain symbols when attributing bytes
to individual metadata pools.

### C. A Godot engine call — godot lane

Engine-class bindings are generated: `BindingGenerator` emits the C# shim surface
(`src/GodotSharpShim/GodotShims.g.cs`) from `extension_api.json`, and
`GodotCallIntrinsics` builds the call map at runtime from the same JSON. A method
already within the supported marshalling shapes needs no work. To enable one that
is filtered out:

1. Widen the shape in `src/Dn2Cpp.Godot/GodotApi.cs` (`IsSupportedArgType` /
   `IsSupportedRetType` / `MapTypeToGd`).
2. The generic method-bind ptrcall (`dn2cpp_godot_call_ptrcall` and its `_ret_*`
   companions) covers the primitive shapes; add to `runtime/godot` only for a new
   shape.
3. Regenerate the shim:
   `dotnet run --project src/Dn2Cpp.Cli -- --generate-bindings extension_api.json`.
4. Use it in `samples/godot/GodotSample/MyNode.cs`; green
   `./gates/build-and-run-godot-sample.sh` and
   `./gates/build-and-run-godot-bindgen.sh` (the bindgen fixpoint).

Exception: builtin value-type instance methods (Vector3, Color, …) are curated
one `(type, method)` tuple at a time in `GodotApi.BridgedBuiltinMethods`.

### D. A new target backend — cross-lane

1. Implement `IEmitBackend` (+ `ICallIntrinsics` if needed).
2. Put the runtime under `runtime/<target>/`.
3. Add the option to the composition root in `src/Dn2Cpp.Cli`.

### E. A `[HotPath]` optimization knob — core lane

`[Dn2Cpp.Runtime.HotPathAttribute]` requests per-instantiation bodies for generic
methods. With the default options, bodies follow the ordinary translation-unit
and header-inlining rules. To force inline expansion with unchecked indexing,
apply both `[Dn2Cpp.Runtime.ForceInlining]` and `[HotPath(SkipBoundsChecks = true)]`.
The CLR ignores both attributes.

`CppEmitter.Emit` groups bodies with explicit per-file options so each source
gets the matching CMake flags.

| OptimizationLevel | FastMath | Generated source | Additional options |
|---|---|---|---|
| Default | false | Ordinary body or shared header | None |
| Default | true | `generated_fast.cpp` | `-ffast-math` or MSVC `/fp:fast` |
| Speed | false | `generated_hot.cpp` | `-O3` on GCC/Clang and any `DN2CPP_HOT_ARCH` flags |
| Speed | true | `generated_hot_fast.cpp` | Both the Speed and FastMath options |

MSVC already builds the application at `/O2`. An explicit force-inline request
combined with `Speed`, `FastMath`, or `NoInlining` fails during transpilation.

When adding a HotPath option, update its public contract, metadata reader,
code generator and gate together.

1. **The attribute** (`src/Dn2Cpp.Runtime/HotPath.cs`). A public named property
   documents what the compiler may assume and what the caller must guarantee.
2. **The metadata** (`Model.cs`, `MethodInfo`). Decode the named argument,
   cache the setting, and validate conflicts when a method becomes reachable.
3. **The consumer.** Read a method-local option where it affects emission
   (`SkipBoundsChecks` in `MethodCompiler.Arithmetic.cs`, `NoAlias` in
   `MethodCompiler.Signature()`). Route options that change native compiler
   flags through `CppEmitter` and `runtime/CMakeLists.txt`.
4. **The sample section + gate** (`samples/dotnet/HotPath`,
   `gates/build-and-run-hotpath.sh`): a new `*.cs` bucket with its own namespace
   and `__GateEntry()`, wired into `Program.cs`. The gate exact-diffs the program
   against real .NET — where the attribute is inert — then grep-asserts the
   knob's effect on the emitted C++.

Four rules the existing knobs were shaped by:

- **A knob-off transpile must be byte-identical.** Route the on/off choice
  through *one* expression family rather than branching at each emission site, so
  the off path is literally the pre-knob code; this keeps the self-host fixpoint.
- **A knob is attribute-driven, never environment-driven**, since it changes the
  C++ a successful transpile emits. A *cap* may be env-driven; a knob may not.
- **Every gate assert needs its complement.** An absence assert ("no
  `dn2cpp_bounds_check` in this body") is also satisfied by a vanished mechanism;
  pair it with a positive control.
- **A verifying knob decides from the emitted text, not from IL shape.**
  `NoAlloc` scans emitted bodies for runtime-call tokens and walks the call
  closure over edges collected at `Compilation.NoteNamedBodySymbol`; inferring
  from IL would miss the intrinsic emission sites that allocate or throw with no
  corresponding IL instruction. Hotupdate images record from the first emitted
  body so late-retained defaults can verify earlier callees; other builds arm
  recording for known NoAlloc roots. Verification runs after the emit fixpoint,
  failing with a `NotSupportedException`.

Auto-`noexcept` is a closed non-goal, not a missing knob.

### F. A managed-fault guard on the emitted body — core lane

Two IL shapes fault on a value rather than on a bug: an instance access on a
**null receiver** and an integer **division by zero**. .NET names and catches both
(`NullReferenceException`, `DivideByZeroException`). Such a guard touches nearly
every line of the program, so its cost is measured rather than assumed —
`gates/measure-faultchecks.sh` re-derives the numbers.

**The guard is an inline function, not a spliced compare, and the C++ optimizer is
the static analysis.** `dn2cpp_null_check(p)` returns `p`;
`dn2cpp_div_signed(a, b)` returns `a / b`. Both are `inline` over
single-assignment temps, so where the receiver is provably non-null or the divisor
constant clang deletes the branch and a loop-invariant check hoists out — hence no
transpiler-side constant-divisor analysis, and a non-null one only for what a body's
own text cannot prove: its `this` and the array of a `List<T>` (below). Trapping on
the hardware fault instead is not available: on arm64 integer division does not
trap, a null deref the optimizer can *see* is undefined behaviour rather than a
fault, and wasm has no signals.

Two rules for adding a guard of this kind:

1. **Guard at the mouth ECMA-335 names, not in the callee.** The null test belongs
   to `callvirt` and to `ldfld`/`stfld`/`ldflda`, not to instance calls in
   general — a plain `call` on a null receiver is defined *not* to throw at the
   call, and its body then faults on the first field read, which the field guard
   turns into the same NRE at the same instruction. A callee-prologue check would
   throw for both and would fire on bodies that never touch `this`. The splices
   are `MethodCompiler.EmitManagedCall` (one splice covers the direct, virtual,
   interface and GVM arms, all of which read `args[0]`) and
   `MethodCompiler.FieldAccess` (the sole builder of the `->` lvalue).
2. **The guard returns its operand**, so it wraps the cast rather than sitting
   beside it. `((T*)dn2cpp_null_check(p))->f` is still an lvalue — one splice
   serves the read, the write and `ldflda` — and the call is *sequenced* before
   the member offset is formed, which a bare adjacent compare would not be.

**A body tests its own `this` only if a null one can reach it.** Every `callvirt`
tests the receiver, so that takes a plain `call`, which C# emits for a receiver it
knows (`this`, a new object, `v?.M()`) and for a captured `this`. The planning pass
records what each call knows about the receiver (`ReceiverFact`), and
`Compilation.NullReceivers.cs` closes the bodies that may get null over the calls
that hand `this` on. The emission pass leaves the test out of all others. A site that
names a body and states nothing counts as "may be null". Whatever enters an instance
body with no IL call must therefore pass an object: an engine callback whose instance
can be null tests it first. An image without a planning pass
(`--no-shared-generics`), or one where a delegate can be bound to a null receiver by
reflection or by a patch (`NullReceiverRgctx`), keeps every test. The address of a
virtual slot names no body, so an image with IL that hands one to `calli` keeps the
tests of its virtual bodies.

**The array of a `List<T>` is never null.** The constructors set one and the members
only replace it, so a load of `_items` states `DN2CPP_ASSUME`, which removes the test
inside the array helpers as well. The planning pass turns this off for an image that
may allocate a list without running a constructor
(`RuntimeHelpers.GetUninitializedObject`), and a patch could, so a `--hotupdate-base`
image keeps the test too (`Compilation.ListArrayNeverNull`).

`--hotupdate-base` applies the same receiver rule to interpreted method imports.
`Compilation.ReachPatchCallableInterfaceBodies` keeps the named default bodies
of retained user-interface rows and reaches their allocated receivers' dispatch
targets. Default bodies retained after sharing verdicts finalize compile as
closed instantiations without adding canonical candidates. A reference-class
instance body that derives RGCTX from `this` uses a
per-method monomorphic fallback, preserving the exact closed context on null
calls and their nested calls. The shared call-edge closure applies that fallback
when context use propagates from a callee's hidden argument. `CppEmitter.NullReceiver`
guards each CLR dictionary
lookup at its IL instruction, after earlier effects. Methods with explicit
contexts and runtime templates outside the patch ABI keep their sharing path.
For a class type parameter, direct `typeof(T)` uses of `IsValueType`,
`IsPrimitive`, `IsEnum` and `IsByRefLike` follow the CLR's storage-kind folds
without a dictionary lookup. The same predicates fold for the body's own
constructed declaring type, including intervening `nop` instructions. Arrays,
other constructed types and other Type getters keep their lookup checks.
Each affected closed instantiation gets its own body, trading code size for an
exact context when `this` is null.

**The opt-out is a native build option, never a transpiler flag.**
`-DDN2CPP_NULL_CHECKS=OFF` / `-DDN2CPP_ARITH_CHECKS=OFF` degrade each family to
the unguarded operation. Because the guards are inline functions the emitted code
names unconditionally, the generated C++ is byte-identical either way, so nothing
here perturbs the self-host fixpoint. Turning either off restores undefined
behaviour, which is not the same as restoring a crash.

**A new guard must reach both execution modes through ONE helper.** The
interpreter (`interp_binary`) and `decimal`'s div/rem call the shared helper;
hand-written copies had drifted on `int.MinValue % -1`, and two execution modes
that answer a fault differently are directly observable by a hot-update program.

## 5. Cross-cutting machinery (a map of where things live)

CLI value storage boundaries preserve the declared width and physical layout.
Promoted enum arguments and locals truncate to their underlying storage width,
including shared generic bodies. Canonical layouts and method signatures cannot
share a managed vector field with an intrinsic-mapped vector field. Box payloads
follow the object header and may lack the alignment required by their value;
`unbox.any` copies bytes into aligned local storage. Field and indirect access
to vector-containing values also copy bytes, while field addresses continue to
alias the original storage and reference stores retain their GC barriers.

| Mechanism | Main location |
|-----------|---------------|
| Generics (instantiation discovery / specialization) | `Compilation` (discovery + specialization at the IL-scan fixpoint), `SignatureProvider` (`GenericContext` threading) |
| Canonical shared generics (default on; `--no-shared-generics` monomorphizes everything) | `CanonicalGenerics` (layout-group canonicalization: enum / sub-8-byte int args → width-preserving placeholders, reference args → `CnRef`), `Compilation.FinalizeSharedGenerics` (owner/user group linkage for classes and generic-method instantiations, instantiation-dependence taint oracle with per-method monomorphic fallback, rgctx slot registries), `CppEmitter` (owner struct/body emission, canonical interface alias rows, per-real forwarders, rgctx tables) |
| Runtime-instantiation templates (`MakeGenericType` over a typeof-only definition, any argument) | `Compilation.BuildRuntimeInstantiationTemplates` (trigger + `$CnAny` metadata registration + shape bound), `Compilation.RuntimeTemplateBaseProjection` (injective bare-parameter recipes in each level's local argument order), `Compilation.JudgeRuntimeTemplates` (per-body/per-slot eligibility; a level's generic-method instantiation qualifies only over closed method arguments, `Compilation.IsTemplateLevelMethodInstance`), `Compilation.ReachTemplateLevelGvmImpl` (the generic-virtual dispatcher case of a template whose clones, but not the template, derive from the dispatcher's declaring type), `CppEmitter.EmitRuntimeTemplates` (the `dn2cpp_runtime_templates` rows, rooted definitions preferred over intermediate sources), `runtime/core/intrinsics/dn2cpp_system_reflection.cpp` (`dn2cpp_try_synthesize_generic`: clone, intern by definition and arguments, project bases, source-specific rgctx tables, clone-owned member rows) |
| Reachability tree-shake | `Compilation` (walks call/newobj/ldftn from roots). Unreached bodies are never decoded |
| Const-folded capability getters + dead-arm pruning | `CoreIntrinsics.ConstFoldedGetter` (the oracle: add a `(type, method) → bool` entry), `BranchLiveness` (per-body live-offset walk shared by the reachability scanner and `MethodCompiler`, so a dead arm's icalls/P-Invokes never enter the tree), `Compilation.ResolveCallTarget` (the getter's own body edge is cut) |
| Platform ISA contract (`X86.*` / `Arm.*` / `Wasm.*` `IsSupported` and instructions) | `src/Dn2Cpp.Transpiler/CoreIntrinsics.PlatformIsa.g.cs` (the generated family table: token, enclosing family, Lowered), the `MdPlatformIsa` intercept row keyed on the `ClassInfo.PlatformIsa` stamp, `runtime/core/dn2cpp_cpu_features.h` + `runtime/core/intrinsics/dn2cpp_cpu_features.cpp` (detection, AVX10.2 opt-in policy, the `DN2CPP_CPU_FEATURES` mask), `runtime/core/isa/` (tokens and per-family helpers, written by `tools/gen-isa-map`) |
| Multi-assembly | the `Module` abstraction + `ResolveTypeRef` (cross-assembly TypeRef/MemberRef resolution) |
| Exception handling | `MethodCompiler` (structural EH-region reconstruction → nested C++ try/catch, `isinst` dispatch) |
| vtables / interfaces | `Compilation` (slot assignment), `CppEmitter` (vtable/interface table emission) |
| Arrays | `runtime/core` (`Dn2CppArrayI4/Ref/N`), `MethodCompiler` (representation chosen by element type) |
| Godot bridge | `runtime/godot/dn2cpp_godot.cpp` (ClassDB registration, ptrcall, method binds) |

## 6. Verification gates

A PR that changes no Godot-specific files may merge after the strict non-Godot
pre-merge check passes in default Debug. Godot-specific changes require a
passing Godot-inclusive pre-merge check. `AGENTS.md` defines the file scope.
The parallel runner provides smoke checks separately.

```bash
./gates/run-all-gates.sh               # all gates (pre-build once → parallel; Godot chained)
SKIP_GODOT=1 ./gates/run-all-gates.sh  # skip Godot for a faster smoke check
./gates/pre-merge.sh                   # the merge gate: Debug, no cache, Xcode gates host-selected
./gates/pre-merge.sh --skip-godot      # sufficient when no Godot-specific files change
./gates/pre-merge.sh --skip-xcode      # explicitly exclude Xcode-only gates
./gates/pre-merge.sh --require-xcode   # include Xcode gates on any host
CONFIG=Release ./gates/pre-merge.sh    # Release only
./gates/pre-merge.sh --both-configs    # Release then Debug, no cache

# the representative trio per lane (manual smoke check)
./gates/build-and-run-sample.sh        # console
./gates/build-and-run-multiassembly.sh # multi-assembly
./gates/build-and-run-godot-sample.sh  # Godot GDExtension (real engine)
```

Gate structure, the skip/partial protocol and the result-cache rules are in
`AGENTS.md`.

`build-and-run-preserve-control.sh` normally checks aggregate preservation,
member-level and type-wide retention (including Low input roots), and native
parity after ILDiet rewriting. `DN2CPP_PRESERVE_CONTROL_FULL=1` adds isolated
native fixtures, raw emission and definition-graph checks. The graph uses independent positive
and negative fixtures, compares both generic-sharing modes for the canonical
array controls, and samples work-budget cutoffs around the rewrite boundary.
Its receipts identify the selected cases and budgets. The exhaustive graph can
be run separately as described in [CONTRIBUTING.md](../CONTRIBUTING.md).

The retained managed `RuntimeTypeHandle.GetInterfaces(RuntimeType)` wrapper uses
native interface rows in their existing order. Formal parameters and compound
pointer/byref/function-pointer types return the precise `Array.Empty<Type>()`
singleton without constraint enumeration. Ordinary empty results share that
singleton; nonempty results own a fresh `RuntimeType[]`. The public enumeration
helper and raw QCall binding policy are outside this bridge. Opaque shells still expose
only retained interface rows; this bridge does not provide a new interface solver.
The native row order is not necessarily CLR interface-map order, and an open
generic shell can omit a substituted generic interface that a closed instance
retains. The wrapper preserves these existing limits rather than sorting rows
or inferring missing interfaces.

The retained managed `RuntimeTypeHandle.GetFields(RuntimeType, Span<IntPtr>, ref int)`
wrapper preserves its TypeDesc branch: a formal, pointer, byref or function-pointer
type writes zero to count and succeeds without reading the span. Ordinary types
explicitly refuse CoreCLR FieldDesc enumeration without changing the caller's
count or buffer; native FieldInfo rows are not VM descriptor pointers. Null type
and custom-header checks precede payload access. A null count address is a native
NRE safety boundary only on the successful TypeDesc branch. This wrapper does not
alter Span's byref-like reflection Invoke refusal or the raw marshaller/import
policy. NoAlloc accepts this exception-only helper under the existing policy,
not a promise that constructing an exception performs no allocation.

### Retained private process-exit orchestration

The exact managed CoreLib `AppContext.OnProcessExit()` hook throws
`PlatformNotSupportedException` when invoked: CoreCLR load-context, listener and
AppDomain shutdown orchestration is not a native runtime capability. Retaining
this private body does not register it with native process exit. No partial
callbacks run before refusal; native exit behavior and EventSource observation
refusals are independent of this hook. This boundary does not provide public
`ProcessExit` or `AssemblyLoadContext.Unloading` delivery. Throw-only NoAlloc
admission follows the existing exception policy, not a physical allocation-free
exception guarantee.

### Retained private assembly execution

The exact private CoreLib `AppDomain.ExecuteAssembly(Assembly, string[])` helper
checks its assembly for null, then throws `PlatformNotSupportedException`:
linked assembly identity does not provide exact entrypoint execution metadata.
Arguments are evaluated normally, but the boundary reads no assembly or argument
payload and invokes no entrypoint. Public name/path validation and assembly
loading occur before this helper. This refusal also covers
linked-name execution; it does not change base or custom virtual
`Assembly.EntryPoint` behavior or fabricate a missing entrypoint. Throw-only
NoAlloc admission follows the existing exception policy.

### Linked-name activation

The exact two-string `Activator.CreateInstance` overload resolves a nonnull
assembly name through the linked registry before validating the type name. It
looks up the type and binds an empty argument list to a public instance
constructor, then wraps the result in a managed `ObjectHandle`. A null
instance produces a null handle.
Direct calls resolve null assembly names in the calling method's module, not
the entry assembly. Address-taken and reflection-invoked wrappers still refuse
null assembly names because they do not carry the invoking caller's identity.
`AppDomain.CreateInstance` rejects a null assembly name with `ArgumentNullException` before reaching this overload.
Linked-name matching and reflection/constructor retention keep their general
limits; this is not a contextual loader or version-binding engine.
The wrapper and instance are allocating operations for NoAlloc analysis.

The exact eight-argument named overload uses the same linked-name path and
managed handle, passing case matching, constructor flags and arguments to the
existing bounded activation engine. Nonempty activation attributes are rejected
after assembly/type lookup but before binder selection. Nonnull binders remain
unsupported; culture is evaluated but the existing non-parse DefaultBinder path
does not consume it. This does not add contextual loading, custom binder execution or
culture-dependent conversion.

The exact three-argument named overload treats its object array as activation
attributes, never constructor arguments. It uses the same validation and managed
handle path with public parameterless defaults; nonempty attributes are rejected
after type lookup and before selecting or invoking a constructor.

The exact two-string, three-argument activation-attributes and eight-argument
`Activator.CreateInstanceFrom` retained adapters stop at the existing unconditional `Assembly.LoadFrom` AOT capability
refusal. Argument expressions are evaluated normally in order, but no path, type,
flags, binder, culture or array payload is validated or inspected, and
no target or `ObjectHandle` is allocated. Null/empty path validation is therefore
not CLR parity; linked-name activation remains a separate supported capability.
The typed unreachable return preserves the managed `ObjectHandle` ABI.

The exact CoreLib default-principal `UnsafeAccessor` is forwarded to the
managed `GenericPrincipal.GetDefaultInstance` factory in `System.Security.Claims`.
It is not a VM principal handle. Automatic framework reference resolution admits
that one dependency beside the original CoreLib; explicit references remain
authoritative. Without automatic references the target must be supplied.
ILDiet retains the factory closure only when the accessor is executable, not
merely because Claims metadata was loaded. The ignored static-target marker
still evaluates normally. The real factory owns identity, roles and freshness;
AppDomain policy branches and explicit principals keep their managed behavior.
Other UnsafeAccessor shapes are not generalized by this bridge.

A nongeneric static `UnsafeAccessor(Method)` on a nongeneric type can forward
to a parameterless, nonvirtual managed property getter on its single class
argument. The method name comes from the attribute's `Name` or the accessor's
own name. The receiver and getter result are named, nongeneric reference types,
including `string` and `object` results.
The accessor returns `object` and its `UnsafeAccessorType` return annotation
names the getter's result type and its defining or forwarding assembly by
simple name. ILDiet and the compiler resolve the getter on demand. The
callable wrapper checks the receiver and uses the same managed body or
native lowering as an ordinary call to that getter.

A static `UnsafeAccessor(Field)` can return a reference to an enum field of a
nongeneric managed class. Its sole `object` parameter names that class through
`UnsafeAccessorType`. An owner name without an assembly is resolved in the
accessor's assembly, then CoreLib. Assembly references for the accessor, owner,
enum and any type forwarders must resolve to manifests with a compatible
version and culture. The field and the byref return must resolve to the same
enum definition. A volatile field yields the same ordinary field address, so a
write through the returned reference updates that receiver.
