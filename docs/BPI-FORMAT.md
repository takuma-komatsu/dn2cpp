# BPI-FORMAT — Baked Patch Image binary specification

The distributable format for dn2cpp hot update.

## Purpose and invariants

A **Baked Patch Image (BPI)** is a binary produced by baking a managed DLL (a
patch) into concrete bytecode. The CLI can produce a distributable file.
An opt-in base can also bake a private image in memory. Both obey these
invariants.

1. **Position independence**: every cross-reference inside the blob is either
   a table index or a byte offset from the blob start. **No absolute pointers
   whatsoever** — independent of the mmap/whole-read address, no relocation.
2. **Zero-copy execution**: code/strings/metadata are referenced **in place**
   at runtime. No per-instruction / per-method allocation.
3. **Binding is one-shot and small**: load-time allocation is only the
   ImportBinding array (proportional to import count) + the patch types'
   `Dn2CppTypeInfo`/vtables (proportional to type count). Not proportional to
   code size.
4. **Execution uses resolved operands.** IL decoding, metadata-token resolution
   and signature parsing finish during conversion and binding. Neither interpreter
   loop consults a PE or performs generic substitution.

## In-memory conversion

`HotUpdate.RunIL(byte[] assembly, string? entry = null, byte[][]? references = null,
string? baseAbi = null)` accepts trusted managed PE bytes. The default entry is
the PE's managed entry point. A unique `Namespace.Type::Method` can also be
selected on a library. Both require a static parameterless void method. Supply
reference PEs to check referenced metadata and an optional matching
`base-abi.json` string to override the embedded manifest. References supply
metadata only. All imports must still bind against the live base. There is
no dependency search, file output, JIT or generation of WebAssembly modules.

The AOT converter uses the register encoding. What a type token does not state
is asked of the live type it names: whether it is a value type, and an enum's
underlying type. A type this image lacks fails the conversion. Temporary binding records for
runtime generic imports travel beside the blob and are consumed once by the
loader. It resolves each argument in its assembly scope, follows type
forwarders and matches the ordered type handles even for AOT types and
methods.
The loader checks the same header, ABI hash, imports and bytecode as a file
load. It owns an aligned GC allocation for the blob and retains the image for
the lifetime of the process. Neither the caller's buffer nor the temporary
binding records are required during execution. File patches keep their
existing version, records and missing-instantiation checks.

`--retain-il Assembly::Type[::Method]` selects an auto-layout, concrete,
top-level generic class or a unique static generic method on a non-generic
class. Use the CLR name including generic arity. A class supplies its fields,
constructors and non-generic methods. Fields and signatures can refer to
the same specialization, as in `Node<T>.Next`. A closed type already in the
base can receive virtual and interface calls even when retained IL supplies
its constructor. A retained static method uses its declaring type's AOT
initialization guard under the usual precise initialization rules.

References to other definitions use the caller's type and method arguments.
The resulting members must be bindable BPI imports. For example, a retained
method can use `List<T>.Add` with the closed list rooted by `--hotupdate-refs`.
An intrinsic such as `Array.Empty<T>()` has no callable import row even
when the AOT helper is present. The loader reports an unresolved import.

Calls back into the same specialization are local edges. A cycle that
would need another unfinished specialization is refused. The same patch
instruction and dispatch limits apply after
substitution. `--retain-il` itself refuses by-ref and pointer types in a
definition's signatures and locals.

Arguments can be primitive types or registered non-generic reference types
and enums. Pre-generate other supported
AOT shapes with `--hotupdate-refs`. Nested generic arguments, thread statics
and declarations of new virtual slots stay outside this path.

Structs of the base image are values in interpreted code (§Struct values),
with the layout compiled code gives them. A struct the patch declares, a
by-ref-like struct by value and a `--emit-patch` file stay refused.
Member imports need a base row as for any other type; a member of a framework
struct that compiled code lowers inline has none.

A receiver and slot identify virtual and interface targets. A delegate
closure or contextual invoker carries the image and method identity. These
paths share the base's typed bridges. Only context-free field accessors and
initializer guards consume the fixed pool in `dn2cpp_runtime_il.cpp`. A field
uses one slot for its getter/setter pair and an initializer uses one.
Slots live with the closed type. Insufficient capacity fails the entire
specialization before assignment. Set `DN2CPP_RUNTIME_IL_TRACE=1` to report
conversions and pool usage on standard error.

## Conventions

- **Endianness**: all multi-byte integers are little-endian.
- **Alignment**: sections on 16-byte boundaries; records naturally aligned.
- **Reference encoding**: variable data (strings/blobs) via blob-relative
  `u32` offsets, structured references via `u32` table indices.
- **Tagged reference `EntityRef` (u32)**: the common encoding for
  type/method/field references.
  - bits 30–31 = tag: `0` = PatchEntity (index into a patch table) /
    `1` = Import (ImportTable index → resolved to an ImportBinding at load) /
    `2` = Primitive (low 30 bits = `PrimitiveTypeCode`) / `3` = reserved.
  - bits 0–29 = index or code.
  - Sentinel is `0xFFFFFFFF` (none).

## File layout

```
[ Header(48B) ][ SectionTable ][ Section 1 ][ Section 2 ] ... (16B aligned)
```

### Header (48 bytes, fixed)
| off | size | field | description |
|-----|------|-------|-------------|
| 0  | 8 | `magic` | `"DN2BPI\0\0"` |
| 8  | 4 | `formatVersion` | `DN2CPP_BPI_VERSION` (`runtime/core/dn2cpp_interp.h`); only the current format is accepted |
| 12 | 4 | `flags` | Bit 0 selects register code (default) when set and stack code (`--patch-stackcode`) when clear. Bit 1 (`0x2`) marks images with exception filters in either encoding. Loaders reject unknown bits |
| 16 | 8 | `baseImageAbiHash` | hash of the base-image ABI contract (below). The loader checks it against the running base |
| 24 | 4 | `sectionCount` | |
| 28 | 4 | `sectionTableOff` | blob-relative |
| 32 | 4 | `patchTypeCount` | TypeTable record count (pre-tallied, for bind allocation) |
| 36 | 4 | `importCount` | ImportTable record count (for ImportBinding allocation) |
| 40 | 4 | `entryMethodIdx` | patch entry point (`0xFFFFFFFF` = none) |
| 44 | 4 | `patchVersion` | deployment ordering key (`--patch-version`; 0 = unversioned default). Directory loads apply BPIs in ascending order (§Deployment) |

### SectionTable entry (16 bytes, fixed)
| off | size | field |
|-----|------|-------|
| 0  | 4 | `kind` (enum below) |
| 4  | 4 | `offset` (blob-relative) |
| 8  | 4 | `length` (bytes) |
| 12 | 4 | `count` (record count; 0 for byte arenas) |

### Section kinds
| kind | name | contents |
|------|------|----------|
| 1 | StringPool | UTF-8 arena for names |
| 2 | ImportTable | external references bound to the base image |
| 3 | TypeTable | patch-defined types |
| 4 | FieldTable | field descriptions |
| 5 | MethodTable | method descriptions |
| 6 | CodeSection | pre-resolved bytecode |
| 7 | EHTable | exception regions |
| 8 | VtableDescTable | slot-override descriptions for patch types |
| 9 | LocalSigTable | per-method arg+local type-reference sequences |
| 10 | UserStringPool | UTF-16 arena for `ldstr` |
| 11 | ItfDescTable | interface-implementation descriptions for patch types |
| 12 | MethodMetadata | private reflection identities of interpreted interface implementations |
| 13 | ParameterMetadata | parameters of those method identities |

## Section details

### StringPool (1)
UTF-8 byte arena. **A name reference = a `u32` offset** pointing at
`{ u16 len; u8 utf8[len] }`. Holds type/method/field names and
signature-shape strings.

### UserStringPool (10)
UTF-16 arena. **An `ldstr` reference = a `u32` offset** pointing at
`{ u32 charLen; u16 utf16[charLen]; u16 0 }` (entries 4-byte-aligned; the
trailing NUL is not counted in `charLen`). The runtime constructs
`Dn2CppString`s pointing into this region (no copy; §Load) — the NUL
satisfies the `Dn2CppString.chars` termination contract.

### ImportTable (2) — `ImportRecord` (24 bytes)
| off | size | field | description |
|-----|------|-------|-------------|
| 0  | 4 | `kind` | 1=Type / 2=Method / 3=Field |
| 4  | 4 | `nameOff` | StringPool (CLR FullName for types — `Elem[]` for a synthetic SZArray record —, simple name for members; `.ctor` for constructors) |
| 8  | 4 | `declTypeImport` | Import index of a member's declaring type (`0xFFFFFFFF` for Type) |
| 12 | 4 | `sigShapeOff` | StringPool. Member overload discrimination + bridge ABI shape |
| 16 | 4 | `aux0` | Type = bit 0 marks a synthetic **SZArray type record**, bit 1 a **by-ref type record** (below; 0 otherwise) / Method = parameter count (excluding `this`) in the low 16 bits, bit 16 = instance (a `this` slot precedes the args), bits 17–18 = **call by address** (below) / Field = 0 |
| 20 | 4 | `aux1` | Type(SZArray, by-ref) = the element type's EntityRef / Method = LocalSigTable index of the import's `[return, params…]` EntityRef run (paramCount+1 entries, one more with `aux0` bit 18; the return entry is `0xFFFFFFFF` for void) / Field = the field type's EntityRef |

At load, each ImportRecord resolves into **ImportBinding[i]** (§Load). The
`aux1` signature references drive the runtime's box/unbox marshalling across
the invoker/accessor-thunk boundary, so the binder never parses signature
strings.

**SZArray type records.** An array type on the patch surface (an array-typed
arg/local/field/import-signature slot, a `newarr`/`isinst`/`castclass` operand)
is encoded as a Type import with `aux0` bit 0 set, named by the CLR array name
(`System.Int32[]`, …), with `aux1` carrying the **element type's** EntityRef (a
Primitive code, a type Import, or a PatchEntity TypeTable index — so no new
EntityRef tag is consumed). The loader binds it to the one type-info the
runtime has for that array, so interpreted and AOT code allocate arrays of the
same `Type`. Arrays over patch classes bind **after patch-type construction**
(§Load step 5b), all others before the members that name them. An element's
record precedes its array's, which lets jagged arrays nest to any depth.
Only single-dimension zero-based arrays over the fenced element kinds exist.

**By-ref type records.** A by-ref argument, local, return or import-signature
position is a Type import with `aux0` bit 1 set, named `Elem&`, with `aux1`
carrying the referent's EntityRef. It follows its referent's record and binds
with the array records, to the runtime's by-ref type-info over the referent.
The pointer crosses every call boundary unboxed, so the referent may be a
base-image struct, which no slot can hold. Register encoding only.

**Calls by address.** The receiver of a value type's instance method is a
managed pointer. The Method import sets `aux0` bit 17 and names the value type
as `declTypeImport`. With bit 18, the `aux1` run ends with the EntityRef of the
type D that declares the method: the value type's own override or
implementation of it runs, and without one, D's method runs on a box of the
value. The converter sets bit 18 for a `constrained.` call and, with the value
type itself as D, for a direct call of an `Object` virtual, whose override may
have no row. A `constrained.` call over a reference type loads the reference
and is an ordinary `callvirt`. Register encoding only.

The `sigShape` string (both here and in MethodTable) is the transpiler's
`SigKey` with the leading name removed: `(<paramTypes, comma-joined>):<ret>`
in `TypeDesc` rendering — e.g. `WriteLine(string)` is `(String):Void`. A
method import of a closed generic-method instantiation, and the base method row
it binds, lead that with the method's type arguments (`AbiContract.ImportShape`):
`TypeName<int>()` is `<Int32>():String`, so instantiations whose signatures
never name a type argument stay distinct. Argument identities containing function
signatures use the structural wire rendering below; the parameter and return ABI
rendering remains unchanged.

**Nested base-image types are outside a file patch's type-import boundary.** The
registry and the manifest key a nested type by its CLR reflection name
(`Ns.Outer+Inner`), but `--emit-patch` renders a nested TypeRef as its bare
metadata simple name (`Inner`, empty namespace), so a patch naming a nested
base-image type — as a base class, a slot type, or an array element — emits an
import the loader cannot bind. In-memory conversion uses the registry's name.

### TypeTable (3) — `TypeRecord` (32 bytes)
| off | size | field |
|-----|------|-------|
| 0  | 4 | `nameOff` |
| 4  | 4 | `baseRef` (EntityRef: Import = AOT base / PatchEntity = patch base — always a **smaller** TypeTable index, the converter bakes the table base-before-derived (patch-base-depth order) so the loader constructs in one pass / `0xFFFFFFFF` = object) |
| 8  | 4 | `flags` (mirror of `DN2CPP_TF_*` + interp-specific bits) |
| 12 | 4 | `itfDescOff` (into ItfDescTable — this type's interface-implementation run; `0xFFFFFFFF` = implements no base-image interface) |
| 16 | 4 | `fieldStart` / `fieldCount` (packed in high/low 16 bits) |
| 20 | 4 | `methodStart` |
| 24 | 4 | `methodCount` |
| 28 | 4 | `vtableDescOff` (into VtableDescTable; `0xFFFFFFFF` = no overrides) |

`flags` mirrors `DN2CPP_TF_*` in its low bits; the high bits are
interp-specific. **Bit 31 (`DN2CPP_BPI_TF_HAS_CCTOR`)** = the type declares a
static constructor, baked as the **first** entry of the type's MethodTable run
(`MethodTable[methodStart]`), so the runtime's lazy-cctor guard finds it
without a load-time name scan. The interpreter runs it lazily, exactly once —
before the first `ldsfld`/`stsfld` on one of the type's static fields and
before the first call into the type from outside it — with the per-type started
flag set **before** the initializer body runs, so re-entry from the running
initializer neither deadlocks nor re-runs. A throwing initializer caches a
`TypeInitializationException` wrapping the original failure and rethrows that
same wrapper on every trigger, matching the AOT accessor thunks' `__ensure`
semantics.

### FieldTable (4) — `FieldRecord` (20 bytes)
| off | size | field |
|-----|------|-------|
| 0  | 4 | `nameOff` |
| 4  | 4 | `typeRef` (EntityRef) |
| 8  | 4 | `offset` (instance fields: the field's **ordinal among its type's instance fields**, declaration order — never a byte offset; the loader assigns real offsets against the live base layout, §Load step 5. 0 for statics) |
| 12 | 4 | `flags` (bit0 = static, mirroring `DN2CPP_FLDA_STATIC`) |
| 16 | 4 | `staticSlot` (static-storage index for statics, `0xFFFFFFFF` for instance) |

`staticSlot` indices are assigned consecutively across the image (`0..N-1`,
type/declaration order); at load the runtime allocates one GC-scanned 8-byte
cell per index (§Load), which holds the value in the field's storage kind
(§Instruction encoding). Instance fields carry **no numeric layout** — the converter
never computes byte offsets or sizes (the C++ side owns layout, the same
ownership rule as `baseImageAbiHash`'s symbolic contract); the loader appends
each instance field after the live base type's `instanceSize` in declaration
order, aligned to its storage kind's width, and rounds the final size up to 8.

### MethodTable (5) — `MethodRecord` (40 bytes)
| off | size | field |
|-----|------|-------|
| 0  | 4 | `nameOff` |
| 4  | 4 | `declTypeIdx` (patch type index) |
| 8  | 4 | `sigShapeOff` (StringPool. Bridge ABI shape + overload discrimination) |
| 12 | 2 | `maxStack` |
| 14 | 2 | `localCount` |
| 16 | 4 | `argCount` (including this) |
| 20 | 4 | `localSigOff` (into LocalSigTable; start of the arg+local type-reference run) |
| 24 | 4 | `codeOff` (byte offset into CodeSection) |
| 28 | 4 | `codeInsnCount` |
| 32 | 4 | `ehStart` (EHTable index) |
| 36 | 2 | `ehCount` |
| 38 | 2 | `vtableSlot` (occupied slot; `0xFFFF` if non-virtual) |

### MethodMetadata (12) and ParameterMetadata (13)

MethodMetadata contains sparse records for the patch methods selected by interface
dispatch. Each 28-byte record contains `methodIdx`, the original MethodDef
`token`, raw MethodAttributes and MethodImplAttributes, the return EntityRef,
and a ParameterMetadata start/count. Each 12-byte ParameterMetadata record
contains the parameter EntityRef, name StringPool offset (`0xFFFFFFFF` for no
name), and raw ParameterAttributes. Display text is formatted from these
identities and signatures when needed and is not part of the file.

The loader validates identities, descriptor extents, declaring-type ownership,
frame signatures and implemented interface signatures before publication. Each
replaced interface slot retains its selected method row, including the true
patch declaring type. `Delegate.Method` of a method group over the slot uses
that identity; its returned MethodInfo invokes the interpreted body and can
roundtrip through `CreateDelegate`. A reflective binding reports the row it was
given, whatever body its receiver runs, so it reads no patch metadata. These rows
are private dispatch metadata and do not add patch members to type member
enumeration. Equality
can return a conservative false without requesting missing metadata. Method and parameter custom
attributes, parameter default values and signature custom modifiers are not
recorded; queries needing those values refuse explicitly.

### CodeSection (6) — `Insn` (12 bytes, fixed)
| off | size | field |
|-----|------|-------|
| 0 | 2 | `op` (internal opcode enum) |
| 2 | 2 | `pfx` (prefix bits: volatile/tail/unaligned; constrained puts the type reference in `b`) |
| 4 | 4 | `a` (primary operand) |
| 8 | 4 | `b` (secondary operand) |

**All operands are resolved at conversion time**:

- `ldc.i4`: `a` = constant. `ldc.i8`/`r8`: `a`/`b` = lo/hi of the 64 bits.
  `r4`: `a` = bit pattern.
- `ldloc`/`stloc`/`ldarg`/`starg`/`ldloca`/`ldarga`: `a` = slot index.
- `ldstr`: `a` = UserStringPool offset.
- branches `br`/`brtrue`/`beq`…: `a` = **target instruction index**
  (absolute, pre-normalized). Conditional branches carry the operand-kind
  hint (below) in `b`.
- `call`/`callvirt`/`newobj`/`ldftn`: `a` = method `EntityRef`,
  `b` = constrained type reference or 0. For a PatchEntity or Import
  `call`/`callvirt` target, `b` bit0 = the callee returns a value (the caller
  pushes the result); for a PatchEntity target, `b` bit1 = instance (arg0 is
  the receiver, null-checked by the interpreter). A `newobj` `a` is a `.ctor`
  Import (AOT type) or a PatchEntity `.ctor` MethodTable index (patch type); it
  always pushes the constructed reference.
  A `callvirt` whose bound method is virtual dispatches through the receiver's
  vtable slot (resolved at bind time) — on a patch instance with overrides that
  is the patched vtable copy, so it lands on the N2M trampoline and the
  interpreted override. `call` and a non-virtual `callvirt` invoke the bound
  pointer directly, so `base.Method()` from an override body lands on the base
  implementation and a `call` of an interface method runs its default body.
  A bodiless abstract instance row remains bindable when its signature-only
  invoker can dispatch through a receiver slot or generic virtual dispatcher.
  A `call` of an abstract class or interface row raises
  `BadImageFormatException` when the call executes (§Carve-outs).
  A `.ctor` Import reached by `call` is an
  inheriting patch ctor's base-ctor chain (a chain to `System.Object::.ctor()`
  folds to `pop` at bake time). A `callvirt` on a *non-virtual* patch method
  canonicalizes to `call`; on a *virtual* patch method it stays `callvirt`, and
  the interpreter re-resolves the frozen slot against the receiver's live patch
  type (the VtableDesc chain walk, §VtableDescTable), so a patch-derived
  receiver lands on its own re-override.
- `ldftn`: `a` = the method `EntityRef` a following delegate `newobj` binds — a
  PatchEntity MethodTable index or an Import naming a base-image **instance**
  method (a static one needs an adapter the interpreter has none of, so it is
  rejected). The interpreter pushes a small GC closure carrying the reference
  (§Delegate thunks); the receiver is captured into it at the `newobj`.
  `ldvirtftn` is a conversion-time rejection. An in-memory image binds method
  rows instead and has neither restriction (§Delegate thunks).
- `newobj` on a **delegate type**: `a` = the delegate type Import (kind Type,
  not a `.ctor` Method import — that is the discriminator the interpreter
  branches on). It pops the `ldftn` closure and the target below it and builds a
  `Dn2CppDelegate` (§Delegate thunks): a patch-method closure captures the
  target as the bound `this` and takes the delegate's pre-emitted thunk as
  `method`; a base-image-method closure becomes the natural AOT delegate
  (`method` = the method pointer, `target` = the receiver). The converter
  recognizes a delegate construction by its `.ctor(object, native int)`
  signature. A generic delegate resolves to its mangled registry name against
  the manifest's `instantiations` map; one the base image never emitted hits the
  missing-AOT-instantiation boundary (§Generics on the patch surface).
- `newobj` on an **exception type** (any base-image type whose chain reaches
  `System.Exception`): the `.ctor` Import binds to shape `kShapeExceptionNew`.
  The interpreter allocates the runtime prefix through `dn2cpp_exception_new`,
  stamped with the derived type-info, then runs the reached constructor through
  its invoker so its base initialization and user field writes land. Ordinary
  opaque or never-reached exception constructors retain positional
  `Message`/`innerException` seeding through
  `Compilation.ExceptionMessageArgIndex` / `ExceptionInnerArgIndex`.
  Exact opaque `AggregateException` imports instead initialize the shared
  `Dn2CppAggregateExceptionObject` prefix, including a validated snapshot and
  its first inner exception. Supported imports are `()`, `(string)`,
  `(string, Exception)`, `(Exception[])`, and `(string, Exception[])`;
  enumerable and other constructor shapes are rejected at binding. A derived
  aggregate constructor must have a callable body; positional seeding cannot
  recover its collection. A **patch** type may derive from a base-image
  exception: the loader appends fields after the base's live instance size,
  floored at `Dn2CppExceptionObject` or `Dn2CppAggregateExceptionObject` for
  ordinary or aggregate exceptions respectively. Its interpreted `base(...)`
  call uses the same constructor initialization without reallocating the receiver.
  Exception `Message` imports use their nonvirtual getter for a `call`
  (`base.Message`), while `callvirt` dispatches the receiver's override.
- `callvirt` on a **delegate** `Invoke`: baked as an ordinary method-import
  `callvirt` (the import's declaring type is the base-image delegate). At bind
  the runtime sees the `DN2CPP_TF_DELEGATE` flag + the `Invoke` name and routes
  the dispatch through the delegate's pre-emitted invoke bridge (§Delegate
  thunks) instead of a reflection-metadata invoker. `+=`/`-=` (multicast
  `Delegate.Combine`/`Remove`) is a conversion-time rejection in a file patch.
- `ret`: `a` = 1 when the method returns a value (pop and return the top slot),
  0 for void.
- `ldfld`/`stfld`/`ldflda`: `a` = field `EntityRef`. An AOT field's storage is
  reached through the `Dn2CppFieldInfo` accessors resolved into the
  ImportBinding; a PatchEntity ref is a patch instance field at its
  loader-assigned byte offset, with `b` = the declaring TypeTable index.
- `ldsfld`/`stsfld`: `a` = static-field `EntityRef`. For a PatchEntity ref
  `b` = the declaring TypeTable index, anchoring the lazy-cctor guard; the
  access is a plain slot copy against the image's static storage.
- `throw` has no operand. For `rethrow`, the converter sets `a` to the
  **method-relative EHTable index** of the innermost enclosing catch or
  filter handler. Rethrowing preserves the caught object and its trace.
- `endfilter` (`0xFE11`) consumes the sole `int32` on the evaluation stack.
  A nonzero result selects the handler and zero continues the search.
- `leave` (short form normalized): `a` = target instruction index. The eval
  stack empties; the interpreter runs the finally handler of every region left
  between the leave and its target, innermost-first. `endfinally`
  (= `endfault`): no operand.
- `castclass`/`isinst`: `a` = type `EntityRef` — an Import ref resolves to its
  bound base-image type (including a synthetic SZArray type import, decided by
  the runtime's array-covariance arm: reference elements covariant by element
  assignability, value elements exact), a PatchEntity ref to the
  loader-constructed patch type-info. Both feed the shared base-chain walk; a
  failed `castclass` raises the catchable `InvalidCastException` with the .NET
  message.
- `newarr`: `a` = the SZArray type `EntityRef` (the resolved array type-info
  stamps the allocation header), `b` = the **element storage kind** (below),
  which selects the array representation (the same three layouts the AOT lane
  allocates, so arrays cross the AOT boundary unconverted). A negative length
  raises the catchable `OverflowException`.
- `switch`, `box`, `unbox.any`, `ldtoken`, checked arithmetic and conversions,
  unsigned and native integer types, managed pointers: conversion-time
  rejections here. Only the register encoding has them (§Register code format).
- `ldelem`/`stelem`: `a` = the element storage kind — every typed/short form
  (`ldelem.i4`, `stelem.ref`, `ldelem <type>`, …) normalizes to this canonical
  pair at bake time, the kind derived from the opcode or the type-token operand.
  An out-of-bounds index raises the catchable `IndexOutOfRangeException`; a
  reference-element `stelem` performs **no covariance check** (AOT-lane parity;
  see the carve-outs). `ldlen`: no operand; the length pushes as an i32.
- arithmetic/comparison (`add`/`ceq`…): `a` = the **operand-kind hint** (below),
  decided by the converter from an abstract eval-stack simulation, eliminating
  runtime type inference. `b` = 0.
- conversions (`conv.i4`/`conv.u8`/`conv.r8`…): `a` = the **source** operand's
  kind hint; the opcode itself carries the target width and signedness.

**Operand-kind hints** (the abstract eval-stack type of the operand(s)):

| value | kind |
|-------|------|
| 0 | i32 (every integer type of up to 32 bits) |
| 1 | i64 |
| 2 | f32 |
| 3 | f64 |
| 4 | ref (object reference) |
| 5 | native int (register encoding only) |

Signedness is **not** part of the hint — the opcode itself (the `.un` forms,
`conv.u*`) carries it. i32 and native int values are kept sign-extended in
their 64-bit slot; f32 values are kept widened to double (exact — narrowing
back is lossless), with f32-hinted operations rounding each result to float32.
An argument, local, field or return value of a type narrower than 32 bits
always holds a value of that type: a store that can exceed its range converts
first.

**Element storage kinds** (the `newarr`/`ldelem`/`stelem` operand and the form
of a patch field; an enum has its underlying type's kind: the
element's byte width, the signedness of sub-int32 loads, and the array
representation — i4 = the int32 array layout, ref = the reference array
layout, everything else the packed element-sized layout):

| value | storage |
|-------|---------|
| 0 | i1 (1 byte, sign-extending load) |
| 1 | u1 (1 byte, zero-extending — Boolean, Byte) |
| 2 | i2 (2 bytes, sign-extending) |
| 3 | u2 (2 bytes, zero-extending — Char, UInt16) |
| 4 | i4 (4 bytes; the int32 array layout) |
| 5 | i8 (8 bytes) |
| 6 | r4 (4 bytes, widened into the f64 slot) |
| 7 | r8 (8 bytes) |
| 8 | ref (pointer; the reference array layout) |
| 9 | native int (pointer width) |
| 11 | struct (register encoding only; an operand or the array type names it) |

A managed pointer has no storage kind: only an argument, a local or a return
value holds one, never a field, an element or a box.

> The opcode enum is the **raw ECMA-335 opcode value** (u16; two-byte opcodes
> encode as `0xFExx`), so there is no separate enum to keep in sync with the
> converter. The converter normalizes short forms to their canonical long
> form (`ldc.i4.3` → `ldc.i4 a=3`, `br.s` → `br`, `ldarg.0` → `ldarg a=0`,
> …) so the interpreter switch handles only the long forms. This applies to
> the stack encoding; `Header.flags` bit0 selects the register code format,
> which carries its own dense opcode enum (§Register code format).

### EHTable (7) — `EHRecord` (28 bytes)
`{ u32 kind(0=catch/1=filter/2=finally/3=fault); u32 tryStart; u32 tryEnd;
u32 handlerStart; u32 handlerEnd; u32 filterStart(or 0xFFFFFFFF);
u32 catchTypeRef(EntityRef or 0xFFFFFFFF) }`.
All ranges are **instruction indices**, half-open (`[start, end)`). One
method's records are consecutive (`MethodRecord.ehStart`/`ehCount`) in
metadata order — **innermost-first**, the order the interpreter's linear EH
scan relies on. `catchTypeRef` is an Import-tagged type `EntityRef` for catch
clauses (matched at run time by a base-chain walk of the thrown object's
type-info; `System.Exception`/`System.Object` are catch-all, the same
root-type rule as the AOT catch dispatch) and `0xFFFFFFFF` otherwise.

A filter (`catch ... when`, kind 1) requires `Header.flags` bit 1 and
`catchTypeRef = 0xFFFFFFFF`. Its condition includes any type test and
occupies `[filterStart, handlerStart)`, with `0 < filterStart < handlerStart`.
Other clauses set `filterStart` to `0xFFFFFFFF`. Only exception dispatch can
enter a condition, and its last instruction must be `endfilter`. The
converter rejects branches across this boundary and nested EH regions,
`leave`, `ret`, `rethrow` or `endfinally` within it. A method called from
the condition can have its own handlers.

The interpreter searches catches and filters in metadata order before
running intervening `finally` and `fault` handlers in the same frame.
The filter and the selected handler each start with the original exception
as the sole stack value and share the method's locals. A managed exception
escaping the condition counts as false. The search resumes with the original
exception without stamping a new trace. Invalid-image diagnostics still
propagate.

An unhandled exception unwinds through interpreted and AOT callers as the
same `Dn2CppException`. Search is local to each frame, so a callee's
`finally` handlers run before a caller's filters.

### VtableDescTable (8)
`TypeRecord.vtableDescOff` points at
`{ u32 vtableLen; u32 overrideCount; SlotEntry[overrideCount] }`,
`SlotEntry = { u32 slot; u32 patchMethodIdx }`. `vtableLen` is the **nearest
AOT ancestor** type's total vtable slot count (baked from the manifest's slot
list — the live `Dn2CppTypeInfo` carries no vtable length; patch types declare
no new slots, so the ancestor owns every occupiable slot at every patch-chain
depth), and each entry pairs a frozen base slot with the overriding patch
method. At load, the base vtable — the AOT base's, or a patch base's
already-patched copy — is copied at `vtableLen` entries and each listed slot is
overwritten with the **N2M trampoline** registered for `(slot, the method's
sigShape)` (§N2M trampolines); types without overrides (`vtableDescOff` =
`0xFFFFFFFF`) keep sharing the base vtable, so a patch-derived type without
re-overrides inherits its patch base's patched slots. Each entry's method must
belong to the owning type and carry the matching `MethodRecord.vtableSlot`.
Slot → method resolution at dispatch time walks the receiver's patch base
chain (its own VtableDesc first, then each patch ancestor's), so the deepest
re-override wins.

**Slot freeze.** The converter resolves an override to its slot by matching the
method's SigKey against the AOT ancestor's slot list in the `base-abi.json`
manifest — never by recomputing the base vtable — so the baked numbers are the
same V lines the ABI hash freezes, and a base rebuild that moves slots changes
the hash and mechanically rejects the stale BPI. New virtual slot declarations
(newslot) and overrides of ToString/GetHashCode/Equals/Finalize (dispatched
through dedicated type-info entries, not vtable slots) are conversion-time
rejections.

### ItfDescTable (11)
`TypeRecord.itfDescOff` points at
`{ u32 itfCount; ItfEntry[itfCount] }`,
`ItfEntry = { u32 itfImport; u32 fullSlotCount; u32 implCount; SlotImpl[implCount] }`,
`SlotImpl = { u32 slot; u32 patchMethodIdx }`. It describes the base-image
interfaces a patch type implements. `itfImport` is an **Import**-tagged type
`EntityRef` to the interface (bound to the live interface type-info at load);
`fullSlotCount` is the interface's total method-slot count (from the manifest's
I lines, §baseImageAbiHash); and each `SlotImpl` pairs an interface method slot
with the patch method (a MethodTable index) that implements it. The converter
resolves a slot's implementer by explicit `.override` (a MethodImpl targeting
the interface method) or by name+SigKey match against the type or its patch
base chain; a slot left to an AOT-base inheritance carries no `SlotImpl` (the
loader fills it from the base's interface map).

At load (§Load step 5) a type with an ItfDesc gets an **extended interface map**
instead of sharing the base's: for each interface, a fresh slots array is seeded
from the base type's implementation of that interface (`fullSlotCount` entries,
which throw when the base does not implement it) and each `SlotImpl` slot is
overwritten with the **N2M interface trampoline** registered for
`(interface type-info, slot)` (§N2M trampolines). Interfaces the type inherits
unchanged keep sharing the base entries. An entry whose AOT implementation the
type overrides through its VtableDesc enters that slot's vtable trampoline
instead, so a type with overrides gets a map of its own too. For every class a
patch can derive from, abstract ones included, the base image states the vtable
slot of each interface implementation (`Dn2CppInterfaceMethodTarget::classSlot`).
Slot → method resolution at dispatch walks the receiver's patch base chain (its
own ItfDesc first, then each patch ancestor's) like the VtableDesc chain, so a
patch-derived re-implementation wins.

Implementation methods that are new virtual slots occupy **no class vtable
slot** (`MethodRecord.vtableSlot` = `0xFFFF`) — they are reached through the
interface map — while an interface method that also overrides a base class
virtual keeps its VtableDesc entry. Generic interfaces, interfaces absent from
the base image, and interface **declarations** inside the patch are
conversion-time rejections.

### LocalSigTable (9)
A flat array of `EntityRef`s. `argCount+localCount` entries starting at
`MethodRecord.localSigOff`. Used for value-type/reference classification of
eval/local slots (box/unbox, GC scanning). The arena also holds each method
import's `[return, params…]` signature run (referenced from
`ImportRecord.aux1`).

## Register code format (`Header.flags` bit0)

`Header.flags` bit0 = 1 selects the **register interpretation of the
CodeSection**. Nothing else about the file changes: the same 12-byte
instruction record size, the same section kinds and layout, the same encoding
of every other section. The bit reinterprets CodeSection records only.
Loaders reject unknown flag bits rather than running them through the wrong
dispatch loop.

> This section is the normative specification for the register format. The C++
> X-macro opcode list (`runtime/core/dn2cpp_interp_regops.h`) and its C# mirror
> (`src/Dn2Cpp.Transpiler/HotUpdate/RegOps.cs`) must match the opcode table
> below, value for value. Converter emission of the format is the default
> (`--emit-patch` bakes register code; `--patch-stackcode` forces the stack
> encoding).

### Instruction record (12 bytes, fixed)

| off | size | field | description |
|-----|------|-------|-------------|
| 0 | 2 | `op` | dense register-opcode enum value (normative table below; 0 = `R_INVALID`, traps) |
| 2 | 2 | `regs` | two register operands: low byte = `r0`, high byte = `r1`; `0xFF` = unused |
| 4 | 4 | `a` | payload, or a third register `r2` in its low byte (class C3) |
| 8 | 4 | `b` | payload |

The stack encoding's `pfx` field **does not exist** in this format — the stack
encoding writes it as 0 and never reads it; any prefix semantics that ever
matter become distinct opcodes. `volatile.`, `unaligned.`, `readonly.` and
`tail.` emit no record: a volatile access carries no memory fence, and a tail
call keeps its caller's frame.

### Register model

One flat frame array of interpreter slots:

```
regs[0 .. argCount)            args   (copied in at entry)
regs[argCount .. slotCount)    locals (zero-initialized)
regs[slotCount + d]            the eval temp at abstract stack depth d
```

with `tempBase = slotCount = argCount + localCount`. The converter's abstract
eval-stack simulation (the same one that decides the stack encoding's
operand-kind hints) makes the depth **statically known at every instruction**
and enforces identical stack shapes at merge points, so
`reg = tempBase + depth` is a pure function of the program point: **no phi
nodes, ever**. Registerization is a renaming, not an optimization problem.

- **Limits**: `argCount` ≤ 64 and `argCount + localCount` plus the eval-temp
  region ≤ 254, so register operands are u8 (`0xFF` = unused). The converter
  enforces both (a method over either is a conversion-time rejection). A
  `call` import takes at most 32 arguments.
- **Address-taken arguments and locals** are their registers' own storage. One
  whose address the method takes keeps its type's storage form (§Element
  storage kinds) in the whole method, because a pointer access reads and writes
  that width. An argument converts to it on entry, and the direct accesses are
  `R_LDIND`/`R_STIND` on the register. References, 64-bit integers and doubles
  have a single form. Managed pointers live only in frames, which the collector
  scans conservatively, interior pointers included.
- **Method-record fields keep their meaning**; under the register format
  `maxStack` records the **eval-temp extent**, including simulated depth and
  call-window bases even for a void zero-argument call. The register verifier
  bounds temp operands against it.
- **Call windows**: an operation consuming *n* values at depth *d* consumes
  regs `[tempBase+d-n, tempBase+d)` — always contiguous, so a call passes
  `&regs[windowBase]` **zero-copy** and the return value lands in
  `regs[windowBase]`. The native↔interpreted ABI
  (`Dn2CppInterpSlot* args + argCount`) is format-agnostic and unchanged.

### Struct values

Only in-memory conversion emits these: a file patch has no live types. A value
of a by-value struct type is a `ref` slot to a box that the slot alone owns,
and the box's payload address is the managed pointer to the value. A load or
`dup` copies the box (`R_CLONE`), a store copies the payload into the
destination's box (`R_BOXCOPY`), and `box`, `ret` and argument passing move it.
Each struct local gets a zeroed box on entry (`R_NEWSTRUCT`), and `initobj`
zeroes the value at an address (`R_INITOBJ`). `Nullable<T>` keeps the
runtime's raw layout in its box, and `box`, `unbox.any` and `isinst` apply
the CLR's rules to it.

### Operand classes

Every opcode belongs to one of four classes; the class fixes which record
fields are registers and which are payloads, driving both decode and the
load-time verifier:

| class | registers | payloads |
|-------|-----------|----------|
| C0 | none | `a` (branch target / EH index / unused) |
| C1 | `r0` | `a`, `b` |
| C2 | `r0`, `r1` | `a`, `b` |
| C3 | `r0`, `r1`, `r2` (= `a & 0xFF`) | `b` |

(`R_EXT`, the reserved extension record, is class C0 but carries both `a` and
`b` as payloads; the verifier rejects it in this version.)

### Opcode table (normative)

Values are assigned **sequentially in table order starting at 0** —
181 opcodes, values 0–180. The last three groups have no stack-interpreter arm.
IL the converter fences has no register opcode.

**R_INVALID and data movement (0–1).** `R_MOV` is the one data-movement op:
`ldarg`/`ldloc`/`starg`/`stloc`/`dup` all become register copies (or nothing
at all when the simulation folds them away); `nop` and `pop` emit no record.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 0 | `R_INVALID` | C0 | traps if executed (never emitted) |
| 1 | `R_MOV` | C2 | `r0` = dst, `r1` = src: `r0 ← r1` (whole 8-byte slot) |

**Constants (2–7).** `r0` = dst throughout. Slot invariants are the stack
interpreter's: i32 values sign-extended in the 64-bit slot, f32 values widened
to double.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 2 | `R_LDNULL` | C1 | `r0 ← null` |
| 3 | `R_LDC_I32` | C1 | `a` = value (sign-extended into the slot) |
| 4 | `R_LDC_I64` | C1 | `a`/`b` = lo/hi of the 64 bits |
| 5 | `R_LDC_R4` | C1 | `a` = float bit pattern (stored widened) |
| 6 | `R_LDC_R8` | C1 | `a`/`b` = lo/hi of the double bit pattern |
| 7 | `R_LDSTR` | C1 | `a` = UserStringPool offset |

**Binary arithmetic (8–43).** All C3: `r0` = dst, `r1` = src1, `r2` = src2.
Div/rem semantics are identical to the stack interpreter's
(`DivideByZeroException` on a zero divisor; signed `INT_MIN / -1` behavior;
float rem = `fmod`). The `_F32` forms compute in float precision and store
widened. Shift amounts mask to the operand width.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 8 | `R_ADD_I32` | C3 | `r0 ← r1 + r2` (i32) |
| 9 | `R_ADD_I64` | C3 | `r0 ← r1 + r2` (i64) |
| 10 | `R_SUB_I32` | C3 | `r0 ← r1 - r2` (i32) |
| 11 | `R_SUB_I64` | C3 | `r0 ← r1 - r2` (i64) |
| 12 | `R_MUL_I32` | C3 | `r0 ← r1 * r2` (i32) |
| 13 | `R_MUL_I64` | C3 | `r0 ← r1 * r2` (i64) |
| 14 | `R_DIV_I32` | C3 | `r0 ← r1 / r2` (i32, signed) |
| 15 | `R_DIV_I64` | C3 | `r0 ← r1 / r2` (i64, signed) |
| 16 | `R_DIV_UN_I32` | C3 | `r0 ← r1 / r2` (u32) |
| 17 | `R_DIV_UN_I64` | C3 | `r0 ← r1 / r2` (u64) |
| 18 | `R_REM_I32` | C3 | `r0 ← r1 % r2` (i32, signed) |
| 19 | `R_REM_I64` | C3 | `r0 ← r1 % r2` (i64, signed) |
| 20 | `R_REM_UN_I32` | C3 | `r0 ← r1 % r2` (u32) |
| 21 | `R_REM_UN_I64` | C3 | `r0 ← r1 % r2` (u64) |
| 22 | `R_AND_I32` | C3 | `r0 ← r1 & r2` (i32) |
| 23 | `R_AND_I64` | C3 | `r0 ← r1 & r2` (i64) |
| 24 | `R_OR_I32` | C3 | `r0 ← r1 \| r2` (i32) |
| 25 | `R_OR_I64` | C3 | `r0 ← r1 \| r2` (i64) |
| 26 | `R_XOR_I32` | C3 | `r0 ← r1 ^ r2` (i32) |
| 27 | `R_XOR_I64` | C3 | `r0 ← r1 ^ r2` (i64) |
| 28 | `R_ADD_F32` | C3 | `r0 ← r1 + r2` (f32, stored widened) |
| 29 | `R_ADD_F64` | C3 | `r0 ← r1 + r2` (f64) |
| 30 | `R_SUB_F32` | C3 | `r0 ← r1 - r2` (f32, stored widened) |
| 31 | `R_SUB_F64` | C3 | `r0 ← r1 - r2` (f64) |
| 32 | `R_MUL_F32` | C3 | `r0 ← r1 * r2` (f32, stored widened) |
| 33 | `R_MUL_F64` | C3 | `r0 ← r1 * r2` (f64) |
| 34 | `R_DIV_F32` | C3 | `r0 ← r1 / r2` (f32, stored widened) |
| 35 | `R_DIV_F64` | C3 | `r0 ← r1 / r2` (f64) |
| 36 | `R_REM_F32` | C3 | `r0 ← fmod(r1, r2)` (f32, stored widened) |
| 37 | `R_REM_F64` | C3 | `r0 ← fmod(r1, r2)` (f64) |
| 38 | `R_SHL_I32` | C3 | `r0 ← r1 << r2` (i32) |
| 39 | `R_SHL_I64` | C3 | `r0 ← r1 << r2` (i64) |
| 40 | `R_SHR_I32` | C3 | `r0 ← r1 >> r2` (i32, arithmetic) |
| 41 | `R_SHR_I64` | C3 | `r0 ← r1 >> r2` (i64, arithmetic) |
| 42 | `R_SHR_UN_I32` | C3 | `r0 ← r1 >> r2` (u32, logical) |
| 43 | `R_SHR_UN_I64` | C3 | `r0 ← r1 >> r2` (u64, logical) |

**Unary (44–49).** All C2: `r0` = dst, `r1` = src.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 44 | `R_NEG_I32` | C2 | `r0 ← -r1` (i32) |
| 45 | `R_NEG_I64` | C2 | `r0 ← -r1` (i64) |
| 46 | `R_NEG_F32` | C2 | `r0 ← -r1` (f32, stored widened) |
| 47 | `R_NEG_F64` | C2 | `r0 ← -r1` (f64) |
| 48 | `R_NOT_I32` | C2 | `r0 ← ~r1` (i32) |
| 49 | `R_NOT_I64` | C2 | `r0 ← ~r1` (i64) |

**Conversions (50–67).** All C2: `r0` = dst, `r1` = src. Semantics are
identical to the stack interpreter's `conv.*` arms; the target width and
signedness ride in the opcode, the source kind is baked in at conversion time
(the stack encoding's hint, promoted to the opcode). `_FROM_F` covers **both**
float widths — the slot holds a widened double either way — which is why the
group is 6×3, not 6×4.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 50 | `R_CONV_I4_FROM_I32` | C2 | `conv.i4`, i32 source |
| 51 | `R_CONV_I4_FROM_I64` | C2 | `conv.i4`, i64 source |
| 52 | `R_CONV_I4_FROM_F` | C2 | `conv.i4`, float source |
| 53 | `R_CONV_U4_FROM_I32` | C2 | `conv.u4`, i32 source |
| 54 | `R_CONV_U4_FROM_I64` | C2 | `conv.u4`, i64 source |
| 55 | `R_CONV_U4_FROM_F` | C2 | `conv.u4`, float source |
| 56 | `R_CONV_I8_FROM_I32` | C2 | `conv.i8`, i32 source (sign-extends) |
| 57 | `R_CONV_I8_FROM_I64` | C2 | `conv.i8`, i64 source |
| 58 | `R_CONV_I8_FROM_F` | C2 | `conv.i8`, float source |
| 59 | `R_CONV_U8_FROM_I32` | C2 | `conv.u8`, i32 source (zero-extends) |
| 60 | `R_CONV_U8_FROM_I64` | C2 | `conv.u8`, i64 source |
| 61 | `R_CONV_U8_FROM_F` | C2 | `conv.u8`, float source |
| 62 | `R_CONV_R4_FROM_I32` | C2 | `conv.r4`, i32 source (rounds to float32, stored widened) |
| 63 | `R_CONV_R4_FROM_I64` | C2 | `conv.r4`, i64 source (rounds to float32, stored widened) |
| 64 | `R_CONV_R4_FROM_F` | C2 | `conv.r4`, float source (rounds to float32, stored widened) |
| 65 | `R_CONV_R8_FROM_I32` | C2 | `conv.r8`, i32 source |
| 66 | `R_CONV_R8_FROM_I64` | C2 | `conv.r8`, i64 source |
| 67 | `R_CONV_R8_FROM_F` | C2 | `conv.r8`, float source |

**Comparisons (68–89).** All C3: `r0` = dst, `r1`/`r2` = operands; the result
is an i32 0/1. Float `_UN` forms carry the stack interpreter's unordered
semantics.
`R_CGT_UN_REF` is the canonical non-null idiom (`cgt.un` on references).

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 68 | `R_CEQ_I32` | C3 | `r0 ← (r1 == r2)` (i32) |
| 69 | `R_CEQ_I64` | C3 | `r0 ← (r1 == r2)` (i64) |
| 70 | `R_CEQ_F32` | C3 | `r0 ← (r1 == r2)` (f32) |
| 71 | `R_CEQ_F64` | C3 | `r0 ← (r1 == r2)` (f64) |
| 72 | `R_CGT_I32` | C3 | `r0 ← (r1 > r2)` (i32, signed) |
| 73 | `R_CGT_I64` | C3 | `r0 ← (r1 > r2)` (i64, signed) |
| 74 | `R_CGT_F32` | C3 | `r0 ← (r1 > r2)` (f32, ordered) |
| 75 | `R_CGT_F64` | C3 | `r0 ← (r1 > r2)` (f64, ordered) |
| 76 | `R_CGT_UN_I32` | C3 | `r0 ← (r1 > r2)` (u32) |
| 77 | `R_CGT_UN_I64` | C3 | `r0 ← (r1 > r2)` (u64) |
| 78 | `R_CGT_UN_F32` | C3 | `r0 ← (r1 > r2)` (f32, unordered) |
| 79 | `R_CGT_UN_F64` | C3 | `r0 ← (r1 > r2)` (f64, unordered) |
| 80 | `R_CLT_I32` | C3 | `r0 ← (r1 < r2)` (i32, signed) |
| 81 | `R_CLT_I64` | C3 | `r0 ← (r1 < r2)` (i64, signed) |
| 82 | `R_CLT_F32` | C3 | `r0 ← (r1 < r2)` (f32, ordered) |
| 83 | `R_CLT_F64` | C3 | `r0 ← (r1 < r2)` (f64, ordered) |
| 84 | `R_CLT_UN_I32` | C3 | `r0 ← (r1 < r2)` (u32) |
| 85 | `R_CLT_UN_I64` | C3 | `r0 ← (r1 < r2)` (u64) |
| 86 | `R_CLT_UN_F32` | C3 | `r0 ← (r1 < r2)` (f32, unordered) |
| 87 | `R_CLT_UN_F64` | C3 | `r0 ← (r1 < r2)` (f64, unordered) |
| 88 | `R_CEQ_REF` | C3 | `r0 ← (r1 == r2)` (reference identity) |
| 89 | `R_CGT_UN_REF` | C3 | `r0 ← (r1 != r2)` (refs; the `!= null` idiom) |

**Branches (90–138).** The target is `a` = the **absolute instruction index in
the register stream**. `R_BRTRUE_*`/`R_BRFALSE_*` are C1 (`r0` = the tested
operand); compare-branches are C2 (`r0`, `r1` = operands). Float
compare-branches keep the stack interpreter's unordered-comparison semantics
(the `_UN` forms take the branch on an unordered pair; the ordered forms fall
through).

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 90 | `R_BR` | C0 | unconditional; `a` = target |
| 91 | `R_BRTRUE_I32` | C1 | branch if `r0 != 0` (i32) |
| 92 | `R_BRTRUE_I64` | C1 | branch if `r0 != 0` (i64) |
| 93 | `R_BRTRUE_REF` | C1 | branch if `r0 != null` |
| 94 | `R_BRFALSE_I32` | C1 | branch if `r0 == 0` (i32) |
| 95 | `R_BRFALSE_I64` | C1 | branch if `r0 == 0` (i64) |
| 96 | `R_BRFALSE_REF` | C1 | branch if `r0 == null` |
| 97 | `R_BEQ_I32` | C2 | branch if `r0 == r1` (i32) |
| 98 | `R_BEQ_I64` | C2 | branch if `r0 == r1` (i64) |
| 99 | `R_BEQ_F32` | C2 | branch if `r0 == r1` (f32) |
| 100 | `R_BEQ_F64` | C2 | branch if `r0 == r1` (f64) |
| 101 | `R_BNE_UN_I32` | C2 | branch if `r0 != r1` (i32) |
| 102 | `R_BNE_UN_I64` | C2 | branch if `r0 != r1` (i64) |
| 103 | `R_BNE_UN_F32` | C2 | branch if `r0 != r1` (f32, unordered) |
| 104 | `R_BNE_UN_F64` | C2 | branch if `r0 != r1` (f64, unordered) |
| 105 | `R_BGE_I32` | C2 | branch if `r0 >= r1` (i32, signed) |
| 106 | `R_BGE_I64` | C2 | branch if `r0 >= r1` (i64, signed) |
| 107 | `R_BGE_F32` | C2 | branch if `r0 >= r1` (f32, ordered) |
| 108 | `R_BGE_F64` | C2 | branch if `r0 >= r1` (f64, ordered) |
| 109 | `R_BGT_I32` | C2 | branch if `r0 > r1` (i32, signed) |
| 110 | `R_BGT_I64` | C2 | branch if `r0 > r1` (i64, signed) |
| 111 | `R_BGT_F32` | C2 | branch if `r0 > r1` (f32, ordered) |
| 112 | `R_BGT_F64` | C2 | branch if `r0 > r1` (f64, ordered) |
| 113 | `R_BLE_I32` | C2 | branch if `r0 <= r1` (i32, signed) |
| 114 | `R_BLE_I64` | C2 | branch if `r0 <= r1` (i64, signed) |
| 115 | `R_BLE_F32` | C2 | branch if `r0 <= r1` (f32, ordered) |
| 116 | `R_BLE_F64` | C2 | branch if `r0 <= r1` (f64, ordered) |
| 117 | `R_BLT_I32` | C2 | branch if `r0 < r1` (i32, signed) |
| 118 | `R_BLT_I64` | C2 | branch if `r0 < r1` (i64, signed) |
| 119 | `R_BLT_F32` | C2 | branch if `r0 < r1` (f32, ordered) |
| 120 | `R_BLT_F64` | C2 | branch if `r0 < r1` (f64, ordered) |
| 121 | `R_BGE_UN_I32` | C2 | branch if `r0 >= r1` (u32) |
| 122 | `R_BGE_UN_I64` | C2 | branch if `r0 >= r1` (u64) |
| 123 | `R_BGE_UN_F32` | C2 | branch if `r0 >= r1` (f32, unordered) |
| 124 | `R_BGE_UN_F64` | C2 | branch if `r0 >= r1` (f64, unordered) |
| 125 | `R_BGT_UN_I32` | C2 | branch if `r0 > r1` (u32) |
| 126 | `R_BGT_UN_I64` | C2 | branch if `r0 > r1` (u64) |
| 127 | `R_BGT_UN_F32` | C2 | branch if `r0 > r1` (f32, unordered) |
| 128 | `R_BGT_UN_F64` | C2 | branch if `r0 > r1` (f64, unordered) |
| 129 | `R_BLE_UN_I32` | C2 | branch if `r0 <= r1` (u32) |
| 130 | `R_BLE_UN_I64` | C2 | branch if `r0 <= r1` (u64) |
| 131 | `R_BLE_UN_F32` | C2 | branch if `r0 <= r1` (f32, unordered) |
| 132 | `R_BLE_UN_F64` | C2 | branch if `r0 <= r1` (f64, unordered) |
| 133 | `R_BLT_UN_I32` | C2 | branch if `r0 < r1` (u32) |
| 134 | `R_BLT_UN_I64` | C2 | branch if `r0 < r1` (u64) |
| 135 | `R_BLT_UN_F32` | C2 | branch if `r0 < r1` (f32, unordered) |
| 136 | `R_BLT_UN_F64` | C2 | branch if `r0 < r1` (f64, unordered) |
| 137 | `R_BEQ_REF` | C2 | branch if `r0 == r1` (reference identity) |
| 138 | `R_BNE_UN_REF` | C2 | branch if `r0 != r1` (reference identity) |

**Object / call (139–152).** Field, cast, and array payloads (`a`/`b`) mean
exactly what they mean in the stack encoding; the element-storage-kind payload
sub-dispatch is retained.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 139 | `R_CALL` | C1 | `r0` = window base; `a` = method `EntityRef`; `b` bit0 = hasResult (the result lands in `regs[r0]`), bit1 = instance-null-check — exactly the stack encoding's meanings. The consumed count comes from the callee's method record / import binding, as in the stack encoding |
| 140 | `R_CALLVIRT` | C1 | as `R_CALL`, with the stack interpreter's virtual/slot re-resolution semantics. A delegate-`Invoke` window is `[dg, args...]` |
| 141 | `R_NEWOBJ` | C1 | as `R_CALL`; the constructed reference lands in `regs[r0]`. A delegate-construction window is `[target, ftn]` |
| 142 | `R_LDFTN` | C1 | `r0` = dst; `a` = method `EntityRef` (pushes the delegate-method closure, as in the stack encoding) |
| 143 | `R_LDFLD` | C2 | `r0` = dst, `r1` = obj; `a`/`b` = the stack encoding's field operands |
| 144 | `R_STFLD` | C2 | `r0` = obj, `r1` = value; `a`/`b` = the stack encoding's field operands |
| 145 | `R_LDSFLD` | C1 | `r0` = dst; `a`/`b` = the stack encoding's static-field operands |
| 146 | `R_STSFLD` | C1 | `r0` = value; `a`/`b` = the stack encoding's static-field operands |
| 147 | `R_CASTCLASS` | C2 | `r0` = dst, `r1` = src; `a` = type `EntityRef` (the stack interpreter's semantics, incl. the catchable `InvalidCastException`) |
| 148 | `R_ISINST` | C2 | `r0` = dst, `r1` = src; `a` = type `EntityRef` |
| 149 | `R_NEWARR` | C2 | `r0` = dst, `r1` = length; `a` = SZArray type `EntityRef`, `b` = element storage kind — as in the stack encoding (incl. the negative-length `OverflowException`) |
| 150 | `R_LDLEN` | C2 | `r0` = dst, `r1` = array (length as i32) |
| 151 | `R_LDELEM` | C3 | `r0` = dst, `r1` = array, `r2` = index; `b` = element storage kind |
| 152 | `R_STELEM` | C3 | `r0` = array, `r1` = index, `r2` = value; `b` = element storage kind |

**Control / EH and reserved extension (153–160).**

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 153 | `R_RET_VOID` | C0 | return, no value |
| 154 | `R_RET` | C1 | return `r0` |
| 155 | `R_LEAVE` | C0 | `a` = target; the stack interpreter's leave machinery (§Exception handling below) |
| 156 | `R_ENDFINALLY` | C0 | end finally/fault, as in the stack interpreter |
| 157 | `R_THROW` | C1 | throw `r0` |
| 158 | `R_RETHROW` | C0 | `a` = the enclosing catch or filter handler's method-relative EHTable index |
| 159 | `R_EXT` | C0 | Reserved for `a`/`b` payloads extending the following instruction. The verifier rejects it |
| 160 | `R_ENDFILTER` | C1 | `r0` supplies the `int32` filter result |

**Scalars, jump tables, tokens and virtual method references (161–167).**
General forms, most covering several IL opcodes through a payload.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 161 | `R_CONV` | C2 | `r0` = dst, `r1` = src; `a` = the source's operand-kind hint, `b` = target primitive code \| `0x100` checked (`OverflowException`) \| `0x200` unsigned source. Also stores an i32 into a narrower slot |
| 162 | `R_BIN` | C3 | `r0` = dst, `r1`/`r2` = operands; `b` = IL opcode \| operand-kind hint `<< 16`. Checked integer arithmetic, and all arithmetic on native ints |
| 163 | `R_SWITCH` | C1 | `r0` = index; `a` = length of the run of `R_BR` records that follows. An index past the run continues after it |
| 164 | `R_BOX` | C2 | `r0` = dst, `r1` = src; `a` = the value type's `EntityRef`. A struct slot's box becomes the object, and an empty `Nullable<T>` is null |
| 165 | `R_UNBOX_ANY` | C2 | `r0` = dst, `r1` = box; `a` as in `R_BOX`. A reference type uses `R_CASTCLASS` |
| 166 | `R_LDTOKEN` | C1 | `r0` = dst; `b` = 0: `a` = type `EntityRef`, the result is its `Type`; `b` = 1: `a` = method `EntityRef`, the result is its `MethodBase`. Includes the `GetTypeFromHandle`/`GetMethodFromHandle` call that must follow the IL token |
| 167 | `R_LDVIRTFTN` | C2 | `r0` = dst, `r1` = receiver; `a` = method `EntityRef`. In-memory images only: the reference `R_LDFTN` loads, over the body a `callvirt` runs on the receiver |

**Managed pointers (168–175).** An access through a null pointer raises
`NullReferenceException`.

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 168 | `R_LDLOCA` | C2 | `r0` = dst, `r1` = the argument or local whose address is taken |
| 169 | `R_LDFLDA` | C2 | `r0` = dst, `r1` = object; `a`/`b` as in `R_LDFLD`. A field of the base image needs its row's address accessor |
| 170 | `R_LDSFLDA` | C1 | `r0` = dst; `a`/`b` as in `R_LDSFLD`, with the same rule |
| 171 | `R_LDELEMA` | C3 | `r0` = dst, `r1` = array, `r2` = index; `b` = the element type's `EntityRef`, or `0xFFFFFFFF` after `readonly.`. A reference array of another element type raises `ArrayTypeMismatchException` |
| 172 | `R_UNBOX` | C2 | `r0` = dst, a pointer into the box `r1`; `a` = the value type's `EntityRef` |
| 173 | `R_LDIND` | C2 | `r0` = dst, `r1` = address; `b` = storage kind \| `0x100` when `r1` is itself the storage; `a` = the struct's `EntityRef` for kind 11. Every `ldind.*`, `ldobj`, and the load of `cpobj` |
| 174 | `R_STIND` | C2 | `r0` = address, `r1` = value; `a`/`b` as in `R_LDIND`, for `r0`. Every `stind.*`, `stobj`, `initobj` of a scalar or reference, and the store of `cpobj` |
| 175 | `R_SIZEOF` | C1 | `r0` = dst; `a` = type `EntityRef`, the result is the width of a field of that type |

**Struct values (176–180)** (§Struct values).

| value | name | class | operands / semantics |
|-------|------|-------|----------------------|
| 176 | `R_CLONE` | C2 | `r0` = dst, `r1` = a struct slot; `r0` owns a copy of its box |
| 177 | `R_BOXCOPY` | C2 | `r0` = a struct slot, `r1` = src; the payload of `r1`'s box is copied into `r0`'s |
| 178 | `R_NEWSTRUCT` | C1 | `r0` = dst, a zeroed box; `a` = the struct's `EntityRef` |
| 179 | `R_BOXADDR` | C2 | `r0` = dst, `r1` = a struct slot; the payload address of its box |
| 180 | `R_INITOBJ` | C1 | `r0` = an address of a struct, which is zeroed; `a` = its `EntityRef` |

### Exception handling

- The converter remaps try and handler ranges, `filterStart` and `R_LEAVE`
  targets to **register-form instruction indices**. `R_RETHROW` retains its
  clause index.
- Filter conditions and catch handlers, including selected filter handlers,
  receive the exception in `regs[tempBase]`. Finally and fault handlers
  start with no live evaluation temps.
- `R_LEAVE` and `R_ENDFINALLY` follow the stack interpreter's rules. Temps
  above the target's depth are dead by construction.

### Load-time verification

A register-format image gets **one linear verification scan per method**,
after import binding:

- every register operand `< slotCount + maxStack` (`maxStack` = the eval-temp
  extent, §Register model);
- every branch/leave target `< codeInsnCount`;
- every `R_RETHROW` EH index `< ehCount`;
- every `R_SWITCH` run ends before the last record;
- every `R_BOX`/`R_UNBOX_ANY` operand names a value type, every
  `R_NEWSTRUCT`/`R_INITOBJ` operand a struct, every `R_UNBOX` operand a value
  type, and every `R_LDTOKEN`, `R_LDELEMA` and
  `R_SIZEOF` operand resolves;
- every `R_LDIND`/`R_STIND` storage kind is one of the table's;
- every `R_CALL`/`R_CALLVIRT`/`R_NEWOBJ` window:
  `windowBase + consumedCount <= slotCount + maxStack`, with the consumed
  count taken from the callee's method record / import binding (the same
  metadata dispatch uses);
- `R_EXT` and any opcode value past the end of the table reject the load
  (`R_INVALID` verifies — it has no operands — and traps if executed).

The dispatch loop then trusts every operand unchecked: all bounds checking
happens once, outside the hot loop.

## Definition of baseImageAbiHash

A 64-bit FNV-1a hash (offset basis `0xcbf29ce484222325`, prime
`0x100000001b3`) over the UTF-8 bytes of the base image's **canonical ABI
contract** (below). The contract covers every type the base image emits under
`--hotupdate-base`.

**The canonical serialization is symbolic, not numeric.** The emitter never
computes numeric layout in C# (`instanceSize` is emitted as a C++ `sizeof`
expression; the C++ compiler owns layout), so the contract hashes the layout
*inputs* instead: any base change that can move a real offset/size/slot
necessarily changes one of the serialized lines. Numeric binding (field
offsets, method pointers) always happens in the runtime loader against the
live `Dn2CppTypeInfo` tables, never from the manifest.

One leading policy line, then per emitted type, ordered by ordinal comparison
of the type's canonical name (FullName, prefixed by the enclosing-type
qualifier for nested types and suffixed with `[typeArgs]` for a closed generic
specialization), the following `\n`-terminated lines:

```
P canon=<N> layout=<N>
T <canonicalName> : <base canonicalName chain, comma-joined>
L vt=<0|1> expl=<0|1> pack=<N> size=<N> inline=<N> [inline32=<N>] [blocks32=<N>] enum=<0|1>
F <declIndex> <name> <type> static=<0|1> exploff=<N> byval=<N>
V <slot> <SigKey>
I <slot> <SigKey>
D <SigKey>
```

- `P` line: the emitter **policies** under which the base image was emitted.
  `canon=` is the generics-canonicalization policy —
  `AbiContract.CanonPolicyVersion` (currently 1) when canonical shared generics
  are enabled (the default), `0` for a `--no-shared-generics` build. Sharing
  changes which concrete function a bound symbol resolves to without moving any
  symbolic line. `layout=` is the field-layout policy —
  `AbiContract.LayoutPolicyVersion` (currently 17) — bumped by any change that
  alters field storage while changing no symbolic `F`/`L`/`V` line
  (field-width narrowing, growth of the runtime `Dn2CppExceptionObject` prefix,
  a repack of a runtime-owned struct). It applies to both sharing modes, so
  bumping `canon=` alone cannot carry it (a non-shared base stamps `canon=0`
  regardless of version). Delegate list nodes include an original-entry
  reference and an atomic invocation cache after the method identity.
  Single-target interpreter delegates initialize both hidden fields to zero.
- The `L` line includes `inline32` when the inline element count on a narrow
  target differs from the count recorded in the input assembly. A recognized
  CoreLib `Number.BigInteger` also records `blocks32` so its narrow buffer size
  affects the hash even if the nested buffer type is not emitted.
- `F` lines: instance and static fields in declaration order; `<type>` is the
  transpiler's `TypeDesc` rendering (`Int32`, `System.String`, `T[]`, …).
- `V` lines: every vtable slot, with the slot owner's `SigKey`
  (`Name(paramTypes):retType`).
- `I` lines: an **interface**'s method slots in slot (declaration) order, each
  with the method's `SigKey`, freezing the interface's slot layout the way `V`
  lines freeze a class vtable. Only interface types emit them.
- `D` lines: a **delegate**'s `Invoke` method `SigKey`. It is neither a `V` nor
  an `I` slot, so without this line a base change to a delegate's Invoke shape
  would move no hashed line (§Delegate thunks). Only delegate types emit it.

The sidecar manifest `base-abi.json` (co-produced by the `--hotupdate-base`
build, consumed by `--emit-patch`) is:

```json
{ "contractVersion": 2, "hash": "0x<16 hex digits>",
  "vtables": {
    "<registry name>": ["<slot 0 SigKey>", "<slot 1 SigKey>", ...]
  },
  "interfaces": {
    "<interface registry name>": ["<slot 0 SigKey>", "<slot 1 SigKey>", ...]
  },
  "instantiations": {
    "<InstantiationKey>": "<mangled registry name>"
  },
  "defaultRefs": {
    "<shim simple name>": "<DefaultRefOutcome>"
  }
}
```

The converter requires the current sidecar version and all four maps below.
Both file and in-memory patches use the base's ordinary stripping and reflection
policy. Preserve external imports with `link.xml`, `[Preserve]` or
`--hotupdate-refs`. A direct call in the base can keep a body without retaining
its lookup row. The loader reports an unresolved import if the required row or
callable target is missing. Dispatch maps and their native trampolines cover
non-generic interfaces and unsealed classes whose metadata the image retains.

`vtables` carries the vtable layout of each such class with a live
vtable (the same per-slot SigKeys as the contract's V lines, so the manifest
cannot drift from the hash): the converter resolves a patch override to its
frozen slot index here, without loading the base assembly, and bakes the
list's length as the VtableDescTable's `vtableLen`. `interfaces` mirrors that
for each such interface (the same per-slot SigKeys as the I lines): the
converter resolves a patch interface-implementation to its frozen slot and
bakes the list's length as the ItfDesc entry's `fullSlotCount`.
`instantiations` maps every emitted **closed generic reference-type**
instantiation's converter-computable lookup key to its mangled registry name
(§Generics on the patch surface).

`defaultRefs` records what the base build's **conditional default-reference**
pass decided for each shipped shim (`DnZlib`, `DnBrotli`, `DnZstd`, `DnHttp`) — the
`Compilation.DefaultRefOutcome` name: `Injected`, `AlreadyLoaded`,
`TriggerAbsent`, `Suppressed`, or `NotFound`. A base build injects a shim
whenever a trigger assembly is in its reference closure; the patch converter
never injects. That asymmetry is benign (a patch reaches the base only through
name-based imports), so `defaultRefs` is deliberately **not hashed** — a shim
actually *reached* emits types that enter the contract as ordinary
`T`/`L`/`F`/`V` lines anyway. The converter uses it to refuse the **reverse**
direction: a `-r` naming a shim whose recorded outcome is not `Injected` or
`AlreadyLoaded` means the base does not carry it, so names resolved against it
would bake into imports that bind against nothing.
`PatchConverter.CheckDefaultRefSymmetry` rejects that at bake, naming the shim
and the base's verdict, and runs **before** the reference set is loaded.
Every shipped shim's verdict is required, including when the shim is absent.

## Generics on the patch surface

The base image monomorphizes every reachable closed generic instantiation
(whole-program specialization): `List<int>`, `Func<int,int>`, a user `Box<int>`
are each an ordinary emitted type with a mangled name (`List_Int32`,
`Box_Int32`), the generic-ness fully erased. A patch may **use** an
instantiation the base carries — as a local/arg/field/return, a `newobj`, and
instance/static member calls and field reads/writes on it — and bind a method
into a generic delegate;
the runtime needs no generic machinery, because a monomorphized instantiation
is a plain type bound by its registry name whose members match by
`(name, arity)` on the specialized type.

The converter never loads the base assembly, so it cannot compute the mangled
name; it computes only a **lookup key** and reads the mangled name back from
the manifest's `instantiations` map:

- **InstantiationKey** = the arity-stripped open-definition full name, then the
  closed type arguments rendered by `AbiContract.ArgumentIdentity`, e.g.
  `System.Collections.Generic.List[Int32]`, `Box[String]`,
  `System.Func[Int32,Int32]`. Both sides compute it from metadata alone (the
  base build from the emitted specialization, the converter from the patch
  IL's TypeSpec). The map's value is the mangled registry name the type-name
  registry is keyed by (`List_Int32`), which the base owns. In the manifest that
  a `--runtime-il` image embeds, a nested argument keeps its registry name
  (`Box[Outer+Inner]`), as in-memory conversion reads it.
- A member reference on a generic instantiation has a **TypeSpecification**
  parent; the converter resolves it to the mangled name and decodes the member
  signature under the instantiation's type arguments, so `List<int>.Add(!0)`
  bakes as `Add(Int32)`.
- A generic field import names the closed owner's registry entry and decodes
  its field type under that owner's arguments (`Cell<int>.Item: !0` becomes
  `Int32`). Discovery reaches only loaded owners' initializers. An unloaded
  base owner's bound accessor supplies its static storage and lazy initializer
  guard; each closed owner retains separate storage. Taking a base-image field's
  address (`ldflda`/`ldsflda`) is a conversion-time rejection.
- Supported surface: instantiations whose type arguments are all
  **non-generic** (a primitive, String, or a non-generic reference type) — the
  key renders identically on both sides. A nested closed-generic argument
  (`List<List<int>>`) would embed the base's mangled inner name the converter
  cannot reproduce and is a converter-side rejection; generic **value-type**
  instantiations (`Nullable<int>`, `KeyValuePair<…>`) are not in the map
  (reference types only) and hit the boundary below; a generic **method** is
  §Generic methods below.

Ordinary argument identities retain `TypeDesc.ToString`. An argument containing
a function signature through array, pointer or by-reference constructors instead
uses `@signature:` followed by a structural tree. `A`, `M<rank>:`, `P` and `R`
prefix those constructors; `F<convention>[...]` holds the return then parameter
children, each prefixed by its string length and `:`. A primitive leaf is `V`
plus its primitive-code name; a named leaf is `N<length>:<registry-name>`. Named
leaves agree between loaded base classes and unloaded patch references. The
convention follows CLR signature identity, merging the unmanaged ABI conventions
and ignoring custom modifiers. Ordinary names starting with `@` gain an `@name:`
prefix, keeping named types disjoint from structural identities. This rendering
also leads generic-method import shapes, so same-ABI function signatures remain
distinct without changing native parameter or return marshalling.

**File-patch boundary.** An instantiation the base image never
emitted is absent from the `instantiations` map, so the converter rejects it
with `NotSupportedException` (`--emit-patch` exit 2) — HybridCLR's rule that a
generic instantiation absent from the AOT image is unavailable. Use
`--hotupdate-refs <file>` to root closed types (one CLR name per line, `#`
comments). For example, `Example.Box[System.String]` preserves the closed type
and its fields and non-generic methods. An instantiation listed in the map
still needs the particular member used by the patch. A plain
`Example.Service::Run` root selects the named method overloads.

### Generic methods

A patch may also call a closed **generic method** on a base-image type
(`Counter.Echo<int>`, `Enumerable.Select<int,string>`), reached through a
`MethodSpecification` IL operand. The base monomorphizes each instantiation and
emits **every instantiation into the declaring type's reflection method table
under the one plain name** (`Dn2CppMethodInfo::name` = `Echo`, no suffix), so
`Echo<int>` and `Echo<string>` are two `Echo` rows differing only in signature.
A generic method therefore needs no `instantiations` map entry — the declaring
type binds normally — but the loader's `(name, arity, staticness)` match cannot
tell two same-named instantiations apart. The discriminator is the **`sigShape`**
(§ImportTable / §MethodTable): a `--hotupdate-base` build stamps every reflected
method row with its shape string (`Dn2CppMethodInfo::sigShape`; null in a normal
build — the loader is its only reader), and the converter bakes the import's
`sigShape` from the **substituted** signature (decoding the
`MethodSpecification`'s type arguments and resolving the closed method under a
method-arg generic context, so `Echo<int>`'s `!!0`→`Int32` gives
`<Int32>(Int32):Int32`). The type arguments lead the shape, so `TypeName<int>()`
and `TypeName<string>()`, whose signatures are both `():String`, stay apart. One
shared routine renders both strings, so they agree byte-for-byte and the loader
binds each import to its exact instantiation (§Load step 3).

A closed base-image generic virtual import is an ordinary method import; the BPI
carries nothing more for it. Such a row has no vtable slot, so the bind pass
(§Load step 3) also takes the call-site dispatcher that the base image's
`dn2cpp_gvm_row_dispatch` table holds for the row's declaring type, definition
token and type arguments, unless the row's own body is every receiver's (a final
method, or one on a sealed class). A `--hotupdate-base` build registers that
dispatcher for each such row the base reaches, however it reaches it (an AOT
`callvirt`, a case of an interface dispatcher, `base.M<T>()`, `ldftn`, a
generic-method root in `hotupdate-refs.txt`), and for each abstract or interface
instantiation it makes. Metadata-only definitions never bind imports or own
dispatchers. A callable generic row is a closed instantiation on a class with a type-info,
never one over a canonical placeholder or a generic parameter; a shared body
never calls a generic virtual method, so a call site names only exact
instantiations; no backend skips a generic virtual body
(`IEmitBackend.ShouldSkipMethodBody`); and the image emits every class a row's
signature names, so a dispatcher no call site names still compiles. Every
dispatched row of a `--hotupdate-base` image therefore has a non-stripping
dispatcher. A `callvirt` of the import enters the
dispatcher whether a class or an interface declares the method, and a `call`
runs the row's own body, an interface's default one included.
A patch receiver below an AOT override runs its nearest AOT
ancestor's case. A delegate over it that binds the row by `ldvirtftn` reports
that case as `Delegate.Method`; one that binds it by reflection reports the row
it was given. Both compare equal to a binding of that case. An instantiation
the base never reaches has no bindable row, so
its import fails the bind as an *unresolved method import* (the boundary below),
and the failed load publishes nothing. The loader refuses an import a `callvirt`
names when its row's dispatcher is missing or stripping, with *no call-site
dispatcher*, rather than run the row's own body for every receiver; a `call`
enters no dispatcher. No patch reaches that refusal, which guards the invariant
above. Patch-declared generic virtual methods are a conversion-time rejection
(§Carve-outs).

**Missing-AOT-instantiation boundary (methods).** Unlike a generic type, the
converter cannot see the base's emitted method table, so it does not reject a
missing method instantiation at bake time; instead the loader's method-import
bind is the boundary — a `sigShape` no reflected row carries is a loud
*unresolved method import* at load, never a silent bind onto a sibling
instantiation. A generic method the base program never calls itself is
force-emitted with a **generic-method root** in `hotupdate-refs.txt`, written
`DeclType::Method[arg,...]` (the `::` distinguishing it from a generic-type
root): the `--hotupdate-base` build resolves the declaring class, instantiates
every matching-arity `Method` template at the arguments, and reaches it. The
declaring type must be non-generic; a generic method **on** a generic type,
nested/value-type method-type arguments, and generic **patch** methods are not
supported.

## N2M trampolines (interpreted virtual overrides)

An AOT `callvirt` site a patch can override loads `receiver->type->vtable[slot]`
as a raw function pointer and calls it with the slot's AOT C++ signature, so
pointing a slot at an interpreted method needs a native bridge with exactly that
ABI. A `--hotupdate-base` build pre-emits one **N2M trampoline per distinct
(slot, signature shape) pair** over the dispatch map's vtables — a set known
and finite at base-build time (the contract's V lines), with the slot number
safely baked in under the slot-freeze rule. Each trampoline (receiver typed as
the base object pointer) packs its arguments into interpreter slots (i32
sign-extended, f32 widened, references and by-refs as-is; the array is a
native-stack local, so the conservative collector sees them) and forwards to
`dn2cpp_interp_vcall(slot, args, argCount)`, converting the result slot back to
the AOT return type.

The build also emits a registration table (`dn2cpp_n2m_trampolines[]` /
`dn2cpp_n2m_trampoline_count`, rows of `{ slot, sigShape, fnPtr }`): the loader
looks each VtableDesc override up by `(slot, the patch method's sigShape)` and
installs the trampoline into the copied vtable. A missing row fails the load
loudly; slots whose signature falls outside the bridged marshalling shapes
get no trampoline, and the
converter's method fence rejects such override shapes at bake time. Only a
`--runtime-il` base bridges UInt32, UInt64, native integers and by-value structs.
A shape spells a nested type by its simple name, so rows that agree in slot and
shape but cross different types name those types as well.

**Interface trampolines.** A `--hotupdate-base` build pre-emits one **N2M
interface trampoline per (mapped interface, method slot)** with a bridgeable
signature, plus a second registration table (`dn2cpp_n2m_itf_trampolines[]` /
`dn2cpp_n2m_itf_trampoline_count`, rows of `{ itf, slot, fnPtr }`). A slot
outside the bridged shapes has a row with a null `fnPtr`: the loader takes the
length of an interface map from these rows. A row for slot -1 names the
canonical form of a closed generic interface. Shared code dispatches through
that form, so a type that implements the interface lists the form over the same
slots. An interface
method's identity is `(interface, slot)` — the interface pointer disambiguates
two interfaces sharing a slot number — so both are baked into the trampoline
body's `dn2cpp_interp_itfcall(&itf, slot, args, argCount)` call and matched in
the table. The loader installs a trampoline into a patch type's interface slots
array by `(interface type-info, slot)` (§ItfDescTable); `dn2cpp_interp_itfcall`
recovers the patch context from the receiver and resolves `(interface, slot)`
against the receiver's ItfDesc chain to the implementing patch method. An
interface-typed `callvirt` in interpreted code resolves the receiver's slot
through `dn2cpp_resolve_interface` and calls it through the interface method's
invoker thunk (emitted signature-only for interface methods in a
`--hotupdate-base` build).

`dn2cpp_interp_vcall` recovers the patch context from the receiver: the loader
constructs every patch type-info as an extended record (the `Dn2CppTypeInfo`
first, then the owning image + TypeTable index + a magic stamp), invisible to
AOT code, and only patch-type vtable copies ever hold trampolines, so the
downcast is sound by construction. The slot maps to the overriding method by
walking the receiver type's VtableDesc chain (§VtableDescTable) and runs as an
ordinary interpreted frame; an exception it throws unwinds through the
trampoline and the AOT caller frame on the runtime's one exception machine.
Native/interpreted mutual recursion through trampolines consumes native stack
per hop (the interpreter's own depth guard resets at each native boundary).

`CppEmitter` computes the ABI hash during a `--hotupdate-base` build and emits
the constant `dn2cpp_base_image_abi_hash` into the base binary. The converter
stamps the manifest hash into each BPI. The loader checks
`bpi.header.baseImageAbiHash == dn2cpp_base_image_abi_hash`; a mismatch throws
`NotSupportedException`.

## Delegate thunks (interpreted delegate targets)

A delegate is the uniform runtime object `Dn2CppDelegate { target, method,
prev, identity, entry, invocationCache }`. `prev` is the multicast chain;
`entry` retains a copied list node's original delegate, and `invocationCache`
is an atomic reference to the invocation-list cache. An interpreter-built
delegate is single-target and initializes these fields to zero. `identity`
identifies the compiled method independently of its entry. A metadata import
takes its identity from the method row; a headerless-parameter or return type
takes the same erasing adapter as a compiled method group. For nonvirtual
`Object.ToString` and for `Object.GetType`, the base image pairs each compiled
entry with the identity of its declaration in the target CoreLib. Other
intrinsic imports without a recorded identity and patch-method closures report
null for `Delegate.Method`. An `Invoke` calls
`method(target, args…)` with the delegate's Invoke C++ ABI (the target is
always the first argument; an instance method's real address takes it as
`this`, a static one goes through an adapter that drops it). A patch method
has neither a native address nor an adapter, so binding one into a
base-image delegate needs a native bridge — one per **bridgeable emitted
delegate type** (its Invoke return + parameters all inside the marshalling
surface), pre-emitted by a `--hotupdate-base` build in two type-info-keyed
registration tables (a delegate's Invoke signature is neither a vtable nor
an interface slot, so the type-info pointer is the key):

- `dn2cpp_n2m_delegate_thunks[]` (rows of `{ dg, fn }`): the `method` a
  patch-bound delegate carries. `fn` is a native function with the delegate's
  Invoke C++ ABI and a leading `Dn2CppObject*` target (the **interpreter
  closure**); it packs the invoke arguments into interpreter slots (i32
  sign-extended, f32 widened, references as-is) and forwards into
  `dn2cpp_interp_dgcall(closure, args, argCount)`, converting the result slot
  back to the AOT return type.
- `dn2cpp_dg_invoke_bridges[]` (rows of `{ dg, fn }`): the reverse, for an
  interpreted `Invoke`. `fn` takes the delegate + the raw argument slots,
  unpacks them into the Invoke C++ ABI, and calls the delegate's own emitted
  multicast invoker `dginvoke_<T>` (each `method` landing on a thunk or an AOT
  method), then packs the result back into a slot.

The **interpreter closure** is a loader-built GC object (a `Dn2CppObject`
header + the owning image, the patch MethodTable index, the captured receiver,
and a magic stamp). `ldftn` on a patch method builds it (receiver null); the
delegate `newobj` captures the target into it and installs the delegate's
thunk as `method` with the closure as `target`. `dn2cpp_interp_dgcall`
recovers `(image, methodIdx, boundThis)` from the closure, prepends the bound
`this` for an instance patch method (otherwise the frame is the invoke
arguments alone), and runs the method as an ordinary interpreted frame. Each
binding builds its own closure, so delegate equality and hashing read its image,
method index and receiver, and `Delegate.Target` reports the receiver. An
`ldftn` on a base-image instance method instead builds an "AOT" closure whose
delegate entry becomes the delegate's `method` directly (the natural AOT
delegate, no interpreter hop). Capture consults the base image, not the BPI:
intrinsic rows name their delegate entry separately from their call entry, and
a method row with a headerless adapter is keyed by its physical metadata row.
Neither substitution changes how an ordinary call import is invoked.

The construction site is where every type statement is enforced, because once
the closure's `method` is a raw pointer the interpreter has no further
interceptable point:

- **A non-null captured receiver must be an instance of the patch method's
  declaring patch type**, by the same `dn2cpp_typeinfo_assignable` rule the
  import side uses; a captured receiver reaching a **static** frame is refused
  outright (arity is all a MethodTable record says about staticness, so the two
  disagreeing means the thunk packed one argument too many and the frame's
  first slot holds register garbage).
- **A null captured target for an instance method is refused** with real
  .NET's `ArgumentException` at construction. For an AOT closure the refusal is
  unconditional (`ldftn` rejects a static base-image target, so a null can mean
  nothing else). For a **patch** closure a null target is legitimate — it is how
  the format encodes a *static* patch method — and instance-ness is derived by
  the arity comparison `dn2cpp_interp_dgcall` performs at invoke time: the
  patch method's `argCount` includes `this`, so it exceeds the delegate's
  `Invoke` parameter count by one. That parameter count is read from the bound
  delegate type-info's method table, and a table that cannot answer
  **degrades** rather than refusing — an absent `Invoke` row is not evidence of
  a static method.
- **An AOT closure's `newobj` tests the captured target's SIGNATURE against the
  delegate's `Invoke`**: arity, plus one position rule — a value type must be
  exact (its C++ representation is its own), two reference types go through
  `dn2cpp_typeinfo_assignable` (the rule `isinst` runs, since a method group
  conversion is legal under variance and every reference is one pointer), and a
  by-ref position needs a by-ref to exactly the same type. The
  comparison material is live metadata — the delegate type-info's own `Invoke`
  row and the base-image method row a metadata bind resolved — never the `D`
  contract line, which is a hash input the loader never sees. An **absent**
  `Invoke` row is a refusal here (a delegate with no `Invoke` row is
  uninvokable by anything), where the null-`this` test above degrades on the
  same absence. An intrinsic-table capture carries no method row and needs
  none: `kShapeRefRetObj` is the one shape `ldftn` may take out of that table
  and its C++ signature is exactly `Dn2CppObject* (*)(Dn2CppObject*)`.
- **An AOT closure's `newobj` also tests the captured target against the
  import's declared receiver type**; a failure is the same
  `NotSupportedException` a dispatch loop's call arm raises. `ldftn` is a
  second mouth onto every bound import's function pointer, so the call arms'
  receiver statements would otherwise be reachable around. `ldftn` additionally
  rejects a binding whose call shape holds no plain instance-method pointer: a
  delegate-Invoke import's `fnPtr` is an M2N bridge and an exception-ctor
  import's is a constructor, neither callable through an Invoke thunk.

An **in-memory image** binds the target's method row instead of a closure, by the
node `MethodInfo.CreateDelegate` makes (`Dn2CppReflBind`,
`dn2cpp_delegate_bind_row`), with the same thunk as the delegate's `method`. Its
`Target`, `Method`, equality and hash code are therefore those of reflection, and
static, closed static, open and boxed value-type targets need no adapter. `ldftn`
binds the row's own body and `ldvirtftn` the one its receiver selects; a compiled
instance method of a reference type keeps the natural delegate above, with the
identity of the selected method. `dn2cpp_interp_dgcall` recognizes a node by its
type: a patch class's method runs directly on the slots, any other through its
boxed invoker. Delegate members compiled code lowers inline (`Combine`, `Remove`,
`==`, `Target`, `Method`, `DynamicInvoke`, `GetInvocationList`) are intrinsic
imports there, so multicast delegates and event accessors work.

The **D contract line** (`D <Invoke SigKey>`, per emitted delegate type)
freezes the Invoke signature into `baseImageAbiHash` — without it a base change
to a delegate's Invoke shape would move no hashed line and a stale patch bound
against the old shape would be silently accepted.

Generic delegates (`Func<>`/`Action<>`) are supported when the base image
carries the instantiation (§Generics on the patch surface) and otherwise hit
the missing-AOT-instantiation boundary; multicast (`Delegate.Combine`/`Remove`,
i.e. `+=`/`-=`) is a conversion-time rejection in a file patch.

## Load & bind (runtime)

`dn2cpp_patch_load(const void* blob, size_t len) -> Dn2CppInterpImage*`:

1. Validate `magic`, `formatVersion`, supported `flags` and `baseImageAbiHash`.
2. Pin-allocate a `Dn2CppInterpImage` holding `blob` as-is (**code, strings,
   and metadata are referenced in place — no copies**). Verify EH ranges,
   the filters flag, filter boundaries and the terminating `endfilter`
   before binding imports.
3. **Bind pass** (the only proportional allocation): pin-allocate
   `ImportBinding[importCount]` and resolve each `ImportRecord`:
   - Type → the type-name registry (may stay null for a pure intrinsic anchor
     like `System.Console`; a member bind against a null type throws). An
     SZArray or by-ref record over a patch class defers to step 5b; any other
     binds here.
   - Method → first the runtime's **intrinsic import table** (exact declaring
     type + name + staticness + `sigShape`): the hand-curated surface for
     intrinsic types with no emitted bodies — the `Console.WriteLine`
     overloads (which the base image defines, so that they go through the
     current writer when its compiled calls do), the `Object`/`Type`/`Exception`
     reflection-lite accessors, and
     the string-only `String.Concat` overloads Roslyn emits for `+` chains and
     string-holed interpolation (2/3/4 operands plus the params `string[]`
     fallback; `Concat(object, …)` shapes stay outside, and value-typed
     interpolation holes are a bake-time converter rejection).
     Otherwise `{ fnPtr, invoker, vtableSlot, returnType }` from the declaring
     type's reflection metadata — `.ctor` against the type's own `ctors` table,
     everything else against the `methods` tables up the base chain — matched
     by name + parameter count + staticness, then disambiguated by full
     `sigShape` (§Generic methods). A same-`(name, arity, staticness)` set with
     no `sigShape` match is unresolved, never a silent bind onto a sibling;
     two rows carrying the import's `sigShape` are ambiguous. A row with no
     shape does not participate. The `aux1`
     signature run is decoded into per-value marshal descriptors (scalars
     box/unbox across the invoker-thunk boundary; references and by-refs pass
     through). A call by address (§ImportTable) searches the value type's own
     rows, and its invoker takes the pointer as the receiver.

     **Receiver and argument typing.** Every bind above matches by NAME, so a
     re-labelled import would otherwise answer a call site with a different
     base-image method; the call arms therefore type-test before dispatching,
     and a failure is `NotSupportedException`. An intrinsic row on the instance
     reference-return shape carries the **receiver type** its declaring type
     demands; a row on one of the three **reference-argument** shapes carries
     the same statement **per parameter position** (the shapes are not
     homogeneous — the single-string shape covers both `Type.GetType(string)`
     and `String.Concat(string[])`, and the second casts that parameter
     straight to an array header). The scalar shapes carry nothing. A `null`
     argument satisfies every kind, matching the helpers. A metadata bind needs
     no receiver *kind* — it holds the declaring type-info, and the call arms
     test the receiver against it with the rule `isinst` runs. **None of this
     is part of the format**: it is a property of the interpreter's own row
     table, so it moves no version and every existing `.bpi` binds unchanged.
   - Field → the declaring type's `Dn2CppFieldInfo` entry matched by name up
     the base chain; its accessor thunks carry the instance offset / static
     address / lazy-cctor guard, so the binding stores no separate location.
4. **Static storage** (one-shot, proportional to the patch's static-field and
   type counts): one zeroed, **GC-scanned** 8-byte slot per FieldTable
   `staticSlot` (reference slots must stay collector-visible; the array hangs
   off the image, which the append-only image chain roots), plus one lazy-cctor
   started flag per patch type. A `DN2CPP_BPI_TF_HAS_CCTOR` type whose
   `MethodTable[methodStart]` is not its own parameterless method is rejected.
5. **Patch-type construction** (one-shot, proportional to type + field count):
   pin-construct a real `Dn2CppTypeInfo` from each `TypeRecord` — as the
   extended interpreter record (§N2M trampolines), so a trampoline can route
   the receiver back to its image. The base is the resolved `baseRef` type: an
   Import ref binds an AOT base-image class (value types, interfaces,
   and sealed/array/delegate bases are rejected), a
   PatchEntity ref an already-constructed patch type of the same image (the
   TypeTable's base-before-derived order guarantees it — a forward patch base
   fails the load), `0xFFFFFFFF` is `System.Object`. **The instance layout is
   computed here, never by the converter**: each instance field of the type's
   FieldTable run is appended after the live base type-info's `instanceSize` —
   for a patch base, the size just computed for it, floored at the runtime
   exception or aggregate prefix when applicable — in declaration order with
   natural alignment (its storage kind's width), the final size rounds up to 8,
   and the per-field byte offsets + storage kinds live on the image. A type
   with a `VtableDesc` gets a **copy** of the base vtable (`vtableLen` entries;
   for a patch base that copy starts from the base's own patched copy) with
   each overridden slot rewritten to its N2M trampoline; a type without
   overrides shares the base vtable as-is. A type with an ItfDesc run
   (§ItfDescTable) gets an **extended interface map**; a type without one
   shares the base's interface map. The tostring/gethashcode/equals/finalize
   entries are always shared from the base (overriding those is fenced at
   conversion).

   **5b. Array-type binding**: each still-unbound SZArray type record
   (§ImportTable) resolves its element EntityRef — a Primitive code to the
   built-in primitive/String type-info, an Import to its bound base type, a
   PatchEntity to the type-info step 5 just constructed — and takes the
   runtime's array type-info over it (`dn2cpp_array_ti`): the base image's own,
   or else one fabricated per element type for the life of the process, which
   the shared type tests and array allocators treat exactly like an emitted
   handle. Fabricated array type-infos are **not** registered (name
   lookups resolve only base-emitted array types) and carry no SZArray
   interface-dispatch map (see the carve-outs). A by-ref record resolves its
   referent the same way.
6. **Registry registration**: after the whole construction loop (a load that
   fails partway publishes nothing), every patch type-info is added to the
   type-name registry's **dynamic side-chain** (`dn2cpp_type_registry_add`),
   keyed by CLR FullName. Lookups (`Type.GetType(string)` from AOT and
   interpreted code, later loads' bind passes) scan the static registry first —
   a built-in type can never be shadowed — then the chain newest-first:
   **re-loading a same-named patch type makes the newest registration the
   visible one**, while instances of older loads keep their original type-info
   (append-only, no unloading). `GetType()`/`isinst`/`castclass`/catch matching
   need no registration — they read object headers and walk base chains.
   Enumerating surfaces (`Assembly.GetTypes`, the `MakeGenericType` scan) stay
   static-table-only — the runtime-instantiation-template fallback behind that
   scan interns on its own chain and never reads a patch table.
7. Return the `Dn2CppInterpImage*`. **Execution proceeds directly from the
   blob** — instructions from `CodeSection`, strings from `UserStringPool`,
   type/method references via `EntityRef` → (PatchEntity = patch tables /
   Import = `ImportBinding`).

## Deployment (discovery & versioning)

The managed surface is `Dn2Cpp.Runtime.HotUpdate`, three intrinsic drivers
over the same load pipeline (`runtime/core/dn2cpp_interp.cpp`):

| C# | runtime | contract |
|----|---------|----------|
| `Run(string bpiPath)` | `dn2cpp_hotupdate_run` | load one BPI and run its entry method; **entry required** (`entryMethodIdx == 0xFFFFFFFF` throws) |
| `Load(string bpiPath)` | `dn2cpp_hotupdate_load` | load one BPI; **entry optional** — run only if present (a registration-only image is a valid deployment unit) |
| `LoadDirectory(string dirPath)` | `dn2cpp_hotupdate_load_dir` | apply a deployment directory; returns the number of BPIs loaded |

`LoadDirectory` is the deployment flow:

- **Discovery**: enumerate the directory's regular files named `*.bpi`
  (byte-wise, lowercase); everything else is ignored. A missing or unopenable
  directory is the normal fresh-install state and loads nothing (returns 0).
- **Header pre-validation, skip on staleness**: each candidate is whole-read
  once and its 48-byte header checked — length, `magic`, `formatVersion`,
  supported `flags` and `baseImageAbiHash`. A failure skips the file with a
  one-line stderr diagnostic and the load continues. Patches baked against a previous base
  build are the routine post-base-update deployment state and must never block
  startup (stdout is untouched — it belongs to the program).
- **Ordering**: survivors are applied in ascending (`patchVersion`, byte-wise
  filename) order — never directory enumeration order. The highest version
  therefore registers last, and with the registry's append-only
  newest-registration-wins chain (§Load step 6), its same-name types are the
  ones name lookups resolve to.
- **Per-BPI atomicity**: past the header pre-validation, a failure is
  corruption or a converter bug — not staleness — and throws exactly like a
  single-file load. A mid-directory throw leaves the earlier BPIs published
  (each `dn2cpp_patch_load` registers nothing until its image fully
  constructs, and loading is append-only).
- Each loaded BPI's entry method runs if present (entry-optional, as with
  `Load`).

### Godot (GDExtension)

A GDExtension game deploys through the same three drivers, with one build
requirement: the shared library must be transpiled with `--gdextension` **and**
`--hotupdate-base` together — the interpreter TU resolves
`dn2cpp_base_image_abi_hash` / `dn2cpp_n2m_trampolines` from the generated
code, so a loader call in a non-`--hotupdate-base` image fails to link.
Calling the drivers from `_Ready` onward is safe: the GDExtension init has
already run the runtime init + module initializers on the main thread. Paths
are **OS filesystem paths** — `res://` / `user://` virtual paths are never
resolved inside `System.IO`, here or anywhere else in the Godot lane (a
permanent non-goal; see the `System.IO` rule in `AGENTS.md`). Convert first
with `ProjectSettings.GlobalizePath(...)`, or take the writable root from
`OS.GetUserDataDir()`.

Engine-virtual dispatch reaches patch overrides: in a `--hotupdate-base`
GDExtension image the per-class virtual trampolines (`_ready`/`_process`/…)
make their inner call through the receiver's vtable slot — the same frozen slots
the patch loader rewrites with N2M trampolines. Node-derived patch classes are
instantiable from patch code: the interpreter's `newobj` consults an allocation
hook the Godot layer registers at extension init
(`dn2cpp_interp_set_alloc_hook`; the hook variable lives in the core runtime TU,
so registering it never links the interpreter into non-hotupdate programs),
which backs the instance with an engine object constructed under the nearest
ClassDB-registered AOT ancestor's class name (`object_set_instance` binds it
there; `init_ref` for the RefCounted family) — the engine sees the instance as
that ancestor class, the dn2cpp side sees the patch type-info, whose vtable copy
carries the interpreted overrides.

Interpreted patch code can call the engine-shim surface: a hot-update base
synthesizes a real, invoker-compatible body for every **reachable** skipped
engine-shim method (through the same call lowering an AOT call site gets —
identical ptrcall / marshalling / RefCounted-ownership semantics) and wires it
into the method's reflection fnPtr/invoker rows, so a patch method import
against `Godot.GD` or a `Godot.Object`-derived shim class binds through the
ordinary §Load step-3 path. Fences on that surface:

- only marshalling shapes the Godot call lowering models get a wrapper (an
  unlowerable shape stays bodyless — an unresolved import at load, the same
  missing-AOT boundary as elsewhere);
- only methods the base image **reaches** are wrapped — an engine method only
  patch code calls must be rooted in `hotupdate-refs.txt` (the plain
  `DeclType::Method` root form);
- builtin value-type instance methods (Vector3, Color, …) and the `GD` utility
  class beyond `Print` are outside it (and `GD.Print`'s `params Variant[]`
  signature needs value-type arrays, which the converter fences anyway);
- the container wrappers (`Godot.Collections`) and `Mathf` are not
  skipped-body shims — their `return default` placeholder bodies are emitted
  (dead code: every call site is lowered inline) but a hot-update base excludes
  them from the reflection fnPtr/invoker wiring
  (`IEmitBackend.HasPlaceholderBody`), so a patch import against them is the
  standard unresolved-import load failure rather than a silent bind onto a body
  that computes nothing;
- patch types are not ClassDB-visible (registration happens once at extension
  init and unload/re-registration semantics are unresolved — GDScript `.new()`
  / `.tscn` cannot name a patch class; a patch instance lives under its base's
  registered class).

`gates/build-and-run-hotupdate-godot.sh` exercises the whole flow.

## Format and base validation

- `formatVersion`: a single wire revision. Increment it when changing record
  layouts or import identities. Old files and unknown sections are rejected;
  no format migration is performed. The converter also requires a current
  base manifest. Rebuild the base to produce a new sidecar and bake its patches
  again when the format changes.
- `flags`: loaders enforce a supported-flags mask and reject an unknown bit.
- `baseImageAbiHash`: independently of format compatibility, guarantees
  **base-binary compatibility** — a base rebuild that changes layouts/slots
  automatically rejects stale BPIs.
- `patchVersion` (`--patch-version <n>`, default 0 = unversioned): the
  **deployment ordering key** within one compatible base — it decides the apply
  order of a directory load (ascending; filename breaks ties), so the newest
  patch's registrations win. It is deliberately not a compatibility gate:
  staleness is `baseImageAbiHash`'s job.

## Conversion surface (the patch fence)

What the converter (`src/Dn2Cpp.Transpiler/HotUpdate/PatchConverter.cs`, the
`--emit-patch` driver) accepts; everything outside this fence throws
`NotSupportedException` at conversion.

**Types.** Patch types are plain classes deriving from `System.Object`, from an
AOT base-image class, or from another patch class of the same image (the
TypeTable bakes base-before-derived so the loader constructs in one pass),
carrying static and instance fields of scalar, String, AOT-reference,
patch-class, or SZArray-over-those type. Scalars are all primitive types;
in-memory conversion adds base-image enums. Parameters, locals and returns can
also be by-refs, to those types or to any non-generic base-image type. The stack
encoding is limited to Int32, Int64, Single, Double, Boolean and Char, without
jagged arrays and by-refs.

**Methods.** Static methods, instance constructors, plain instance methods, or
overrides of base-image virtual methods (including a patch-derived re-override
of a patch base's override — the same frozen slot), all over the same type
fence for parameters, locals, and returns (void included). An override resolves
to its frozen base vtable slot through the `base-abi.json` manifest (keyed by
the nearest AOT ancestor) and bakes into the type's VtableDesc run. New virtual
slot declarations (newslot) and the object overrides
(ToString/GetHashCode/Equals/Finalize — dedicated type-info entries, not vtable
slots) are rejected. So is a baked `[InlineCpp]` method: the interpreter would
run the IL its C++ body replaces. A patch calls a base-image `[InlineCpp]`
method through an import like any AOT method.

**Fields and initializers.** Static fields bake into the FieldTable with
image-consecutive staticSlot indices; instance fields bake with their per-type
declaration ordinal only — byte offsets and instance sizes are assigned by the
runtime loader against the live base layout (§Load & bind). A `.cctor` bakes as
the type's first MethodTable entry (the has-cctor type flag), run lazily by the
interpreter; a `.ctor` bakes as a normal instance method whose body chains into
the AOT base constructor through an instance-call import (a chain to
`System.Object::.ctor()` folds to dropping the receiver).

**Bodies.** Constants, argument/local access, branches, `switch`,
arithmetic/comparison/conversion including the checked forms, `box` and
`unbox.any` over the fenced types, `typeof` and `ldtoken` of a method (each
with the `GetTypeFromHandle`/`GetMethodFromHandle` call that consumes the
handle), addresses of arguments, locals, patch fields and array elements, `unbox`,
loads and stores of the fenced types through a pointer, `sizeof`, `constrained.`
calls, intra-patch calls (static and instance,
`newobj` on patch types), patch field access, AOT-type access through import
bindings — external static and instance calls (scalar/string/AOT-reference/by-ref
arguments and returns, and value-type receivers by address), `newobj` on AOT
reference types, and
`ldfld`/`stfld`/`ldsfld`/`stsfld` via field imports — and exception handling:
try/catch/filter/finally/fault regions baked into EHTable records with
`throw`/`rethrow`/`leave`/`endfilter`/`endfinally` (a `newobj` on an exception
type binds to the runtime's `dn2cpp_exception_new` interception — the uniform
message/inner allocation; a patched body constructing a BCL exception that
declares fields of its own reads them back null, the AOT path having since
grown a real ctor call the interpreter does not make). Plus reference-type
`isinst`/`castclass` over patch, AOT class, and SZArray targets, and
single-dimension zero-based arrays of the fenced element kinds:
`newarr`/`ldlen`/`ldelem*`/`stelem*` (typed and short forms normalized to the
canonical `ldelem`/`stelem` with a baked element storage kind), with an array
type encoded as a synthetic SZArray type import carrying the element's
EntityRef.

**Outside the fence** (conversion-time `NotSupportedException`): value types
other than the fenced scalars, also when a pointer reaches them (`ldobj`,
`stobj`, `initobj` and field access on a struct), the address of a base-image
field, unmanaged pointers and arithmetic on managed ones, runtime handles kept as
values, multi-dimensional
arrays and generic members beyond the closed base-image
instantiations of §Generics on the patch surface — see also the carve-out
list below.

## Carve-outs (known boundaries)

- **No unloading** (append-only loading; avoids stale patch-type instances).
  Same-name re-loads follow §Load step 6: the newest registration wins in name
  lookups, old instances keep their old type-info.
- **Missing generic instantiations.** File patches require pre-emission
  (`hotupdate-refs.txt`). The [in-memory path](#in-memory-conversion)
  can use an eligible template or explicitly retained definition.
- **Inter-patch dependencies**: references are limited to the base image + the
  same BPI (a multi-BPI dependency graph is future work). Patch bases in
  particular must live in the same BPI.
- **Type-system boundaries** (each a conversion-time rejection with a clear
  message unless noted): structs by value, base-image enums and unboxing to or
  a `constrained.` call on a base-image type in a file patch (its converter has
  no live type to ask for their kind), patch-declared enums, new virtual slots
  (newslot) and
  ToString/GetHashCode/Equals/Finalize overrides (dedicated type-info entries,
  not vtable slots), patch-declared generic virtual methods (a generic method definition has
  no patch body, so its receivers would run the base image's),
  and patch types as the `catchTypeRef` of a typed catch. Closed
  generic base-image **types** on the patch surface are supported (§Generics
  on the patch surface); generic **methods** on generic types, generic patch
  types, and nested/value-type generic arguments are not.
  Patch types are also not enumerated by `Assembly.GetTypes` (registration is
  name-lookup-only). A patch type carries no enumerable member rows of its own, so member
  reflection answers as if it declared no members: `GetMethods`, `GetFields`,
  `GetProperties` and the by-name lookups see only what its AOT ancestors
  declare (nothing under `DeclaredOnly`), `GetMethod` of a method the patch
  overrides returns the AOT row, and a method group over a patch receiver of
  a plain virtual method, an Object virtual included, reports as
  `Delegate.Method` the nearest AOT ancestor's override, never the patch
  override. Interface method groups instead retain their selected interpreted
  implementation's private MethodMetadata row. A reflection-bound delegate
  reports the row it was given, as on an AOT receiver.
- **Bad-IL timing**: .NET raises `BadImageFormatException` for a `call` of an
  abstract method when the JIT compiles the calling method, before that method
  runs. The interpreter raises it when the call executes, so the calling
  method's effects before the call happen, and a call on a path not taken
  raises nothing.
- **Calls on a box of a value type** (§ImportTable, bit 18): a struct's method
  that has no bindable row runs on a box. What it changed is copied back when it
  returns or throws, so only code that reads the original during the call can
  tell.
- **SZArray carve-outs**: multi-dimensional (`T[,]`) arrays, which only an
  emitted image can hold and pass on, and in a file patch value-type elements
  other than the fenced scalars are conversion-time rejections. A reference-element
  `stelem` performs **no covariance check** — storing a mismatched element into
  a covariantly-viewed array silently succeeds instead of raising
  `ArrayTypeMismatchException`, matching the AOT lane's stelem helpers (one
  behavior across both lanes; `isinst`/`castclass` on array types do check
  element assignability). An array type the base image never emitted
  (patch-class elements always) gets a fabricated type-info:
  functionally identical for allocation/access/casts/GetType, but not
  resolvable via `Type.GetType(string)`, and without an SZArray
  interface-dispatch map (it cannot be viewed as `IEnumerable<T>`/`IList<T>`
  from AOT code — the missing-AOT-instantiation boundary, surfaced as the
  runtime's interface-dispatch failure rather than a load error).
- **Interface carve-outs**: a patch type may implement a **non-generic
  base-image interface** (present in the manifest) with implicit or explicit
  (`.override`) methods; a patch instance dispatches to the interpreted
  implementation from AOT and interpreted interface-typed callers alike, and
  `isinst`/`as` answer the interface. Conversion-time rejections: declaring an
  interface inside the patch, implementing a generic (or patch-declared)
  interface, and an implementation method whose signature falls outside the
  bridged marshalling shapes (no interface trampoline). A patch type that
  *re-implements* an interface its AOT base already implements is supported
  when it declares the interface itself (a fresh interface entry). A call
  through a non-generic interface of the AOT base also reaches a class method
  the patch type merely overrides. A generic interface keeps the inherited AOT
  slot, except in an image that uses Reflection.Emit: only such an image
  registers the slots of generic interfaces.
- **Delegate carve-outs**: a patch may bind a method — a patch static method, a
  patch instance method (its receiver captured as the closure's bound `this`),
  or a base-image **instance** method — into a base-image delegate type, invoke
  it from patch code, and hand it across the AOT boundary; delegates flow
  through array/field/arg/return slots as ordinary references. A **generic**
  delegate is supported when the base image carries the instantiation
  (`Func<int,int>`, a user `Mapper<int>` — resolved to its mangled name against
  the manifest); one the base never emitted hits the missing-AOT-instantiation
  boundary unless pre-referenced in `hotupdate-refs.txt`. Conversion-time
  rejections of a file patch: a **multicast** delegate (`Delegate.Combine`/`Remove`, i.e.
  `+=`/`-=` — only single-target delegates are baked), `ldvirtftn` (a delegate
  over a virtual method), and binding a base-image **static** method (it needs
  the shuffle adapter the interpreter has no symbol for — use an instance
  method). A delegate whose `Invoke` signature falls outside the bridged
  marshalling surface has no thunk/bridge and fails loudly at load, like an
  out-of-surface interface method.
