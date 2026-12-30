// dn2cpp_interp.cpp — hot update: the Baked Patch Image loader/binder and the
// minimal IL interpreter. The spec lives in docs/BPI-FORMAT.md — the format,
// the interpreter/converter surface (§"Conversion surface", the patch fence),
// §"Load & bind" (imports, static storage, patch-type construction and
// layout), §"N2M trampolines", §"Delegate thunks", the EH model, and the
// carve-outs. This file implements that spec; only implementation-local
// invariants are stated here, at their sites.
//
// Execution is zero-copy: instructions, names, and ldstr characters are read
// from the blob in place. The blob must therefore be GC-visible memory
// (dn2cpp_alloc), and every loaded image is kept on an append-only static
// list — a data-segment GC root — so blobs live for the process lifetime
// (no unloading; see §"Carve-outs").
//
// Operand kinds are converter-decided hints baked into each instruction, so
// execution never infers types.

#include "dn2cpp_interp.h"
#include "dn2cpp_runtime_il.h"
#include <mutex>

#include "dn2cpp_interp_regops.h"

#include "dn2cpp_core.h"

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <new>
#include <string>
#include <unordered_set>
#include <vector>

// POSIX directory enumeration for the deployment driver
// (dn2cpp_hotupdate_load_dir). Deliberately not std::filesystem: the runtime
// uses it nowhere else, it drags -lstdc++fs on older libstdc++, and <dirent.h>
// also works under Emscripten.
#if defined(_WIN32)
// Win32 has no <dirent.h>. Reproduce just the slice of the POSIX surface
// dn2cpp_hotupdate_load_dir calls (DIR/dirent/opendir/readdir/closedir) over
// FindFirstFileA/FindNextFileA, so that loop stays platform-independent. The
// CRT's <sys/stat.h> already declares a POSIX-shaped `struct stat` + `stat()`;
// only the S_ISREG macro is missing.
#include <windows.h>
#include <sys/stat.h>
#define S_ISREG(m) (((m) & S_IFMT) == S_IFREG)

struct dirent { char d_name[MAX_PATH]; };
struct DIR { HANDLE h; WIN32_FIND_DATAA data; bool first; struct dirent ent; };

static DIR* opendir(const char* path)
{
    char pattern[MAX_PATH];
    std::snprintf(pattern, sizeof(pattern), "%s\\*", path);
    DIR* dp = new DIR();
    dp->h = FindFirstFileA(pattern, &dp->data);
    if (dp->h == INVALID_HANDLE_VALUE)
    {
        delete dp;
        return nullptr;
    }
    dp->first = true;
    return dp;
}

static struct dirent* readdir(DIR* dp)
{
    if (!dp->first && !FindNextFileA(dp->h, &dp->data))
        return nullptr;
    dp->first = false;
    std::snprintf(dp->ent.d_name, sizeof(dp->ent.d_name), "%s", dp->data.cFileName);
    return &dp->ent;
}

static void closedir(DIR* dp)
{
    FindClose(dp->h);
    delete dp;
}
#else
#include <dirent.h>
#include <sys/stat.h>
#endif

namespace
{

// How a bound method import is invoked by the `call` arm.
enum : uint32_t
{
    kShapeVoidStr = 1,   // void (*)(Dn2CppString*) — the intrinsic import table
    kShapeInvoker = 2,   // through a Dn2CppMethodInfo invoker thunk
    kShapeVoidEmpty = 3, // void (*)()
    kShapeVoidI4 = 4,    // void (*)(int32_t)
    kShapeVoidI8 = 5,    // void (*)(int64_t)
    kShapeVoidR8 = 6,    // void (*)(double)
    kShapeVoidBool = 7,  // void (*)(int32_t), printed as True/False
    kShapeRefRetObj = 8, // Dn2CppObject* (*)(Dn2CppObject*) — instance intrinsic, no
                         // args, reference (string/Type/...) return
    kShapeExceptionNew = 9, // newobj on an exception type -> dn2cpp_exception_new
    kShapeRefRetStr = 10, // Dn2CppObject* (*)(Dn2CppString*) — static intrinsic, one
                          // string arg, reference return
    kShapeDelegateInvoke = 11, // callvirt <delegate>::Invoke -> the pre-emitted M2N
                               // invoke bridge (fnPtr), which unpacks the argument
                               // slots and dispatches through the delegate's invoker
    kShapeRefRetRefN = 12, // Dn2CppObject* (*)(Dn2CppObject* const*) — static
                           // intrinsic, argCount reference args handed over as a
                           // dense array (arg 0 first), reference return
    kShapeDelegateTarget = 13, // an instance method of a value type, whose receiver is
                           // an address: only ldftn takes it, over a boxed one
    kShapeI4RetRefN = 14,  // int32_t (*)(Dn2CppObject* const*, bool callvirt) — as
                           // kShapeRefRetRefN, with an int32 or bool return
    kShapeEmitted = 15, // a method of another emitted image, entered with the argument
                        // slots as they are
    kShapeNullable = 16, // a member of Nullable<T>, answered on the value
};

enum : uint8_t
{
    kNullableCtor,
    kNullableHasValue,
    kNullableValue,
    kNullableValueOrDefault,
    kNullableToString,
    kNullableHashCode,
    kNullableEquals,
};

// What a kShapeRefRetObj row's DECLARED receiver type must be. A method import
// binds by name alone and nothing signs a `.bpi`, so a malformed image can label
// any call site with any intrinsic row — and the helpers behind this shape
// reinterpret_cast the receiver with no header test of their own. The row states
// what it needs and both dispatch loops test it before the call.
// kRecvUnspecified is the zero value on purpose: a row minted without a kind is
// refused at the call arm rather than aliasing kRecvAny.
enum : uint32_t
{
    kRecvUnspecified = 0,
    kRecvAny = 1,        // System.Object — every non-null reference is one
    kRecvException = 2,  // System.Exception, by base chain
    kRecvType = 3,       // System.Type — a Dn2CppType, exactly
    kRecvMemberInfo = 4, // System.Reflection.MemberInfo — the handle headers
                         // dn2cpp_memberinfo_name dispatches on
    kRecvAggregate = 5, // AggregateException, including subclasses with its prefix
    kRecvDelegate = 6,  // System.Delegate — the Dn2CppDelegate layout
};

// The same axis one position over: what a row's REFERENCE PARAMETERS must be.
// The kind is per ROW and per POSITION, not per shape — the reference-argument
// shapes are not homogeneous: kShapeRefRetStr's two rows share one C++ signature
// (`Dn2CppObject* (*)(Dn2CppString*)`) yet one of them casts its operand
// straight to a Dn2CppArrayRef, so reading either under the other's layout
// follows a wrong pointer. Scalar shapes dereference nothing and need no kind.
// kArgUnspecified is the zero value on kRecvUnspecified's terms: the predicate
// defaults to false, so a row that forgets its kinds fails at its first call.
enum : uint32_t
{
    kArgUnspecified = 0,
    kArgString = 1,   // System.String — a Dn2CppString, exactly
    kArgRefArray = 2, // a reference-element SZArray (the Dn2CppArrayRef layout)
    kArgDelegate = 3, // System.Delegate — the Dn2CppDelegate layout
    kArgAny = 4,      // System.Object — a parameter the helper reads only the header of
    kArgAddress = 5,  // a managed pointer to a reference, never null
};

// Operand-kind hints stamped by the converter (docs/BPI-FORMAT.md
// "Operand-kind hints"). Signedness is not part of the hint — the opcode
// itself (.un forms, conv.u*) carries it.
enum : uint32_t
{
    kKindI32 = 0,
    kKindI64 = 1,
    kKindF32 = 2,
    kKindF64 = 3,
    kKindRef = 4,
    kKindI = 5, // native int: a sign-extended pointer-width integer
};

// ECMA-335 primitive codes as baked into Primitive-tagged EntityRefs by the
// converter (System.Reflection.Metadata.PrimitiveTypeCode values).
enum : uint32_t
{
    kPrimVoid = 0x01,
    kPrimBoolean = 0x02,
    kPrimChar = 0x03,
    kPrimSByte = 0x04,
    kPrimByte = 0x05,
    kPrimInt16 = 0x06,
    kPrimUInt16 = 0x07,
    kPrimInt32 = 0x08,
    kPrimUInt32 = 0x09,
    kPrimInt64 = 0x0A,
    kPrimUInt64 = 0x0B,
    kPrimSingle = 0x0C,
    kPrimDouble = 0x0D,
    kPrimString = 0x0E,
    kPrimIntPtr = 0x18,
    kPrimUIntPtr = 0x19,
};

// The interpreter's per-call boxed-argument buffer (the converter rejects
// wider external calls at bake time), and the arity a binding or an intrinsic
// row holds in place.
enum : uint32_t
{
    kMaxImportArgs = 32,
    kShortImportArgs = 8,
};

// Storage kinds of fields, statics, array elements and boundary values; the
// converter bakes the element kind into newarr/ldelem/stelem
// (docs/BPI-FORMAT.md "element storage kinds"): the width, the signedness of
// sub-int32 loads, and the array representation (i4 = the int32 array layout,
// ref = the reference array layout, everything else the packed element-sized
// layout — the same representations the AOT lane uses).
enum : uint32_t
{
    kElemI1 = 0,
    kElemU1 = 1,
    kElemI2 = 2,
    kElemU2 = 3,
    kElemI4 = 4,
    kElemI8 = 5,
    kElemR4 = 6,
    kElemR8 = 7,
    kElemRef = 8,
    kElemI = 9,
    kElemPtr = 10,    // a managed pointer, which only a signature position holds
    kElemStruct = 11, // a value type, held in a private box
    kElemVoid = 0xFF, // no value (returns only)

    // R_LDIND/R_STIND: the address operand register is itself the storage.
    kIndirectRegister = 0x100,
};

// How one value crosses the invoker-thunk/accessor-thunk boundary: scalars and
// enums box into `boxType` on the way in and unbox by payload width on the way
// out (the emitted C++ widens every sub-int32 scalar to an int32_t payload);
// references and managed pointers pass through as the pointer itself.
struct MarshalDesc
{
    uint8_t kind;                  // kElem*
    const Dn2CppTypeInfo* boxType; // the scalar or enum type-info (unused for pointers)
};

// A frame slot / eval-stack slot. Which member is live is decided by the
// converter's operand-kind hints (i32 values are kept sign-extended in `i`;
// f32 values are kept widened in `f` — exact, since every float32 is
// representable as a double and narrowing back is lossless). The public mirror type
// (dn2cpp.h) is the same union, so N2M trampoline argument arrays cross
// dn2cpp_interp_vcall without conversion.
using Slot = Dn2CppInterpSlot;

struct ImportBinding
{
    uint32_t kind;      // DN2CPP_BPI_IMPORT_* (0 = unbound)
    uint32_t callShape; // kShape* for methods
    uint32_t argCount;  // parameter count, excluding this
    uint32_t recvKind;  // kRecv* — the declared receiver type the call arm tests
                        // before a kShapeRefRetObj call; carried from the
                        // intrinsic table row, the only source of that shape
    uint32_t argKinds[kShortImportArgs]; // kArg* per reference parameter, tested by the
                        // three reference-argument shapes' call arms; carried
                        // from the same row, and unspecified (hence refused) elsewhere
    bool isInstance;    // a this slot precedes the args
    bool isCtor;        // a newobj target (bound from the type's ctors table)
    bool allocationUnsupported; // a ctor whose type refuses allocation when newobj runs
    bool isInterface;   // an interface-typed callvirt: dispatch resolves the fn
                        // from the receiver's interface map (type = the interface,
                        // vtableSlot = the interface method slot)
    bool byAddress;     // the receiver is a managed pointer to `type`, a value type
    const Dn2CppTypeInfo* boxReceiver; // the receiver is a managed pointer to this value
                        // type, and the call runs on a box of the value
    bool boxCopy;       // the box is a copy whose changes the value does not see
    Dn2CppObject* context; // what the invoker of a static method of a shared instantiation
                        // takes for its receiver
    int32_t vtableSlot; // >= 0: virtual — callvirt dispatches the receiver's vtable
    const Dn2CppInterpDelegateEntry* intrinsicDelegate; // optional entry for delegate capture, never an ordinary call
    void* virtualEntry; // what ldvirtftn captures of an intrinsic row, null for none
    void* gvmDispatcher; // a generic virtual row, which has no slot: the dispatcher a
                        // callvirt enters to select the receiver's override
    void* fnPtr;
    void* invoker;
    void (*initializer)(); // the bound row's initializer guard, run before each call
    const Dn2CppTypeInfo* type; // Type import: the resolved base type-info (may
                                // be null — a declaring-type anchor an intrinsic
                                // import binds by name needs no type-info).
                                // Method import: the declaring type-info (the
                                // allocation source for a ctor).
    const Dn2CppTypeInfo* retType;      // the invoker thunk's retType argument; also
                                        // the declared RETURN type the delegate-capture
                                        // signature test reads — set by both bind
                                        // routes, from the resolved method row or from
                                        // the intrinsic row's own retTi
    Dn2CppMetadataHandle<Dn2CppMethodInfo> method;     // the base-image method row a METADATA bind
                                        // resolved (null for an intrinsic-table bind,
                                        // which resolves no row). Carries the parameter
                                        // types the delegate-capture signature test
                                        // compares position by position; the MarshalDesc
                                        // args below cannot serve, a reference parameter
                                        // marshalling as a bare kElemRef with no
                                        // type-info of its own.
    MarshalDesc ret;                    // result marshalling (kElemVoid = void)
    MarshalDesc shortArgs[kShortImportArgs]; // per-parameter marshalling
    MarshalDesc* longArgs;              // every parameter, once shortArgs cannot hold them
    const MarshalDesc& arg(uint32_t j) const { return longArgs != nullptr ? longArgs[j] : shortArgs[j]; }
    uint8_t nullableMember;             // kShapeNullable: which member of Nullable<T>
    Dn2CppMetadataHandle<Dn2CppFieldInfo> field;       // Field import: the bound accessor entry
    MarshalDesc fieldVal;               // Field import: value marshalling
    int8_t excMsgArg;   // exception-ctor intercept: the Message ctor-arg index or -1
    int8_t excInnerArg; // exception-ctor intercept: the innerException arg index or -1
    int8_t excArrayArg; // exact AggregateException ctor: the Exception[] arg index or -1
    bool aggregateCtor; // initialize the runtime-owned aggregate prefix
};

} // namespace

struct Dn2CppInterpImage
{
    const uint8_t* blob;
    size_t len;
    const uint8_t* strings;
    uint32_t stringsLen;
    const Dn2CppBpiImport* imports;
    uint32_t importCount;
    const Dn2CppBpiType* types;
    uint32_t typeCount;
    const Dn2CppBpiField* fields;
    uint32_t fieldCount;
    const Dn2CppBpiMethod* methods;
    uint32_t methodCount;
    const Dn2CppBpiMethodMetadata* methodMetadata;
    uint32_t methodMetadataCount;
    const Dn2CppBpiParameterMetadata* parameterMetadata;
    uint32_t parameterMetadataCount;
    Dn2CppMethodInfo* patchMethods;
    const Dn2CppBpiInsn* code;
    uint32_t insnCount;
    const Dn2CppBpiEH* eh;
    uint32_t ehCount;
    const uint32_t* localSigs;
    uint32_t localSigCount;
    const uint8_t* userStrings;
    uint32_t userStringsLen;
    const uint8_t* vtdesc; // VtableDescTable byte arena (vtable-slot overrides)
    uint32_t vtdescLen;
    const uint8_t* itfdesc; // ItfDescTable byte arena (interface-slot implementations)
    uint32_t itfdescLen;
    ImportBinding* bindings;
    Slot* statics;         // patch static-field storage (GC-scanned; one cell per staticSlot,
                           // holding the value at its storage width)
    uint32_t staticCount;
    std::atomic<int8_t>* initialized; // per patch type: the run-once flag of its .cctor
    // Load-time patch-type construction: one real Dn2CppTypeInfo per TypeTable
    // record, plus the loader-computed layout — per FieldTable index, the
    // field's storage kind (kElem*) and byte offset from the object start (0
    // for statics). Numeric layout lives only here, derived
    // fresh per load from the live base type-infos.
    const Dn2CppTypeInfo** patchTypes;
    uint32_t* instFieldOffsets;
    uint8_t* fieldKinds;
    const Dn2CppTypeInfo** fieldStructs; // per FieldTable index: the type of a struct field
    const char* const* frameNames; // per-MethodTable-index materialized "DeclType.Method()"
                                   // shadow-stack frame name; null unless the base image was
                                   // built with --shadow-stack (the image is dn2cpp_alloc'd —
                                   // zero-initialized — so flag-off loads read null for free)
    uint32_t entryMethodIdx;
    bool regCode; // Header.flags bit0: CodeSection records carry the register
                  // encoding (dn2cpp_interp_regops.h) — dispatched by
                  // interp_run_reg, verified up front by verify_reg_code
    bool liveTypes; // converted in memory, where the converter asked the live types
                    // which imports are enums; a file patch bakes them as references
    void (*ensureRetained)();
    // Only an image built in this process has these: the reflection object behind each
    // import, the call that turns one still being built into its live member, the field
    // rows of its types, and what Delegate.Method names instead of its method.
    Dn2CppArrayRef* operands;
    Dn2CppObject* (*resolve)(Dn2CppObject*);
    Dn2CppFieldInfo* fieldRows;
    Dn2CppObject* methodIdentity;
    Dn2CppInterpImage* nextLoaded;
};

namespace
{

// The append-only list of loaded images. A static pointer lives in the data
// segment, which the Boehm collector scans as a root set, so everything an
// image references (its blob, its bindings) stays alive.
DN2CPP_GC_STATIC_ROOT Dn2CppInterpImage* g_loadedImages = nullptr;

// A bad image must stay diagnosable even inside a filter. A user-thrown
// NotSupportedException has the same managed type but rejects only the filter.
struct InterpFailure : Dn2CppException {};

[[noreturn]] void interp_fail(const char* msg)
{
    auto* obj = dn2cpp_exception_new(&dn2cpp_not_supported_exception_type,
        dn2cpp_string_from_utf8(msg, static_cast<int32_t>(std::strlen(msg))), nullptr);
    dn2cpp_exc_stamp_trace(obj);
    dn2cpp_exc_inflight_push(obj);
    throw InterpFailure{ { obj } };
}

// Only this loader-created subclass carries DN2CPP_TF_PATCH. Trampolines
// recover it from its real Dn2CppTypeInfo base, not a first-member layout cast.
enum : uint32_t
{
    kInterpTypeInfoMagic = 0x31495449u, // "ITI1"
};

// An interpreted method. A type runs those it inherits from the images of its bases.
struct PatchTarget
{
    const Dn2CppInterpImage* img;
    uint32_t methodIdx;

    const Dn2CppBpiMethod& method() const { return img->methods[methodIdx]; }
};

struct InterpTypeInfo : Dn2CppTypeInfo
{
    const Dn2CppInterpImage* img;
    uint32_t typeIdx;
    uint32_t magic;
    // Set while an emitted type is only declared: images that name it before its own is
    // loaded hold this handle, and its loader completes it in place.
    uint32_t pending;
    // The method each virtual slot runs; a null image leaves the slot to the base image's
    // vtable. Slots past that vtable exist only here. Shared with the base when nothing
    // is overridden.
    uint32_t slotCount;
    const PatchTarget* targets;
    // Present only for a map rebuilt by this type. An unchanged derived type
    // borrows the base's entries, and identity lookup finds the owning map.
    const Dn2CppInterfaceMethodTarget* const* interfaceMethodTargets;
    // The emitted type this one nests in.
    const Dn2CppTypeInfo* enclosing;
};

constexpr bool patch_type_info_starts_at_allocation()
{
    constexpr InterpTypeInfo record{};
    return static_cast<const void*>(static_cast<const Dn2CppTypeInfo*>(&record))
        == static_cast<const void*>(&record);
}
static_assert(patch_type_info_starts_at_allocation(),
    "A patch type handle keeps the GC allocation alive without interior pointers.");

const InterpTypeInfo* try_interp_type_info(const Dn2CppTypeInfo* ti)
{
    return ti != nullptr && (ti->flags & DN2CPP_TF_PATCH) != 0
        ? static_cast<const InterpTypeInfo*>(ti) : nullptr;
}

// The interpreted method a virtual call through `slot` runs on this type, or a null image.
PatchTarget virtual_target(const Dn2CppTypeInfo* receiver, uint32_t slot)
{
    const auto* type = try_interp_type_info(receiver);
    if (type == nullptr || type->targets == nullptr || slot >= type->slotCount)
        return {};
    return type->targets[slot];
}

// The virtual slot of a method, or -1. The converter bakes a file patch's; the loader
// assigns those of an emitted image.
int32_t method_slot(PatchTarget target)
{
    if (target.img->operands != nullptr)
        return target.img->patchMethods[target.methodIdx].vtableSlot;
    const uint16_t slot = target.method().vtableSlot;
    return slot == 0xFFFFu ? -1 : slot;
}

// A loader-built delegate closure — what a patch method bound into a base-image
// delegate carries as the AOT delegate's `target`. `ldftn` builds it; the
// delegate `newobj` captures the receiver into it (null for a static method) and
// installs the delegate thunk as the delegate's `method`, so an Invoke from
// either side lands on the thunk, which hands the closure back to
// dn2cpp_interp_dgcall. The Aot kind is a transient carrier between `ldftn` and
// the delegate `newobj` for a base-image method reference (its aotFn becomes the
// delegate's `method` directly), and so is the Row kind of an in-memory image, whose
// `newobj` makes the bind node of reflection. The Dn2CppObject header comes first so the AOT
// side sees an ordinary object; the magic stamp turns a violated invariant into a
// diagnosable failure. GC-scanned: `boundThis` and `img` must stay
// collector-visible.
enum : uint32_t
{
    kDgFtnMagic = 0x4E544644u, // "DFTN"
    kDgFtnPatch = 1,           // a baked patch method (img + methodIdx [+ boundThis])
    kDgFtnAot = 2,             // a base-image method (aotFn) — the natural AOT delegate
    kDgFtnRow = 3,             // a method row (aotMethod), bound as reflection binds it
};

// The base fields hold the loading image, for kDgFtnPatch the owning one and its
// MethodTable index, and the captured receiver; when `dispatched`, the receiver ldvirtftn
// selected on.
struct Dn2CppInterpDgFtn : Dn2CppPatchBind
{
    uint32_t kind;
    void* aotFn;                  // kDgFtnAot: the closed delegate's actual entry
    const Dn2CppDelegateMethodIdentity* intrinsicIdentity;
    bool dispatched;              // loaded by ldvirtftn
    // kDgFtnAot: what the bound import declared its receiver to be, carried from
    // `ldftn` to the delegate `newobj` because that is where the receiver first
    // exists. Exactly one of the two is set — an intrinsic-table row has a kRecv*
    // kind and no type-info, a metadata-bound one has the declaring type-info and
    // kRecvUnspecified — so dg_aot_target_ok asks the question the row it came
    // from can answer. Both are zero for kDgFtnPatch.
    uint32_t aotRecvKind;
    const Dn2CppTypeInfo* aotDeclType;
    // kDgFtnAot: what the bound import declared its SIGNATURE to be, carried from
    // `ldftn` for the same reason — the delegate type first exists at the
    // `newobj`. `aotMethod` is the resolved base-image method row for a metadata
    // bind and null for an intrinsic-table one, whose fixed `Dn2CppObject*
    // (*)(Dn2CppObject*)` shape needs none: aotArgCount is 0 and aotRetType is the
    // row's declared return. All three are zero for kDgFtnPatch. kDgFtnRow: the row
    // the delegate binds, with aotDeclType the type it was obtained through.
    Dn2CppMetadataHandle<Dn2CppMethodInfo> aotMethod;
    const Dn2CppTypeInfo* aotRetType;
    uint32_t aotArgCount;
    uint32_t magic;
};

// One decoded VtableDescTable entry run: `{ u32 vtableLen; u32 overrideCount;
// { u32 slot; u32 patchMethodIdx }[overrideCount] }` at a TypeRecord's
// vtableDescOff. Returns the bounds-checked entry pointer.
const uint32_t* vtdesc_at(const Dn2CppInterpImage* img, uint32_t off,
    uint32_t* vtableLenOut, uint32_t* overrideCountOut)
{
    if (img->vtdesc == nullptr || off % 4 != 0
        || static_cast<uint64_t>(off) + 8 > img->vtdescLen)
        interp_fail("BPI: vtable description out of bounds");
    const uint32_t* d = reinterpret_cast<const uint32_t*>(img->vtdesc + off);
    uint32_t vtableLen = d[0];
    uint32_t overrideCount = d[1];
    if (static_cast<uint64_t>(off) + 8 + static_cast<uint64_t>(overrideCount) * 8 > img->vtdescLen)
        interp_fail("BPI: vtable description out of bounds");
    *vtableLenOut = vtableLen;
    *overrideCountOut = overrideCount;
    return d + 2;
}

// StringPool entry at `off`: { u16 len; u8 utf8[len] }.
//
// `off` is untrusted image data, so the bounds arithmetic widens to uint64_t and
// the section pointer is tested (as in vtdesc_at / itfdesc_at): in uint32_t
// `off + 2 > stringsLen` wraps at 0xFFFFFFFE, and an image with no STRINGPOOL
// section has a null `strings` with stringsLen 0, which the wrapped compare also
// lets through.
const char* pool_name(const Dn2CppInterpImage* img, uint32_t off, uint32_t* lenOut)
{
    if (img->strings == nullptr || static_cast<uint64_t>(off) + 2 > img->stringsLen)
        interp_fail("BPI: string offset out of bounds");
    uint16_t n;
    std::memcpy(&n, img->strings + off, 2);
    if (static_cast<uint64_t>(off) + 2 + n > img->stringsLen)
        interp_fail("BPI: string entry out of bounds");
    *lenOut = n;
    return reinterpret_cast<const char*>(img->strings + off + 2);
}

// `literal` is not always a C++ literal: the overload resolver and the field and
// trampoline binds pass a base-image Dn2CppMethodInfo/Dn2CppFieldInfo name, and
// a type-info's name can be null. A null name matches nothing rather than
// reaching strlen.
bool name_equals(const char* name, uint32_t len, const char* literal)
{
    if (name == nullptr || literal == nullptr)
        return false;
    return std::strlen(literal) == len && std::memcmp(name, literal, len) == 0;
}

// The intrinsic import table: base-image surfaces that exist as runtime
// intrinsics rather than emitted Dn2CppTypeInfo methods (System.Console has no
// type-info to walk; System.Exception members map to the uniform exception
// object's accessors, exactly like the AOT emit intercept), keyed by declaring
// type + name + staticness + sigShape.
struct IntrinsicImport
{
    const char* type;
    const char* method;
    const char* sigShape;
    void* fnPtr;
    uint32_t callShape;
    uint32_t argCount;
    bool isInstance;
    // kRecv* — required on a kShapeRefRetObj row, left at the aggregate-init zero
    // on every other shape. The call arm refuses kRecvUnspecified, so a row that
    // forgets its kind fails at its first call rather than accepting anything.
    uint32_t recvKind;
    // kArg* per reference parameter, in parameter order — required on a
    // kShapeVoidStr / kShapeRefRetStr / kShapeRefRetRefN row. One entry per
    // position rather than one kind for the row: nothing about a shape makes its
    // parameters homogeneous, and kShapeRefRetStr's own two rows are not.
    uint32_t argKinds[kShortImportArgs];
    // The row's declared RETURN type-info — required on a kShapeRefRetObj row (the
    // one shape `ldftn` may capture out of this table). The delegate-capture
    // signature test compares it against the delegate's Invoke return, an
    // intrinsic bind resolving no Dn2CppMethodInfo to read it off. A null answers
    // false there, on kRecvUnspecified's terms.
    const Dn2CppTypeInfo* retTi;
    const Dn2CppInterpDelegateEntry* delegateEntry = nullptr;
    // What a compiled ldvirtftn of the member loads.
    void* virtualEntry = nullptr;
    // Bound for in-memory images only: a file patch's delegate has no identity to read.
    bool inMemory = false;
};

void intrinsic_console_writeline_str(Dn2CppString* s) { dn2cpp_console_writeline_str(s); }
void intrinsic_console_writeline_empty() { dn2cpp_console_writeline_empty(); }
void intrinsic_console_writeline_i4(int32_t v) { dn2cpp_console_writeline_i4(v); }
void intrinsic_console_writeline_i8(int64_t v) { dn2cpp_console_writeline_i8(v); }
void intrinsic_console_writeline_r8(double v) { dn2cpp_console_writeline_r8(v); }
void intrinsic_console_writeline_bool(int32_t v) { dn2cpp_console_writeline_bool(v); }
// The kShapeRefRetObj/kShapeRefRetStr intrinsics share one exact C++ signature
// (references in, reference out), so the call arm's function-pointer cast is
// always to the type the wrapper was defined with.
Dn2CppObject* intrinsic_exception_get_message(Dn2CppObject* e)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_exception_message_stored(e));
}
Dn2CppObject* intrinsic_aggregate_get_message(Dn2CppObject* e)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_aggregate_exception_message(e));
}
// The instance wrappers below guard their own receiver even though the dispatch
// loops' intrinsic call arms test it too: `ldftn` hands a wrapper's raw fnPtr to
// the delegate `newobj` as the delegate's f_method, so a delegate Invoke reaches
// the wrapper without ever crossing a call arm. The construction-side guards
// (null-'this' plus dg_aot_target_ok) cover that route today; this layer turns a
// regression in either into a catchable NullReferenceException instead of a
// segfault at o->type. Wrappers whose runtime helper already null-checks its
// receiver (exception_get_message, memberinfo_get_name) need no guard here.
Dn2CppObject* intrinsic_object_get_type(Dn2CppObject* o)
{
    if (o == nullptr)
        dn2cpp_throw_null_reference();
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_get_type_from_handle(o->type));
}
Dn2CppObject* intrinsic_object_tostring(Dn2CppObject* o)
{
    // The dispatch entry point, NOT the null-folding dn2cpp_object_tostring:
    // this is the interpreter's `x.ToString()` dispatch mouth, so a null receiver
    // must throw here as the AOT mouths do (invariant stated at the formatter's
    // definition in dn2cpp_runtime.cpp). The folding entry point serves
    // concatenation only, reached through the dn2cpp_string_concat* helpers.
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_object_tostring_virtual(o));
}
Dn2CppObject* intrinsic_type_get_fullname(Dn2CppObject* t)
{
    return reinterpret_cast<Dn2CppObject*>(
        dn2cpp_type_fullname(dn2cpp_type_require(reinterpret_cast<Dn2CppType*>(t))));
}
Dn2CppObject* intrinsic_type_get_name(Dn2CppObject* t)
{
    return reinterpret_cast<Dn2CppObject*>(
        dn2cpp_type_name(dn2cpp_type_require(reinterpret_cast<Dn2CppType*>(t))));
}
Dn2CppObject* intrinsic_memberinfo_get_name(Dn2CppObject* m)
{
    // Type.Name resolves as MemberInfo::get_Name (where .NET declares it);
    // the runtime helper dispatches on the receiver's object header.
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_memberinfo_name(m));
}
Dn2CppObject* intrinsic_type_get_type(Dn2CppString* name)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_type_get_by_name(name, 0));
}
// String.Concat, string-only overloads — what Roslyn lowers `s + t` and
// string-holed interpolation to. The runtime concat helpers skip null parts,
// matching the AOT call-site lowering (and .NET, which treats null as empty).
Dn2CppObject* intrinsic_string_concat2(Dn2CppObject* const* a)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_string_concat2(
        reinterpret_cast<Dn2CppString*>(a[0]), reinterpret_cast<Dn2CppString*>(a[1])));
}
Dn2CppObject* intrinsic_string_concat3(Dn2CppObject* const* a)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_string_concat3(
        reinterpret_cast<Dn2CppString*>(a[0]), reinterpret_cast<Dn2CppString*>(a[1]),
        reinterpret_cast<Dn2CppString*>(a[2])));
}
Dn2CppObject* intrinsic_string_concat4(Dn2CppObject* const* a)
{
    return reinterpret_cast<Dn2CppObject*>(dn2cpp_string_concat4(
        reinterpret_cast<Dn2CppString*>(a[0]), reinterpret_cast<Dn2CppString*>(a[1]),
        reinterpret_cast<Dn2CppString*>(a[2]), reinterpret_cast<Dn2CppString*>(a[3])));
}
// String.Concat(string[]) — the params fallback for 5+ operands. Elements go
// through the same ToString-formatting helper the AOT lowering uses (a string
// element passes through unchanged, nulls contribute nothing); a null array is
// .NET's ArgumentNullException, as the AOT lowering raises it.
Dn2CppObject* intrinsic_string_concat_array(Dn2CppString* arr)
{
    if (arr == nullptr)
        dn2cpp_throw_argument_null_param("values");
    return reinterpret_cast<Dn2CppObject*>(
        dn2cpp_string_concat_objects(reinterpret_cast<Dn2CppArrayRef*>(arr)));
}

// Delegate construction over a null 'this': message and type match real .NET,
// whose CtorClosed raises ArgumentException at CONSTRUCTION rather than a
// NullReferenceException at invoke. Construction is also the interpreter's only
// interceptable point for the kDgFtnAot route — the delegate's f_method is a raw
// AOT pointer, so a later Invoke hands the null receiver to code the dispatch
// loops never see again. Raised from inside a dispatch loop's own try, so it is
// scanned against the frame's EH records like an interpreted `throw`.
[[noreturn]] void throw_delegate_null_this()
{
    dn2cpp_throw_delegate_null_this();
}

// The patch-target half of that refusal. Dn2CppBpiMethod carries no static bit
// (dn2cpp_interp.h), so instance-ness is DERIVED by arity, exactly as
// dn2cpp_interp_dgcall derives it at invoke time: an instance patch method's
// argCount includes `this`, so it is the delegate's Invoke parameter count plus
// one. The evidence is the delegate type's own method table, which
// reflection trimming never strips (AGENTS.md).
//
// A table that cannot answer is NOT evidence of a static method: an absent or
// nameless Invoke row DEGRADES — the null rides into the interpreted body, whose
// receiver guards raise the catchable NRE — rather than refusing a legitimate
// static-method closure, whose null captured receiver is the format's own
// encoding of "static".
Dn2CppMetadataHandle<Dn2CppMethodInfo> dg_invoke_row(const Dn2CppTypeInfo* dti)
{
    if (dti == nullptr || dti->reflection().methods == nullptr)
        return nullptr;
    for (int32_t i = 0; i < dti->reflection().methodCount; i++)
        if (dti->reflection().methods[i]->name != nullptr
            && std::strcmp(dti->reflection().methods[i]->name, "Invoke") == 0)
            return dti->reflection().methods[i];
    return nullptr;
}

int32_t dg_invoke_param_count(const Dn2CppTypeInfo* dti)
{
    Dn2CppMetadataHandle<Dn2CppMethodInfo> inv = dg_invoke_row(dti);
    return inv != nullptr ? inv->paramCount : -1;
}

void check_patch_delegate_null_this(const Dn2CppInterpImage* img, uint32_t methodIdx,
    const Dn2CppTypeInfo* dti, const Dn2CppObject* target)
{
    if (target != nullptr || img == nullptr || methodIdx >= img->methodCount)
        return;
    int32_t invokeParams = dg_invoke_param_count(dti);
    if (invokeParams < 0)
        return; // the degrade — see above
    if (img->methods[methodIdx].argCount == static_cast<uint32_t>(invokeParams) + 1u)
        throw_delegate_null_this();
}

Dn2CppObject* intrinsic_delegate_combine(Dn2CppObject* const* a) { return dn2cpp_delegate_combine(a[0], a[1]); }
Dn2CppObject* intrinsic_delegate_combine_array(Dn2CppObject* const* a)
{
    return dn2cpp_delegate_combine_array(reinterpret_cast<Dn2CppArrayRef*>(a[0]));
}
Dn2CppObject* intrinsic_delegate_remove(Dn2CppObject* const* a) { return dn2cpp_delegate_remove(a[0], a[1]); }
int32_t intrinsic_delegate_equality(Dn2CppObject* const* a, bool) { return dn2cpp_delegate_equal(a[0], a[1]); }
int32_t intrinsic_delegate_inequality(Dn2CppObject* const* a, bool) { return dn2cpp_delegate_equal(a[0], a[1]) == 0 ? 1 : 0; }
int32_t intrinsic_delegate_equals(Dn2CppObject* const* a, bool) { return dn2cpp_object_equals_virtual(a[0], a[1]); }
int32_t intrinsic_delegate_gethashcode(Dn2CppObject* const* a, bool) { return dn2cpp_object_gethashcode(a[0]); }
Dn2CppObject* intrinsic_delegate_get_target(Dn2CppObject* d) { return dn2cpp_delegate_get_target(d); }
Dn2CppObject* intrinsic_delegate_get_method(Dn2CppObject* d)
{
    auto* method = dn2cpp_delegate_get_method(d);
    if (method == nullptr)
        interp_fail("interp: Delegate.Method: the base image keeps no method identity for this delegate");
    return method;
}
Dn2CppObject* intrinsic_delegate_dynamic_invoke(Dn2CppObject* const* a)
{
    return dn2cpp_delegate_dynamic_invoke(a[0], reinterpret_cast<Dn2CppArrayRef*>(a[1]));
}
Dn2CppObject* intrinsic_delegate_invocation_list(Dn2CppObject* d)
{
    const Dn2CppTypeInfo* element = d->type;
    while (element != nullptr && (element->name == nullptr || std::strcmp(element->name, "System.Delegate") != 0))
        element = element->base;
    if (element == nullptr)
        interp_fail("interp: Delegate.GetInvocationList: the base image has no System.Delegate type");
    return dn2cpp_delegate_invocation_list(d, dn2cpp_array_ti(element, 1));
}
int32_t intrinsic_object_equals(Dn2CppObject* const* a, bool callvirt)
{
    return callvirt ? dn2cpp_object_equals_virtual(a[0], a[1]) : dn2cpp_object_equals_nonvirtual(a[0], a[1]);
}
int32_t intrinsic_object_gethashcode(Dn2CppObject* const* a, bool callvirt)
{
    return callvirt ? dn2cpp_object_gethashcode(a[0]) : dn2cpp_object_hashcode(a[0]);
}
Dn2CppObject* intrinsic_compare_exchange(Dn2CppObject* const* a)
{
    return dn2cpp_interlocked_cmpxchg_ref(
        reinterpret_cast<Dn2CppObject**>(const_cast<Dn2CppObject*>(a[0])), a[1], a[2]);
}

const IntrinsicImport g_intrinsicImports[] = {
    { "System.Console", "WriteLine", "(String):Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_str), kShapeVoidStr, 1, false,
      kRecvUnspecified, { kArgString } },
    { "System.Console", "WriteLine", "():Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_empty), kShapeVoidEmpty, 0, false },
    { "System.Console", "WriteLine", "(Int32):Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_i4), kShapeVoidI4, 1, false },
    { "System.Console", "WriteLine", "(Int64):Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_i8), kShapeVoidI8, 1, false },
    { "System.Console", "WriteLine", "(Double):Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_r8), kShapeVoidR8, 1, false },
    { "System.Console", "WriteLine", "(Boolean):Void",
      reinterpret_cast<void*>(&intrinsic_console_writeline_bool), kShapeVoidBool, 1, false },
    { "System.Exception", "get_Message", "():String",
      reinterpret_cast<void*>(&intrinsic_exception_get_message), kShapeRefRetObj, 0, true,
      kRecvException, {}, &dn2cpp_string_type },
    { "System.Exception", "get_InnerException", "():System.Exception",
      reinterpret_cast<void*>(&dn2cpp_exception_inner), kShapeRefRetObj, 0, true,
      kRecvException, {}, &dn2cpp_exception_type },
    { "System.AggregateException", "get_Message", "():String",
      reinterpret_cast<void*>(&intrinsic_aggregate_get_message), kShapeRefRetObj, 0, true,
      kRecvAggregate, {}, &dn2cpp_string_type },
    // The object/Type reflection-lite surface behind patch-type registry
    // visibility: GetType() reads the live object header (a patch instance
    // reports its loader-constructed type-info), the Type getters unwrap the
    // handle, ToString is the runtime's uniform dispatcher (an overridden
    // ToString routes through the type-info's dedicated entry; the default
    // prints the type's full name), and Type.GetType(string) resolves against
    // the registry including its dynamic side-chain.
    { "System.Object", "GetType", "():System.Type",
      reinterpret_cast<void*>(&intrinsic_object_get_type), kShapeRefRetObj, 0, true,
      kRecvAny, {}, &dn2cpp_public_type_type, &dn2cpp_interp_object_gettype_delegate },
    { "System.Object", "ToString", "():String",
      reinterpret_cast<void*>(&intrinsic_object_tostring), kShapeRefRetObj, 0, true,
      kRecvAny, {}, &dn2cpp_string_type, &dn2cpp_interp_object_tostring_delegate,
      reinterpret_cast<void*>(&dn2cpp_object_tostring_virtual) },
    { "System.Type", "get_FullName", "():String",
      reinterpret_cast<void*>(&intrinsic_type_get_fullname), kShapeRefRetObj, 0, true,
      kRecvType, {}, &dn2cpp_string_type },
    { "System.Type", "get_Name", "():String",
      reinterpret_cast<void*>(&intrinsic_type_get_name), kShapeRefRetObj, 0, true,
      kRecvType, {}, &dn2cpp_string_type },
    { "System.Reflection.MemberInfo", "get_Name", "():String",
      reinterpret_cast<void*>(&intrinsic_memberinfo_get_name), kShapeRefRetObj, 0, true,
      kRecvMemberInfo, {}, &dn2cpp_string_type },
    { "System.Type", "GetType", "(String):System.Type",
      reinterpret_cast<void*>(&intrinsic_type_get_type), kShapeRefRetStr, 1, false,
      kRecvUnspecified, { kArgString } },
    // The string-building surface: the String.Concat overloads Roslyn emits
    // for string-only `+` chains and string-holed interpolation (2..4 operands
    // hit the typed overloads, 5+ the params string[] fallback). The
    // Concat(Object, ...) shapes (mixed/value operands) and
    // DefaultInterpolatedStringHandler (value-typed interpolation holes) stay
    // outside the surface — see docs/BPI-FORMAT.md §Deployment.
    { "System.String", "Concat", "(String,String):String",
      reinterpret_cast<void*>(&intrinsic_string_concat2), kShapeRefRetRefN, 2, false,
      kRecvUnspecified, { kArgString, kArgString } },
    { "System.String", "Concat", "(String,String,String):String",
      reinterpret_cast<void*>(&intrinsic_string_concat3), kShapeRefRetRefN, 3, false,
      kRecvUnspecified, { kArgString, kArgString, kArgString } },
    { "System.String", "Concat", "(String,String,String,String):String",
      reinterpret_cast<void*>(&intrinsic_string_concat4), kShapeRefRetRefN, 4, false,
      kRecvUnspecified, { kArgString, kArgString, kArgString, kArgString } },
    // The one row of the reference-argument shapes whose operand is NOT a string,
    // and the reason the kinds are per row: it shares kShapeRefRetStr's C++
    // signature with Type.GetType above and reinterpret_casts its `Dn2CppString*`
    // parameter straight to a Dn2CppArrayRef.
    { "System.String", "Concat", "(String[]):String",
      reinterpret_cast<void*>(&intrinsic_string_concat_array), kShapeRefRetStr, 1, false,
      kRecvUnspecified, { kArgRefArray } },
    // The delegate surface, which compiled code calls inline: `+=`, `-=`, `==` and the
    // members of System.Delegate.
    { "System.Delegate", "Combine", "(System.Delegate,System.Delegate):System.Delegate",
      reinterpret_cast<void*>(&intrinsic_delegate_combine), kShapeRefRetRefN, 2, false,
      kRecvUnspecified, { kArgDelegate, kArgDelegate }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "Combine", "(System.Delegate[]):System.Delegate",
      reinterpret_cast<void*>(&intrinsic_delegate_combine_array), kShapeRefRetRefN, 1, false,
      kRecvUnspecified, { kArgRefArray }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "Remove", "(System.Delegate,System.Delegate):System.Delegate",
      reinterpret_cast<void*>(&intrinsic_delegate_remove), kShapeRefRetRefN, 2, false,
      kRecvUnspecified, { kArgDelegate, kArgDelegate }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "op_Equality", "(System.Delegate,System.Delegate):Boolean",
      reinterpret_cast<void*>(&intrinsic_delegate_equality), kShapeI4RetRefN, 2, false,
      kRecvUnspecified, { kArgDelegate, kArgDelegate }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "op_Inequality", "(System.Delegate,System.Delegate):Boolean",
      reinterpret_cast<void*>(&intrinsic_delegate_inequality), kShapeI4RetRefN, 2, false,
      kRecvUnspecified, { kArgDelegate, kArgDelegate }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "Equals", "(Object):Boolean",
      reinterpret_cast<void*>(&intrinsic_delegate_equals), kShapeI4RetRefN, 1, true,
      kRecvDelegate, { kArgAny }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "GetHashCode", "():Int32",
      reinterpret_cast<void*>(&intrinsic_delegate_gethashcode), kShapeI4RetRefN, 0, true,
      kRecvDelegate, {}, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "get_Target", "():Object",
      reinterpret_cast<void*>(&intrinsic_delegate_get_target), kShapeRefRetObj, 0, true,
      kRecvDelegate, {}, &dn2cpp_object_type, nullptr, nullptr, true },
    { "System.Delegate", "get_Method", "():System.Reflection.MethodInfo",
      reinterpret_cast<void*>(&intrinsic_delegate_get_method), kShapeRefRetObj, 0, true,
      kRecvDelegate, {}, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "DynamicInvoke", "(Object[]):Object",
      reinterpret_cast<void*>(&intrinsic_delegate_dynamic_invoke), kShapeRefRetRefN, 1, true,
      kRecvDelegate, { kArgRefArray }, nullptr, nullptr, nullptr, true },
    { "System.Delegate", "GetInvocationList", "():System.Delegate[]",
      reinterpret_cast<void*>(&intrinsic_delegate_invocation_list), kShapeRefRetObj, 0, true,
      kRecvDelegate, {}, nullptr, nullptr, nullptr, true },
    { "System.Object", "Equals", "(Object):Boolean",
      reinterpret_cast<void*>(&intrinsic_object_equals), kShapeI4RetRefN, 1, true,
      kRecvAny, { kArgAny }, &dn2cpp_bool_type, nullptr, reinterpret_cast<void*>(&dn2cpp_object_equals_virtual), true },
    { "System.Object", "GetHashCode", "():Int32",
      reinterpret_cast<void*>(&intrinsic_object_gethashcode), kShapeI4RetRefN, 0, true,
      kRecvAny, {}, &dn2cpp_int32_type, nullptr, reinterpret_cast<void*>(&dn2cpp_object_gethashcode), true },
    // The generic overload, over any reference type: the swap of an event accessor.
    { "System.Threading.Interlocked", "CompareExchange", nullptr,
      reinterpret_cast<void*>(&intrinsic_compare_exchange), kShapeRefRetRefN, 3, false,
      kRecvUnspecified, { kArgAddress, kArgAny, kArgAny }, nullptr, nullptr, nullptr, true },
};

const Dn2CppTypeInfo* find_registry_type(const char* name, uint32_t len)
{
    // The shared lookup covers the static table plus the dynamic side-chain,
    // so a later patch's binds see the types earlier loads registered.
    return dn2cpp_type_registry_find(name, static_cast<int32_t>(len));
}

// Whether the type's base chain reaches System.Exception — the same predicate
// the AOT emit path uses to intercept exception-type newobj into
// dn2cpp_exception_new (registry-bound exception types chain to the shared
// runtime handle; emitted user exception types chain into it by name).
bool type_is_exception(const Dn2CppTypeInfo* ti)
{
    for (const Dn2CppTypeInfo* t = ti; t != nullptr; t = t->base)
    {
        // A null name is possible on a chain node (the bindIntrinsic walk tests
        // for it before its own strcmp) — it is simply not System.Exception.
        if (t == &dn2cpp_exception_type
            || (t->name != nullptr && std::strcmp(t->name, "System.Exception") == 0))
            return true;
    }
    return false;
}

// Whether `self` satisfies the declared receiver type of the kShapeRefRetObj row
// an import bound to. Header identity, not a name walk: &dn2cpp_type_type is the
// header every interned Dn2CppType carries, and the MemberInfo set is exactly
// the handle headers dn2cpp_memberinfo_name discriminates — Type included,
// because that helper's FALL-THROUGH is the Dn2CppType* cast, so "not one of the
// other three" would be the confusion rather than the guard. `self` is non-null
// here (the arms null-check first); a null `self->type` answers false.
bool intrinsic_receiver_ok(uint32_t recvKind, const Dn2CppObject* self)
{
    switch (recvKind)
    {
        case kRecvAny:
            return true;
        case kRecvException:
            return type_is_exception(self->type);
        case kRecvAggregate:
            return dn2cpp_is_aggregate_exception_type(self->type);
        case kRecvDelegate:
            return (self->type->flags & DN2CPP_TF_DELEGATE) != 0;
        case kRecvType:
            return self->type == &dn2cpp_type_type;
        case kRecvMemberInfo:
            return self->type == &dn2cpp_type_type || self->type == &dn2cpp_fieldinfo_type
                || self->type == &dn2cpp_methodinfo_type
                || self->type == &dn2cpp_runtimeconstructorinfo_type
                || self->type == &dn2cpp_propertyinfo_type
                || self->type == &dn2cpp_eventinfo_type;
        default:
            // kRecvUnspecified, and anything a future row leaves unset.
            return false;
    }
}

// The same question for one reference ARGUMENT of a kShapeVoidStr /
// kShapeRefRetStr / kShapeRefRetRefN row. Header identity again, and
// dn2cpp_is_ref_array is the shared rule dn2cpp_pinned_data_addr picks its data
// offset with, so the guard and the layout it protects cannot drift apart.
//
// A NULL argument passes every kind: `Console.WriteLine((string)null)`,
// `String.Concat(null, s)` and `String.Concat((string[])null)` are all
// legitimate calls, and each helper answers null as .NET does. The null test
// sits INSIDE each case, not ahead of the switch, so it cannot launder
// kArgUnspecified.
bool intrinsic_arg_ok(uint32_t argKind, const Dn2CppObject* a)
{
    switch (argKind)
    {
        case kArgString:
            return a == nullptr || a->type == &dn2cpp_string_type;
        case kArgRefArray:
            return a == nullptr || dn2cpp_is_ref_array(a->type);
        case kArgDelegate:
            return a == nullptr || (a->type->flags & DN2CPP_TF_DELEGATE) != 0;
        case kArgAny:
            return true;
        case kArgAddress:
            return a != nullptr;
        default:
            // kArgUnspecified, and anything a future row leaves unset.
            return false;
    }
}

// One constant for six call arms: three reference-argument shapes across both
// dispatch loops.
const char* const kIntrinsicArgFail
    = "interp: intrinsic call argument is not an instance of the import's declared parameter type";

// The receiver question for the three shapes the intrinsic table does NOT
// produce — kShapeInvoker, kShapeExceptionNew, kShapeDelegateInvoke. These are
// bound from the DECLARING TYPE's own metadata, so the binding already holds the
// answer (`b.type`) and no kRecv* kind is wanted. What each does with an
// unchecked receiver:
//
//   kShapeInvoker       a `callvirt` reads self->type->vtable[b.vtableSlot] at a
//                       slot index from the DECLARED type: on another type, an
//                       out-of-range read then a call through whatever it held.
//   kShapeExceptionNew  exc_seed_and_run_base_ctor writes message/inner/hresult
//                       at the uniform Dn2CppExceptionObject prefix — on a
//                       non-exception, an out-of-range WRITE.
//   kShapeDelegateInvoke the M2N bridge reads prev/method/target off the receiver
//                       as a Dn2CppDelegate and CALLS `method`.
//
// The rule is dn2cpp_typeinfo_assignable — the one rule `isinst` runs, i.e. the
// rule the C# receiver actually satisfied at bake time, already knowing about
// interfaces, variance and arrays. Asking it for the INTERFACE arm too is not
// redundant with dn2cpp_resolve_interface's own miss report: that one is
// dn2cpp_fail, an abort, where every other malformed-image refusal here is
// interp_fail's catchable NotSupportedException.
//
// A null `b.type` answers false — the fail-closed direction, for a bind mouth
// that forgot to set it.
bool receiver_is_a(const Dn2CppTypeInfo* declTi, const Dn2CppObject* self)
{
    return declTi != nullptr && self != nullptr && self->type != nullptr
        && dn2cpp_typeinfo_assignable(self->type, declTi) != 0;
}

bool import_receiver_ok(const ImportBinding& b, const Dn2CppObject* self)
{
    return receiver_is_a(b.type, self);
}

const char* const kImportRecvFail
    = "interp: call receiver is not an instance of the import's declared type";

// .NET rejects a `call` of an abstract method as bad IL before its caller runs, whatever
// the receiver.
[[noreturn]] void throw_abstract_call()
{
    Dn2CppString* message = dn2cpp_sr_message(DN2CPP_SR_BAD_IL_FORMAT, nullptr, 0);
    Dn2CppObject* fault = dn2cpp_exception_new(&dn2cpp_bad_image_format_exception_type,
        message != nullptr ? message : dn2cpp_default_message(&dn2cpp_bad_image_format_exception_type), nullptr);
    reinterpret_cast<Dn2CppExceptionObject*>(fault)->hresult = static_cast<int32_t>(0x8007000Bu);
    dn2cpp_throw(fault);
}

// A `call` of an instance import whose row has no body. A default interface body the
// base image does not carry cannot run.
[[noreturn]] void throw_call_without_body(const ImportBinding& b)
{
    if (b.method == nullptr || (b.method->ilAttrs & DN2CPP_MA_ABSTRACT) == 0)
        interp_fail("interp: the base image carries no body for a non-virtual call of this method import");
    throw_abstract_call();
}

// An AOT delegate bypasses the interpreter's call checks. Carry the import's
// receiver and signature through `ldftn` until `newobj` can validate both.
//
// The call-shape gate is not decoration: an AOT delegate's `method` is invoked
// through the delegate's OWN Invoke ABI, and only these two shapes hold a plain
// instance-method pointer. kShapeDelegateInvoke's fnPtr is an M2N bridge
// (Dn2CppInterpSlot (*)(Dn2CppObject*, const Dn2CppInterpSlot*, int32_t)) and
// kShapeExceptionNew's is a constructor — both pass `b.isInstance && b.fnPtr`
// and neither is callable through an Invoke thunk, which is a signature
// mismatch no receiver test would ever notice.
struct PatchMethodContext
{
    const Dn2CppInterpImage* image;
    uint32_t methodIdx;
    const Dn2CppBpiMethodMetadata* metadata;
};

Dn2CppObject* invoke_patch_method(void*, Dn2CppObject*, Dn2CppObject**, const Dn2CppTypeInfo*);

// The interpreted method behind a row, or a null image for one of the base image.
PatchTarget row_target(const Dn2CppMethodInfo& row)
{
    if (row.invoker != reinterpret_cast<void*>(&invoke_patch_method))
        return {};
    const auto* context = static_cast<const PatchMethodContext*>(row.fnPtr);
    return { context->image, context->methodIdx };
}

PatchTarget emitted_import(const ImportBinding& b)
{
    const auto* context = static_cast<const PatchMethodContext*>(b.fnPtr);
    return { context->image, context->methodIdx };
}

[[noreturn]] void throw_abstract_instance()
{
    dn2cpp_throw_invalid_operation_msg("Instances of abstract classes cannot be created.");
}

Dn2CppObject* invoke_answered_member(void* answer, Dn2CppObject* self, Dn2CppObject** args, const Dn2CppTypeInfo*)
{
    return reinterpret_cast<Dn2CppMemberAnswer>(answer)(nullptr, self, args);
}

// A generic one is static, and its type arguments are the context of the binding.
Dn2CppObject* invoke_answered_generic(void* answer, Dn2CppObject* typeArgs, Dn2CppObject** args, const Dn2CppTypeInfo*)
{
    return reinterpret_cast<Dn2CppMemberAnswer>(answer)(
        reinterpret_cast<const Dn2CppTypeInfo* const*>(typeArgs), nullptr, args);
}

void dg_ftn_describe_aot(Dn2CppInterpDgFtn* c, const ImportBinding& b)
{
    c->aotRecvKind = b.recvKind;
    c->aotDeclType = b.type;
    // And the SIGNATURE, for the same reason and by the same route.
    c->aotMethod = b.method;
    c->aotRetType = b.retType;
    c->aotArgCount = b.argCount;
}

void dg_ftn_bind_aot(Dn2CppInterpDgFtn* c, const ImportBinding& b, bool live)
{
    // The compiled body of an instance method of a reference type is a delegate's
    // entry already; every other method needs a node to adapt it.
    if (live && b.method != nullptr
        && (!b.isInstance || b.callShape == kShapeDelegateTarget || b.callShape == kShapeDelegateInvoke
            || b.invoker == reinterpret_cast<void*>(&invoke_patch_method)))
    {
        c->kind = kDgFtnRow;
        c->aotMethod = b.method;
        c->aotDeclType = b.type;
        return;
    }
    if (b.invoker == reinterpret_cast<void*>(&invoke_patch_method))
    {
        const auto* context = static_cast<const PatchMethodContext*>(b.fnPtr);
        c->kind = kDgFtnPatch;
        c->img = context->image;
        c->methodIdx = context->methodIdx;
        return;
    }
    auto* intrinsic = b.intrinsicDelegate;
    if (b.invoker == reinterpret_cast<void*>(&invoke_answered_member)
        && (intrinsic == nullptr || intrinsic->fn == nullptr))
        interp_fail("interp: a delegate over this member of System.Object is not supported yet");
    if (!b.isInstance || b.fnPtr == nullptr)
        interp_fail("interp: a delegate over a base-image method needs a bound instance method (static AOT targets need an adapter)");
    if (b.callShape != kShapeInvoker && b.callShape != kShapeRefRetObj)
        interp_fail("interp: a delegate over a base-image method needs a plain instance method (this import's call shape carries no such pointer)");
    c->kind = kDgFtnAot;
    c->aotFn = intrinsic != nullptr && intrinsic->fn != nullptr ? intrinsic->fn : b.fnPtr;
    c->intrinsicIdentity = intrinsic != nullptr ? intrinsic->identity : nullptr;
    // A direct ldftn can name a class body or a default interface body. Look up
    // its physical row here, so ordinary imports keep their original call ABI.
    if (b.method != nullptr && !b.isCtor)
        for (int32_t i = 0; i < dn2cpp_interp_delegate_adapter_count; i++)
            if (dn2cpp_interp_delegate_adapters[i].methodRow == b.method.identity())
            {
                c->aotFn = dn2cpp_interp_delegate_adapters[i].fn;
                break;
            }
    dg_ftn_describe_aot(c, b);
}

// Invoke enters the delegate's own thunk, which has no import information.
bool dg_aot_target_ok(const Dn2CppInterpDgFtn* c, const Dn2CppObject* target)
{
    if (target == nullptr)
        return false;
    if (c->aotRecvKind != kRecvUnspecified)
        return intrinsic_receiver_ok(c->aotRecvKind, target);
    return receiver_is_a(c->aotDeclType, target);
}

// The capture's other question: the rest of the call, past the receiver. An AOT
// delegate's `method` is the bound import's raw function pointer, invoked through
// the delegate's OWN Invoke C++ ABI (`dginvoke_<T>` at an AOT call site,
// `dn2cpp_dgbridge_<T>` from an interpreted one), so a `method` whose real
// signature is not that ABI is called with the wrong argument registers — and a
// reference parameter the caller never set is a pointer forged out of whatever
// was live. dg_ftn_bind_aot's call-shape gate rules out the pointers that are not
// plain instance methods; this rules out the plain instance method whose shape is
// simply a different one.
//
// The comparison material is live metadata, not the contract's `D` line, which is
// a hash input only (docs/BPI-FORMAT.md §Delegate thunks): the delegate
// type-info's own `Invoke` row and the base-image method row a metadata bind
// resolved. A by-ref position reads Object there, so its referent is compared too.
//
// One position of the two signatures, `from` what the caller supplies and `to`
// what the callee declares. Identity settles the common case and both voids. A
// value type must be EXACT — its C++ representation is its own, so
// int32-for-int64 or float-for-pointer is the ABI break under test. Two reference
// types go to dn2cpp_typeinfo_assignable, the one rule `isinst` runs, because a
// method group conversion is legal under variance and every reference is one
// pointer, so variance costs the ABI nothing.
bool dg_sig_position_ok(const Dn2CppTypeInfo* from, const Dn2CppTypeInfo* to)
{
    if (from == to)
        return true;
    if (from == nullptr || to == nullptr)
        return false; // one side is void and the other is not
    if ((from->flags & DN2CPP_TF_VALUETYPE) != 0 || (to->flags & DN2CPP_TF_VALUETYPE) != 0)
        return false;
    return dn2cpp_typeinfo_assignable(from, to) != 0;
}

// An ABSENT Invoke row is a REFUSAL here, where the null-'this' test degrades on
// the same absence — the asymmetry is deliberate. That one asks "is this patch
// method static?", whose unknown answer has a legitimate reading, so refusing
// would break correct images. This asks "is this pointer callable through that
// ABI?", where the unknown answer has no legitimate reading at all: a delegate
// with no Invoke row cannot be invoked by anything, and admitting the capture
// only moves the failure to a raw indirect call. The row is there in practice
// because a delegate's method table is never stripped (AGENTS.md).
//
// The intrinsic-table route (aotMethod null) carries no row and needs none: the
// one capturable shape out of that table is kShapeRefRetObj, whose C++ signature
// is exactly `Dn2CppObject* (*)(Dn2CppObject*)` — no parameters past the
// receiver, one reference return — so aotArgCount and the row's declared retTi
// state it completely.
bool dg_aot_signature_ok(const Dn2CppInterpDgFtn* c, const Dn2CppTypeInfo* dti)
{
    Dn2CppMetadataHandle<Dn2CppMethodInfo> inv = dg_invoke_row(dti);
    if (inv == nullptr)
        return false;
    if (static_cast<uint32_t>(inv->paramCount) != c->aotArgCount)
        return false;
    // Covariant return, contravariant parameters — the directions a method group
    // conversion is allowed to move in, asked position by position.
    if (!dg_sig_position_ok(c->aotRetType, inv->returnType))
        return false;
    if (c->aotMethod == nullptr)
        return true; // the intrinsic shape; argCount 0, so there are no positions left
    if (c->aotMethod->paramCount != inv->paramCount)
        return false;
    if (((c->aotMethod->attrs ^ inv->attrs) & DN2CPP_MTHA_RETURN_BYREF) != 0
        || c->aotMethod->returnPassType != inv->returnPassType)
        return false;
    for (int32_t i = 0; i < inv->paramCount; i++)
    {
        if (inv->parameters == nullptr || c->aotMethod->parameters == nullptr)
            return false;
        const auto from = inv->parameters[i];
        const auto to = c->aotMethod->parameters[i];
        if (from->passKind != to->passKind || from->passType != to->passType
            || !dg_sig_position_ok(from->paramType, to->paramType))
            return false;
    }
    return true;
}

// The identity a compiled `newobj` of the same method stamps, so a delegate bound here
// equals, hashes with and reports the method of its compiled twin. The base image
// provides intrinsic identities; a metadata binding shares one immortal record per
// method row, and per receiver type where ldvirtftn selected on one.
struct DgIdentityNode
{
    const void* row;
    const Dn2CppTypeInfo* receiver;
    DgIdentityNode* next;
    Dn2CppDelegateMethodIdentity identity;
};
std::atomic<DgIdentityNode*> g_dg_identity_buckets[64];

const Dn2CppDelegateMethodIdentity* dg_aot_identity(const Dn2CppInterpDgFtn* c)
{
    if (c->aotMethod == nullptr && (!c->dispatched || c->intrinsicIdentity == nullptr))
        return c->intrinsicIdentity;
    const Dn2CppTypeInfo* receiver = c->dispatched ? c->boundThis->type : nullptr;
    const void* key = c->aotMethod == nullptr ? c->intrinsicIdentity : c->aotMethod.identity();
    auto& bucket = g_dg_identity_buckets[(reinterpret_cast<uintptr_t>(key) >> 4) % 64];
    DgIdentityNode* head = bucket.load(std::memory_order_acquire);
    for (DgIdentityNode* n = head; n != nullptr; n = n->next)
        if (n->row == key && n->receiver == receiver)
            return &n->identity;
    Dn2CppDelegateMethodIdentity identity{};
    if (c->aotMethod == nullptr)
    {
        identity = *c->intrinsicIdentity;
        identity.virtualBinding = true;
    }
    else
    {
        const Dn2CppMethodInfo row = *c->aotMethod;
        identity = { row.declaringType, row.metadataToken, row.genericParamCount, row.genericArgs,
            c->dispatched, 0, nullptr, 0, nullptr, row.vtableSlot };
        if (c->dispatched)
            dn2cpp_delegate_select_identity(c->aotMethod, c->boundThis, identity);
    }
    auto* node = new DgIdentityNode{ key, receiver, nullptr, identity };
    for (;;)
    {
        node->next = head;
        if (bucket.compare_exchange_weak(head, node, std::memory_order_acq_rel))
            return &node->identity;
        for (DgIdentityNode* n = head; n != nullptr && n != node->next; n = n->next)
            if (n->row == key && n->receiver == receiver)
            {
                delete node;
                return &n->identity;
            }
    }
}

// The patch-side receiver test. A patch method's receiver is arg0 of its frame,
// and what follows a patch call is `ldfld`/`stfld` at a LOADER-ASSIGNED offset of
// the DECLARING type — an offset the receiver does not bound, so on a shorter
// object it is an out-of-range write, not a misread. (dn2cpp_interp_vcall and
// dn2cpp_interp_itfcall already state the receiver's type by re-resolving the
// target down its own patch chain; the non-virtual `call` arm and
// dn2cpp_interp_dgcall need this.)
//
// The rule is receiver_is_a against the declaring patch type-info the loader
// built: strictly stronger than the magic test the virtual mouths run, and it
// needs no magic of its own. A well-formed image pays one pointer compare —
// dn2cpp_typeinfo_assignable answers `st == ti` before probing its cache, and the
// receiver of a patch call is its declaring type in every shape but a base-class
// call from a derived patch type.
bool patch_receiver_ok(const Dn2CppInterpImage* img, uint32_t methodIdx,
    const Dn2CppObject* self)
{
    uint32_t t = img->methods[methodIdx].declTypeIdx;
    if (t >= img->typeCount || img->patchTypes == nullptr || img->patchTypes[t] == nullptr)
        return false;
    return receiver_is_a(img->patchTypes[t], self);
}

const char* const kPatchRecvFail
    = "interp: call receiver is not an instance of the patch method's declaring type";

// The storage kind and type-info a primitive code names; a null type-info means
// the code has no baked form.
MarshalDesc primitive_desc(uint32_t code)
{
    switch (code)
    {
        case kPrimVoid: return { kElemVoid, &dn2cpp_void_type };
        case kPrimBoolean: return { kElemU1, &dn2cpp_bool_type };
        case kPrimChar: return { kElemU2, &dn2cpp_char_type };
        case kPrimSByte: return { kElemI1, &dn2cpp_sbyte_type };
        case kPrimByte: return { kElemU1, &dn2cpp_byte_type };
        case kPrimInt16: return { kElemI2, &dn2cpp_int16_type };
        case kPrimUInt16: return { kElemU2, &dn2cpp_uint16_type };
        case kPrimInt32: return { kElemI4, &dn2cpp_int32_type };
        case kPrimUInt32: return { kElemI4, &dn2cpp_uint32_type };
        case kPrimInt64: return { kElemI8, &dn2cpp_int64_type };
        case kPrimUInt64: return { kElemI8, &dn2cpp_uint64_type };
        case kPrimSingle: return { kElemR4, &dn2cpp_single_type };
        case kPrimDouble: return { kElemR8, &dn2cpp_double_type };
        case kPrimString: return { kElemRef, &dn2cpp_string_type };
        case kPrimIntPtr: return { kElemI, &dn2cpp_intptr_type };
        case kPrimUIntPtr: return { kElemI, &dn2cpp_uintptr_type };
        default: return { kElemVoid, nullptr };
    }
}

uint8_t enum_storage(const Dn2CppTypeInfo* type)
{
    const Dn2CppTypeInfo* underlying = type->enum_underlying();
    for (uint32_t code = kPrimBoolean; code <= kPrimUInt64; code++)
        if (primitive_desc(code).boxType == underlying)
            return primitive_desc(code).kind;
    interp_fail("BPI bind: unsupported enum underlying type");
}

uint32_t storage_width(uint32_t kind)
{
    switch (kind)
    {
        case kElemI1:
        case kElemU1: return 1;
        case kElemI2:
        case kElemU2: return 2;
        case kElemI4:
        case kElemR4: return 4;
        case kElemI8:
        case kElemR8: return 8;
        case kElemI:
        case kElemRef: return sizeof(void*);
        default: interp_fail("interp: bad storage kind");
    }
}

// A value of any other value type lives in a box that its slot alone holds: the payload
// is laid out as compiled code lays the type out, and its address is the managed pointer.
size_t struct_size(const Dn2CppTypeInfo* type)
{
    return static_cast<size_t>(type->instanceSize);
}

Dn2CppObject* new_struct(const Dn2CppTypeInfo* type)
{
    auto* box = static_cast<Dn2CppObject*>(dn2cpp_alloc(sizeof(Dn2CppObject) + struct_size(type)));
    box->type = type;
    return box;
}

Dn2CppObject* box_struct(const Dn2CppTypeInfo* type, const void* payload)
{
    return dn2cpp_box(type, payload, struct_size(type));
}

// The private box for a value a boundary handed over: the box itself when it is already
// one of the value's own type, as invokers and getters return one they made. A boundary
// that boxes as `box` does gives a Nullable<T> as null or as its T.
Dn2CppObject* owned_struct(const Dn2CppTypeInfo* type, Dn2CppObject* o)
{
    if (o != nullptr && o->type == type)
        return o;
    if (dn2cpp_nullable_underlying_ti(type) != nullptr)
        return dn2cpp_rebox_to_nullable(o, dn2cpp_get_type_from_handle(type));
    if (o == nullptr)
        return new_struct(type);
    if (o->type->instanceSize != type->instanceSize)
        interp_fail("interp: a value of another value type");
    return box_struct(type, o + 1);
}

// The same for a value another holder still reads.
Dn2CppObject* copied_struct(const Dn2CppTypeInfo* type, Dn2CppObject* o)
{
    auto* box = owned_struct(type, o);
    return box == o ? box_struct(type, o + 1) : box;
}

template <typename T>
DN2CPP_FORCE_INLINE T read_storage(const void* p)
{
    T x;
    std::memcpy(&x, p, sizeof(x));
    return x;
}

template <typename T>
DN2CPP_FORCE_INLINE void write_storage(void* p, T x)
{
    std::memcpy(p, &x, sizeof(x));
}

// Every typed memory access converts between storage and slots here: loads
// widen to the slot invariants, stores truncate to the storage width.
DN2CPP_FORCE_INLINE Slot load_typed(uint32_t kind, const void* p)
{
    Slot v{};
    switch (kind)
    {
        case kElemI1: v.i = read_storage<int8_t>(p); break;
        case kElemU1: v.i = read_storage<uint8_t>(p); break;
        case kElemI2: v.i = read_storage<int16_t>(p); break;
        case kElemU2: v.i = read_storage<uint16_t>(p); break;
        case kElemI4: v.i = read_storage<int32_t>(p); break;
        case kElemI8: v.i = read_storage<int64_t>(p); break;
        case kElemI: v.i = read_storage<intptr_t>(p); break;
        case kElemR4: v.f = read_storage<float>(p); break;
        case kElemR8: v.f = read_storage<double>(p); break;
        case kElemRef: v.ref = read_storage<void*>(p); break;
        default: interp_fail("interp: bad storage kind");
    }
    return v;
}

DN2CPP_FORCE_INLINE void store_typed(uint32_t kind, void* p, Slot v)
{
    switch (kind)
    {
        case kElemI1:
        case kElemU1: write_storage(p, static_cast<uint8_t>(v.i)); break;
        case kElemI2:
        case kElemU2: write_storage(p, static_cast<uint16_t>(v.i)); break;
        case kElemI4: write_storage(p, static_cast<int32_t>(v.i)); break;
        case kElemI8: write_storage(p, v.i); break;
        case kElemI: write_storage(p, static_cast<intptr_t>(v.i)); break;
        case kElemR4: write_storage(p, static_cast<float>(v.f)); break;
        case kElemR8: write_storage(p, v.f); break;
        case kElemRef:
            dn2cpp_store_release(static_cast<void**>(p), v.ref);
            dn2cpp_gc_write_barrier(p);
            break;
        default: interp_fail("interp: bad storage kind");
    }
}

// How a value of a value type crosses the invoker boundary: a primitive or an enum by
// its storage, any other in the box that holds it.
MarshalDesc value_desc(const Dn2CppTypeInfo* ti)
{
    if ((ti->flags & DN2CPP_TF_ENUM) != 0)
        return { enum_storage(ti), ti };
    for (uint32_t code = kPrimBoolean; (ti->flags & DN2CPP_TF_PRIMITIVE) != 0 && code <= kPrimUIntPtr; code++)
        if (primitive_desc(code).boxType == ti)
            return primitive_desc(code);
    if ((ti->flags & DN2CPP_TF_BYREFLIKE) != 0)
        interp_fail("BPI bind: a by-ref-like value cannot be held by value");
    dn2cpp_require_layout(ti);
    return { kElemStruct, ti };
}

// Decode a signature EntityRef for the invoker/accessor boundary.
// 0xFFFFFFFF (none) is a void return.
MarshalDesc marshal_from_ref(const Dn2CppInterpImage* img, uint32_t ref)
{
    if (ref == DN2CPP_BPI_REF_NONE)
        return { kElemVoid, nullptr };
    switch (DN2CPP_BPI_REF_TAG(ref))
    {
        case DN2CPP_BPI_TAG_PRIM:
        {
            const MarshalDesc d = primitive_desc(DN2CPP_BPI_REF_INDEX(ref));
            if (d.boxType == nullptr)
                interp_fail("BPI bind: unsupported primitive in an import signature");
            return d;
        }
        case DN2CPP_BPI_TAG_IMPORT:
        {
            uint32_t idx = DN2CPP_BPI_REF_INDEX(ref);
            if (idx >= img->importCount)
                interp_fail("BPI bind: signature type import out of bounds");
            // An SZArray type import is always a reference and a by-ref one always
            // a pointer; one over a patch class is bound after patch-type
            // construction, so the marshalling never waits on it.
            if (img->imports[idx].kind == DN2CPP_BPI_IMPORT_TYPE
                && (img->imports[idx].aux0 & (DN2CPP_BPI_TYPE_SZARRAY | DN2CPP_BPI_TYPE_BYREF)) != 0)
            {
                return { static_cast<uint8_t>((img->imports[idx].aux0 & DN2CPP_BPI_TYPE_BYREF) != 0
                    ? kElemPtr : kElemRef), nullptr };
            }
            const Dn2CppTypeInfo* ti = img->bindings[idx].type;
            if (ti == nullptr)
                interp_fail("BPI bind: unresolved type import in a signature");
            if ((ti->flags & DN2CPP_TF_VALUETYPE) == 0)
                return { kElemRef, nullptr };
            // A file patch bakes every value type it names as a reference.
            if (!img->liveTypes)
                interp_fail("BPI bind: value types in import signatures need a later slice");
            return value_desc(ti);
        }
        case DN2CPP_BPI_TAG_PATCH:
            // A class can name itself in fields and method signatures. An emitted image binds
            // its imports before its types exist, and a member of another one can name them.
            if (DN2CPP_BPI_REF_INDEX(ref) >= img->typeCount || (img->operands == nullptr
                    && (img->patchTypes == nullptr || img->patchTypes[DN2CPP_BPI_REF_INDEX(ref)] == nullptr)))
                interp_fail("BPI: unresolved patch type in signature");
            return { kElemRef, nullptr };
        default:
            interp_fail("BPI bind: unsupported signature EntityRef tag");
    }
}

// Forward declarations: the delegate bridge lookups are defined below (next to
// find_itf_trampoline) but bind_method_import resolves a delegate Invoke here.
void* find_dg_thunk(const Dn2CppTypeInfo* dg);
const void* find_dg_invoke_bridge(const Dn2CppTypeInfo* dg);

enum OverloadStatus { kOverloadNone, kOverloadFound, kOverloadAmbiguous };

// Resolves one method import against a single reflected method table (`methods`
// / `count`), among entries matching (name — unless `matchName` is false, for
// constructors —, `paramCount`, `wantStatic`). A --hotupdate-base build stamps a
// `sigShape` on every callable row, so the import's `shape` string picks the exact
// overload — chiefly one instantiation out of the several a generic method emits
// under one name, whose shapes its type arguments lead. A row without the
// exact shape cannot bind. One match resolves, two are ambiguous, and no
// match lets the caller try a base table or report an unresolved import.
OverloadStatus resolve_overload(
    Dn2CppMetadataTable<Dn2CppMethodInfo> methods, int32_t count,
    const char* name, uint32_t nameLen, bool matchName,
    uint32_t paramCount, bool wantStatic,
    const char* shape, uint32_t shapeLen,
    Dn2CppMetadataHandle<Dn2CppMethodInfo>* out, Dn2CppArrayRef* methodArgs = nullptr)
{
    Dn2CppMetadataHandle<Dn2CppMethodInfo> exact = nullptr;
    for (int32_t i = 0; i < count; i++)
    {
        auto mi = methods[i];
        if (mi->genericParamCount > 0 && mi->genericArgs == nullptr)
            continue; // Definition-only rows cannot bind a compiled method import.
        if (mi->paramCount != static_cast<int32_t>(paramCount))
            continue;
        if (((mi->attrs & DN2CPP_MTHA_STATIC) != 0) != wantStatic)
            continue;
        if (matchName && !name_equals(name, nameLen, mi->name))
            continue;
        if (!name_equals(shape, shapeLen, mi->sigShape))
            continue;
        if (methodArgs != nullptr && !dn2cpp_row_args_equal(*mi, methodArgs->length,
                [methodArgs](int32_t j) {
                    return dn2cpp_type_require(reinterpret_cast<Dn2CppType*>(methodArgs->data[j]));
                }))
            continue;
        if (exact != nullptr)
            return kOverloadAmbiguous;
        exact = mi;
    }
    if (exact == nullptr)
        return kOverloadNone;
    *out = exact;
    return kOverloadFound;
}

// Whether a callvirt of the image's code names method import `imp`.
bool callvirt_names_import(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp)
{
    const uint32_t index = static_cast<uint32_t>(&imp - img->imports);
    const uint16_t callvirt = img->regCode ? static_cast<uint16_t>(R_CALLVIRT) : uint16_t{0x6F};
    for (uint32_t i = 0; i < img->insnCount; i++)
    {
        const Dn2CppBpiInsn& insn = img->code[i];
        if (insn.op == callvirt && DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_IMPORT
            && DN2CPP_BPI_REF_INDEX(insn.a) == index)
            return true;
    }
    return false;
}

// The dispatcher a callvirt of a closed generic virtual row enters, or null when
// the row's own body is every receiver's (dn2cpp_gvm_row_dispatched); a `call`
// never enters it. A --hotupdate-base image gives every dispatched row its tables
// carry a non-stripping one (docs/BPI-FORMAT.md), so the refusal guards that
// invariant for an import a callvirt names (scanned only then): binding the row's
// own body would skip every override, and a stripping dispatcher every override
// the image stripped. An import no callvirt names binds null.
void* gvm_row_dispatcher(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp, const Dn2CppMethodInfo& row)
{
    if (!dn2cpp_gvm_row_dispatched(row))
        return nullptr;
    const Dn2CppGvmRowDispatch* d = dn2cpp_gvm_row_dispatch_of(row);
    if (d != nullptr && d->dispatcher != nullptr && !d->strips)
        return d->dispatcher;
    if (callvirt_names_import(img, imp))
        interp_fail("BPI bind: a generic virtual method import has no call-site dispatcher in the base image");
    return nullptr;
}

// The intrinsic table has TWO bind mouths — the exact-match loop below and the
// base-chain walk further down — so the row-to-binding transfer is ONE function
// both call: a field added to IntrinsicImport that a call arm tests cannot then
// reach half the bindings. (Only this row set produces the shapes those tests
// guard; every other bind route leaves both kinds unspecified, which the arms
// refuse.)
void bind_from_intrinsic_row(ImportBinding& b, const IntrinsicImport& ii)
{
    b.callShape = ii.callShape;
    b.fnPtr = ii.fnPtr;
    b.intrinsicDelegate = ii.delegateEntry;
    b.virtualEntry = ii.virtualEntry;
    b.argCount = ii.argCount;
    b.recvKind = ii.recvKind;
    for (uint32_t j = 0; j < kShortImportArgs; j++)
        b.argKinds[j] = ii.argKinds[j];
    // This route resolves no method row, so the row IS the signature statement:
    // `method` stays null and the capture test reads argCount + retType instead,
    // which is exact for the one capturable shape (Dn2CppObject*
    // (*)(Dn2CppObject*)).
    b.retType = ii.retTi;
}

const Dn2CppTypeInfo* patch_metadata_type(const Dn2CppInterpImage* img, uint32_t reference);
const Dn2CppTypeInfo* type_ref_at(const Dn2CppInterpImage* img, uint32_t ref);

[[noreturn]] void unresolved_import(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp, const char* kind)
{
    uint32_t ownerLen, memberLen;
    const char* owner = pool_name(img, img->imports[imp.declTypeImport].nameOff, &ownerLen);
    const char* member = pool_name(img, imp.nameOff, &memberLen);
    interp_fail((std::string("BPI bind: unresolved ") + kind + " import " + std::string(owner, ownerLen)
        + "::" + std::string(member, memberLen) + ", check link.xml or --hotupdate-refs").c_str());
}

// The kind of an import whose operand was still a builder when its image was loaded.
// import_at binds it when it first executes.
constexpr uint32_t kPendingImport = 0x80000000u;

// Whether a method import is the one-argument generic method of this parameter count,
// closed over a reference type, which its return type then is.
bool generic_reference_shape(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp, uint32_t paramCount)
{
    uint32_t shapeLen;
    const char* shape = pool_name(img, imp.sigShapeOff, &shapeLen);
    return shapeLen != 0 && shape[0] == '<' && (imp.aux0 & 0xFFFFu) == paramCount
        && static_cast<uint64_t>(imp.aux1) + paramCount + 1 <= img->localSigCount
        && marshal_from_ref(img, img->localSigs[imp.aux1]).kind == kElemRef;
}

bool is_live_operand(const Dn2CppObject* operand)
{
    return operand->type == &dn2cpp_type_type || operand->type == &dn2cpp_methodinfo_type
        || operand->type == &dn2cpp_runtimeconstructorinfo_type || operand->type == &dn2cpp_fieldinfo_type;
}

// The callable row value type `type` implements an interface method with, null when the image
// keeps none. `copy` tells that the interface's own body runs, on a box of its own.
Dn2CppMetadataHandle<Dn2CppMethodInfo> value_type_implementation(const Dn2CppTypeInfo* type,
    const Dn2CppTypeInfo* itf, int32_t slot, bool* copy)
{
    int32_t count;
    const Dn2CppInterfaceEntry* entries = dn2cpp_type_interfaces(type, &count);
    for (int32_t i = 0; i < count; i++)
    {
        const auto* targets = entries[i].itf == itf ? dn2cpp_aot_interface_method_targets(&entries[i]) : nullptr;
        if (targets == nullptr || targets[slot].declaringType == nullptr)
            continue;
        *copy = targets[slot].declaringType != type;
        const auto table = type->reflection();
        for (int32_t m = 0; !*copy && m < table.methodCount; m++)
            if (const auto row = table.methods[m]; row->metadataToken == targets[slot].metadataToken
                && row->invoker != nullptr && row->fnPtr != nullptr)
                return row;
    }
    return nullptr;
}

// The parameters of an import signature run, after its return.
void marshal_params(const Dn2CppInterpImage* img, ImportBinding& b, const uint32_t* run, uint32_t count)
{
    MarshalDesc* args = b.shortArgs;
    if (count > kShortImportArgs)
    {
        args = static_cast<MarshalDesc*>(dn2cpp_alloc(count * sizeof(MarshalDesc)));
        b.longArgs = args;
        dn2cpp_gc_write_barrier_if_heap(&b.longArgs);
    }
    for (uint32_t j = 0; j < count; j++)
        args[j] = marshal_from_ref(img, run[1 + j]);
}

// Binds a call by address to the value type's own method. False when it has none and the
// call runs on a box of the value: `imp` then names the type that declares the method.
// `bound` is the row an emitted image names by handle, null for a lookup by name.
bool bind_call_by_address(const Dn2CppInterpImage* img, Dn2CppBpiImport& imp, ImportBinding& b,
    Dn2CppArrayRef* methodArgs, Dn2CppMetadataHandle<Dn2CppMethodInfo> bound)
{
    if (!img->regCode)
        interp_fail("BPI bind: a call by address needs register code");
    const Dn2CppTypeInfo* type = img->bindings[imp.declTypeImport].type;
    if (type == nullptr)
        unresolved_import(img, imp, "method");
    if ((type->flags & DN2CPP_TF_VALUETYPE) == 0)
        interp_fail("BPI bind: a call by address on a reference type");
    const uint32_t paramCount = imp.aux0 & 0xFFFFu;
    const bool constrained = (imp.aux0 & DN2CPP_BPI_CALL_CONSTRAINED) != 0;
    if (paramCount > kMaxImportArgs)
        interp_fail("BPI bind: import call arity needs a later slice");
    if (static_cast<uint64_t>(imp.aux1) + paramCount + (constrained ? 2 : 1) > img->localSigCount)
        interp_fail("BPI: import signature run out of bounds");
    const uint32_t* run = img->localSigs + imp.aux1;
    uint32_t nameLen, shapeLen;
    const char* name = pool_name(img, imp.nameOff, &nameLen);
    const char* shape = pool_name(img, imp.sigShapeOff, &shapeLen);

    const Dn2CppTypeInfo* declTi = type;
    if (constrained)
    {
        if (DN2CPP_BPI_REF_TAG(run[1 + paramCount]) != DN2CPP_BPI_TAG_IMPORT)
            interp_fail("BPI: constrained call without a declaring type import");
        declTi = type_ref_at(img, run[1 + paramCount]);
    }
    Dn2CppMetadataHandle<Dn2CppMethodInfo> found = nullptr;
    auto find = [&](const Dn2CppTypeInfo* ti, bool ctor) {
        const auto rows = ti->reflection();
        if (bound != nullptr)
        {
            if (bound->declaringType == ti)
                found = bound;
            for (int32_t i = 0; i < rows.methodCount && found == nullptr && bound->vtableSlot >= 0; i++)
                if (rows.methods[i]->vtableSlot == bound->vtableSlot)
                    found = rows.methods[i];
        }
        else if ((ti->flags & DN2CPP_TF_METADATA_STRIPPED) == 0
            && resolve_overload(ctor ? rows.ctors : rows.methods, ctor ? rows.ctorCount : rows.methodCount,
                name, nameLen, /*matchName*/ !ctor, paramCount, /*wantStatic*/ false, shape, shapeLen,
                &found, methodArgs) == kOverloadAmbiguous)
            interp_fail("BPI bind: ambiguous method import (same-arity overloads share a sigShape)");
    };
    if ((declTi->flags & DN2CPP_TF_INTERFACE) == 0)
    {
        find(type, name_equals(name, nameLen, ".ctor"));
        // A method that hides the one another type declares does not implement it.
        if (declTi != type && found != nullptr
            && (found->ilAttrs & (DN2CPP_MA_VIRTUAL | DN2CPP_MA_NEWSLOT)) != DN2CPP_MA_VIRTUAL)
            found = nullptr;
    }
    else
    {
        find(declTi, false);
        if (found != nullptr)
            found = found->vtableSlot < 0 ? nullptr
                : value_type_implementation(type, declTi, found->vtableSlot, &b.boxCopy);
    }
    if (found == nullptr && constrained)
    {
        b.boxReceiver = type;
        imp.declTypeImport = DN2CPP_BPI_REF_INDEX(run[1 + paramCount]);
        return false;
    }
    // A box would not run a body the image left out either.
    if (found == nullptr || found->invoker == nullptr || found->fnPtr == nullptr)
        unresolved_import(img, imp, "method");
    b.ret = marshal_from_ref(img, run[0]);
    marshal_params(img, b, run, paramCount);
    b.callShape = kShapeInvoker;
    b.fnPtr = found->fnPtr;
    b.invoker = found->invoker;
    b.initializer = found->initializer;
    b.retType = found->returnType;
    b.method = found;
    b.type = type;
    b.byAddress = true;
    return true;
}

// A base image keeps no member of Nullable<T> a call could bind: the interpreter answers
// each one on the value at the address.
bool bind_nullable_member(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp, ImportBinding& b,
    const Dn2CppTypeInfo* type, const char* name, uint32_t nameLen)
{
    static const struct
    {
        const char* name;
        uint8_t member;
    } members[] = {
        { ".ctor", kNullableCtor }, { "get_HasValue", kNullableHasValue }, { "get_Value", kNullableValue },
        { "GetValueOrDefault", kNullableValueOrDefault }, { "ToString", kNullableToString },
        { "GetHashCode", kNullableHashCode }, { "Equals", kNullableEquals },
    };
    const uint32_t paramCount = imp.aux0 & 0xFFFFu;
    for (const auto& member : members)
    {
        if (!name_equals(name, nameLen, member.name))
            continue;
        if (static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
            interp_fail("BPI: import signature run out of bounds");
        const uint32_t* run = img->localSigs + imp.aux1;
        b.ret = marshal_from_ref(img, run[0]);
        marshal_params(img, b, run, paramCount);
        b.callShape = kShapeNullable;
        b.nullableMember = member.member;
        b.type = type;
        b.isCtor = member.member == kNullableCtor;
        return true;
    }
    return false;
}

void bind_method_import(const Dn2CppInterpImage* img, Dn2CppBpiImport imp, ImportBinding& b,
    const Dn2CppILBindings* links, Dn2CppArrayRef* recipe)
{
    uint32_t nameLen, shapeLen;
    const char* name = pool_name(img, imp.nameOff, &nameLen);
    const char* shape = pool_name(img, imp.sigShapeOff, &shapeLen);
    if (imp.declTypeImport >= img->importCount)
        interp_fail("BPI: method import has no declaring type");

    uint32_t paramCount = imp.aux0 & 0xFFFFu;
    bool isInstance = (imp.aux0 & 0x10000u) != 0;
    b.argCount = paramCount;
    b.isInstance = isInstance;
    b.vtableSlot = -1;
    // Only the intrinsic table below yields the guarded shapes, so every other
    // route leaves the receiver kind and the argument kinds unspecified — which
    // the call arms refuse.
    b.recvKind = kRecvUnspecified;
    for (uint32_t j = 0; j < kShortImportArgs; j++)
        b.argKinds[j] = kArgUnspecified;

    // An emitted image holds the handle of the row, so nothing is looked up by name.
    const bool live = links != nullptr && links->emitted != nullptr;
    const Dn2CppMetadataHandle<Dn2CppMethodInfo> bound = live
        ? reinterpret_cast<Dn2CppMethodRef*>(recipe)->method : nullptr;
    if (live)
    {
        const auto row = bound.operator->();
        const PatchTarget target = row_target(*bound);
        if (target.img != nullptr)
        {
            b.callShape = kShapeEmitted;
            b.fnPtr = row->fnPtr;
            b.invoker = row->invoker;
            b.retType = row->returnType;
            b.method = bound;
            b.type = row->declaringType;
            b.isCtor = name_equals(name, nameLen, ".ctor");
            return;
        }
    }
    if (img->liveTypes
        && ((imp.aux0 & DN2CPP_BPI_CALL_BY_ADDRESS) != 0 || name_equals(name, nameLen, ".ctor")))
    {
        const Dn2CppTypeInfo* owner = img->bindings[imp.declTypeImport].type;
        if (owner != nullptr && dn2cpp_nullable_underlying_ti(owner) != nullptr
            && bind_nullable_member(img, imp, b, owner, name, nameLen))
            return;
    }
    // Resolve scoped arguments once, even if a name-matching AOT body exists.
    auto* methodArgs = recipe == nullptr || live ? nullptr : links->arguments(recipe, 0);
    if ((imp.aux0 & DN2CPP_BPI_CALL_BY_ADDRESS) != 0 && bind_call_by_address(img, imp, b, methodArgs, bound))
        return;
    const Dn2CppBpiImport& declImp = img->imports[imp.declTypeImport];
    uint32_t declLen;
    const char* declName = pool_name(img, declImp.nameOff, &declLen);

    // 1. The intrinsic import table (exact type + name + staticness + sigShape
    // match). For Object's virtual members a call and a callvirt differ, which it cannot say.
    const bool answered = live && (bound->attrs & DN2CPP_MTHA_METAANSWER) != 0;
    for (const IntrinsicImport& ii : g_intrinsicImports)
    {
        if (ii.isInstance == isInstance && (!ii.inMemory || links != nullptr)
            && name_equals(declName, declLen, ii.type) && name_equals(name, nameLen, ii.method)
            && (ii.sigShape != nullptr ? name_equals(shape, shapeLen, ii.sigShape)
                                       : generic_reference_shape(img, imp, ii.argCount)))
        {
            if (answered && (bound->ilAttrs & DN2CPP_MA_VIRTUAL) != 0)
            {
                // Its answer tells `call` from `callvirt`; a delegate still captures these entries.
                b.intrinsicDelegate = ii.delegateEntry;
                b.virtualEntry = ii.virtualEntry;
                break;
            }
            bind_from_intrinsic_row(b, ii);
            // A delegate over a static one runs the method's row, where the base image has it.
            const auto* owner = img->bindings[imp.declTypeImport].type;
            if (live && !isInstance && bound->invoker != nullptr)
                b.method = bound;
            else if (links != nullptr && !isInstance && owner != nullptr
                && (owner->flags & DN2CPP_TF_METADATA_STRIPPED) == 0)
                resolve_overload(owner->reflection().methods, owner->reflection().methodCount, name, nameLen,
                    /*matchName*/ true, paramCount, /*wantStatic*/ true, shape, shapeLen, &b.method);
            return;
        }
    }

    // 2. The declaring type's emitted reflection metadata: `.ctor` against the
    // type's own ctors table, anything else against the method tables up the
    // base chain — matched by name + parameter count + staticness, then
    // disambiguated by full sigShape (resolve_overload) so same-(name, arity)
    // overloads — chiefly a generic method's several same-named instantiations —
    // bind to the exact one; a genuine tie (or no shape match) is rejected.
    const Dn2CppTypeInfo* declTi = img->bindings[imp.declTypeImport].type;
    if (live && declTi == nullptr)
        declTi = bound->declaringType;
    if (declTi == nullptr)
        unresolved_import(img, imp, "method");
    if (live && (bound->attrs & DN2CPP_MTHA_CONTEXTARG) != 0)
        b.context = dn2cpp_invoke_context_arg(bound->declaringType, declTi);
    if (answered)
    {
        const Dn2CppAnsweredMember member = dn2cpp_answered_member(bound.native());
        if (member.dispatch == nullptr || static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
            unresolved_import(img, imp, "method");
        const uint32_t* run = img->localSigs + imp.aux1;
        b.ret = marshal_from_ref(img, run[0]);
        marshal_params(img, b, run, paramCount);
        b.callShape = kShapeInvoker;
        b.invoker = reinterpret_cast<void*>(&invoke_answered_member);
        if (bound->genericArgs != nullptr)
        {
            b.invoker = reinterpret_cast<void*>(&invoke_answered_generic);
            b.context = reinterpret_cast<Dn2CppObject*>(const_cast<const Dn2CppTypeInfo**>(bound->genericArgs));
        }
        b.fnPtr = reinterpret_cast<void*>(member.body);
        b.gvmDispatcher = reinterpret_cast<void*>(member.dispatch);
        b.retType = bound->returnType;
        b.method = bound;
        b.type = declTi;
        return;
    }
    auto select = [&](Dn2CppMetadataTable<Dn2CppMethodInfo> rows, int32_t count, bool matchName, bool wantStatic,
        Dn2CppMetadataHandle<Dn2CppMethodInfo>* out, Dn2CppArrayRef* arguments = nullptr) {
        if (!live)
            return resolve_overload(rows, count, name, nameLen, matchName, paramCount, wantStatic,
                shape, shapeLen, out, arguments);
        *out = bound;
        return kOverloadFound;
    };

    // An interface-typed callvirt (the declaring type is a base-image
    // interface): the concrete implementation is resolved from the receiver's
    // interface-dispatch map at run time, so the binding records the interface
    // type-info + method slot + the interface method's invoker (a --hotupdate-base
    // build emits it signature-only). Dispatch reuses the invoker arm. A generic
    // virtual row has no slot: a callvirt enters its dispatcher instead, whose C++
    // signature is the row's, so the row's invoker calls it. A `call` dispatches
    // neither way: it runs the row's own body, the interface's default one.
    if ((declTi->flags & DN2CPP_TF_INTERFACE) != 0)
    {
        if (!isInstance)
            interp_fail("BPI bind: static interface method imports need a later slice");
        Dn2CppMetadataHandle<Dn2CppMethodInfo> im = nullptr;
        if (select(declTi->reflection().methods, declTi->reflection().methodCount, /*matchName*/ true,
                /*wantStatic*/ false, &im, methodArgs) == kOverloadAmbiguous)
            interp_fail("BPI bind: ambiguous interface method import (same-arity overloads share a sigShape)");
        // A row without an invoker is unresolved whatever its dispatcher.
        void* gvm = im != nullptr && im->invoker != nullptr ? gvm_row_dispatcher(img, imp, *im) : nullptr;
        if (im == nullptr || im->invoker == nullptr || (im->vtableSlot < 0 && gvm == nullptr))
            unresolved_import(img, imp, "interface method");
        if (paramCount > kMaxImportArgs)
            interp_fail("BPI bind: import call arity needs a later slice");
        if (static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
            interp_fail("BPI: import signature run out of bounds");
        const uint32_t* run = img->localSigs + imp.aux1;
        b.ret = marshal_from_ref(img, run[0]);
        marshal_params(img, b, run, paramCount);
        b.callShape = kShapeInvoker;
        b.invoker = im->invoker;
        b.retType = im->returnType;
        b.method = im;
        b.type = declTi;          // the interface type-info (resolve_interface key)
        b.fnPtr = im->fnPtr;      // what a `call` runs; null on an abstract row
        if (gvm != nullptr)
        {
            b.gvmDispatcher = gvm;
            return;
        }
        b.vtableSlot = im->vtableSlot; // the interface method slot
        b.isInterface = true;
        return;
    }

    // A delegate Invoke (the declaring type is a base-image delegate): route
    // through the pre-emitted M2N invoke bridge keyed by the delegate type-info,
    // which unpacks the argument slots and dispatches through the delegate's own
    // emitted invoker (walking the multicast chain, landing each f_method on an
    // interpreted thunk or an AOT method). The receiver is the delegate, so the
    // dispatch reads no reflection metadata on the delegate type.
    if ((declTi->flags & DN2CPP_TF_DELEGATE) != 0 && name_equals(name, nameLen, "Invoke"))
    {
        if (!isInstance)
            interp_fail("BPI bind: a delegate Invoke import must be an instance member");
        if (paramCount > kMaxImportArgs)
            interp_fail("BPI bind: delegate Invoke arity needs a later slice");
        const void* bridge = find_dg_invoke_bridge(declTi);
        if (bridge == nullptr)
            interp_fail("BPI bind: no delegate invoke bridge (Invoke signature outside the bridged surface)");
        b.callShape = kShapeDelegateInvoke;
        if (links != nullptr)
            b.method = dg_invoke_row(declTi);
        b.fnPtr = const_cast<void*>(bridge);
        b.type = declTi;
        return;
    }

    bool isCtor = name_equals(name, nameLen, ".ctor");
    Dn2CppMetadataHandle<Dn2CppMethodInfo> found = nullptr;
    if (isCtor)
    {
        if (!isInstance)
            interp_fail("BPI bind: a constructor import must be an instance member");
        // Exception subclasses run their reached ctor after prefix allocation.
        // Exact AggregateException imports initialize the shared collection prefix;
        // ordinary opaque exception imports retain positional message/inner seeding.
        if (type_is_exception(declTi))
        {
            if (paramCount > kMaxImportArgs)
                interp_fail("BPI bind: import call arity needs a later slice");
            if (static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
                interp_fail("BPI: import signature run out of bounds");
            const uint32_t* run = img->localSigs + imp.aux1;
            marshal_params(img, b, run, paramCount);
            b.excMsgArg = -1;
            b.excInnerArg = -1;
            b.excArrayArg = -1;
            // A parameter is a plain (string) message.
            auto isStringParam = [&](uint32_t j) {
                return DN2CPP_BPI_REF_TAG(run[1 + j]) == DN2CPP_BPI_TAG_PRIM
                    && DN2CPP_BPI_REF_INDEX(run[1 + j]) == kPrimString;
            };
            // A parameter is an Exception (the innerException) — a resolved
            // type import whose base chain reaches System.Exception.
            auto isExceptionParam = [&](uint32_t j) {
                uint32_t r = run[1 + j];
                if (DN2CPP_BPI_REF_TAG(r) != DN2CPP_BPI_TAG_IMPORT
                    || DN2CPP_BPI_REF_INDEX(r) >= img->importCount)
                    return false;
                const Dn2CppTypeInfo* it = img->bindings[DN2CPP_BPI_REF_INDEX(r)].type;
                return it != nullptr && type_is_exception(it);
            };
            if (declTi == &dn2cpp_aggregate_exception_type)
            {
                auto isExceptionArrayParam = [&](uint32_t j) {
                    uint32_t r = run[1 + j];
                    if (DN2CPP_BPI_REF_TAG(r) != DN2CPP_BPI_TAG_IMPORT
                        || DN2CPP_BPI_REF_INDEX(r) >= img->importCount)
                        return false;
                    const Dn2CppBpiImport& array = img->imports[DN2CPP_BPI_REF_INDEX(r)];
                    if (array.kind != DN2CPP_BPI_IMPORT_TYPE || (array.aux0 & 1u) == 0
                        || DN2CPP_BPI_REF_TAG(array.aux1) != DN2CPP_BPI_TAG_IMPORT
                        || DN2CPP_BPI_REF_INDEX(array.aux1) >= img->importCount)
                        return false;
                    // Array handles can bind after methods; classify by the element
                    // import instead of requiring an already-published array handle.
                    uint32_t element = DN2CPP_BPI_REF_INDEX(array.aux1);
                    return img->imports[element].kind == DN2CPP_BPI_IMPORT_TYPE
                        && img->bindings[element].type == &dn2cpp_exception_type;
                };
                if (paramCount == 1 && isStringParam(0))
                    b.excMsgArg = 0;
                else if (paramCount == 1 && isExceptionArrayParam(0))
                    b.excArrayArg = 0;
                else if (paramCount == 2 && isStringParam(0) && isExceptionParam(1))
                {
                    b.excMsgArg = 0;
                    b.excInnerArg = 1;
                }
                else if (paramCount == 2 && isStringParam(0) && isExceptionArrayParam(1))
                {
                    b.excMsgArg = 0;
                    b.excArrayArg = 1;
                }
                else if (paramCount != 0)
                    interp_fail("BPI bind: AggregateException constructor requires a default, message, single-exception or Exception[] shape");
                b.aggregateCtor = true;
            }
            else
            {
                // Mirror Compilation.ExceptionMessageArgIndex /
                // ExceptionInnerArgIndex exactly (Compilation.cs): (string),
                // (string, Exception), (TCode, string), (TCode, string, Exception)
                // — TCode being a lead param that is neither string nor Exception
                // (e.g. ZlibException's (ZlibResult, string)).
                if (paramCount == 1 && isStringParam(0))
                {
                    b.excMsgArg = 0;
                }
                else if (paramCount == 2 && isStringParam(0) && isExceptionParam(1))
                {
                    b.excMsgArg = 0;
                    b.excInnerArg = 1;
                }
                else if (paramCount == 2 && !isStringParam(0) && !isExceptionParam(0)
                    && isStringParam(1))
                {
                    b.excMsgArg = 1;
                }
                else if (paramCount == 3 && !isStringParam(0) && !isExceptionParam(0)
                    && isStringParam(1) && isExceptionParam(2))
                {
                    b.excMsgArg = 1;
                    b.excInnerArg = 2;
                }
            }
            // Resolve the real ctor body when the base build reached it (a
            // non-opaque derived exception's ctor with its own field writes).
            // Ambiguity is rejected identically to the normal ctor path; a
            // Ordinary opaque or unavailable ctors retain seed-only behavior;
            // aggregate constructors use their initializer or require a real body.
            Dn2CppMetadataHandle<Dn2CppMethodInfo> exFound = nullptr;
            if (select(declTi->reflection().ctors, declTi->reflection().ctorCount, /*matchName*/ false,
                    /*wantStatic*/ false, &exFound) == kOverloadAmbiguous)
                interp_fail("BPI bind: ambiguous constructor import (same-arity overloads share a sigShape)");
            if (exFound != nullptr && (exFound->constructorBinding & DN2CPP_MTHB_OWN_OBJECT) != 0)
                b.gvmDispatcher = exFound->fnPtr;
            else if (exFound != nullptr && exFound->fnPtr != nullptr && exFound->invoker != nullptr)
            {
                b.fnPtr = exFound->fnPtr;
                b.invoker = exFound->invoker;
                b.initializer = exFound->initializer;
            }
            // A missing derived aggregate ctor cannot recover its collection from
            // positional seeds. Refuse instead of publishing an empty aggregate.
            if (declTi != &dn2cpp_aggregate_exception_type
                && dn2cpp_is_aggregate_exception_type(declTi) && b.fnPtr == nullptr)
                interp_fail("BPI bind: derived AggregateException constructor body was not compiled into the base image");
            b.callShape = kShapeExceptionNew;
            b.type = declTi;
            b.isCtor = true;
            return;
        }
        if ((declTi->flags & DN2CPP_TF_INTERFACE) != 0
            || ((declTi->flags & DN2CPP_TF_VALUETYPE) != 0 && !img->liveTypes))
            interp_fail("BPI bind: newobj target is not a constructible reference type");
        if (select(declTi->reflection().ctors, declTi->reflection().ctorCount, /*matchName*/ false,
                /*wantStatic*/ false, &found) == kOverloadAmbiguous)
            interp_fail("BPI bind: ambiguous constructor import (same-arity overloads share a sigShape)");
    }
    else
    {
        if (links == nullptr && isInstance && (declTi->flags & DN2CPP_TF_VALUETYPE) != 0 && b.boxReceiver == nullptr)
            interp_fail("BPI bind: an instance method of a value type needs a call by address");
        for (const Dn2CppTypeInfo* ti = declTi; ti != nullptr && found == nullptr; ti = ti->base)
        {
            // A stripped declaration may hide a different inherited member.
            if ((ti->flags & DN2CPP_TF_METADATA_STRIPPED) != 0)
                break;
            if (select(ti->reflection().methods, ti->reflection().methodCount, /*matchName*/ true,
                    /*wantStatic*/ !isInstance, &found, methodArgs) == kOverloadAmbiguous)
                interp_fail("BPI bind: ambiguous method import (same-arity overloads share a sigShape)");
        }
        // Object-inherited intrinsics imported through a DERIVED declaring type:
        // Roslyn stamps a non-virtual `base.ToString()` against the nearest
        // override at or above the base type, which the exact-name loop above
        // misses, and a registry-bound BCL declaring type carries no emitted
        // method table for the metadata walk to hit. So mirror that walk over the
        // intrinsic table — each instance row at every base type-info's name, then
        // at System.Object, the IMPLICIT root every reference-type chain inherits
        // GetType/ToString from without materializing a node for it. Emitted
        // metadata stays first: a real body wins over the uniform dispatcher.
        if (found == nullptr && isInstance)
        {
            auto bindIntrinsic = [&](const char* typeName) {
                for (const IntrinsicImport& ii : g_intrinsicImports)
                {
                    if (ii.isInstance && (!ii.inMemory || links != nullptr) && std::strcmp(typeName, ii.type) == 0
                        && name_equals(name, nameLen, ii.method)
                        && name_equals(shape, shapeLen, ii.sigShape))
                    {
                        // The SECOND mouth of the intrinsic table, and the
                        // reason the transfer is a shared function: the call
                        // arms refuse an unspecified kind, so a row bound here
                        // without one would fail every legitimate call. The
                        // kinds stay the ROW's, not the derived declaring
                        // type's — a derived exception binding
                        // System.Exception's get_Message wants kRecvException,
                        // which its own base chain satisfies.
                        bind_from_intrinsic_row(b, ii);
                        return true;
                    }
                }
                return false;
            };
            for (const Dn2CppTypeInfo* ti = declTi->base; ti != nullptr; ti = ti->base)
            {
                if (ti->name != nullptr && bindIntrinsic(ti->name))
                    return;
            }
            if (bindIntrinsic("System.Object"))
                return;
        }
    }
    if (methodArgs != nullptr && !isCtor && (found == nullptr || found->invoker == nullptr || found->fnPtr == nullptr))
    {
        auto selected = links->method(declTi, name, static_cast<int32_t>(nameLen), methodArgs);
        if (selected != nullptr)
        {
            if (isInstance != ((selected->attrs & DN2CPP_MTHA_STATIC) == 0)
                || selected->paramCount != static_cast<int32_t>(paramCount)
                || (selected->sigShape != nullptr && !name_equals(shape, shapeLen, selected->sigShape)))
                interp_fail("RunIL: closed method ABI mismatch");
            if (selected->sigShape == nullptr)
            {
                // A shared AOT row has no pre-baked closed shape. Its
                // MethodSpec has already fixed the definition and arguments.
                if (static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
                    interp_fail("BPI: import signature run out of bounds");
                const auto* run = img->localSigs + imp.aux1;
                auto matches = [&](uint32_t ref, const Dn2CppTypeInfo* expected, const Dn2CppTypeInfo* referent) {
                    if (ref == DN2CPP_BPI_REF_NONE)
                        return expected == &dn2cpp_void_type;
                    const auto* type = patch_metadata_type(img, ref);
                    return dn2cpp_signature_kind(type) == 0 ? type == expected : type->elementType == referent;
                };
                if (!matches(run[0], selected->returnType, selected->returnPassType))
                    interp_fail("RunIL: closed method return type mismatch");
                for (uint32_t i = 0; i < paramCount; ++i)
                    if (!matches(run[1 + i], selected->parameters[i]->paramType, selected->parameters[i]->passType))
                        interp_fail("RunIL: closed method parameter type mismatch");
            }
            found = selected;
        }
    }
    if (links != nullptr && found != nullptr && (found->invoker == nullptr || found->fnPtr == nullptr)
        && dn2cpp_il_fallback != nullptr)
        if (auto body = dn2cpp_il_fallback->body(found))
            found = body;
    // Abstract rows keep a signature-only invoker for receiver-slot or GVM dispatch.
    if (found == nullptr || found->invoker == nullptr
        || (found->fnPtr == nullptr && (isCtor || (found->ilAttrs & DN2CPP_MA_ABSTRACT) == 0)))
        unresolved_import(img, imp, "method");

    // The [return, params...] signature run drives argument boxing and result
    // unboxing across the invoker-thunk boundary.
    if (paramCount > kMaxImportArgs)
        interp_fail("BPI bind: import call arity needs a later slice");
    if (static_cast<uint64_t>(imp.aux1) + paramCount + 1 > img->localSigCount)
        interp_fail("BPI: import signature run out of bounds");
    const uint32_t* run = img->localSigs + imp.aux1;
    b.ret = marshal_from_ref(img, run[0]);
    marshal_params(img, b, run, paramCount);

    // A bodiless instance row can dispatch through its slot or GVM. Non-virtual
    // calls still refuse the missing body in throw_call_without_body.
    void* gvm = isCtor ? nullptr : gvm_row_dispatcher(img, imp, *found);
    if (found->fnPtr == nullptr && gvm == nullptr
        && (!isInstance || found->vtableSlot < 0))
        unresolved_import(img, imp, "method");

    // An instance method of a value type takes its receiver by address, which a call
    // without one cannot give; a constructor here makes the value it then receives.
    b.callShape = isInstance && !isCtor && (declTi->flags & DN2CPP_TF_VALUETYPE) != 0
        ? kShapeDelegateTarget : kShapeInvoker;
    b.fnPtr = found->fnPtr;
    b.invoker = found->invoker;
    b.initializer = found->initializer;
    b.retType = found->returnType;
    b.method = found;
    b.type = declTi;
    b.isCtor = isCtor;
    b.allocationUnsupported = isCtor && dn2cpp_allocation_unsupported(declTi);
    // The contextual invoker dispatches its own overrides. A native
    // vtable slot can never be used as a PatchMethodContext.
    b.vtableSlot = b.invoker == reinterpret_cast<void*>(&invoke_patch_method) ? -1 : found->vtableSlot;
    b.gvmDispatcher = gvm;
    // A body that settles its own object serves a newobj or a callvirt, and no call of
    // an object that exists.
    if ((found->constructorBinding & DN2CPP_MTHB_OWN_OBJECT) != 0)
    {
        b.gvmDispatcher = b.fnPtr;
        b.fnPtr = nullptr;
        b.vtableSlot = -1;
    }
}

// Field import: resolved to the declaring type's Dn2CppFieldInfo entry (base
// chain walked; fields are unique by name). The bound accessor thunks carry
// the instance offset / static address / lazy-cctor guard, so the binding
// holds no separate storage location.
void bind_field_import(const Dn2CppInterpImage* img, const Dn2CppBpiImport& imp, ImportBinding& b,
    const Dn2CppFieldRef* live = nullptr)
{
    uint32_t nameLen;
    const char* name = pool_name(img, imp.nameOff, &nameLen);
    if (imp.declTypeImport >= img->importCount)
        interp_fail("BPI: field import has no declaring type");
    const Dn2CppTypeInfo* declTi = img->bindings[imp.declTypeImport].type;
    if (declTi == nullptr && live == nullptr)
        unresolved_import(img, imp, "field");
    Dn2CppMetadataHandle<Dn2CppFieldInfo> found = live != nullptr ? live->field : nullptr;
    for (const Dn2CppTypeInfo* ti = declTi; ti != nullptr && found == nullptr; ti = ti->base)
    {
        if ((ti->flags & DN2CPP_TF_METADATA_STRIPPED) != 0)
            unresolved_import(img, imp, "field");
        for (int32_t i = 0; i < ti->reflection().fieldCount; i++)
        {
            if (name_equals(name, nameLen, ti->reflection().fields[i]->name))
            {
                found = ti->reflection().fields[i];
                break;
            }
        }
    }
    if (found == nullptr)
        unresolved_import(img, imp, "field");
    b.field = found;
    b.fieldVal = marshal_from_ref(img, imp.aux1);
    if (b.fieldVal.kind == kElemVoid || b.fieldVal.kind == kElemPtr)
        interp_fail("BPI bind: field import carries no value type reference");
}

// The storage kind of one patch field, decided at load from its baked type
// reference: fixes the width/alignment the loader lays the field out with.
uint8_t patch_field_kind(const Dn2CppInterpImage* img, uint32_t typeRef)
{
    // A field can name a patch class that is not constructed yet.
    if (DN2CPP_BPI_REF_TAG(typeRef) == DN2CPP_BPI_TAG_PATCH)
        return kElemRef;
    const uint8_t kind = marshal_from_ref(img, typeRef).kind;
    if (kind == kElemVoid || kind == kElemPtr)
        interp_fail("BPI: patch field carries no value type reference");
    return kind;
}

// Binds each SZArray and by-ref type import (aux1 = the element type's EntityRef) to
// the runtime's one type-info for that type, so an array allocated here has the
// type an AOT allocation gets. An element precedes the type over it in the table, so
// one pass reaches every nesting depth. Member binding needs the types over
// base-image elements; those over patch classes wait for patch-type construction.
void bind_array_imports(Dn2CppInterpImage* img, bool patchTypesBuilt)
{
    for (uint32_t i = 0; i < img->importCount; i++)
    {
        const Dn2CppBpiImport& imp = img->imports[i];
        if (imp.kind != DN2CPP_BPI_IMPORT_TYPE
            || (imp.aux0 & (DN2CPP_BPI_TYPE_SZARRAY | DN2CPP_BPI_TYPE_BYREF)) == 0)
            continue;
        const bool byRef = (imp.aux0 & DN2CPP_BPI_TYPE_BYREF) != 0;
        if (img->bindings[i].type != nullptr)
        {
            if (!byRef && (img->bindings[i].type->flags & DN2CPP_TF_ARRAY) == 0)
                interp_fail("BPI bind: an array type name resolved to a non-array type");
            continue;
        }
        const uint32_t index = DN2CPP_BPI_REF_INDEX(imp.aux1);
        const Dn2CppTypeInfo* el = nullptr;
        switch (DN2CPP_BPI_REF_TAG(imp.aux1))
        {
            case DN2CPP_BPI_TAG_PRIM:
                el = primitive_desc(index).boxType;
                if (el == nullptr || index == kPrimVoid)
                    interp_fail("BPI bind: unsupported array element primitive");
                break;
            case DN2CPP_BPI_TAG_IMPORT:
                if (index >= img->importCount)
                    interp_fail("BPI: array element import out of bounds");
                el = img->bindings[index].type;
                if (!byRef && el != nullptr && (el->flags & DN2CPP_TF_VALUETYPE) != 0 && !img->liveTypes)
                    interp_fail("BPI bind: value-type array elements need a later slice");
                break;
            case DN2CPP_BPI_TAG_PATCH:
                if (index >= img->typeCount)
                    interp_fail("BPI: array element patch type out of bounds");
                el = img->patchTypes == nullptr ? nullptr : img->patchTypes[index];
                break;
            default:
                interp_fail("BPI: unsupported array element reference");
        }
        if (el != nullptr)
            dn2cpp_gc_store_ref(&img->bindings[i].type,
                byRef ? dn2cpp_compound_type(2, 0, &el, 1) : dn2cpp_array_ti(el, 1));
        else if (patchTypesBuilt)
            interp_fail(byRef ? "BPI bind: unresolved by-ref element type (not in the base image)"
                              : "BPI bind: unresolved array element type (not in the base image)");
    }
}

// Reads the ItfDesc header at `off` — { u32 itfCount; ItfEntry[] } — returning
// a pointer to the first ItfEntry and the entry count. Bounds-checked; each
// ItfEntry is variable-length ({ u32 itfImport; u32 fullSlotCount; u32
// implCount; { u32 slot; u32 patchMethodIdx }[implCount] }) and walked by the
// callers.
const uint8_t* itfdesc_at(const Dn2CppInterpImage* img, uint32_t off, uint32_t* itfCountOut)
{
    if (img->itfdesc == nullptr || off % 4 != 0
        || static_cast<uint64_t>(off) + 4 > img->itfdescLen)
        interp_fail("BPI: interface description out of bounds");
    uint32_t itfCount;
    std::memcpy(&itfCount, img->itfdesc + off, 4);
    *itfCountOut = itfCount;
    return img->itfdesc + off + 4;
}

// Finds the pre-emitted N2M interface trampoline for (interface, slot) in the
// registration table, or null when none is registered (a signature outside the
// bridged marshalling surface — the load fails loudly at the call site).
const void* find_itf_trampoline(const Dn2CppTypeInfo* itf, uint32_t slot)
{
    for (int32_t r = 0; r < dn2cpp_n2m_itf_trampoline_count; r++)
    {
        if (dn2cpp_n2m_itf_trampolines[r].itf == itf
            && dn2cpp_n2m_itf_trampolines[r].slot == static_cast<int32_t>(slot))
            return dn2cpp_n2m_itf_trampolines[r].fn;
    }
    return nullptr;
}

// The pre-emitted delegate thunk (the AOT-ABI f_method a patch method bound into
// this delegate uses) and the M2N invoke bridge (an interpreted Invoke's entry
// into the delegate's emitted invoker) for a delegate type, or null when the
// delegate's Invoke signature is outside the bridged marshalling surface.
void* find_dg_thunk(const Dn2CppTypeInfo* dg)
{
    for (int32_t r = 0; r < dn2cpp_n2m_delegate_thunk_count; r++)
        if (dn2cpp_n2m_delegate_thunks[r].dg == dg)
            return const_cast<void*>(dn2cpp_n2m_delegate_thunks[r].fn);
    return nullptr;
}

const void* find_dg_invoke_bridge(const Dn2CppTypeInfo* dg)
{
    for (int32_t r = 0; r < dn2cpp_dg_invoke_bridge_count; r++)
        if (dn2cpp_dg_invoke_bridges[r].dg == dg)
            return dn2cpp_dg_invoke_bridges[r].fn;
    return nullptr;
}

const Dn2CppInterfaceMethodTarget* patch_interface_method_targets(
    const Dn2CppTypeInfo* receiver, const Dn2CppInterfaceEntry* row)
{
    for (const auto* level = receiver; level != nullptr && (level->flags & DN2CPP_TF_PATCH) != 0;
         level = level->base)
    {
        const auto* interpreted = static_cast<const InterpTypeInfo*>(level);
        if (interpreted->interfaceMethodTargets == nullptr)
            continue;
        int32_t index = dn2cpp_interface_table_index(row, level->interfaces, level->interfaceCount);
        if (index >= 0)
            return interpreted->interfaceMethodTargets[index];
    }
    return dn2cpp_aot_interface_method_targets(row);
}

// The interpreted method an interface call runs on `receiver`. An implementation that is
// itself virtual is overridden without a new map, so its class slot has the last word.
PatchTarget interface_target(const Dn2CppTypeInfo* receiver, const Dn2CppTypeInfo* itf, uint32_t slot)
{
    for (const auto* level = try_interp_type_info(receiver); level != nullptr; level = try_interp_type_info(level->base))
        for (int32_t i = 0; i < level->interfaceCount; i++)
        {
            if (level->interfaces[i].itf != itf || level->interfaces[i].slots == nullptr)
                continue;
            const auto* targets = patch_interface_method_targets(level, &level->interfaces[i]);
            if (targets == nullptr || targets[slot].method == nullptr)
                return {};
            const PatchTarget target = row_target(*targets[slot].method);
            if (target.img == nullptr)
                return {};
            const int32_t classSlot = method_slot(target);
            return classSlot < 0 ? target : virtual_target(receiver, static_cast<uint32_t>(classSlot));
        }
    return {};
}

// The image registers a row for every instance member of an interface it can dispatch.
int32_t interface_slot_count(const Dn2CppTypeInfo* itf)
{
    int32_t count = 0;
    for (int32_t r = 0; r < dn2cpp_n2m_itf_trampoline_count; r++)
        if (dn2cpp_n2m_itf_trampolines[r].itf == itf)
            count = std::max(count, dn2cpp_n2m_itf_trampolines[r].slot + 1);
    return count;
}

// The canonical form through which shared code dispatches a generic interface, or null.
const Dn2CppTypeInfo* shared_form(const Dn2CppTypeInfo* itf)
{
    for (int32_t r = 0; r < dn2cpp_n2m_itf_trampoline_count; r++)
        if (dn2cpp_n2m_itf_trampolines[r].itf == itf && dn2cpp_n2m_itf_trampolines[r].slot < 0)
            return static_cast<const Dn2CppTypeInfo*>(dn2cpp_n2m_itf_trampolines[r].fn);
    return nullptr;
}

// Fills the slots of a shared form that a type implements twice, whose callers cannot say
// which of its interfaces they mean. A struct result can take the place of the receiver, so
// the message names no type.
[[noreturn]] void ambiguous_shared_form()
{
    dn2cpp_throw_not_supported_msg("Shared generic code cannot call an emitted type through "
        "an interface it implements with several type arguments");
}

// Fills an interface slot an interpreted type inherits without a body the image kept.
[[noreturn]] void missing_interface_body()
{
    dn2cpp_throw_not_supported_msg("The image keeps no body for an interface member that an "
        "interpreted type inherits, check link.xml");
}

const Dn2CppBpiMethodMetadata* method_metadata(const Dn2CppInterpImage* img, uint32_t methodIdx)
{
    for (uint32_t i = 0; i < img->methodMetadataCount; i++)
        if (img->methodMetadata[i].methodIdx == methodIdx)
            return &img->methodMetadata[i];
    return nullptr;
}

// The row of `type` that dispatches exactly `itf`, or null. A table states the interfaces of
// the bases too.
const Dn2CppInterfaceEntry* dispatching_row(const Dn2CppTypeInfo* type, const Dn2CppTypeInfo* itf)
{
    int32_t count;
    const auto* rows = dn2cpp_type_interfaces(type, &count);
    for (int32_t i = 0; i < count; i++)
        if (rows[i].itf == itf && rows[i].slots != nullptr)
            return &rows[i];
    return nullptr;
}

// The nearest row of the base image that fills a virtual slot of `type`, or null where
// trimming left none.
Dn2CppMetadataHandle<Dn2CppMethodInfo> compiled_slot_row(const Dn2CppTypeInfo* type, int32_t slot)
{
    for (const auto* level = type->base; level != nullptr; level = level->base)
    {
        if (try_interp_type_info(level) != nullptr)
            continue;
        const auto table = level->reflection();
        for (int32_t i = 0; i < table.methodCount; i++)
            if (table.methods[i]->vtableSlot == slot)
                return table.methods[i];
    }
    return {};
}

// Builds the interface rows of an interpreted type: its own, then the ones it inherits.
struct InterfaceMap
{
    InterpTypeInfo* type;
    Dn2CppInterfaceEntry* entries;
    const Dn2CppInterfaceMethodTarget** targets;
    int32_t count = 0;

    InterfaceMap(InterpTypeInfo* owner, int32_t own) : type(owner)
    {
        int32_t inherited;
        dn2cpp_type_interfaces(type->base, &inherited);
        own = 2 * (own + inherited); // for the shared forms
        entries = static_cast<Dn2CppInterfaceEntry*>(dn2cpp_alloc(own * sizeof(Dn2CppInterfaceEntry)));
        targets = static_cast<const Dn2CppInterfaceMethodTarget**>(
            dn2cpp_alloc(own * sizeof(const Dn2CppInterfaceMethodTarget*)));
    }

    bool lists(const Dn2CppTypeInfo* itf) const
    {
        for (int32_t i = 0; i < count; i++)
            if (entries[i].itf == itf)
                return true;
        return false;
    }

    void add(const Dn2CppTypeInfo* itf, const void** slots, const Dn2CppInterfaceMethodTarget* selected)
    {
        entries[count] = { itf, slots };
        targets[count++] = selected;
        const auto* shared = shared_form(itf);
        if (shared == nullptr)
            return;
        for (int32_t i = 0; i < count; i++)
            if (entries[i].itf == shared)
            {
                const int32_t length = interface_slot_count(itf) + 1;
                entries[i].slots = static_cast<const void**>(dn2cpp_alloc_atomic(length * sizeof(const void*)));
                std::fill_n(entries[i].slots, length, reinterpret_cast<const void*>(&ambiguous_shared_form));
                targets[i] = nullptr;
                return;
            }
        entries[count] = { shared, slots };
        targets[count++] = selected;
    }

    // Replaces the body the base gives an interface member where the type overrides the class
    // slot that holds it.
    bool enter_override(const void*& body, Dn2CppInterfaceMethodTarget& selected) const
    {
        const int32_t slot = selected.classSlot;
        if (slot < 0)
            return false;
        const PatchTarget inherited = virtual_target(type->base, static_cast<uint32_t>(slot));
        const PatchTarget current = virtual_target(type, static_cast<uint32_t>(slot));
        if (current.img == inherited.img && current.methodIdx == inherited.methodIdx)
            return false;
        const auto* metadata = method_metadata(current.img, current.methodIdx);
        // A compiled body is entered directly, so its override takes the class slot's entry; the
        // entry of an interpreted one finds the override at the call.
        if (inherited.img == nullptr)
        {
            body = type->vtable[slot];
            selected = {};
            selected.classSlot = slot;
        }
        else if (metadata == nullptr)
            return false;
        // A file patch keeps no row of a plain override.
        if (metadata != nullptr)
        {
            const uint32_t declaring = current.method().declTypeIdx;
            // An emitted type has numbered its rows by now; those of a file patch are still empty.
            const auto& row = current.img->patchMethods[current.methodIdx];
            selected = { current.img == type->img && declaring == type->typeIdx ? type : current.img->patchTypes[declaring],
                row.metadataToken != 0 ? row.metadataToken : static_cast<int32_t>(metadata->token), &row, nullptr, 0, slot };
        }
        return true;
    }

    void inherit()
    {
        int32_t rows;
        const auto* entry = dn2cpp_type_interfaces(type->base, &rows);
        for (int32_t e = 0; e < rows; e++, entry++)
        {
            // The shared form of a changed row came with it.
            if (lists(entry->itf))
                continue;
            const auto* known = patch_interface_method_targets(type->base, entry);
            const int32_t slotCount = known == nullptr || entry->slots == nullptr ? 0 : interface_slot_count(entry->itf);
            auto** slots = static_cast<const void**>(dn2cpp_alloc_atomic((slotCount + 1) * sizeof(const void*)));
            auto* selected = static_cast<Dn2CppInterfaceMethodTarget*>(
                dn2cpp_alloc((slotCount + 1) * sizeof(Dn2CppInterfaceMethodTarget)));
            bool changed = false;
            for (int32_t s = 0; s < slotCount; s++)
            {
                slots[s] = entry->slots[s];
                selected[s] = known[s];
                changed |= enter_override(slots[s], selected[s]);
            }
            dn2cpp_gc_write_barrier(selected);
            if (changed)
                add(entry->itf, slots, selected);
            else
                add(entry->itf, entry->slots, known);
        }
    }

    void install()
    {
        dn2cpp_gc_write_barrier(entries);
        dn2cpp_gc_write_barrier(targets);
        dn2cpp_gc_store_ref(&type->interfaceMethodTargets,
            static_cast<const Dn2CppInterfaceMethodTarget* const*>(targets));
        dn2cpp_gc_store_ref(&type->interfaces, static_cast<const Dn2CppInterfaceEntry*>(entries));
        type->interfaceCount = count;
    }
};

// Builds a patch type's interface-dispatch map from its ItfDesc run, if it has one:
// for each implemented base-image interface, a fresh slots array seeded from the
// base type's implementation of that interface (if any) with each implemented
// slot rewritten to the matching N2M interface trampoline — so an AOT (or
// interpreted) interface call on a patch instance lands on the interpreted
// implementation. The other interfaces are the base's.
//
// `ti` and `base` are non-null by contract; a new
// caller must establish both the way the single existing one does (`ti` is the
// fresh loader allocation, `base` defaults to &dn2cpp_object_type and an
// unresolved import is rejected earlier).
void build_patch_itf_map(const Dn2CppInterpImage* img, InterpTypeInfo* ti,
    const Dn2CppTypeInfo* base, uint32_t itfDescOff)
{
    uint32_t itfCount = 0;
    const uint8_t* p = itfDescOff == DN2CPP_BPI_REF_NONE ? nullptr : itfdesc_at(img, itfDescOff, &itfCount);
    const uint8_t* end = img->itfdesc + img->itfdescLen;
    InterfaceMap map(ti, static_cast<int32_t>(itfCount));
    for (uint32_t e = 0; e < itfCount; e++)
    {
        if (p + 12 > end)
            interp_fail("BPI: interface description entry out of bounds");
        uint32_t itfImport, fullSlotCount, implCount;
        std::memcpy(&itfImport, p, 4);
        std::memcpy(&fullSlotCount, p + 4, 4);
        std::memcpy(&implCount, p + 8, 4);
        p += 12;
        if (DN2CPP_BPI_REF_TAG(itfImport) != DN2CPP_BPI_TAG_IMPORT)
            interp_fail("BPI: interface description import tag");
        uint32_t ii = DN2CPP_BPI_REF_INDEX(itfImport);
        if (ii >= img->importCount)
            interp_fail("BPI: interface import out of bounds");
        const Dn2CppTypeInfo* itfTi = img->bindings[ii].type;
        if (itfTi == nullptr || (itfTi->flags & DN2CPP_TF_INTERFACE) == 0)
            interp_fail("BPI bind: interface import did not resolve to an interface type");

        auto** slots = static_cast<const void**>(
            dn2cpp_alloc_atomic(fullSlotCount * sizeof(const void*)));
        auto* targets = static_cast<Dn2CppInterfaceMethodTarget*>(
            dn2cpp_alloc(fullSlotCount * sizeof(Dn2CppInterfaceMethodTarget)));
        const auto* inheritedEntry = dispatching_row(base, dn2cpp_dispatch_interface_of(base, itfTi));
        const auto* inheritedTargets = inheritedEntry == nullptr ? nullptr
            : patch_interface_method_targets(base, inheritedEntry);
        const void** baseSlots = dn2cpp_try_resolve_interface(base, itfTi);
        for (uint32_t s = 0; s < fullSlotCount; s++)
        {
            slots[s] = baseSlots != nullptr ? baseSlots[s] : reinterpret_cast<const void*>(&missing_interface_body);
            targets[s] = inheritedTargets != nullptr ? inheritedTargets[s] : Dn2CppInterfaceMethodTarget{};
            map.enter_override(slots[s], targets[s]);
        }

        if (p + static_cast<uint64_t>(implCount) * 8 > end)
            interp_fail("BPI: interface description slots out of bounds");
        for (uint32_t s = 0; s < implCount; s++)
        {
            uint32_t slot, methodIdx;
            std::memcpy(&slot, p, 4);
            std::memcpy(&methodIdx, p + 4, 4);
            p += 8;
            if (methodIdx >= img->methodCount)
                interp_fail("BPI: interface implementation method index out of bounds");
            uint32_t declaringIndex = img->methods[methodIdx].declTypeIdx;
            const Dn2CppTypeInfo* declaring = declaringIndex == ti->typeIdx ? ti
                : declaringIndex < img->typeCount ? img->patchTypes[declaringIndex] : nullptr;
            bool ownsReceiver = false;
            for (const Dn2CppTypeInfo* level = ti; level != nullptr; level = level->base)
                if (level == declaring)
                    ownsReceiver = true;
            if (!ownsReceiver)
                interp_fail("BPI: interface implementation method ownership mismatch");
            const auto* metadata = method_metadata(img, methodIdx);
            if (metadata == nullptr)
                interp_fail("BPI: interface implementation method metadata missing");
            if (slot >= fullSlotCount)
                interp_fail("BPI: interface override slot out of bounds");
            const void* fn = find_itf_trampoline(itfTi, slot);
            if (fn == nullptr)
                interp_fail("BPI bind: no N2M interface trampoline for the implemented slot "
                            "(signature shape outside the bridged surface)");
            slots[slot] = fn;
            targets[slot] = { declaring, static_cast<int32_t>(metadata->token), &img->patchMethods[methodIdx],
                nullptr, 0, method_slot({ img, methodIdx }) };
        }
        dn2cpp_gc_write_barrier(targets);
        map.add(itfTi, slots, targets);
    }
    map.inherit();
    map.install();
}

// Finds the pre-emitted trampoline that enters the interpreter for an overridden vtable slot,
// by the shape the base image gives that slot: that of `declared`, or else the method's own.
const void* vtable_trampoline(const Dn2CppInterpImage* img, uint32_t methodIdx, uint32_t slot,
    Dn2CppMetadataHandle<Dn2CppMethodInfo> declared = {})
{
    uint32_t shapeLen;
    const char* shape = pool_name(img, img->methods[methodIdx].sigShapeOff, &shapeLen);
    if (declared && declared->sigShape != nullptr)
    {
        shape = declared->sigShape;
        shapeLen = static_cast<uint32_t>(std::strlen(shape));
    }
    auto carries = [&](const Dn2CppTypeInfo* const* types) {
        if (types == nullptr)
            return true;
        bool same = declared && (types[0] == nullptr || types[0] == declared->returnType);
        for (int32_t i = 0; same && i < declared->paramCount; i++)
            same = types[i + 1] == nullptr || types[i + 1] == declared->parameters[i]->paramType;
        return same;
    };
    for (int32_t r = 0; r < dn2cpp_n2m_trampoline_count; r++)
        if (dn2cpp_n2m_trampolines[r].slot == static_cast<int32_t>(slot)
            && name_equals(shape, shapeLen, dn2cpp_n2m_trampolines[r].sigShape)
            && carries(dn2cpp_n2m_trampolines[r].types))
            return dn2cpp_n2m_trampolines[r].fn;
    interp_fail("BPI bind: no N2M trampoline for the overridden vtable slot "
                "(signature shape outside the bridged surface)");
}

// The class dispatch a type shares with its base until it overrides something.
void inherit_class_entries(InterpTypeInfo* type)
{
    const auto* base = type->base;
    type->vtable = base->vtable;
    type->tostring = base->tostring;
    type->gethashcode = base->gethashcode;
    type->equals = base->equals;
    type->set_finalizer(base->finalizer());
    if (const auto* interpreted = try_interp_type_info(base))
    {
        type->slotCount = interpreted->slotCount;
        type->targets = interpreted->targets;
    }
    dn2cpp_gc_write_barrier(type);
}

void materialize_patch_methods(Dn2CppInterpImage* img);
const Dn2CppTypeInfo* type_operand(const Dn2CppInterpImage* img, uint32_t ref);
const Dn2CppTypeInfo* type_ref_at(const Dn2CppInterpImage* img, uint32_t ref);
Dn2CppMetadataHandle<Dn2CppMethodInfo> method_ref_at(const Dn2CppInterpImage* img, uint32_t ref);
[[noreturn]] void throw_sealed_parent(const Dn2CppEmittedImage& emitted, uint32_t type);
void attach_emitted_types(Dn2CppInterpImage* img, const Dn2CppEmittedImage& emitted);
Dn2CppInterfaceMethodTarget patch_slot_method(const Dn2CppTypeInfo* receiver, int32_t slot);
Dn2CppMetadataHandle<Dn2CppMethodInfo> patch_virtual_method(const Dn2CppTypeInfo* receiver, int32_t slot);

constexpr uint16_t kEndFilter = 0xFE11;

// A filter is entered only by the exception search, with its own decision
// as the sole normal exit. Verify those boundaries before executing any code.
void verify_filter(const Dn2CppInterpImage* img, const Dn2CppBpiMethod& m, const Dn2CppBpiEH& filter)
{
    if (filter.filterStart == 0 || filter.filterStart >= filter.handlerStart
        || filter.catchTypeRef != DN2CPP_BPI_REF_NONE || m.maxStack == 0
        || (filter.tryStart < filter.handlerEnd && filter.tryEnd > filter.filterStart))
        interp_fail("BPI: invalid filter clause");
    uint32_t first = m.codeOff / sizeof(Dn2CppBpiInsn);
    if (m.codeOff % sizeof(Dn2CppBpiInsn) != 0 || first + static_cast<uint64_t>(m.codeInsnCount) > img->insnCount)
        interp_fail("BPI: filter method code out of bounds");
    const auto* code = img->code + first;
    const bool reg = img->regCode;
    if (code[filter.handlerStart - 1].op != (reg ? static_cast<uint16_t>(R_ENDFILTER) : kEndFilter))
        interp_fail("BPI: filter must end with endfilter");
    auto inside = [&](uint32_t pc) { return filter.filterStart <= pc && pc < filter.handlerStart; };
    for (uint32_t i = 0; i < m.ehCount; i++)
    {
        const auto& other = img->eh[m.ehStart + i];
        if (inside(other.tryStart) || inside(other.handlerStart)
            || (&other != &filter && other.kind == 1 && inside(other.filterStart)))
            interp_fail("BPI: nested EH inside a filter");
    }
    for (uint32_t pc = 0; pc < m.codeInsnCount; pc++)
    {
        const auto& insn = code[pc];
        const uint16_t op = insn.op;
        bool branch = reg ? op >= R_BR && op <= R_BNE_UN_REF : op >= 0x38 && op <= 0x44;
        bool leave = reg ? op == R_LEAVE : op == 0xDD;
        if ((branch || leave) && inside(pc) != inside(insn.a))
            interp_fail("BPI: branch crosses a filter boundary");
        bool invalidExit = reg ? op == R_RET || op == R_RET_VOID || op == R_ENDFINALLY || op == R_RETHROW
                               : op == 0x2A || op == 0xDC || op == 0xFE1A;
        if (inside(pc) && (leave || invalidExit))
            interp_fail("BPI: invalid filter exit");
        // A switch index past the jump table continues after it.
        if (reg && op == R_SWITCH && inside(pc) != (filter.filterStart <= pc + 1ull + insn.a
                && pc + 1ull + insn.a < filter.handlerStart))
            interp_fail("BPI: branch crosses a filter boundary");
        if (pc + 1 == filter.filterStart && !leave && !invalidExit
            && !(reg ? op == R_THROW || op == R_BR : op == 0x7A || op == 0x38))
            interp_fail("BPI: control falls through into a filter");
    }
}

void verify_eh(const Dn2CppInterpImage* img, uint32_t flags)
{
    for (uint32_t mi = 0; mi < img->methodCount; mi++)
    {
        const auto& m = img->methods[mi];
        if (m.ehCount == 0)
            continue;
        if (m.ehStart + static_cast<uint64_t>(m.ehCount) > img->ehCount)
            interp_fail("BPI: EH table run out of bounds");
        for (uint32_t i = 0; i < m.ehCount; i++)
        {
            const auto& r = img->eh[m.ehStart + i];
            if (r.kind > 3)
                interp_fail("BPI: unknown EH clause kind");
            if (r.tryStart >= r.tryEnd || r.tryEnd > m.codeInsnCount
                || r.handlerStart >= r.handlerEnd || r.handlerEnd > m.codeInsnCount)
                interp_fail("BPI: EH clause range out of bounds");
            if (r.kind == 1)
            {
                if (!(flags & DN2CPP_BPI_FLAG_FILTERS))
                    interp_fail("BPI: filter clause requires the filters flag");
                verify_filter(img, m, r);
            }
            else if (r.filterStart != DN2CPP_BPI_REF_NONE)
                interp_fail("BPI: filter offset on a non-filter clause");
        }
    }
}

// ---- register code format: load-time verification ----

// Operand-class lookup for the register opcode table, indexed by opcode value
// (the X-macro list is value-sequential from 0; dn2cpp_interp_regops.h asserts
// it, so position == value).
constexpr uint8_t g_regOpClass[kRegOpCount] = {
#define DN2CPP_REGOP_CLASS_ENTRY(name, value, cls) kRegClass##cls,
    DN2CPP_REGOPS(DN2CPP_REGOP_CLASS_ENTRY)
#undef DN2CPP_REGOP_CLASS_ENTRY
};

// How many contiguous registers a call-family instruction consumes from its
// window base — derived from the callee's method record / import binding, the
// same metadata the dispatch arms read (docs/BPI-FORMAT.md "Load-time
// verification"). `a` is the instruction's EntityRef operand.
uint32_t reg_call_consumed(const Dn2CppInterpImage* img, uint16_t op, uint32_t a)
{
    if (DN2CPP_BPI_REF_TAG(a) == DN2CPP_BPI_TAG_PATCH)
    {
        uint32_t idx = DN2CPP_BPI_REF_INDEX(a);
        if (idx >= img->methodCount)
            interp_fail("BPI: call method index out of bounds");
        uint32_t n = img->methods[idx].argCount;
        if (op == R_NEWOBJ)
        {
            // The receiver is allocated by the arm itself; the window holds
            // only the ctor parameters.
            if (n == 0)
                interp_fail("BPI: patch newobj target has an invalid frame shape");
            return n - 1;
        }
        return n;
    }
    if (DN2CPP_BPI_REF_TAG(a) != DN2CPP_BPI_TAG_IMPORT)
        interp_fail("interp: unsupported entity-reference tag");
    uint32_t idx = DN2CPP_BPI_REF_INDEX(a);
    if (idx >= img->importCount)
        interp_fail("BPI: import index out of bounds");
    const ImportBinding& b = img->bindings[idx];
    if (op == R_NEWOBJ && b.kind == DN2CPP_BPI_IMPORT_TYPE)
        return 2; // delegate construction: [target, ftn]
    if ((b.kind & ~kPendingImport) != DN2CPP_BPI_IMPORT_METHOD)
        interp_fail("interp: import kind mismatch");
    // A ctor window carries the parameters only (the object is allocated by
    // the arm); a call window prepends the receiver / delegate for instance
    // imports (a delegate Invoke binds as an instance member, so its
    // [dg, args...] window falls out of the same rule).
    if (op == R_NEWOBJ)
        return b.argCount;
    return b.argCount + (b.isInstance ? 1u : 0u);
}

// One linear verification scan per method of a register-format image, run at
// the end of dn2cpp_patch_load — after import binding and patch-type
// construction, so call windows can read callee argCounts. Validates opcode
// values, register operands (per operand class) against the method's register
// count, branch/leave targets, rethrow EH indices, and call windows; the
// dispatch loop then trusts every operand unchecked (the stack interpreter's
// validate-up-front philosophy). R_INVALID is rejected here too — zero-filled
// corruption fails loudly at load — and keeps a runtime trap arm as backstop.
// The type of a struct operand, which has a layout the image can hold by value.
void struct_type_at(const Dn2CppInterpImage* img, uint32_t operand)
{
    if (marshal_from_ref(img, operand).kind != kElemStruct)
        interp_fail("BPI: a struct operand names no struct");
}

void verify_reg_code(const Dn2CppInterpImage* img)
{
    for (uint32_t mi = 0; mi < img->methodCount; mi++)
    {
        const Dn2CppBpiMethod& m = img->methods[mi];
        uint64_t slotCount = static_cast<uint64_t>(m.argCount) + m.localCount;
        if (m.argCount > kRegArgLimit || slotCount + m.maxStack > kRegLimit)
            interp_fail("BPI: register frame exceeds the 64-argument/254-register limits");
        uint32_t regCount = static_cast<uint32_t>(slotCount) + m.maxStack;
        if (m.codeOff % sizeof(Dn2CppBpiInsn) != 0)
            interp_fail("BPI: misaligned code offset");
        uint32_t first = m.codeOff / sizeof(Dn2CppBpiInsn);
        if (first + static_cast<uint64_t>(m.codeInsnCount) > img->insnCount)
            interp_fail("BPI: method code out of bounds");
        const Dn2CppBpiInsn* code = img->code + first;
        for (uint32_t pc = 0; pc < m.codeInsnCount; pc++)
        {
            const Dn2CppBpiInsn& insn = code[pc];
            if (insn.op >= kRegOpCount || insn.op == R_EXT || insn.op == R_INVALID)
                interp_fail("BPI: register opcode outside the table");
            // Register operands per the opcode's operand class. Fields the
            // class leaves unused (0xFF by convention) are not operands and
            // are not validated.
            uint32_t r0 = insn.pfx & 0xFFu;
            uint32_t r1 = insn.pfx >> 8;
            switch (g_regOpClass[insn.op])
            {
                case kRegClassC3:
                    if ((insn.a & 0xFFu) >= regCount)
                        interp_fail("BPI: register operand out of bounds");
                    [[fallthrough]];
                case kRegClassC2:
                    if (r1 >= regCount)
                        interp_fail("BPI: register operand out of bounds");
                    [[fallthrough]];
                case kRegClassC1:
                    if (r0 >= regCount)
                        interp_fail("BPI: register operand out of bounds");
                    break;
                default: // C0: no register operands
                    break;
            }
            // The branch block (R_BR through the compare-branches) plus
            // R_LEAVE carry an absolute instruction index in `a`.
            if ((insn.op >= R_BR && insn.op <= R_BNE_UN_REF) || insn.op == R_LEAVE)
            {
                if (insn.a >= m.codeInsnCount)
                    interp_fail("BPI: branch target out of bounds");
            }
            switch (insn.op)
            {
                case R_ENDFILTER:
                {
                    bool inFilter = false;
                    for (uint32_t i = 0; i < m.ehCount; i++)
                    {
                        const auto& r = img->eh[m.ehStart + i];
                        if (r.kind == 1 && r.filterStart <= pc && pc < r.handlerStart)
                            inFilter = true;
                    }
                    if (!inFilter)
                        interp_fail("BPI: endfilter outside a filter");
                    break;
                }
                case R_RETHROW:
                    if (insn.a >= m.ehCount)
                        interp_fail("BPI: rethrow record index out of bounds");
                    break;
                case R_SWITCH:
                    if (pc + 1ull + insn.a >= m.codeInsnCount)
                        interp_fail("BPI: switch table out of bounds");
                    break;
                case R_BOX:
                case R_UNBOX_ANY:
                {
                    const uint8_t kind = marshal_from_ref(img, insn.a).kind;
                    if (kind == kElemRef || kind == kElemPtr || kind == kElemVoid)
                        interp_fail("BPI: boxing type reference is not a value type");
                    break;
                }
                case R_LDELEMA:
                    if (insn.b != DN2CPP_BPI_REF_NONE)
                        type_operand(img, insn.b);
                    break;
                case R_UNBOX:
                    if ((type_operand(img, insn.a)->flags & DN2CPP_TF_VALUETYPE) == 0)
                        interp_fail("BPI: boxing type reference is not a value type");
                    break;
                case R_LDIND:
                case R_STIND:
                    if (insn.b == kElemStruct)
                        struct_type_at(img, insn.a);
                    else if ((insn.b & ~kIndirectRegister) > kElemI)
                        interp_fail("BPI: bad storage kind of an indirect access");
                    break;
                case R_NEWSTRUCT:
                case R_INITOBJ:
                    struct_type_at(img, insn.a);
                    break;
                case R_SIZEOF:
                    type_operand(img, insn.a);
                    break;
                case R_LDTOKEN:
                    if (insn.b == 0)
                        type_operand(img, insn.a);
                    else if (DN2CPP_BPI_REF_TAG(insn.a) != DN2CPP_BPI_TAG_IMPORT
                        || DN2CPP_BPI_REF_INDEX(insn.a) >= img->importCount
                        || (img->bindings[DN2CPP_BPI_REF_INDEX(insn.a)].kind & kPendingImport) == 0)
                        method_ref_at(img, insn.a);
                    break;
                case R_CALL:
                case R_CALLVIRT:
                case R_NEWOBJ:
                {
                    uint32_t consumed = reg_call_consumed(img, insn.op, insn.a);
                    if (static_cast<uint64_t>(r0) + consumed > regCount)
                        interp_fail("BPI: call window out of bounds");
                    break;
                }
                default:
                    break;
            }
        }
    }
}

// Directory scans skip incompatible headers. Once the header passes, section
// and binding errors are fatal in both loaders.
struct BpiHeaderCheck
{
    const char* loadError;
    const char* skipReason;
};

BpiHeaderCheck check_bpi_header(const Dn2CppBpiHeader* h, size_t len)
{
    if (len < sizeof(Dn2CppBpiHeader))
        return { "BPI: blob shorter than the header", "shorter than a BPI header" };
    if (std::memcmp(h->magic, DN2CPP_BPI_MAGIC, sizeof(h->magic)) != 0)
        return { "BPI: bad magic", "bad BPI magic" };
    if (h->formatVersion != DN2CPP_BPI_VERSION)
        return { "BPI: unsupported format version", "unsupported BPI format version" };
    if ((h->flags & ~DN2CPP_BPI_FLAGS_SUPPORTED) != 0)
        return { "BPI: unsupported header flags (patch baked for a newer runtime)",
            "unsupported BPI header flags" };
    if (h->baseImageAbiHash != dn2cpp_base_image_abi_hash)
        return { "BPI/base ABI mismatch: rebuild the patch against this base image",
            "stale BPI (base ABI hash mismatch)" };
    return {};
}

} // namespace

// The image owns the canonical Type object. Keep it private until validation
// finishes so a rejected load leaves no entry in the global interner.
static InterpTypeInfo* new_interp_type_info()
{
    auto* ti = new (dn2cpp_alloc(sizeof(InterpTypeInfo))) InterpTypeInfo{};
    ti->magic = kInterpTypeInfoMagic;
    ti->flags = DN2CPP_TF_PATCH;
    const Dn2CppType** slot = ti->typeObject.reset_external();
    const Dn2CppType* object = new (dn2cpp_alloc(sizeof(Dn2CppType))) Dn2CppType({ &dn2cpp_type_type }, ti);
    dn2cpp_gc_store_ref(slot, object);
    return ti;
}

Dn2CppInterpImage* dn2cpp_patch_load(const void* blobPtr, size_t len)
{
    auto* img = dn2cpp_patch_prepare(blobPtr, len, nullptr);
    dn2cpp_patch_publish(img);
    return img;
}

Dn2CppInterpImage* dn2cpp_patch_prepare(const void* blobPtr, size_t len, const Dn2CppILBindings* links)
{
    const uint8_t* blob = static_cast<const uint8_t*>(blobPtr);
    if (blob == nullptr || (reinterpret_cast<uintptr_t>(blob) & 7) != 0)
        interp_fail("BPI: blob must be 8-byte-aligned non-null memory");
    const Dn2CppBpiHeader* h = reinterpret_cast<const Dn2CppBpiHeader*>(blob);
    if (const char* error = check_bpi_header(h, len).loadError)
        interp_fail(error);
    if (h->sectionTableOff + static_cast<uint64_t>(h->sectionCount) * sizeof(Dn2CppBpiSection) > len)
        interp_fail("BPI: section table out of bounds");

    auto* img = static_cast<Dn2CppInterpImage*>(dn2cpp_alloc(sizeof(Dn2CppInterpImage)));
    img->blob = blob;
    img->len = len;
    img->entryMethodIdx = h->entryMethodIdx;
    img->regCode = (h->flags & DN2CPP_BPI_FLAG_REGCODE) != 0;
    img->liveTypes = links != nullptr;
    if (links != nullptr && links->emitted != nullptr)
    {
        dn2cpp_gc_store_ref(&img->operands, links->imports);
        img->resolve = links->emitted->resolve;
    }

    const Dn2CppBpiSection* sections =
        reinterpret_cast<const Dn2CppBpiSection*>(blob + h->sectionTableOff);
    for (uint32_t i = 0; i < h->sectionCount; i++)
    {
        const Dn2CppBpiSection& s = sections[i];
        if (static_cast<uint64_t>(s.offset) + s.length > len)
            interp_fail("BPI: section out of bounds");
        const uint8_t* data = blob + s.offset;
        switch (s.kind)
        {
            case DN2CPP_BPI_SEC_STRINGPOOL:
                img->strings = data;
                img->stringsLen = s.length;
                break;
            case DN2CPP_BPI_SEC_IMPORTTABLE:
                img->imports = reinterpret_cast<const Dn2CppBpiImport*>(data);
                img->importCount = s.count;
                break;
            case DN2CPP_BPI_SEC_TYPETABLE:
                img->types = reinterpret_cast<const Dn2CppBpiType*>(data);
                img->typeCount = s.count;
                break;
            case DN2CPP_BPI_SEC_FIELDTABLE:
                img->fields = reinterpret_cast<const Dn2CppBpiField*>(data);
                img->fieldCount = s.count;
                break;
            case DN2CPP_BPI_SEC_METHODTABLE:
                if (static_cast<uint64_t>(s.count) * sizeof(Dn2CppBpiMethod) != s.length)
                    interp_fail("BPI: method section extent mismatch");
                img->methods = reinterpret_cast<const Dn2CppBpiMethod*>(data);
                img->methodCount = s.count;
                break;
            case DN2CPP_BPI_SEC_METHODMETADATA:
                if (static_cast<uint64_t>(s.count) * sizeof(Dn2CppBpiMethodMetadata) != s.length)
                    interp_fail("BPI: method metadata section extent mismatch");
                img->methodMetadata = reinterpret_cast<const Dn2CppBpiMethodMetadata*>(data);
                img->methodMetadataCount = s.count;
                break;
            case DN2CPP_BPI_SEC_PARAMETERMETADATA:
                if (static_cast<uint64_t>(s.count) * sizeof(Dn2CppBpiParameterMetadata) != s.length)
                    interp_fail("BPI: parameter metadata section extent mismatch");
                img->parameterMetadata = reinterpret_cast<const Dn2CppBpiParameterMetadata*>(data);
                img->parameterMetadataCount = s.count;
                break;
            case DN2CPP_BPI_SEC_CODE:
                if (static_cast<uint64_t>(s.count) * sizeof(Dn2CppBpiInsn) != s.length)
                    interp_fail("BPI: code section extent mismatch");
                img->code = reinterpret_cast<const Dn2CppBpiInsn*>(data);
                img->insnCount = s.count;
                break;
            case DN2CPP_BPI_SEC_EHTABLE:
                if (static_cast<uint64_t>(s.count) * sizeof(Dn2CppBpiEH) != s.length)
                    interp_fail("BPI: EH section extent mismatch");
                img->eh = reinterpret_cast<const Dn2CppBpiEH*>(data);
                img->ehCount = s.count;
                break;
            case DN2CPP_BPI_SEC_LOCALSIG:
                img->localSigs = reinterpret_cast<const uint32_t*>(data);
                img->localSigCount = s.count;
                break;
            case DN2CPP_BPI_SEC_USERSTRINGS:
                img->userStrings = data;
                img->userStringsLen = s.length;
                break;
            case DN2CPP_BPI_SEC_VTABLEDESC:
                img->vtdesc = data;
                img->vtdescLen = s.length;
                break;
            case DN2CPP_BPI_SEC_ITFDESC:
                img->itfdesc = data;
                img->itfdescLen = s.length;
                break;
            default:
                interp_fail("BPI: unknown section kind");
        }
    }
    if (img->importCount != h->importCount || img->typeCount != h->patchTypeCount)
        interp_fail("BPI: header counts disagree with the section table");
    verify_eh(img, h->flags);

    if (img->methodCount > 0)
        dn2cpp_gc_store_ref(&img->patchMethods, static_cast<Dn2CppMethodInfo*>(
            dn2cpp_alloc(img->methodCount * sizeof(Dn2CppMethodInfo))));
    for (uint32_t i = 0; i < img->methodMetadataCount; i++)
    {
        const auto& metadata = img->methodMetadata[i];
        if (metadata.methodIdx >= img->methodCount
            || (metadata.token & 0xFF000000u) != 0x06000000u || (metadata.token & 0xFFFFFFu) == 0
            || static_cast<uint64_t>(metadata.parameterStart) + metadata.parameterCount > img->parameterMetadataCount
            || metadata.parameterCount + ((metadata.attrs & 0x10u) == 0 ? 1u : 0u)
                != img->methods[metadata.methodIdx].argCount)
            interp_fail("BPI: invalid method metadata identity or signature");
        for (uint32_t j = 0; j < i; j++)
            if (img->methodMetadata[j].methodIdx == metadata.methodIdx
                || img->methodMetadata[j].token == metadata.token)
                interp_fail("BPI: duplicate method metadata identity");
    }

    // One-shot bind pass — the only load-time allocation besides the image
    // itself, proportional to the import count. Types first (methods anchor to
    // them), then members.
    if (links != nullptr && static_cast<uint32_t>(links->imports->length) != img->importCount)
        interp_fail("RunIL: incomplete import metadata");
    auto recipe = [&](uint32_t i) {
        return links == nullptr ? nullptr : reinterpret_cast<Dn2CppArrayRef*>(links->imports->data[i]);
    };
    if (img->importCount > 0)
    {
        dn2cpp_gc_store_ref(&img->bindings, static_cast<ImportBinding*>(
            dn2cpp_alloc(img->importCount * sizeof(ImportBinding))));
        for (uint32_t i = 0; i < img->importCount; i++)
        {
            if (img->imports[i].kind != DN2CPP_BPI_IMPORT_TYPE)
                continue;
            uint32_t nameLen;
            const char* name = pool_name(img, img->imports[i].nameOff, &nameLen);
            img->bindings[i].kind = DN2CPP_BPI_IMPORT_TYPE;
            if (img->operands != nullptr)
            {
                auto* operand = img->operands->data[i];
                if (operand != nullptr && operand->type == &dn2cpp_type_type)
                    dn2cpp_gc_store_ref(&img->bindings[i].type,
                        dn2cpp_type_require(reinterpret_cast<const Dn2CppType*>(operand)));
                continue;
            }
            // Null is fine here: an intrinsic-table method import (e.g. on
            // System.Console) anchors by name only.
            auto* key = recipe(i);
            if ((img->imports[i].aux0 & DN2CPP_BPI_TYPE_BYREF) != 0
                || (links != nullptr && (img->imports[i].aux0 & DN2CPP_BPI_TYPE_SZARRAY) != 0))
                continue; // the name does not say which assembly its element comes from
            const auto* type = key == nullptr ? find_registry_type(name, nameLen)
                : key->length == 0 ? links->existing : links->type(key);
            dn2cpp_gc_store_ref(&img->bindings[i].type, type);
        }
        bind_array_imports(img, false);
        for (uint32_t i = 0; i < img->importCount; i++)
        {
            const Dn2CppBpiImport& imp = img->imports[i];
            if (img->operands != nullptr && imp.kind != DN2CPP_BPI_IMPORT_TYPE
                && !is_live_operand(img->operands->data[i]))
            {
                // A call window is verified before its callee exists.
                img->bindings[i].kind = imp.kind | kPendingImport;
                img->bindings[i].argCount = imp.aux0 & 0xFFFFu;
                img->bindings[i].isInstance = (imp.aux0 & 0x10000u) != 0;
                continue;
            }
            switch (imp.kind)
            {
                case DN2CPP_BPI_IMPORT_TYPE:
                    break;
                case DN2CPP_BPI_IMPORT_METHOD:
                    img->bindings[i].kind = DN2CPP_BPI_IMPORT_METHOD;
                    bind_method_import(img, imp, img->bindings[i], links, recipe(i));
                    break;
                case DN2CPP_BPI_IMPORT_FIELD:
                    img->bindings[i].kind = DN2CPP_BPI_IMPORT_FIELD;
                    bind_field_import(img, imp, img->bindings[i], img->operands == nullptr ? nullptr
                        : reinterpret_cast<const Dn2CppFieldRef*>(img->operands->data[i]));
                    break;
                default:
                    interp_fail("BPI bind: unknown import kind");
            }
        }
    }

    // Patch static state: one GC-scanned cell per baked static field
    // (converter-assigned staticSlot indices are consecutive across the
    // image). Reference slots must be collector-visible, so the storage is
    // dn2cpp_alloc (scanned, zero-initialized) hung off the image — itself
    // chained into the static root list below, so it lives for the process
    // lifetime.
    uint32_t staticCount = 0;
    for (uint32_t i = 0; i < img->fieldCount; i++)
    {
        if (img->fields[i].staticSlot != DN2CPP_BPI_REF_NONE)
            staticCount++;
    }
    for (uint32_t i = 0; i < img->fieldCount; i++)
    {
        uint32_t slot = img->fields[i].staticSlot;
        if (slot != DN2CPP_BPI_REF_NONE && slot >= staticCount)
            interp_fail("BPI: static slot index out of bounds");
    }
    if (staticCount > 0)
        dn2cpp_gc_store_ref(&img->statics,
            static_cast<Slot*>(dn2cpp_alloc(staticCount * sizeof(Slot))));
    img->staticCount = staticCount;

    // Per-type lazy-cctor guard flags, and the has-cctor contract check: a
    // flagged type's .cctor is the first entry of its own MethodTable run.
    if (img->typeCount > 0)
    {
        auto* initialized = static_cast<std::atomic<int8_t>*>(
            dn2cpp_alloc_atomic(img->typeCount * sizeof(std::atomic<int8_t>)));
        for (uint32_t t = 0; t < img->typeCount; t++)
            new (&initialized[t]) std::atomic<int8_t>(0);
        dn2cpp_gc_store_ref(&img->initialized, initialized);
        for (uint32_t t = 0; t < img->typeCount; t++)
        {
            if ((img->types[t].flags & DN2CPP_BPI_TF_HAS_CCTOR) == 0)
                continue;
            if (img->types[t].methodCount == 0 || img->types[t].methodStart >= img->methodCount
                || img->methods[img->types[t].methodStart].declTypeIdx != t
                || img->methods[img->types[t].methodStart].argCount != 0)
                interp_fail("BPI: has-cctor type does not lead with its parameterless initializer");
        }
    }

    // Patch-type construction (one-shot): one real Dn2CppTypeInfo per TypeTable
    // record — an InterpTypeInfo, so N2M trampolines can route back to the image.
    // Numeric layout is owned HERE, never by the converter: each instance field's
    // byte offset is assigned by appending after the LIVE base type's
    // instanceSize with natural alignment, so a base-image relayout can never go
    // stale inside a BPI (the ABI hash guards the symbolic contract; the numbers
    // are derived fresh per load). A type with a baked VtableDesc gets a copy of
    // the base vtable with each overridden slot rewritten to the matching
    // pre-emitted N2M trampoline, so an AOT callvirt on a patch instance
    // dispatches into the interpreted override; likewise an extended
    // interface-dispatch map for a type implementing a base-image interface.
    // Types without either share the base's tables as-is.
    // A FieldTable with no TypeTable is refused rather than tolerated: the
    // instance-field offset and kind tables the ldfld/stfld arms index are built
    // inside the per-type walk below, so such an image would leave those arms
    // with null tables that only their fieldCount bound protects — and that bound
    // does not test the table pointer.
    if (img->typeCount == 0 && img->fieldCount > 0)
        interp_fail("BPI: a field table with no type table");
    if (img->typeCount > 0)
    {
        dn2cpp_gc_store_ref(&img->patchTypes, static_cast<const Dn2CppTypeInfo**>(
            dn2cpp_alloc(img->typeCount * sizeof(const Dn2CppTypeInfo*))));
        if (img->fieldCount > 0)
        {
            dn2cpp_gc_store_ref(&img->instFieldOffsets, static_cast<uint32_t*>(
                dn2cpp_alloc_atomic(img->fieldCount * sizeof(uint32_t))));
            std::memset(img->instFieldOffsets, 0, img->fieldCount * sizeof(uint32_t));
            dn2cpp_gc_store_ref(&img->fieldKinds,
                static_cast<uint8_t*>(dn2cpp_alloc_atomic(img->fieldCount)));
            std::memset(img->fieldKinds, 0, img->fieldCount);
            dn2cpp_gc_store_ref(&img->fieldStructs, static_cast<const Dn2CppTypeInfo**>(
                dn2cpp_alloc(img->fieldCount * sizeof(const Dn2CppTypeInfo*))));
        }
        for (uint32_t t = 0; t < img->typeCount; t++)
        {
            if (links != nullptr && links->existing != nullptr)
            {
                if (img->typeCount != 1 || img->fieldCount != 0)
                    interp_fail("RunIL: cannot replace an existing type layout");
                dn2cpp_gc_store_ref(&img->patchTypes[t], links->existing);
                continue;
            }
            const Dn2CppBpiType& bt = img->types[t];
            const Dn2CppTypeInfo* base = &dn2cpp_object_type;
            if (bt.baseRef != DN2CPP_BPI_REF_NONE)
            {
                if (DN2CPP_BPI_REF_TAG(bt.baseRef) == DN2CPP_BPI_TAG_PATCH)
                {
                    // A patch base: the converter bakes the TypeTable in
                    // base-before-derived order, so the base type-info (and
                    // its loader-computed instanceSize the field append below
                    // builds on) already exists.
                    uint32_t bi = DN2CPP_BPI_REF_INDEX(bt.baseRef);
                    if (bi >= t || img->patchTypes[bi] == nullptr)
                        interp_fail("BPI: a patch base type must precede its derived types");
                    base = img->patchTypes[bi];
                }
                else
                {
                    if (DN2CPP_BPI_REF_TAG(bt.baseRef) != DN2CPP_BPI_TAG_IMPORT)
                        interp_fail("BPI: unsupported patch base-type reference");
                    uint32_t bi = DN2CPP_BPI_REF_INDEX(bt.baseRef);
                    if (bi >= img->importCount)
                        interp_fail("BPI: patch base-type import out of bounds");
                    base = img->bindings[bi].type;
                    if (base == nullptr || (base->reflection().activation & DN2CPP_TA_UNRESOLVED_BASE) != 0)
                        interp_fail("BPI bind: unresolved patch base type (not in the base image)");
                    if (img->operands != nullptr && (base->flags & DN2CPP_TF_SEALED) != 0)
                        throw_sealed_parent(*links->emitted, t);
                    if ((base->flags & (DN2CPP_TF_VALUETYPE | DN2CPP_TF_INTERFACE
                            | DN2CPP_TF_SEALED | DN2CPP_TF_ARRAY | DN2CPP_TF_DELEGATE)) != 0)
                        interp_fail("BPI bind: patch base type is not an inheritable class");
                    // Runtime-owned exception slots precede every patch-declared field.
                }
            }
            // Opaque handles may report instanceSize zero; floor at the full runtime
            // prefix so a derived field cannot overwrite message or collection slots.
            size_t floorSize = dn2cpp_is_aggregate_exception_type(base)
                ? sizeof(Dn2CppAggregateExceptionObject)
                : type_is_exception(base) ? sizeof(Dn2CppExceptionObject) : sizeof(Dn2CppObject);
            uint32_t size = base->instanceSize > static_cast<int32_t>(floorSize)
                ? static_cast<uint32_t>(base->instanceSize)
                : static_cast<uint32_t>(floorSize);
            uint32_t fieldStart = bt.fieldStartCount >> 16;
            uint32_t fieldCount = bt.fieldStartCount & 0xFFFFu;
            if (static_cast<uint64_t>(fieldStart) + fieldCount > img->fieldCount)
                interp_fail("BPI: type field run out of bounds");
            for (uint32_t i = fieldStart; i < fieldStart + fieldCount; i++)
            {
                img->fieldKinds[i] = patch_field_kind(img, img->fields[i].typeRef);
                const Dn2CppTypeInfo* structType = img->fieldKinds[i] != kElemStruct ? nullptr
                    : marshal_from_ref(img, img->fields[i].typeRef).boxType;
                if (structType != nullptr)
                    dn2cpp_gc_store_ref(&img->fieldStructs[i], structType);
                const uint32_t slot = img->fields[i].staticSlot;
                if (slot != DN2CPP_BPI_REF_NONE)
                {
                    // A struct static lives in a box of its own, which the cell holds.
                    if (structType != nullptr)
                    {
                        img->statics[slot].ref = new_struct(structType);
                        dn2cpp_gc_write_barrier(&img->statics[slot]);
                    }
                    continue;
                }
                // A struct field is laid out inline, 8-aligned as it is in a box.
                const uint32_t width = structType != nullptr
                    ? static_cast<uint32_t>(struct_size(structType)) : storage_width(img->fieldKinds[i]);
                const uint32_t align = structType != nullptr ? 8u : width;
                size = (size + align - 1) & ~(align - 1);
                img->instFieldOffsets[i] = size;
                size += width;
            }
            size = (size + 7u) & ~7u;

            uint32_t nameLen;
            const char* name = pool_name(img, bt.nameOff, &nameLen);
            char* nameCopy = static_cast<char*>(dn2cpp_alloc_atomic(nameLen + 1));
            std::memcpy(nameCopy, name, nameLen);
            nameCopy[nameLen] = '\0';
            // Other images can hold the handle of an emitted type since before this load.
            auto* declared = links == nullptr || links->emitted == nullptr ? nullptr
                : links->emitted->declared->data[t];
            auto* ti = declared == nullptr ? new_interp_type_info()
                : static_cast<InterpTypeInfo*>(const_cast<Dn2CppTypeInfo*>(
                    dn2cpp_type_require(reinterpret_cast<const Dn2CppType*>(declared))));
            ti->img = img;
            ti->typeIdx = t;
            ti->name = nameCopy;
            ti->base = base;
            ti->instanceSize = static_cast<int32_t>(size);
            ti->interfaces = dn2cpp_type_interfaces(base, &ti->interfaceCount);
            inherit_class_entries(ti);
            if (bt.vtableDescOff != DN2CPP_BPI_REF_NONE)
            {
                // Vtable overrides: copy the base vtable at the converter-baked
                // length (= the base type's slot count, which the ABI contract's
                // V lines freeze against the live base), then rewrite each
                // overridden slot to the N2M trampoline matching (slot, the
                // override's sigShape) in the base image's registration table.
                uint32_t vtableLen, overrideCount;
                const uint32_t* entries = vtdesc_at(img, bt.vtableDescOff, &vtableLen, &overrideCount);
                if (vtableLen == 0 || overrideCount == 0 || overrideCount > vtableLen)
                    interp_fail("BPI: malformed vtable description");
                if (base->vtable == nullptr)
                    interp_fail("BPI bind: vtable overrides on a base type without a vtable");
                auto** vt = static_cast<const void**>(
                    dn2cpp_alloc_atomic(vtableLen * sizeof(const void*)));
                std::memcpy(vt, base->vtable, vtableLen * sizeof(const void*));
                auto* targets = static_cast<PatchTarget*>(dn2cpp_alloc(vtableLen * sizeof(PatchTarget)));
                if (ti->targets != nullptr)
                    std::memcpy(targets, ti->targets, std::min(vtableLen, ti->slotCount) * sizeof(PatchTarget));
                for (uint32_t e = 0; e < overrideCount; e++)
                {
                    uint32_t slot = entries[e * 2];
                    uint32_t methodIdx = entries[e * 2 + 1];
                    if (slot >= vtableLen)
                        interp_fail("BPI: vtable override slot out of bounds");
                    if (methodIdx >= img->methodCount
                        || img->methods[methodIdx].declTypeIdx != t
                        || img->methods[methodIdx].vtableSlot != slot)
                        interp_fail("BPI: vtable override method mismatch");
                    vt[slot] = vtable_trampoline(img, methodIdx, slot, compiled_slot_row(ti, static_cast<int32_t>(slot)));
                    targets[slot] = { img, methodIdx };
                }
                dn2cpp_gc_store_ref(&ti->vtable, vt);
                dn2cpp_gc_write_barrier(targets);
                dn2cpp_gc_store_ref(&ti->targets, static_cast<const PatchTarget*>(targets));
                ti->slotCount = vtableLen;
            }
            // Interface implementations: a type with an ItfDesc run, or whose
            // vtable overrides a method its base implements an interface with,
            // gets its own interface-dispatch map, so AOT and interpreted
            // interface calls on a patch instance land on the interpreted body.
            // Every other type shares the map of its base.
            if (img->operands == nullptr && (bt.itfDescOff != DN2CPP_BPI_REF_NONE || ti->vtable != base->vtable))
                build_patch_itf_map(img, ti, base, bt.itfDescOff);
            dn2cpp_gc_store_ref(&img->patchTypes[t], static_cast<const Dn2CppTypeInfo*>(ti));
        }
    }

    bind_array_imports(img, true);

    materialize_patch_methods(img);
    if (img->operands != nullptr)
        attach_emitted_types(img, *links->emitted);

    // A register-format image gets one linear verification scan per method
    // before anything publishes: import binding and patch-type construction
    // are done, so call windows can read callee argCounts, and a failing
    // verify leaves the registry untouched (registration is below).
    if (img->regCode)
        verify_reg_code(img);

    // Interpreted frames join the shadow stack: one "DeclType.Method()" frame
    // name per MethodTable index, materialized eagerly (the loader is
    // single-threaded, so no synthesize-then-publish race exists, and a flag-off
    // base leaves frameNames null and pays nothing per interpreted call). Name
    // parity with the AOT guard is a DECLARED divergence — a NESTED patch type
    // renders its bare simple name, not "Ns.Outer+Inner", and there is no
    // " [shared generic]" mark because patch methods are never canonical bodies.
    // The pointer array is dn2cpp_alloc (scanned: hanging off the rooted image, it
    // is what keeps the name buffers alive); the buffers themselves are atomic.
    if (dn2cpp_shadow_stack_is_enabled() && img->methodCount > 0)
    {
        const char** names = static_cast<const char**>(
            dn2cpp_alloc(img->methodCount * sizeof(const char*)));
        for (uint32_t i = 0; i < img->methodCount; i++)
        {
            const Dn2CppBpiMethod& m = img->methods[i];
            if (m.declTypeIdx >= img->typeCount)
                interp_fail("BPI: method declaring-type index out of bounds");
            const char* typeName = img->patchTypes[m.declTypeIdx]->name;
            uint32_t nameLen;
            const char* name = pool_name(img, m.nameOff, &nameLen);
            size_t typeLen = std::strlen(typeName);
            char* buf = static_cast<char*>(dn2cpp_alloc_atomic(typeLen + 1 + nameLen + 3));
            std::memcpy(buf, typeName, typeLen);
            buf[typeLen] = '.';
            std::memcpy(buf + typeLen + 1, name, nameLen);
            std::memcpy(buf + typeLen + 1 + nameLen, "()", 3);
            dn2cpp_gc_store_ref(&names[i], static_cast<const char*>(buf));
        }
        dn2cpp_gc_store_ref(&img->frameNames, static_cast<const char* const*>(names));
    }

    return img;
}

namespace
{
extern const Dn2CppEmittedRows emitted_rows;
}

void dn2cpp_patch_publish(Dn2CppInterpImage* img)
{
    // File loads and in-memory loads append to the same root chain.
    static auto& publication = dn2cpp_never_destroyed<std::mutex>();
    std::lock_guard<std::mutex> lock(publication);
    dn2cpp_set_patch_virtual_method_resolver(&patch_slot_method);
    dn2cpp_set_patch_interface_method_resolver(&patch_interface_method_targets);
    if (img->operands != nullptr)
        dn2cpp_emitted_rows.store(&emitted_rows, std::memory_order_release);
    else if (img->typeCount > 0)
    {
        // Registry visibility: every constructed patch type-info becomes
        // resolvable by CLR FullName — to later loads' bind passes, to
        // Type.GetType(string), and to reflection-lite surfaces. Only name
        // lookups need this; GetType()/isinst/castclass/catch matching read
        // object headers and walk base chains. The side-chain is newest-first, so
        // re-loading a same-named type makes the newest registration visible
        // while instances of older loads keep their original type-info.
        // Registration runs after the whole construction loop, so a load that
        // fails partway publishes nothing.
        for (uint32_t t = 0; t < img->typeCount; t++)
            dn2cpp_type_registry_add(img->patchTypes[t]->name, img->patchTypes[t]);
    }

    for (uint32_t t = 0; t < img->typeCount; t++)
        __atomic_store_n(&static_cast<InterpTypeInfo*>(const_cast<Dn2CppTypeInfo*>(img->patchTypes[t]))->pending,
            0u, __ATOMIC_RELEASE);

    dn2cpp_gc_store_ref(&img->nextLoaded, g_loadedImages);
    __atomic_store_n(&g_loadedImages, img, __ATOMIC_RELEASE);
}

namespace
{

// Frame limits. Frames live on the native stack (conservatively scanned by
// the collector, so reference slots are GC-visible); the depth guard keeps
// runaway patch recursion from tearing through the native stack.
enum : int32_t
{
    kMaxStack = 64,
    kMaxFrame = 64,
    kMaxEH = 32,
    kMaxCallDepth = 1000,
};

// Boxes one eval-stack slot, as `box` and for the invoker/accessor-thunk
// boundary (the thunks unbox scalar payloads at obj+1); references and managed
// pointers pass through unboxed. An integer narrower than int32 truncates to its
// type and boxes as the int32 the emitted C++ widens it to: a boxed byte is 4 bytes,
// matching dn2cpp_byte_type.instanceSize.
Dn2CppObject* marshal_slot_to_object(const MarshalDesc& d, Slot v)
{
    auto box = [&d](auto payload) { return dn2cpp_box(d.boxType, &payload); };
    switch (d.kind)
    {
        case kElemRef:
        case kElemPtr:
        case kElemStruct: // the box moves to the callee
            return static_cast<Dn2CppObject*>(v.ref);
        case kElemI1: return box(static_cast<int32_t>(static_cast<int8_t>(v.i)));
        case kElemU1: return box(static_cast<int32_t>(static_cast<uint8_t>(v.i)));
        case kElemI2: return box(static_cast<int32_t>(static_cast<int16_t>(v.i)));
        case kElemU2: return box(static_cast<int32_t>(static_cast<uint16_t>(v.i)));
        case kElemI4: return box(static_cast<int32_t>(v.i));
        case kElemI8: return box(v.i);
        case kElemR4: return box(static_cast<float>(v.f));
        case kElemR8: return box(v.f);
        case kElemI: return box(static_cast<intptr_t>(v.i));
        default: interp_fail("interp: bad marshal kind");
    }
}

// Reads a scalar box payload into an eval-stack slot; i32 is kept sign-extended
// and f32 widened per the slot invariants. The low bytes of a narrow type's payload
// are its value: a store through an unbox pointer leaves the others as they were.
Slot load_boxed(uint32_t kind, const void* payload)
{
    return load_typed(kind, payload);
}

// Unboxes an invoker/accessor result back into an eval-stack slot; references
// and managed pointers are the pointer itself.
Slot marshal_object_to_slot(const MarshalDesc& d, Dn2CppObject* o)
{
    Slot s{};
    if (d.kind == kElemRef || d.kind == kElemPtr)
    {
        s.ref = o;
        return s;
    }
    if (d.kind == kElemStruct)
    {
        s.ref = owned_struct(d.boxType, o);
        return s;
    }
    if (o == nullptr)
        interp_fail("interp: a scalar import result came back unboxed");
    return load_boxed(d.kind, o + 1);
}

// Binds an import whose operand was a builder at load. Two threads can build the same
// binding; the first one is kept.
void bind_pending_import(const Dn2CppInterpImage* img, uint32_t idx, uint32_t wantKind)
{
    if (img->operands == nullptr || (wantKind | kPendingImport) != __atomic_load_n(&img->bindings[idx].kind, __ATOMIC_ACQUIRE))
    {
        if (__atomic_load_n(&img->bindings[idx].kind, __ATOMIC_ACQUIRE) == wantKind)
            return;
        interp_fail("interp: import kind mismatch");
    }
    auto* operand = img->resolve(img->operands->data[idx]);
    ImportBinding bound{};
    if (wantKind == DN2CPP_BPI_IMPORT_METHOD)
    {
        const Dn2CppEmittedImage emitted{ nullptr, nullptr, nullptr, nullptr, img->resolve };
        const Dn2CppILBindings links{ img->operands, nullptr, nullptr, nullptr, nullptr, &emitted };
        bind_method_import(img, img->imports[idx], bound, &links, reinterpret_cast<Dn2CppArrayRef*>(operand));
    }
    else
        bind_field_import(img, img->imports[idx], bound, reinterpret_cast<const Dn2CppFieldRef*>(operand));
    static auto& publication = dn2cpp_never_destroyed<std::mutex>();
    std::lock_guard<std::mutex> lock(publication);
    ImportBinding& b = img->bindings[idx];
    if (b.kind == wantKind)
        return;
    bound.kind = b.kind;
    b = bound;
    dn2cpp_gc_write_barrier(&b);
    __atomic_store_n(&b.kind, wantKind, __ATOMIC_RELEASE);
}

// Resolves an Import-tagged instruction operand to its bound import, checked
// against the expected import kind.
const ImportBinding& import_at(const Dn2CppInterpImage* img, uint32_t operand, uint32_t wantKind)
{
    if (DN2CPP_BPI_REF_TAG(operand) != DN2CPP_BPI_TAG_IMPORT)
        interp_fail("interp: unsupported entity-reference tag");
    uint32_t idx = DN2CPP_BPI_REF_INDEX(operand);
    if (idx >= img->importCount)
        interp_fail("BPI: import index out of bounds");
    const ImportBinding& b = img->bindings[idx];
    // Acquire: a pending import is bound while other threads run its image.
    if (__atomic_load_n(&b.kind, __ATOMIC_ACQUIRE) != wantKind)
        bind_pending_import(img, idx, wantKind);
    return b;
}

Dn2CppMetadataHandle<Dn2CppMethodInfo> patch_method_row(const Dn2CppInterpImage* img, uint32_t idx)
{
    if (img->patchMethods == nullptr || img->patchMethods[idx].declaringType == nullptr)
        interp_fail("BPI: a delegate target method has no metadata row");
    return &img->patchMethods[idx];
}

// The delegate helpers stay out of the dispatch loops, whose frames would otherwise hold
// every metadata row they decode.
DN2CPP_NOINLINE Dn2CppInterpDgFtn* load_delegate_method(const Dn2CppInterpImage* img,
    uint32_t operand)
{
    auto* c = static_cast<Dn2CppInterpDgFtn*>(dn2cpp_alloc(sizeof(Dn2CppInterpDgFtn)));
    c->magic = kDgFtnMagic;
    c->boundThis = nullptr;
    c->img = img;
    if (DN2CPP_BPI_REF_TAG(operand) == DN2CPP_BPI_TAG_PATCH)
    {
        uint32_t idx = DN2CPP_BPI_REF_INDEX(operand);
        if (idx >= img->methodCount)
            interp_fail("BPI: ldftn patch method index out of bounds");
        c->kind = img->liveTypes ? kDgFtnRow : kDgFtnPatch;
        c->methodIdx = idx;
        if (img->liveTypes)
            c->aotMethod = patch_method_row(img, idx);
    }
    else
    {
        const ImportBinding& b = import_at(img, operand, DN2CPP_BPI_IMPORT_METHOD);
        if (img->liveTypes && b.method == nullptr && (!b.isInstance || b.intrinsicDelegate == nullptr))
            unresolved_import(img, img->imports[DN2CPP_BPI_REF_INDEX(operand)], "delegate target");
        dg_ftn_bind_aot(c, b, img->liveTypes);
    }
    return c;
}

// Only a Type import selects delegate construction. Validate it before
// consuming operands and leave all other references to the constructor path.
const Dn2CppTypeInfo* delegate_newobj_type(const Dn2CppInterpImage* img, uint32_t operand)
{
    if (DN2CPP_BPI_REF_TAG(operand) != DN2CPP_BPI_TAG_IMPORT)
        return nullptr;
    uint32_t idx = DN2CPP_BPI_REF_INDEX(operand);
    if (idx >= img->importCount || img->bindings[idx].kind != DN2CPP_BPI_IMPORT_TYPE)
        return nullptr;
    const Dn2CppTypeInfo* dti = img->bindings[idx].type;
    if (dti == nullptr || (dti->flags & DN2CPP_TF_DELEGATE) == 0)
        interp_fail("BPI bind: delegate newobj type import is not a delegate");
    return dti;
}

[[noreturn]] void refuse_delegate(const Dn2CppTypeInfo* dti, const Dn2CppInterpDgFtn* c, const char* reason)
{
    interp_fail((std::string("interp: a ") + dti->name + " over " + c->aotMethod->declaringType->name + "::"
        + c->aotMethod->name + reason).c_str());
}

DN2CPP_NOINLINE Dn2CppObject* bind_delegate(const Dn2CppTypeInfo* dti, Slot targetSlot, Slot ftnSlot)
{
    auto* c = static_cast<Dn2CppInterpDgFtn*>(ftnSlot.ref);
    if (c == nullptr || c->magic != kDgFtnMagic)
        interp_fail("interp: delegate newobj without a method reference (ldftn)");
    auto* target = static_cast<Dn2CppObject*>(targetSlot.ref);
    // A compiled entry takes the receiver from the delegate, which an open one lacks.
    if (c->kind == kDgFtnRow || (c->kind == kDgFtnAot && c->img->liveTypes && c->aotMethod != nullptr
            && dg_invoke_param_count(dti) == static_cast<int32_t>(c->aotArgCount) + 1))
    {
        void* thunk = find_dg_thunk(dti);
        if (thunk == nullptr)
            refuse_delegate(dti, c, " has an Invoke signature outside the bridged surface");
        auto* bound = dn2cpp_delegate_bind_row(dti, thunk, target, c->aotMethod, c->aotDeclType, /*exact*/ !c->dispatched);
        if (bound == nullptr)
            refuse_delegate(dti, c, " does not match its Invoke signature or its target");
        return bound;
    }
    auto* dg = static_cast<Dn2CppDelegate*>(dn2cpp_alloc(sizeof(Dn2CppDelegate)));
    dg->type = dti;
    dg->prev = nullptr;
    if (c->kind == kDgFtnPatch)
    {
        // A static patch method legitimately captures null. Invoke arity
        // distinguishes it from an instance method with a missing receiver.
        check_patch_delegate_null_this(c->img, c->methodIdx, dti, target);
        c->type = &dn2cpp_patchbind_type;
        dn2cpp_gc_store_ref(&c->boundThis, target);
        void* thunk = find_dg_thunk(dti);
        if (thunk == nullptr)
            interp_fail("BPI bind: no delegate thunk (Invoke signature outside the bridged surface)");
        dn2cpp_gc_store_ref(&dg->target, reinterpret_cast<Dn2CppObject*>(c));
        dg->method = thunk;
    }
    else
    {
        // AOT targets are always bound instance methods.
        if (target == nullptr)
            throw_delegate_null_this();
        if (!dg_aot_target_ok(c, target) || (c->dispatched && target->type != c->boundThis->type))
            interp_fail(kImportRecvFail);
        if (!dg_aot_signature_ok(c, dti))
            interp_fail("interp: the delegate target's signature is not the delegate's Invoke signature");
        dn2cpp_gc_store_ref(&dg->target, target);
        dg->method = c->aotFn;
        dg->identity = dg_aot_identity(c);
    }
    return dg;
}

// Resolves a type-operand EntityRef (isinst/castclass/ldtoken) to a live
// type-info: a Primitive-tagged reference to its runtime type, an Import-tagged
// reference to its bound base-image type, a PatchEntity-tagged reference to the
// loader-constructed patch type-info. All feed the shared
// dn2cpp_isinst/dn2cpp_castclass base-chain walk — a patch type-info's base
// chain is fully wired at load, so no interpreter-specific matching exists.
const Dn2CppTypeInfo* type_operand(const Dn2CppInterpImage* img, uint32_t ref)
{
    switch (DN2CPP_BPI_REF_TAG(ref))
    {
        case DN2CPP_BPI_TAG_PRIM:
        {
            const Dn2CppTypeInfo* ti = primitive_desc(DN2CPP_BPI_REF_INDEX(ref)).boxType;
            if (ti == nullptr)
                interp_fail("BPI: unsupported primitive type reference");
            return ti;
        }
        case DN2CPP_BPI_TAG_IMPORT:
        {
            uint32_t idx = DN2CPP_BPI_REF_INDEX(ref);
            if (idx >= img->importCount || img->bindings[idx].kind != DN2CPP_BPI_IMPORT_TYPE)
                interp_fail("BPI: type reference import out of bounds");
            const Dn2CppTypeInfo* ti = img->bindings[idx].type;
            if (ti == nullptr)
                interp_fail("BPI bind: unresolved type import in a type test");
            return ti;
        }
        case DN2CPP_BPI_TAG_PATCH:
        {
            uint32_t idx = DN2CPP_BPI_REF_INDEX(ref);
            if (idx >= img->typeCount || img->patchTypes[idx] == nullptr)
                interp_fail("BPI: type reference patch index out of bounds");
            return img->patchTypes[idx];
        }
        default:
            interp_fail("interp: unsupported type-reference tag");
    }
}

[[noreturn]] void throw_type_load(const Dn2CppInterpImage* img, const Dn2CppTypeInfo* type)
{
    // The glue raises it: it knows the builder's assembly.
    img->resolve(reinterpret_cast<Dn2CppObject*>(dn2cpp_get_type_from_handle(type)));
    interp_fail("Emit: a type is used before it is created");
}

// The type an instruction executes with. An emitted type can still be only declared.
const Dn2CppTypeInfo* type_ref_at(const Dn2CppInterpImage* img, uint32_t ref)
{
    const Dn2CppTypeInfo* type = type_operand(img, ref);
    if (img->operands != nullptr && DN2CPP_BPI_REF_TAG(ref) == DN2CPP_BPI_TAG_IMPORT)
        if (const auto* emitted = try_interp_type_info(type); emitted != nullptr
            && __atomic_load_n(&emitted->pending, __ATOMIC_ACQUIRE) != 0)
            throw_type_load(img, type);
    return type;
}

// The invoker-thunk ABI shared by every emitted member (docs in dn2cpp.h at
// Dn2CppMethodInfo::invoker).
using InvokerFn = Dn2CppObject* (*)(void*, Dn2CppObject*, Dn2CppObject**, const Dn2CppTypeInfo*);

// Both constructor mouths initialize exact aggregates through the same prefix.
// A base call reuses its non-null receiver; newobj allocates before entering here.
static void exc_init_aggregate(const ImportBinding& b, Dn2CppObject* self,
    Dn2CppObject** callArgs)
{
    Dn2CppObject* messageArg = b.excMsgArg >= 0 ? callArgs[b.excMsgArg] : nullptr;
    if (!intrinsic_arg_ok(kArgString, messageArg))
        interp_fail(kIntrinsicArgFail);
    Dn2CppArrayRef* inner = nullptr;
    if (b.excArrayArg >= 0)
    {
        Dn2CppObject* argument = callArgs[b.excArrayArg];
        if (argument == nullptr)
            dn2cpp_throw_argument_null_param("innerExceptions");
        if (argument->type == nullptr || !intrinsic_arg_ok(kArgRefArray, argument)
            || argument->type->arrayRank != 1 || argument->type->elementType == nullptr
            || dn2cpp_typeinfo_assignable(argument->type->elementType, &dn2cpp_exception_type) == 0)
            interp_fail(kIntrinsicArgFail);
        inner = reinterpret_cast<Dn2CppArrayRef*>(argument);
        for (int32_t i = 0; i < inner->length; i++)
            if (inner->data[i] != nullptr && !receiver_is_a(&dn2cpp_exception_type, inner->data[i]))
                interp_fail(kIntrinsicArgFail);
    }
    else if (b.excInnerArg >= 0)
    {
        Dn2CppObject* single = callArgs[b.excInnerArg];
        if (single == nullptr)
            dn2cpp_throw_argument_null_param("innerException");
        if (!receiver_is_a(&dn2cpp_exception_type, single))
            interp_fail(kIntrinsicArgFail);
        inner = dn2cpp_newarr_ref(1);
        dn2cpp_gc_store_ref(&inner->data[0], single);
    }
    auto* message = reinterpret_cast<Dn2CppString*>(messageArg);
    dn2cpp_aggregate_exception_init(self, inner, message);
}

// `self` is non-null: both interpreter call mouths guard before seeding.
// Ordinary opaque or unreached exception ctors keep their positional seed behavior.
static void exc_seed_and_run_base_ctor(const ImportBinding& b, Dn2CppObject* self,
    Dn2CppObject** callArgs)
{
    // An emitted class over the runtime's own exception would lose its overrides: that type
    // has no vtable for compiled code to dispatch through.
    if (b.gvmDispatcher != nullptr)
        throw_call_without_body(b);
    dn2cpp_run_initializer(b.initializer);
    if (b.aggregateCtor)
    {
        exc_init_aggregate(b, self, callArgs);
        return;
    }
    auto* e = reinterpret_cast<Dn2CppExceptionObject*>(self);
    if (b.excMsgArg >= 0)
        dn2cpp_gc_store_ref(&e->message,
            reinterpret_cast<Dn2CppString*>(callArgs[b.excMsgArg]));
    if (b.excInnerArg >= 0)
        dn2cpp_gc_store_ref(&e->inner, callArgs[b.excInnerArg]);
    // Seed the base COR_E_EXCEPTION default before the base body runs, matching the
    // AOT newobj intercept: a derived ctor's own set_HResult (above this in the
    // chain) then overwrites it with the per-type value. The general newobj that
    // allocated `self` zero-fills, so without this a patch exception relying on the
    // base default would read HResult 0. (kShapeExceptionNew allocates via
    // dn2cpp_exception_new, which already seeds, and does not reach here.)
    e->hresult = static_cast<int32_t>(0x80131500);
    if (b.fnPtr != nullptr)
        reinterpret_cast<InvokerFn>(b.invoker)(b.fnPtr, self, callArgs, nullptr);
}

enum class CmpOp
{
    Eq,
    Ne,
    Lt,
    Le,
    Gt,
    Ge,
};

template <typename T>
bool cmp_num(CmpOp op, T x, T y)
{
    switch (op)
    {
        case CmpOp::Eq: return x == y;
        case CmpOp::Ne: return x != y;
        case CmpOp::Lt: return x < y;
        case CmpOp::Le: return x <= y;
        case CmpOp::Gt: return x > y;
        case CmpOp::Ge: return x >= y;
    }
    return false;
}

// Evaluates one comparison over the hinted operand kind. For floats, `un`
// means "unordered or" (ECMA-335 III.1.5) — NaN makes the .un forms true; for
// integers it selects the unsigned interpretation; for references only
// (in)equality exists (cgt.un doubles as the "!= null" pattern).
bool interp_cmp(uint32_t kind, CmpOp op, bool un, Slot a, Slot b)
{
    switch (kind)
    {
        case kKindI32:
            return un ? cmp_num(op, static_cast<uint32_t>(a.i), static_cast<uint32_t>(b.i))
                      : cmp_num(op, static_cast<int32_t>(a.i), static_cast<int32_t>(b.i));
        case kKindI64:
            return un ? cmp_num(op, static_cast<uint64_t>(a.i), static_cast<uint64_t>(b.i))
                      : cmp_num(op, a.i, b.i);
        case kKindF32:
        case kKindF64:
        {
            double x = a.f, y = b.f;
            if (!un)
                return cmp_num(op, x, y);
            switch (op)
            {
                case CmpOp::Eq: return x == y;
                case CmpOp::Ne: return !(x == y);
                case CmpOp::Lt: return !(x >= y);
                case CmpOp::Le: return !(x > y);
                case CmpOp::Gt: return !(x <= y);
                case CmpOp::Ge: return !(x < y);
            }
            return false;
        }
        case kKindRef:
            switch (op)
            {
                case CmpOp::Eq: return a.ref == b.ref;
                case CmpOp::Ne: return a.ref != b.ref;
                case CmpOp::Gt: // cgt.un on refs: the canonical "!= null" pattern
                    if (un)
                        return a.ref != b.ref;
                    break;
                default:
                    break;
            }
            interp_fail("interp: ordered comparison on references");
        default:
            interp_fail("interp: bad comparison kind hint");
    }
}

// Evaluates one binary arithmetic instruction (add..rem.un, and/or/xor) over
// the hinted operand kind. Integer add/sub/mul use unsigned arithmetic for
// well-defined wraparound; div/rem delegate the two trapping cases to the same
// dn2cpp_div_signed / dn2cpp_rem_signed / _unsigned guards the EMITTED code
// takes (dn2cpp_core.h), so the two execution modes cannot answer a fault
// differently.
//
// SHARE those guards rather than copying their arms: a copy answers `x % -1`
// with 0, where real .NET raises OverflowException for `int.MinValue % -1`
// exactly as it does for the division.
Slot interp_binary(uint16_t op, uint32_t kind, Slot a, Slot b)
{
    Slot s;
    switch (kind)
    {
        case kKindI32:
        {
            int32_t x = static_cast<int32_t>(a.i), y = static_cast<int32_t>(b.i);
            uint32_t ux = static_cast<uint32_t>(x), uy = static_cast<uint32_t>(y);
            int32_t r;
            switch (op)
            {
                case 0x58: r = static_cast<int32_t>(ux + uy); break; // add
                case 0x59: r = static_cast<int32_t>(ux - uy); break; // sub
                case 0x5A: r = static_cast<int32_t>(ux * uy); break; // mul
                case 0x5B: r = dn2cpp_div_signed<int32_t>(x, y); break;                      // div
                case 0x5C: r = static_cast<int32_t>(dn2cpp_div_unsigned<uint32_t>(ux, uy)); break; // div.un
                case 0x5D: r = dn2cpp_rem_signed<int32_t>(x, y); break;                      // rem
                case 0x5E: r = static_cast<int32_t>(dn2cpp_rem_unsigned<uint32_t>(ux, uy)); break; // rem.un
                case 0x5F: r = x & y; break; // and
                case 0x60: r = x | y; break; // or
                case 0x61: r = x ^ y; break; // xor
                default: interp_fail("interp: bad binary opcode");
            }
            s.i = r; // sign-extended: the i32 slot invariant
            return s;
        }
        case kKindI64:
        {
            int64_t x = a.i, y = b.i;
            uint64_t ux = static_cast<uint64_t>(x), uy = static_cast<uint64_t>(y);
            switch (op)
            {
                case 0x58: s.i = static_cast<int64_t>(ux + uy); break; // add
                case 0x59: s.i = static_cast<int64_t>(ux - uy); break; // sub
                case 0x5A: s.i = static_cast<int64_t>(ux * uy); break; // mul
                case 0x5B: s.i = dn2cpp_div_signed<int64_t>(x, y); break;                      // div
                case 0x5C: s.i = static_cast<int64_t>(dn2cpp_div_unsigned<uint64_t>(ux, uy)); break; // div.un
                case 0x5D: s.i = dn2cpp_rem_signed<int64_t>(x, y); break;                      // rem
                case 0x5E: s.i = static_cast<int64_t>(dn2cpp_rem_unsigned<uint64_t>(ux, uy)); break; // rem.un
                case 0x5F: s.i = x & y; break; // and
                case 0x60: s.i = x | y; break; // or
                case 0x61: s.i = x ^ y; break; // xor
                default: interp_fail("interp: bad binary opcode");
            }
            return s;
        }
        case kKindF32:
        {
            float x = static_cast<float>(a.f), y = static_cast<float>(b.f);
            float r;
            switch (op)
            {
                case 0x58: r = x + y; break;           // add
                case 0x59: r = x - y; break;           // sub
                case 0x5A: r = x * y; break;           // mul
                case 0x5B: r = x / y; break;           // div
                case 0x5D: r = std::fmod(x, y); break; // rem
                default: interp_fail("interp: bad float binary opcode");
            }
            s.f = r;
            return s;
        }
        case kKindF64:
        {
            double x = a.f, y = b.f;
            switch (op)
            {
                case 0x58: s.f = x + y; break;             // add
                case 0x59: s.f = x - y; break;             // sub
                case 0x5A: s.f = x * y; break;             // mul
                case 0x5B: s.f = x / y; break;             // div
                case 0x5D: s.f = std::fmod(x, y); break;   // rem
                default: interp_fail("interp: bad float binary opcode");
            }
            return s;
        }
        default:
            interp_fail("interp: bad arithmetic kind hint");
    }
}

// An integer in its slot form: 32 bits and wider ride sign-extended whatever
// their signedness, narrower ones already fit an int32.
template <typename T>
int64_t integer_slot(T x)
{
    if constexpr (sizeof(T) >= sizeof(int32_t))
        return static_cast<std::make_signed_t<T>>(x);
    else
        return x;
}

template <typename T>
Slot checked_binary(uint32_t op, int64_t a, int64_t b)
{
    const T x = static_cast<T>(a), y = static_cast<T>(b);
    T r;
    const bool overflow = op == 0xD6 || op == 0xD7 ? __builtin_add_overflow(x, y, &r)
        : op == 0xD8 || op == 0xD9 ? __builtin_mul_overflow(x, y, &r)
        : __builtin_sub_overflow(x, y, &r);
    if (overflow)
        dn2cpp_overflow();
    Slot s{};
    s.i = integer_slot(r);
    return s;
}

// R_BIN: the binary operations without a width-specialized register opcode.
Slot interp_general_binary(uint32_t op, uint32_t kind, Slot a, Slot b)
{
    // A native int computes at pointer width, whose slot form is the same.
    if (kind == kKindI)
        kind = sizeof(void*) == 8 ? kKindI64 : kKindI32;
    const bool wide = kind == kKindI64;
    Slot s{};
    switch (op)
    {
        case 0x62: // shl
            s.i = wide ? static_cast<int64_t>(static_cast<uint64_t>(a.i) << (b.i & 63))
                : static_cast<int32_t>(static_cast<uint32_t>(a.i) << (b.i & 31));
            return s;
        case 0x63: // shr
            s.i = wide ? a.i >> (b.i & 63) : static_cast<int32_t>(a.i) >> (b.i & 31);
            return s;
        case 0x64: // shr.un
            s.i = wide ? static_cast<int64_t>(static_cast<uint64_t>(a.i) >> (b.i & 63))
                : static_cast<int32_t>(static_cast<uint32_t>(a.i) >> (b.i & 31));
            return s;
        case 0xD6: // add.ovf
        case 0xD8: // mul.ovf
        case 0xDA: // sub.ovf
            return wide ? checked_binary<int64_t>(op, a.i, b.i) : checked_binary<int32_t>(op, a.i, b.i);
        case 0xD7: // add.ovf.un
        case 0xD9: // mul.ovf.un
        case 0xDB: // sub.ovf.un
            return wide ? checked_binary<uint64_t>(op, a.i, b.i) : checked_binary<uint32_t>(op, a.i, b.i);
        default:
            return interp_binary(static_cast<uint16_t>(op), kind, a, b);
    }
}

// R_CONV's mode bits above the target's primitive code.
enum : uint32_t
{
    kConvChecked = 0x100,  // conv.ovf.*
    kConvUnsigned = 0x200, // read an integer operand as unsigned
};

template <typename TTo, typename TFrom>
int64_t convert_integer(TFrom v, bool checked)
{
    if (checked)
        return integer_slot(dn2cpp_create_checked<TTo>(v));
    if constexpr (std::is_floating_point_v<TFrom>)
        return integer_slot(dn2cpp_convert_to_integer_native<TTo>(v));
    else
        return integer_slot(static_cast<TTo>(v));
}

template <typename TFrom>
Slot convert_from(TFrom v, uint32_t mode)
{
    const bool checked = (mode & kConvChecked) != 0;
    Slot s{};
    switch (mode & 0xFFu)
    {
        case kPrimSByte: s.i = convert_integer<int8_t>(v, checked); break;
        case kPrimByte: s.i = convert_integer<uint8_t>(v, checked); break;
        case kPrimInt16: s.i = convert_integer<int16_t>(v, checked); break;
        case kPrimUInt16: s.i = convert_integer<uint16_t>(v, checked); break;
        case kPrimInt32: s.i = convert_integer<int32_t>(v, checked); break;
        case kPrimUInt32: s.i = convert_integer<uint32_t>(v, checked); break;
        case kPrimInt64: s.i = convert_integer<int64_t>(v, checked); break;
        case kPrimUInt64: s.i = convert_integer<uint64_t>(v, checked); break;
        case kPrimIntPtr: s.i = convert_integer<intptr_t>(v, checked); break;
        case kPrimUIntPtr: s.i = convert_integer<uintptr_t>(v, checked); break;
        case kPrimSingle: s.f = static_cast<float>(v); break;
        case kPrimDouble: s.f = static_cast<double>(v); break;
        default: interp_fail("interp: bad conversion target");
    }
    return s;
}

// R_CONV: `kind` is the operand's stack kind, `mode` the target and mode bits.
Slot interp_convert(uint32_t kind, uint32_t mode, Slot v)
{
    const bool isUnsigned = (mode & kConvUnsigned) != 0;
    switch (kind)
    {
        case kKindI32:
            return isUnsigned ? convert_from(static_cast<uint32_t>(v.i), mode)
                : convert_from(static_cast<int32_t>(v.i), mode);
        case kKindI64:
            return isUnsigned ? convert_from(static_cast<uint64_t>(v.i), mode) : convert_from(v.i, mode);
        case kKindI:
            return isUnsigned ? convert_from(static_cast<uintptr_t>(v.i), mode)
                : convert_from(static_cast<intptr_t>(v.i), mode);
        case kKindF32:
        case kKindF64: return convert_from(v.f, mode);
        default: interp_fail("interp: bad conversion operand kind");
    }
}

// The method row an ldtoken operand names.
Dn2CppMetadataHandle<Dn2CppMethodInfo> method_ref_at(const Dn2CppInterpImage* img, uint32_t ref)
{
    Dn2CppMetadataHandle<Dn2CppMethodInfo> row = nullptr;
    if (DN2CPP_BPI_REF_TAG(ref) == DN2CPP_BPI_TAG_IMPORT)
    {
        row = import_at(img, ref, DN2CPP_BPI_IMPORT_METHOD).method;
        // The intrinsic table binds without a row, but an emitted image holds the handle.
        if (row == nullptr && img->operands != nullptr)
            row = reinterpret_cast<const Dn2CppMethodRef*>(img->operands->data[DN2CPP_BPI_REF_INDEX(ref)])->method;
    }
    else if (DN2CPP_BPI_REF_TAG(ref) == DN2CPP_BPI_TAG_PATCH && ref < img->methodCount
        && img->patchMethods != nullptr && img->patchMethods[ref].declaringType != nullptr)
        row = &img->patchMethods[ref];
    if (row == nullptr)
        interp_fail("BPI: ldtoken names a method without reflection metadata");
    return row;
}

// One executing patch-method frame: the pieces the dispatch loop and the EH
// machinery share. `frame`/`stack`/`handlerExc` live on interp_call's native
// stack (conservatively scanned, so reference slots — including a caught
// exception — stay GC-visible).
struct InterpFrame
{
    const Dn2CppInterpImage* img;
    const Dn2CppBpiMethod* m;
    const Dn2CppBpiInsn* code;
    const Dn2CppBpiEH* eh;     // the method's EHTable run (null when ehCount == 0)
    Slot* frame;
    Slot* stack;
    Dn2CppObject** handlerExc; // per-EH-record caught exception (the rethrow source)
    int32_t sp;
    int32_t depth;
};

// Nested runs share the frame. Only exception dispatch can request Resume.
enum class ExecKind
{
    Return,
    EndFinally,
    EndFilter,
    Resume,
};

struct ExecResult
{
    ExecKind kind;
    Slot value;
};

Slot interp_call(const Dn2CppInterpImage* img, uint32_t methodIdx, const Slot* args, int32_t depth);

// Runs a patch type's static constructor lazily, through the run-once guard AOT types
// use: before the first static-field access on the type and before the first call into it
// from outside.
void interp_ensure_cctor(const Dn2CppInterpImage* img, uint32_t typeIdx, int32_t depth)
{
    if (typeIdx >= img->typeCount)
        interp_fail("BPI: cctor-guard type index out of bounds");
    if (img->ensureRetained != nullptr)
        return img->ensureRetained();
    if ((img->types[typeIdx].flags & DN2CPP_BPI_TF_HAS_CCTOR) == 0
        || img->initialized[typeIdx].load(std::memory_order_acquire) != 0)
        return;
    struct Initializer
    {
        const Dn2CppInterpImage* img;
        uint32_t methodIdx;
        int32_t depth;
    } initializer{ img, img->types[typeIdx].methodStart, depth };
    dn2cpp_cctor_run_once(&img->initialized[typeIdx], [](void* argument) {
        const auto& run = *static_cast<const Initializer*>(argument);
        interp_call(run.img, run.methodIdx, nullptr, run.depth + 1);
    }, &initializer, img->patchTypes[typeIdx]->name);
}

// Resolves a PatchEntity static-field operand to its storage cell, running
// the declaring type's lazy-cctor guard first (`a` = the field reference,
// `b` = the declaring TypeTable index, baked by the converter).
Slot* patch_static_addr(const Dn2CppInterpImage* img, uint32_t a, uint32_t b, int32_t depth)
{
    uint32_t idx = DN2CPP_BPI_REF_INDEX(a);
    if (idx >= img->fieldCount)
        interp_fail("BPI: patch field index out of bounds");
    uint32_t slot = img->fields[idx].staticSlot;
    if (slot == DN2CPP_BPI_REF_NONE || slot >= img->staticCount)
        interp_fail("BPI: patch field has no static slot");
    interp_ensure_cctor(img, b, depth);
    return &img->statics[slot];
}

// The address of a static field's value: its cell, or the payload of the box a struct's holds.
void* patch_static_storage(const Dn2CppInterpImage* img, uint32_t idx, Slot* cell)
{
    return img->fieldKinds[idx] == kElemStruct ? static_cast<void*>(static_cast<Dn2CppObject*>(cell->ref) + 1)
        : static_cast<void*>(cell);
}

// A field's value at its address: a struct field's in a box of its own.
DN2CPP_FORCE_INLINE Slot load_field_storage(const Dn2CppInterpImage* img, uint32_t idx, const void* p)
{
    if (img->fieldKinds[idx] != kElemStruct)
        return load_typed(img->fieldKinds[idx], p);
    Slot v{};
    v.ref = box_struct(img->fieldStructs[idx], p);
    return v;
}

DN2CPP_FORCE_INLINE void store_field_storage(const Dn2CppInterpImage* img, uint32_t idx, void* p, Slot v)
{
    if (img->fieldKinds[idx] != kElemStruct)
        store_typed(img->fieldKinds[idx], p, v);
    else
        dn2cpp_gc_memmove_refs(p, static_cast<Dn2CppObject*>(v.ref) + 1, struct_size(img->fieldStructs[idx]));
}

Slot load_patch_static(const Dn2CppInterpImage* img, uint32_t a, uint32_t b, int32_t depth)
{
    Slot* cell = patch_static_addr(img, a, b, depth);
    const uint32_t idx = DN2CPP_BPI_REF_INDEX(a);
    return load_field_storage(img, idx, patch_static_storage(img, idx, cell));
}

void store_patch_static(const Dn2CppInterpImage* img, uint32_t a, Slot* cell, Slot value)
{
    const uint32_t idx = DN2CPP_BPI_REF_INDEX(a);
    store_field_storage(img, idx, patch_static_storage(img, idx, cell), value);
}

// Validate the field before consuming either operand from the evaluation stack.
uint32_t patch_instance_index(const Dn2CppInterpImage* img, uint32_t operand, bool store)
{
    uint32_t idx = DN2CPP_BPI_REF_INDEX(operand);
    if (idx >= img->fieldCount)
        interp_fail("BPI: patch field index out of bounds");
    if (img->fields[idx].staticSlot != DN2CPP_BPI_REF_NONE)
        interp_fail(store ? "interp: stfld on a static patch field"
                          : "interp: ldfld on a static patch field");
    return idx;
}

Dn2CppObject* field_receiver(void* ref)
{
    if (ref == nullptr)
        dn2cpp_throw_null_reference();
    return static_cast<Dn2CppObject*>(ref);
}

char* patch_instance_addr(const Dn2CppInterpImage* img, uint32_t idx, void* receiver)
{
    auto* obj = field_receiver(receiver);
    return reinterpret_cast<char*>(obj) + img->instFieldOffsets[idx];
}

DN2CPP_FORCE_INLINE Slot load_patch_field(const Dn2CppInterpImage* img, uint32_t idx, void* receiver)
{
    return load_field_storage(img, idx, patch_instance_addr(img, idx, receiver));
}

DN2CPP_FORCE_INLINE void store_patch_field(const Dn2CppInterpImage* img, uint32_t idx,
    void* receiver, Slot v)
{
    store_field_storage(img, idx, patch_instance_addr(img, idx, receiver), v);
}

// The storage a managed pointer names: the pointer in `s`, or `s` itself.
DN2CPP_FORCE_INLINE void* indirect_addr(Slot& s, uint32_t access)
{
    if ((access & kIndirectRegister) != 0)
        return &s;
    if (s.ref == nullptr)
        dn2cpp_throw_null_reference();
    return s.ref;
}

DN2CPP_FORCE_INLINE Slot load_indirect(uint32_t kind, const void* p)
{
    if (kind != kElemRef)
        return load_typed(kind, p);
    Slot v{};
    v.ref = dn2cpp_byref_load_ref(p);
    return v;
}

// A managed pointer may name the native stack, whose stores need no barrier.
DN2CPP_FORCE_INLINE void store_indirect(uint32_t kind, void* p, Slot v)
{
    if (kind != kElemRef)
    {
        store_typed(kind, p, v);
        return;
    }
    dn2cpp_store_release(static_cast<Dn2CppObject**>(p),
        dn2cpp_byref_store_value(p, static_cast<Dn2CppObject*>(v.ref)));
    dn2cpp_gc_write_barrier_if_heap(p);
}

// Staticness precedes operand reads. Return the owning view so a packed
// field stays decoded until its accessor runs, after the receiver check.
DN2CPP_FORCE_INLINE auto import_field_view(const ImportBinding& b, bool isStatic)
{
    auto fi = b.field.operator->();
    if (((fi->attrs & DN2CPP_FLDA_STATIC) != 0) != isStatic)
        interp_fail("interp: field import staticness mismatch");
    return fi;
}

void* emitted_field_address(const Dn2CppFieldInfo* row, Dn2CppObject* receiver);

// The storage of an emitted field, or of a compiled one whose row has an address accessor,
// after the initializer guard its getter runs; null for a row without one. The receiver of a
// value type's field is the address of the value.
template <typename View>
DN2CPP_FORCE_INLINE void* field_address(const ImportBinding& b, const View& fi, Dn2CppObject* obj)
{
    if ((fi->attrs & DN2CPP_FLDA_ADDRESS) != 0)
        return reinterpret_cast<void*>(fi->valueCheck(obj));
    if (fi->getter == &dn2cpp_emitted_field_getter)
        return emitted_field_address(b.field.native(), obj);
    if (obj != nullptr && (fi->declaringType->flags & DN2CPP_TF_VALUETYPE) != 0)
        interp_fail("interp: the base image gives no address for a struct's field");
    return nullptr;
}

template <typename View>
DN2CPP_FORCE_INLINE Slot load_import_field(const ImportBinding& b, const View& fi, Dn2CppObject* obj)
{
    if (void* address = field_address(b, fi, obj))
    {
        if (b.fieldVal.kind == kElemStruct)
        {
            Slot v{};
            v.ref = box_struct(b.fieldVal.boxType, address);
            return v;
        }
        return load_indirect(b.fieldVal.kind == kElemPtr ? kElemI : b.fieldVal.kind, address);
    }
    const auto getter = fi->getter;
    if (getter == nullptr)
        interp_fail("interp: field has no reflectable storage");
    return marshal_object_to_slot(b.fieldVal, getter(obj));
}

template <typename View>
void store_import_field(const ImportBinding& b, const View& fi, Dn2CppObject* obj, const Slot& value)
{
    if (void* address = field_address(b, fi, obj))
    {
        if (b.fieldVal.kind == kElemStruct)
            dn2cpp_gc_memmove_refs(address, static_cast<Dn2CppObject*>(value.ref) + 1,
                struct_size(b.fieldVal.boxType));
        else
            store_indirect(b.fieldVal.kind == kElemPtr ? kElemI : b.fieldVal.kind, address, value);
        return;
    }
    const auto setter = fi->setter;
    if (setter == nullptr)
        interp_fail("interp: field has no reflectable storage");
    setter(obj, marshal_slot_to_object(b.fieldVal, value));
}

void* import_field_address(const ImportBinding& b, bool isStatic, Dn2CppObject* obj)
{
    const auto fi = import_field_view(b, isStatic);
    void* address = field_address(b, fi, obj);
    if (address == nullptr)
        interp_fail("interp: the base image gives no address for a compiled field");
    return address;
}

// A member of Nullable<T> on the value at `address`, through the boxes that `box` and
// unbox.any exchange. `args` are the call's parameters.
Slot call_nullable(const ImportBinding& b, void* address, const Slot* args)
{
    const Dn2CppTypeInfo* type = b.type;
    Slot result{};
    if (b.nullableMember == kNullableCtor)
    {
        auto* value = marshal_slot_to_object(b.arg(0), args[0]);
        auto* made = dn2cpp_rebox_to_nullable(value, dn2cpp_get_type_from_handle(type));
        dn2cpp_gc_memmove_refs(address, made + 1, struct_size(type));
        return result;
    }
    auto* value = dn2cpp_rebox_from_nullable(box_struct(type, address)); // null or a boxed T
    switch (b.nullableMember)
    {
        case kNullableHasValue:
            result.i = value != nullptr;
            break;
        case kNullableValue:
            if (value == nullptr)
                dn2cpp_throw_invalid_operation_msg("Cannot read the Value property of a Nullable object "
                    "that has no value. Check HasValue before reading Value.");
            return marshal_object_to_slot(b.ret, value);
        case kNullableValueOrDefault:
            if (value != nullptr)
                return marshal_object_to_slot(b.ret, value);
            if (b.argCount == 1)
                return args[0];
            if (b.ret.kind == kElemStruct)
                result.ref = new_struct(b.ret.boxType);
            break;
        case kNullableToString:
            result.ref = value == nullptr ? dn2cpp_string_literal(u"", 0) : dn2cpp_object_tostring_virtual(value);
            break;
        case kNullableHashCode:
            result.i = value == nullptr ? 0 : dn2cpp_object_gethashcode(value);
            break;
        case kNullableEquals:
        {
            auto* other = static_cast<Dn2CppObject*>(args[0].ref);
            result.i = value == nullptr ? other == nullptr : dn2cpp_object_equals_virtual(value, other);
            break;
        }
        default:
            interp_fail("interp: bad Nullable<T> member");
    }
    return result;
}

// Resolve the array type before taking the length operand. A negative length
// in turn faults before the allocation kind is checked.
const Dn2CppTypeInfo* newarr_type_at(const Dn2CppInterpImage* img, uint32_t operand)
{
    const Dn2CppTypeInfo* ti = type_ref_at(img, operand);
    if ((ti->flags & DN2CPP_TF_ARRAY) == 0)
        interp_fail("BPI: newarr type reference is not an array type");
    return ti;
}

// I4 and reference arrays have their own layouts. Only ArrayN carries a
// packed width, shared by allocation and the check against the live header.
int32_t packed_element_width(uint32_t kind)
{
    if (kind == kElemI4 || kind == kElemRef)
        interp_fail("interp: bad array element kind");
    return static_cast<int32_t>(storage_width(kind));
}

DN2CPP_FORCE_INLINE Slot new_array(const Dn2CppTypeInfo* ti, int64_t length, uint32_t kind)
{
    if (length < 0 || length > INT32_MAX)
        dn2cpp_overflow();
    const auto len = static_cast<int32_t>(length);
    Slot v{};
    if (kind == kElemI4)
        v.ref = dn2cpp_newarr_i4_t(len, ti);
    else if (kind == kElemRef)
        v.ref = dn2cpp_newarr_ref_t(len, ti);
    else if (kind == kElemStruct)
        v.ref = dn2cpp_newarr_n_t(len, ti->elementType->instanceSize, ti);
    else
        v.ref = dn2cpp_newarr_n_atomic_t(len, packed_element_width(kind), ti);
    return v;
}

char* packed_element_addr(Dn2CppArray* arr, int32_t idx, uint32_t kind)
{
    int32_t width = packed_element_width(kind);
    auto* an = static_cast<Dn2CppArrayN*>(arr);
    if (an->elemSize != width)
        interp_fail("interp: array element width mismatch");
    return an->data + static_cast<size_t>(idx) * width;
}

// A struct element of a packed array, whose header states the width of its elements.
char* struct_element(Dn2CppArray* arr, int32_t idx)
{
    const Dn2CppTypeInfo* element = arr->type->elementType;
    if (dn2cpp_is_ref_array(arr->type) || dn2cpp_array_is_i4_elem(element)
        || static_cast<Dn2CppArrayN*>(arr)->elemSize != element->instanceSize)
        interp_fail("interp: array element width mismatch");
    return static_cast<Dn2CppArrayN*>(arr)->data + static_cast<size_t>(idx) * element->instanceSize;
}

// Both formats check null and bounds before selecting storage. The stack
// pops the index first, while the register loop reads it after the null check.
DN2CPP_FORCE_INLINE Slot load_array_element(Dn2CppArray* arr, int32_t idx, uint32_t kind)
{
    Slot v{};
    if (kind == kElemI4)
        v.i = static_cast<Dn2CppArrayI4*>(arr)->data[idx];
    else if (kind == kElemRef)
        v.ref = static_cast<Dn2CppArrayRef*>(arr)->data[idx];
    else if (kind == kElemStruct)
        v.ref = box_struct(arr->type->elementType, struct_element(arr, idx));
    else
        v = load_typed(kind, packed_element_addr(arr, idx, kind));
    return v;
}

DN2CPP_FORCE_INLINE void store_array_element(Dn2CppArray* arr, int32_t idx, uint32_t kind, Slot val)
{
    if (kind == kElemI4)
        static_cast<Dn2CppArrayI4*>(arr)->data[idx] = static_cast<int32_t>(val.i);
    else if (kind == kElemRef)
    {
        // BPI stelem publishes the reference without a covariance check.
        dn2cpp_gc_store_ref(&static_cast<Dn2CppArrayRef*>(arr)->data[idx],
            static_cast<Dn2CppObject*>(val.ref));
    }
    else if (kind == kElemStruct)
        dn2cpp_gc_memmove_refs(struct_element(arr, idx), static_cast<Dn2CppObject*>(val.ref) + 1,
            struct_size(arr->type->elementType));
    else
        store_typed(kind, packed_element_addr(arr, idx, kind), val);
}

// The address of an element, which the array's own type lays out: the element type
// the IL names can differ in sign or be an enum. A writable address to a reference
// needs exactly the type `elementRef` names, which is none for a readonly. one.
void* array_element_addr(const Dn2CppInterpImage* img, Dn2CppArray* arr, int32_t idx, uint32_t elementRef)
{
    if (dn2cpp_is_ref_array(arr->type))
    {
        auto* refs = static_cast<Dn2CppArrayRef*>(arr);
        if (elementRef != DN2CPP_BPI_REF_NONE)
            dn2cpp_sz_require_address_element(refs, type_ref_at(img, elementRef));
        return &refs->data[idx];
    }
    if (dn2cpp_array_is_i4_elem(arr->type->elementType))
        return &static_cast<Dn2CppArrayI4*>(arr)->data[idx];
    auto* packed = static_cast<Dn2CppArrayN*>(arr);
    return packed->data + static_cast<size_t>(idx) * packed->elemSize;
}

// sizeof: the width a value of the type has in a field or an element.
int32_t type_size(const Dn2CppTypeInfo* type)
{
    if ((type->flags & DN2CPP_TF_VALUETYPE) == 0)
        return sizeof(void*);
    const int32_t code = dn2cpp_prim_code(
        (type->flags & DN2CPP_TF_ENUM) != 0 ? dn2cpp_enum_storage_type(type) : type);
    if (code >= 0)
        return dn2cpp_prim_storage_width(code);
    dn2cpp_require_layout(type);
    return type->instanceSize;
}

PatchTarget decode_patch_call(const Dn2CppInterpImage* img, uint32_t operand)
{
    uint32_t idx = DN2CPP_BPI_REF_INDEX(operand);
    if (idx >= img->methodCount)
        interp_fail("BPI: call method index out of bounds");
    return { img, idx };
}

// The body a virtual call of `named` runs on `receiver`, an instance of its declaring type.
PatchTarget resolve_virtual(PatchTarget named, const Dn2CppTypeInfo* receiver)
{
    const int32_t slot = method_slot(named);
    if (slot < 0)
        return named;
    const PatchTarget target = virtual_target(receiver, static_cast<uint32_t>(slot));
    // An override must accept the argument window sized for the named method.
    if (target.img == nullptr || target.method().argCount != named.method().argCount)
        interp_fail("interp: vtable slot has no interpreted override");
    return target;
}

// A static call can have an empty argument window. A callvirt always needs
// a receiver, even if the image cleared the instance bit.
DN2CPP_FORCE_INLINE PatchTarget resolve_patch_call(PatchTarget named, const Slot* args,
    uint32_t flags, bool callvirt)
{
    if ((flags & 2) == 0 && !callvirt)
        return named;
    auto* self = static_cast<Dn2CppObject*>(args[0].ref);
    if (self == nullptr)
        dn2cpp_throw_null_reference();
    // Field offsets belong to the declaring type of the body. One selected from the
    // receiver's own table is declared by a base of the receiver.
    if (!patch_receiver_ok(named.img, named.methodIdx, self))
        interp_fail(kPatchRecvFail);
    return callvirt ? resolve_virtual(named, self->type) : named;
}

// Runs a call of an interpreted method, of this image or another one, over its window.
DN2CPP_FORCE_INLINE Slot run_patch_call(const Dn2CppInterpImage* img, const Dn2CppBpiMethod& caller,
    PatchTarget named, const Slot* window, uint32_t flags, bool callvirt, int32_t depth)
{
    const PatchTarget target = resolve_patch_call(named, window, flags, callvirt);
    const uint32_t declaring = target.method().declTypeIdx;
    if (target.img != img || declaring != caller.declTypeIdx)
        interp_ensure_cctor(target.img, declaring, depth);
    return interp_call(target.img, target.methodIdx, window, depth + 1);
}

// Constructs an instance of an interpreted type; `args` are the constructor's parameters.
Dn2CppObject* new_patch_object(PatchTarget ctor, const Slot* args, int32_t depth)
{
    const Dn2CppInterpImage* img = ctor.img;
    const Dn2CppBpiMethod& cm = ctor.method();
    if (cm.argCount == 0 || cm.argCount > static_cast<uint32_t>(kMaxFrame))
        interp_fail("BPI: patch newobj target has an invalid frame shape");
    const uint32_t t = cm.declTypeIdx;
    if (t >= img->typeCount || img->patchTypes[t] == nullptr)
        interp_fail("BPI: patch newobj declaring type out of bounds");
    const Dn2CppTypeInfo* ti = img->patchTypes[t];
    if ((ti->flags & DN2CPP_TF_ABSTRACT) != 0)
        throw_abstract_instance();
    // Creating the first instance counts as a call into the type from outside: the lazy
    // cctor runs first.
    interp_ensure_cctor(img, t, depth);
    size_t sz = ti->instanceSize > static_cast<int32_t>(sizeof(Dn2CppObject))
        ? static_cast<size_t>(ti->instanceSize)
        : sizeof(Dn2CppObject);
    // External allocation hook (dn2cpp.h): an embedding layer may back the fresh
    // instance with a host object (e.g. the Godot layer constructs the engine object
    // a Node-derived patch instance is bound to) — before the ctor chain, exactly
    // like the AOT `new` path. A null return declines: default GC allocation.
    // Finalizer registration stays here.
    Dn2CppObject* obj = dn2cpp_interp_alloc_hook != nullptr
        ? dn2cpp_interp_alloc_hook(ti, sz)
        : nullptr;
    if (obj == nullptr)
    {
        obj = static_cast<Dn2CppObject*>(dn2cpp_alloc(sz));
        obj->type = ti;
    }
    if (ti->finalizer() != nullptr)
        dn2cpp_register_finalizer(obj);
    Slot ctorArgs[kMaxFrame];
    ctorArgs[0].ref = obj;
    for (uint32_t j = 1; j < cm.argCount; j++)
        ctorArgs[j] = args[j - 1];
    interp_call(img, ctor.methodIdx, ctorArgs, depth + 1);
    return obj;
}

// A constrained. call on a value type runs on a box of the value when the image names
// no method of the type's own for it: the type inherits the method, or its own has no row.
struct BoxedReceiver
{
    void* address = nullptr;
    Dn2CppObject* box = nullptr;
    // The value the call starts from; null where the type cannot change or runs no method of its own.
    Dn2CppObject* before = nullptr;

    // What a struct's own method wrote to its receiver belongs in the original, also when it
    // throws. An unchanged value is not written back: another thread may have replaced the
    // original.
    ~BoxedReceiver()
    {
        if (before == nullptr)
            return;
        const auto size = static_cast<size_t>(box->type->instanceSize);
        if (std::memcmp(box + 1, before + 1, size) != 0)
            dn2cpp_gc_memmove_refs(address, box + 1, size);
    }
};

void box_receiver(const ImportBinding& b, Slot* receiver, BoxedReceiver* boxed)
{
    const Dn2CppTypeInfo* type = b.boxReceiver;
    boxed->address = receiver->ref;
    boxed->box = dn2cpp_box_by_handle(type, receiver->ref);
    receiver->ref = boxed->box;
    // A Nullable boxes to null or to its value.
    if (!b.boxCopy && boxed->box != nullptr && boxed->box->type == type && dn2cpp_prim_code(type) < 0
        && (type->flags & DN2CPP_TF_ENUM) == 0)
        boxed->before = dn2cpp_box(type, boxed->box + 1, static_cast<size_t>(type->instanceSize));
}

DN2CPP_FORCE_INLINE void* resolve_import_call(const ImportBinding& b, Dn2CppObject* self,
    bool callvirt)
{
    void* fn = b.fnPtr;
    if (!b.isInstance)
        return fn;
    if (b.byAddress)
    {
        if (self == nullptr)
            dn2cpp_throw_null_reference();
        return fn;
    }

    // A direct call needs the named body even on null. Only callvirt faults
    // on null before entry and dispatches through the receiver's slots.
    if (fn == nullptr && !callvirt)
        throw_call_without_body(b);
    if (self == nullptr)
    {
        if (callvirt)
            dn2cpp_throw_null_reference();
        return fn;
    }
    if (!import_receiver_ok(b, self))
        interp_fail(kImportRecvFail);
    if (!callvirt)
        return fn;

    if (b.isInterface)
    {
        if (self->type == nullptr)
            interp_fail("interp: interface dispatch on a typeless receiver");
        const void** slots = dn2cpp_resolve_interface(self->type, b.type);
        fn = const_cast<void*>(slots[b.vtableSlot]);
        if (fn == nullptr)
            interp_fail("interp: interface slot is empty");
    }
    else if (b.vtableSlot >= 0)
    {
        // A runtime-owned handle or a boxed value has no vtable and runs the row's own body.
        if (self->type == nullptr || (self->type->vtable == nullptr && fn == nullptr))
            interp_fail("interp: receiver type has no vtable");
        if (self->type->vtable != nullptr)
            fn = const_cast<void*>(self->type->vtable[b.vtableSlot]);
        if (fn == nullptr)
            interp_fail("interp: receiver vtable slot is empty");
    }
    else if (b.gvmDispatcher != nullptr)
    {
        fn = b.gvmDispatcher;
    }
    return fn;
}

DN2CPP_FORCE_INLINE Dn2CppObject* invoke_import(const ImportBinding& b, Dn2CppObject* self,
    Dn2CppObject** args, bool callvirt)
{
    if (callvirt && b.isInterface && dn2cpp_is_default_equality_comparer(self) && import_receiver_ok(b, self))
        return dn2cpp_default_equality_comparer_invoker(nullptr, self, args, b.retType);
    void* fn = resolve_import_call(b, self, callvirt);
    dn2cpp_run_initializer(b.initializer);
    return reinterpret_cast<InvokerFn>(b.invoker)(fn, self, args, b.retType);
}

// The patch method a callvirt of slot `slot` of `declaring` runs on `receiver`, or {}
// where a compiled body does.
Dn2CppMetadataHandle<Dn2CppMethodInfo> patch_override(const Dn2CppTypeInfo* receiver,
    const Dn2CppTypeInfo* declaring, int32_t slot)
{
    if (slot < 0 || (receiver->flags & DN2CPP_TF_PATCH) == 0)
        return {};
    if ((declaring->flags & DN2CPP_TF_INTERFACE) == 0)
        return patch_virtual_method(receiver, slot);
    const auto* targets = dn2cpp_interface_method_targets(receiver,
        dn2cpp_dispatch_interface_row_of(receiver, declaring));
    if (targets == nullptr || !targets[slot].method
        || targets[slot].method->invoker != reinterpret_cast<void*>(&invoke_patch_method))
        return {};
    return targets[slot].method;
}

// Whether a compiled body takes or returns a culture or a number format, which has no object
// header there and has one in a delegate.
bool passes_format(const Dn2CppMethodInfo& row)
{
    auto headerless = [](const Dn2CppTypeInfo* type) {
        return type == &dn2cpp_cultureinfo_type || type == &dn2cpp_numberformatinfo_type; };
    bool found = headerless(row.returnType);
    for (int32_t i = 0; i < row.paramCount; i++)
        found |= headerless(row.parameters[i]->paramType);
    return found;
}

// The method pointer ldvirtftn loads: the body a callvirt of `operand` runs on `self`.
DN2CPP_NOINLINE Dn2CppInterpDgFtn* load_virtual_delegate_method(const Dn2CppInterpImage* img, uint32_t operand,
    Dn2CppObject* self)
{
    if (self == nullptr)
        dn2cpp_throw_null_reference();
    auto* c = static_cast<Dn2CppInterpDgFtn*>(dn2cpp_alloc(sizeof(Dn2CppInterpDgFtn)));
    c->magic = kDgFtnMagic;
    c->img = img;
    dn2cpp_gc_store_ref(&c->boundThis, self);
    c->dispatched = true;
    const bool patch = DN2CPP_BPI_REF_TAG(operand) == DN2CPP_BPI_TAG_PATCH;
    if (patch && DN2CPP_BPI_REF_INDEX(operand) >= img->methodCount)
        interp_fail("BPI: ldvirtftn patch method index out of bounds");
    const ImportBinding* b = patch ? nullptr : &import_at(img, operand, DN2CPP_BPI_IMPORT_METHOD);
    if (b != nullptr && !b->isInstance)
        interp_fail("interp: ldvirtftn of a static method");
    if (Dn2CppMetadataHandle<Dn2CppMethodInfo> row = patch
            ? patch_method_row(img, DN2CPP_BPI_REF_INDEX(operand)) : b->method)
    {
        const Dn2CppTypeInfo* declaring = row->declaringType;
        if (!receiver_is_a(declaring, self))
            interp_fail(kImportRecvFail);
        if (const auto selected = patch_override(self->type, declaring, row->vtableSlot))
            row = selected;
        // A value type's own method and a delegate's Invoke have no override. The binder
        // selects the one of a row that needs its arguments adapted, or its receiver's slots.
        if (row->invoker == reinterpret_cast<void*>(&invoke_patch_method)
            || (declaring->flags & (DN2CPP_TF_VALUETYPE | DN2CPP_TF_DELEGATE)) != 0
            || dn2cpp_is_default_equality_comparer(self)
            || (row->invoker != nullptr && passes_format(*row)))
        {
            c->kind = kDgFtnRow;
            c->aotMethod = row;
            return c;
        }
    }
    c->kind = kDgFtnAot;
    if (b->virtualEntry != nullptr)
        c->aotFn = b->virtualEntry;
    else if (b->method != nullptr && b->invoker != reinterpret_cast<void*>(&invoke_answered_member))
        c->aotFn = resolve_import_call(*b, self, /*callvirt*/ true);
    if (c->aotFn == nullptr)
        unresolved_import(img, img->imports[DN2CPP_BPI_REF_INDEX(operand)], "delegate target");
    c->intrinsicIdentity = b->intrinsicDelegate != nullptr ? b->intrinsicDelegate->identity : nullptr;
    dg_ftn_describe_aot(c, *b);
    return c;
}

// Whether a thrown object matches a catch clause: resolve the clause's bound
// type import and walk the exception's type-info base chain (dn2cpp_isinst).
// catch (Exception) / catch (object) are catch-all — the same root-type rule
// the AOT catch dispatch applies, since runtime-trapped exceptions carry the
// flat runtime exception handles.
bool eh_catch_matches(const Dn2CppInterpImage* img, uint32_t catchTypeRef, Dn2CppObject* exc)
{
    if (catchTypeRef == DN2CPP_BPI_REF_NONE)
        return true;
    const Dn2CppTypeInfo* ti = type_ref_at(img, catchTypeRef);
    if (ti == &dn2cpp_exception_type || ti == &dn2cpp_object_type)
        return true;
    return dn2cpp_isinst(exc, ti) != nullptr;
}

using RunFrame = ExecResult (*)(InterpFrame&, uint32_t, bool);

// Filter and catch entry both start with the original exception at depth 0.
void enter_exception(InterpFrame& f, Dn2CppObject* exc)
{
    Slot value{};
    value.ref = exc;
    if (f.stack != nullptr)
    {
        f.stack[0] = value;
        f.sp = 1;
    }
    else
        f.frame[f.m->argCount + f.m->localCount] = value;
}

bool evaluate_filter(InterpFrame& f, const Dn2CppBpiEH& clause, Dn2CppObject* exc, RunFrame run)
{
    enter_exception(f, exc);
    try
    {
        ExecResult result = run(f, clause.filterStart, true);
        if (result.kind != ExecKind::EndFilter)
            interp_fail("BPI: filter did not reach endfilter");
        return static_cast<int32_t>(result.value.i) != 0;
    }
    catch (const InterpFailure&)
    {
        throw;
    }
    catch (const Dn2CppException& fault)
    {
        dn2cpp_exc_inflight_pop(fault.obj);
        return false;
    }
}

ExecResult dispatch_exception(InterpFrame& f, uint32_t& pc, Dn2CppObject* exc, RunFrame run)
{
    // Keep the original rooted through both passes. A finally can supersede
    // it by throwing or transferring control to an enclosing handler.
    struct Inflight
    {
        Dn2CppObject* obj;
        ~Inflight() { if (obj != nullptr) dn2cpp_exc_inflight_pop(obj); }
    } root{exc};

    // Search in metadata order before any finally changes the state a
    // filter sees. The search is local to this interpreted frame.
    uint16_t match = 0;
    for (; match < f.m->ehCount; match++)
    {
        const auto& r = f.eh[match];
        if (pc < r.tryStart || pc >= r.tryEnd)
            continue;
        if ((r.kind == 0 && eh_catch_matches(f.img, r.catchTypeRef, exc))
            || (r.kind == 1 && evaluate_filter(f, r, exc, run)))
            break;
    }
    for (uint16_t i = 0; i < match; i++)
    {
        const auto& r = f.eh[i];
        if ((r.kind != 2 && r.kind != 3) || pc < r.tryStart || pc >= r.tryEnd)
            continue;
        f.sp = 0;
        ExecResult fin = run(f, r.handlerStart, false);
        if (fin.kind != ExecKind::EndFinally)
            return fin;
    }
    if (match == f.m->ehCount)
    {
        root.obj = nullptr; // The same C++ throw carries the root into the caller.
        throw;
    }
    f.handlerExc[match] = exc;
    enter_exception(f, exc);
    pc = f.eh[match].handlerStart;
    return { ExecKind::Resume, Slot{} };
}

// A filter runs against the same locals. Its faults go straight back to
// evaluate_filter, bypassing the enclosing handlers of its instruction range.
ExecResult interp_run(InterpFrame& f, uint32_t pc, bool filtering = false)
{
    const Dn2CppInterpImage* img = f.img;
    const Dn2CppBpiMethod& m = *f.m;
    const Dn2CppBpiInsn* code = f.code;
    Slot* frame = f.frame;
    Slot* stack = f.stack;
    int32_t& sp = f.sp;
    int32_t depth = f.depth;

    auto push = [&](Slot v) {
        if (sp == kMaxStack)
            interp_fail("interp: eval stack overflow");
        stack[sp++] = v;
    };
    auto pop = [&]() -> Slot {
        if (sp == 0)
            interp_fail("interp: eval stack underflow");
        return stack[--sp];
    };
    auto branch_target = [&](uint32_t t) -> uint32_t {
        if (t >= m.codeInsnCount)
            interp_fail("BPI: branch target out of bounds");
        return t;
    };

    // A pending leave. Its finally handlers must run OUTSIDE the dispatch
    // loop's try: an exception one of them raises has already been dispatched
    // against every record of this frame that can see the handler (by the
    // nested interp_run below), so it must unwind out of the frame directly
    // rather than re-enter this frame's catch scan against the stale leave pc.
    bool haveLeave = false;
    uint32_t leaveFrom = 0;
    uint32_t leaveTarget = 0;

    for (;;)
    {
        if (haveLeave)
        {
            haveLeave = false;
            // Run the finally handler of every region the leave exits,
            // innermost first (fault handlers run only on the exceptional
            // path). The handler executes in this frame and reports back
            // through endfinally; any other completion abandons the leave
            // (a handler-raised exception that an enclosing catch consumed
            // took control of the frame), matching .NET semantics.
            for (uint16_t i = 0; i < m.ehCount; i++)
            {
                const Dn2CppBpiEH& r = f.eh[i];
                if (r.kind != 2)
                    continue;
                if (!(r.tryStart <= leaveFrom && leaveFrom < r.tryEnd))
                    continue;
                if (r.tryStart <= leaveTarget && leaveTarget < r.tryEnd)
                    continue;
                sp = 0;
                ExecResult fin = interp_run(f, r.handlerStart);
                if (fin.kind != ExecKind::EndFinally)
                    return fin;
            }
            sp = 0;
            pc = leaveTarget;
        }
        try
        {
            while (pc < m.codeInsnCount)
            {
                const Dn2CppBpiInsn& insn = code[pc];
                uint32_t next = pc + 1;
                switch (insn.op)
                {
                    case 0x00: // nop
                        break;
                    case 0x20: // ldc.i4 (short forms normalized by the converter)
                    {
                        Slot v;
                        v.i = static_cast<int32_t>(insn.a);
                        push(v);
                        break;
                    }
                    case 0x21: // ldc.i8 (a/b = lo/hi)
                    {
                        Slot v;
                        v.i = static_cast<int64_t>(
                            static_cast<uint64_t>(insn.a) | (static_cast<uint64_t>(insn.b) << 32));
                        push(v);
                        break;
                    }
                    case 0x22: // ldc.r4 (a = float bit pattern; widened into the slot)
                    {
                        float fv;
                        uint32_t bits = insn.a;
                        std::memcpy(&fv, &bits, 4);
                        Slot v;
                        v.f = fv;
                        push(v);
                        break;
                    }
                    case 0x23: // ldc.r8 (a/b = lo/hi of the double bit pattern)
                    {
                        uint64_t bits = static_cast<uint64_t>(insn.a) | (static_cast<uint64_t>(insn.b) << 32);
                        double d;
                        std::memcpy(&d, &bits, 8);
                        Slot v;
                        v.f = d;
                        push(v);
                        break;
                    }
                    case 0xFE09: // ldarg
                        if (insn.a >= m.argCount)
                            interp_fail("BPI: argument slot out of bounds");
                        push(frame[insn.a]);
                        break;
                    case 0xFE0B: // starg
                        if (insn.a >= m.argCount)
                            interp_fail("BPI: argument slot out of bounds");
                        frame[insn.a] = pop();
                        break;
                    case 0xFE0C: // ldloc
                        if (insn.a >= m.localCount)
                            interp_fail("BPI: local slot out of bounds");
                        push(frame[m.argCount + insn.a]);
                        break;
                    case 0xFE0E: // stloc
                        if (insn.a >= m.localCount)
                            interp_fail("BPI: local slot out of bounds");
                        frame[m.argCount + insn.a] = pop();
                        break;
                    case 0x25: // dup
                    {
                        Slot v = pop();
                        push(v);
                        push(v);
                        break;
                    }
                    case 0x26: // pop
                        pop();
                        break;
                    case 0x14: // ldnull
                    {
                        Slot v{};
                        v.ref = nullptr;
                        push(v);
                        break;
                    }
                    case 0x72: // ldstr — a Dn2CppString aliasing the blob (zero-copy)
                    {
                        // Widened and pointer-tested for pool_name's reason: the
                        // header read's bound is image data, and in uint32_t
                        // `insn.a + 4` wraps at 0xFFFFFFFC. The length read below
                        // was already widened; this one was not.
                        if (img->userStrings == nullptr
                            || static_cast<uint64_t>(insn.a) + 4 > img->userStringsLen)
                            interp_fail("BPI: user string out of bounds");
                        uint32_t charLen;
                        std::memcpy(&charLen, img->userStrings + insn.a, 4);
                        if (insn.a + 4 + static_cast<uint64_t>(charLen) * 2 > img->userStringsLen)
                            interp_fail("BPI: user string out of bounds");
                        Slot v;
                        v.ref = dn2cpp_string_literal(
                            reinterpret_cast<const char16_t*>(img->userStrings + insn.a + 4),
                            static_cast<int32_t>(charLen));
                        push(v);
                        break;
                    }
                    case 0x38: // br
                        next = branch_target(insn.a);
                        break;
                    case 0x39: // brfalse (b = operand-kind hint)
                    case 0x3A: // brtrue
                    {
                        Slot v = pop();
                        bool truthy;
                        switch (insn.b)
                        {
                            case kKindI32: truthy = static_cast<int32_t>(v.i) != 0; break;
                            case kKindI64: truthy = v.i != 0; break;
                            case kKindRef: truthy = v.ref != nullptr; break;
                            default: interp_fail("interp: bad brtrue/brfalse kind hint");
                        }
                        if (truthy == (insn.op == 0x3A))
                            next = branch_target(insn.a);
                        break;
                    }
                    case 0x3B: // beq (a = target, b = operand-kind hint)
                    case 0x3C: // bge
                    case 0x3D: // bgt
                    case 0x3E: // ble
                    case 0x3F: // blt
                    case 0x40: // bne.un
                    case 0x41: // bge.un
                    case 0x42: // bgt.un
                    case 0x43: // ble.un
                    case 0x44: // blt.un
                    {
                        Slot b = pop();
                        Slot a = pop();
                        CmpOp op;
                        bool un = false;
                        switch (insn.op)
                        {
                            case 0x3B: op = CmpOp::Eq; break;
                            case 0x3C: op = CmpOp::Ge; break;
                            case 0x3D: op = CmpOp::Gt; break;
                            case 0x3E: op = CmpOp::Le; break;
                            case 0x3F: op = CmpOp::Lt; break;
                            case 0x40: op = CmpOp::Ne; un = true; break;
                            case 0x41: op = CmpOp::Ge; un = true; break;
                            case 0x42: op = CmpOp::Gt; un = true; break;
                            case 0x43: op = CmpOp::Le; un = true; break;
                            default:   op = CmpOp::Lt; un = true; break;
                        }
                        if (interp_cmp(insn.b, op, un, a, b))
                            next = branch_target(insn.a);
                        break;
                    }
                    case 0xFE01: // ceq (a = operand-kind hint; result is an i4 0/1)
                    case 0xFE02: // cgt
                    case 0xFE03: // cgt.un
                    case 0xFE04: // clt
                    case 0xFE05: // clt.un
                    {
                        Slot b = pop();
                        Slot a = pop();
                        CmpOp op;
                        bool un = false;
                        switch (insn.op)
                        {
                            case 0xFE01: op = CmpOp::Eq; break;
                            case 0xFE02: op = CmpOp::Gt; break;
                            case 0xFE03: op = CmpOp::Gt; un = true; break;
                            case 0xFE04: op = CmpOp::Lt; break;
                            default:     op = CmpOp::Lt; un = true; break;
                        }
                        Slot r;
                        r.i = interp_cmp(insn.a, op, un, a, b) ? 1 : 0;
                        push(r);
                        break;
                    }
                    case 0x58: // add    (a = operand-kind hint)
                    case 0x59: // sub
                    case 0x5A: // mul
                    case 0x5B: // div
                    case 0x5C: // div.un
                    case 0x5D: // rem
                    case 0x5E: // rem.un
                    case 0x5F: // and
                    case 0x60: // or
                    case 0x61: // xor
                    {
                        Slot b = pop();
                        Slot a = pop();
                        push(interp_binary(insn.op, insn.a, a, b));
                        break;
                    }
                    case 0x62: // shl (a = value operand-kind hint; amount masked to width)
                    case 0x63: // shr
                    case 0x64: // shr.un
                    {
                        Slot amount = pop();
                        Slot value = pop();
                        int32_t sh = static_cast<int32_t>(amount.i);
                        Slot r;
                        if (insn.a == kKindI64)
                        {
                            sh &= 63;
                            if (insn.op == 0x62)
                                r.i = static_cast<int64_t>(static_cast<uint64_t>(value.i) << sh);
                            else if (insn.op == 0x63)
                                r.i = value.i >> sh;
                            else
                                r.i = static_cast<int64_t>(static_cast<uint64_t>(value.i) >> sh);
                        }
                        else
                        {
                            sh &= 31;
                            int32_t v = static_cast<int32_t>(value.i);
                            if (insn.op == 0x62)
                                r.i = static_cast<int32_t>(static_cast<uint32_t>(v) << sh);
                            else if (insn.op == 0x63)
                                r.i = v >> sh;
                            else
                                r.i = static_cast<int32_t>(static_cast<uint32_t>(v) >> sh);
                        }
                        push(r);
                        break;
                    }
                    case 0x65: // neg (a = operand-kind hint)
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32: v.i = static_cast<int32_t>(0u - static_cast<uint32_t>(v.i)); break;
                            case kKindI64: v.i = static_cast<int64_t>(0ull - static_cast<uint64_t>(v.i)); break;
                            case kKindF32: v.f = -static_cast<float>(v.f); break;
                            case kKindF64: v.f = -v.f; break;
                            default: interp_fail("interp: bad neg kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0x66: // not (a = operand-kind hint)
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32: v.i = static_cast<int32_t>(~static_cast<uint32_t>(v.i)); break;
                            case kKindI64: v.i = ~v.i; break;
                            default: interp_fail("interp: bad not kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0x69: // conv.i4 (a = source operand-kind hint)
                    case 0x6D: // conv.u4
                    {
                        Slot v = pop();
                        int64_t raw;
                        switch (insn.a)
                        {
                            case kKindI32:
                            case kKindI64: raw = v.i; break;
                            case kKindF32:
                            case kKindF64:
                                // Saturating, NaN -> 0: the conversion compiled code performs.
                                raw = insn.op == 0x69
                                    ? static_cast<int64_t>(dn2cpp_convert_to_integer_native<int32_t>(v.f))
                                    : static_cast<int64_t>(dn2cpp_convert_to_integer_native<uint32_t>(v.f));
                                break;
                            default: interp_fail("interp: bad conv kind hint");
                        }
                        v.i = static_cast<int32_t>(raw); // truncate, then keep sign-extended
                        push(v);
                        break;
                    }
                    case 0x6A: // conv.i8 (sign-extends a 32-bit source)
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32:
                            case kKindI64: break; // i32 slots are already sign-extended
                            case kKindF32:
                            case kKindF64: v.i = dn2cpp_convert_to_integer_native<int64_t>(v.f); break;
                            default: interp_fail("interp: bad conv kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0x6E: // conv.u8 (zero-extends a 32-bit source)
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32: v.i = static_cast<int64_t>(static_cast<uint32_t>(v.i)); break;
                            case kKindI64: break;
                            case kKindF32:
                            case kKindF64: v.i = static_cast<int64_t>(dn2cpp_convert_to_integer_native<uint64_t>(v.f)); break;
                            default: interp_fail("interp: bad conv kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0x6B: // conv.r4 (rounds to float32, kept widened in the slot)
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32: v.f = static_cast<float>(static_cast<int32_t>(v.i)); break;
                            case kKindI64: v.f = static_cast<float>(v.i); break;
                            case kKindF32:
                            case kKindF64: v.f = static_cast<float>(v.f); break;
                            default: interp_fail("interp: bad conv kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0x6C: // conv.r8
                    {
                        Slot v = pop();
                        switch (insn.a)
                        {
                            case kKindI32: v.f = static_cast<double>(static_cast<int32_t>(v.i)); break;
                            case kKindI64: v.f = static_cast<double>(v.i); break;
                            case kKindF32:
                            case kKindF64: break; // f32 slots are already widened
                            default: interp_fail("interp: bad conv kind hint");
                        }
                        push(v);
                        break;
                    }
                    case 0xFE06: // ldftn
                    {
                        Slot v{};
                        v.ref = load_delegate_method(img, insn.a);
                        push(v);
                        break;
                    }
                    case 0x28: // call — intra-patch (PatchEntity) or through a pre-bound import
                    case 0x6F: // callvirt — a pre-bound import, or a PatchEntity target
                               // when the bound patch method is virtual (an override):
                               // the receiver may be a patch-derived type, so the slot
                               // re-resolves against the receiver's live patch type. A
                               // callvirt on a NON-virtual patch method canonicalizes
                               // to call at bake time (exact dispatch either way).
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            const PatchTarget named = decode_patch_call(img, insn.a);
                            int32_t n = static_cast<int32_t>(named.method().argCount);
                            if (sp < n)
                                interp_fail("interp: eval stack underflow at call");
                            sp -= n;
                            Slot r = run_patch_call(img, m, named, &stack[sp], insn.b, insn.op == 0x6F, depth);
                            if (insn.b & 1)
                                push(r);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_METHOD);
                        if (sp < static_cast<int32_t>(b.argCount + (b.isInstance ? 1u : 0u)))
                            interp_fail("interp: eval stack underflow at call");
                        switch (b.callShape)
                        {
                            case kShapeVoidStr:
                            {
                                // The import bound by NAME and the helper behind
                                // it casts the operand raw, so test the declared
                                // parameter type before handing it over.
                                auto* a0 = static_cast<Dn2CppObject*>(pop().ref);
                                if (!intrinsic_arg_ok(b.argKinds[0], a0))
                                    interp_fail(kIntrinsicArgFail);
                                reinterpret_cast<void (*)(Dn2CppString*)>(b.fnPtr)(
                                    reinterpret_cast<Dn2CppString*>(a0));
                                break;
                            }
                            case kShapeVoidEmpty:
                                reinterpret_cast<void (*)()>(b.fnPtr)();
                                break;
                            case kShapeVoidI4:
                            case kShapeVoidBool:
                                reinterpret_cast<void (*)(int32_t)>(b.fnPtr)(
                                    static_cast<int32_t>(pop().i));
                                break;
                            case kShapeVoidI8:
                                reinterpret_cast<void (*)(int64_t)>(b.fnPtr)(pop().i);
                                break;
                            case kShapeVoidR8:
                                reinterpret_cast<void (*)(double)>(b.fnPtr)(pop().f);
                                break;
                            case kShapeRefRetObj: // instance intrinsic (e.g. Exception.get_Message)
                            {
                                auto* self = static_cast<Dn2CppObject*>(pop().ref);
                                if (self == nullptr)
                                    dn2cpp_throw_null_reference();
                                // The import bound by NAME and the helper behind
                                // it casts the receiver raw, so test the
                                // declared type before handing it over.
                                if (!intrinsic_receiver_ok(b.recvKind, self))
                                    interp_fail("interp: intrinsic call receiver is not an instance of the import's declared type");
                                Slot v{};
                                // Exception base.Message uses its own getter; callvirt
                                // still honors the receiver's Message override.
                                v.ref = insn.op == 0x6F
                                    && (b.fnPtr == reinterpret_cast<void*>(&intrinsic_exception_get_message)
                                        || b.fnPtr == reinterpret_cast<void*>(&intrinsic_aggregate_get_message))
                                    ? reinterpret_cast<Dn2CppObject*>(dn2cpp_exception_message(self))
                                    : reinterpret_cast<Dn2CppObject* (*)(Dn2CppObject*)>(b.fnPtr)(self);
                                if (insn.b & 1)
                                    push(v);
                                break;
                            }
                            case kShapeRefRetStr: // static intrinsic (e.g. Type.GetType)
                            {
                                // The shape where the kinds earn their per-row
                                // storage: this one C++ signature serves both
                                // Type.GetType(string) and
                                // String.Concat(string[]).
                                auto* a0 = static_cast<Dn2CppObject*>(pop().ref);
                                if (!intrinsic_arg_ok(b.argKinds[0], a0))
                                    interp_fail(kIntrinsicArgFail);
                                Slot v{};
                                v.ref = reinterpret_cast<Dn2CppObject* (*)(Dn2CppString*)>(b.fnPtr)(
                                    reinterpret_cast<Dn2CppString*>(a0));
                                if (insn.b & 1)
                                    push(v);
                                break;
                            }
                            case kShapeRefRetRefN: // static intrinsic (e.g. String.Concat)
                            {
                                Dn2CppObject* refArgs[kMaxImportArgs];
                                for (uint32_t j = b.argCount; j-- > 0;)
                                    refArgs[j] = static_cast<Dn2CppObject*>(pop().ref);
                                // Per position: nothing about the shape makes
                                // the parameters homogeneous.
                                for (uint32_t j = 0; j < b.argCount; j++)
                                    if (!intrinsic_arg_ok(b.argKinds[j], refArgs[j]))
                                        interp_fail(kIntrinsicArgFail);
                                Slot v{};
                                v.ref = reinterpret_cast<Dn2CppObject* (*)(Dn2CppObject* const*)>(
                                    b.fnPtr)(refArgs);
                                if (insn.b & 1)
                                    push(v);
                                break;
                            }
                            case kShapeDelegateInvoke:
                            {
                                // Invoke on a delegate: the delegate receiver sits
                                // below the invoke arguments. Hand it plus the raw
                                // argument slots to the pre-emitted M2N invoke
                                // bridge, which unpacks the slots into the delegate's
                                // Invoke C++ ABI and dispatches through its emitted
                                // invoker (the multicast chain, each f_method landing
                                // on an interpreted thunk or an AOT method).
                                int32_t n = static_cast<int32_t>(b.argCount);
                                if (sp < n + 1)
                                    interp_fail("interp: eval stack underflow at delegate invoke");
                                sp -= n;
                                const Slot* callArgs = &stack[sp];
                                auto* dg = static_cast<Dn2CppObject*>(stack[sp - 1].ref);
                                sp -= 1;
                                if (dg == nullptr)
                                    dn2cpp_throw_null_reference();
                                // The bridge reads prev/method/target off this
                                // object as a Dn2CppDelegate and CALLS `method`.
                                // The import bound by name, so test that the
                                // receiver really is the delegate type the
                                // binding names.
                                if (!import_receiver_ok(b, dg))
                                    interp_fail(kImportRecvFail);
                                using DgBridge = Dn2CppInterpSlot (*)(
                                    Dn2CppObject*, const Dn2CppInterpSlot*, int32_t);
                                Slot r = reinterpret_cast<DgBridge>(b.fnPtr)(dg, callArgs, n);
                                if (insn.b & 1)
                                    push(r);
                                break;
                            }
                            case kShapeInvoker:
                            {
                                // Reject virtual construction before boxing any arguments.
                                if (b.isCtor && insn.op == 0x6F)
                                    interp_fail("interp: a constructor import is not a callvirt target");
                                Dn2CppObject* callArgs[kMaxImportArgs];
                                for (uint32_t j = b.argCount; j-- > 0;)
                                    callArgs[j] = marshal_slot_to_object(b.arg(j), pop());
                                auto* self = b.isInstance ? static_cast<Dn2CppObject*>(pop().ref) : nullptr;
                                Dn2CppObject* r = invoke_import(b, self, callArgs, insn.op == 0x6F);
                                if (insn.b & 1)
                                    push(marshal_object_to_slot(b.ret, r));
                                break;
                            }
                            case kShapeExceptionNew:
                            {
                                // `base(message)` from an interpreted patch exception
                                // ctor: an ordinary instance call on the half-built
                                // receiver the patch newobj already allocated — do NOT
                                // allocate. Marshal the args (the receiver sits below
                                // them), seed the prefix, and run the resolved base
                                // ctor. See exc_seed_and_run_base_ctor.
                                if (insn.op == 0x6F)
                                    interp_fail("interp: a constructor import is not a callvirt target");
                                Dn2CppObject* callArgs[kMaxImportArgs];
                                for (uint32_t j = b.argCount; j-- > 0;)
                                    callArgs[j] = marshal_slot_to_object(b.arg(j), pop());
                                auto* self = static_cast<Dn2CppObject*>(pop().ref);
                                if (self == nullptr)
                                    dn2cpp_throw_null_reference();
                                // The seed writes message/inner/hresult at the
                                // uniform exception prefix. On an object that is
                                // not one, those words are whatever the type
                                // does hold, or past its end.
                                if (!import_receiver_ok(b, self))
                                    interp_fail(kImportRecvFail);
                                exc_seed_and_run_base_ctor(b, self, callArgs);
                                break;
                            }
                            default:
                                interp_fail("interp: unbound call import");
                        }
                        break;
                    }
                    case 0x73: // newobj (a = ctor import or a patch `.ctor` method
                               // index) — allocate from the bound/constructed
                               // type-info exactly like the AOT newobj path (zeroed
                               // GC allocation, header type stamp, finalizer
                               // registration before the ctor), then run the ctor:
                               // through its invoker thunk for an import, as an
                               // interpreted frame with the fresh object in the
                               // `this` slot for a patch type.
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            const PatchTarget ctor = decode_patch_call(img, insn.a);
                            int32_t nParams = static_cast<int32_t>(ctor.method().argCount) - 1;
                            if (nParams < 0 || sp < nParams)
                                interp_fail("interp: eval stack underflow at newobj");
                            sp -= nParams;
                            Slot v{};
                            v.ref = new_patch_object(ctor, &stack[sp], depth);
                            push(v);
                            break;
                        }
                        if (const auto* dti = delegate_newobj_type(img, insn.a))
                        {
                            if (sp < 2)
                                interp_fail("interp: eval stack underflow at delegate newobj");
                            Slot ftnSlot = pop();
                            Slot targetSlot = pop();
                            Slot v{};
                            v.ref = bind_delegate(dti, targetSlot, ftnSlot);
                            push(v);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_METHOD);
                        if (sp < static_cast<int32_t>(b.argCount))
                            interp_fail("interp: eval stack underflow at newobj");
                        if (b.type != nullptr && (b.type->flags & DN2CPP_TF_ABSTRACT) != 0)
                            throw_abstract_instance();
                        if (b.callShape == kShapeExceptionNew)
                        {
                            // Allocate the runtime prefix, then initialize an opaque
                            // aggregate or run the reached derived constructor body.
                            Dn2CppObject* callArgs[kMaxImportArgs];
                            for (uint32_t j = b.argCount; j-- > 0;)
                                callArgs[j] = marshal_slot_to_object(b.arg(j), pop());
                            Dn2CppString* message = b.excMsgArg >= 0
                                ? reinterpret_cast<Dn2CppString*>(callArgs[b.excMsgArg]) : nullptr;
                            Dn2CppObject* inner = b.excInnerArg >= 0
                                ? callArgs[b.excInnerArg] : nullptr;
                            dn2cpp_run_initializer(b.initializer);
                            Dn2CppObject* obj = dn2cpp_exception_new(b.type,
                                b.aggregateCtor ? nullptr : message, b.aggregateCtor ? nullptr : inner);
                            if (b.aggregateCtor)
                                exc_init_aggregate(b, obj, callArgs);
                            else if (b.fnPtr != nullptr)
                                reinterpret_cast<InvokerFn>(b.invoker)(b.fnPtr, obj, callArgs, nullptr);
                            Slot v{};
                            v.ref = obj;
                            push(v);
                            break;
                        }
                        if (!b.isCtor || b.callShape != kShapeInvoker)
                            interp_fail("interp: newobj target is not a bound constructor import");
                        Dn2CppObject* callArgs[kMaxImportArgs];
                        for (uint32_t j = b.argCount; j-- > 0;)
                            callArgs[j] = marshal_slot_to_object(b.arg(j), pop());
                        dn2cpp_run_initializer(b.initializer);
                        const Dn2CppTypeInfo* ti = b.type;
                        if (b.allocationUnsupported)
                            dn2cpp_throw_allocation_unsupported();
                        size_t sz = ti->instanceSize > static_cast<int32_t>(sizeof(Dn2CppObject))
                            ? static_cast<size_t>(ti->instanceSize)
                            : sizeof(Dn2CppObject);
                        auto* obj = static_cast<Dn2CppObject*>(dn2cpp_alloc(sz));
                        obj->type = ti;
                        if (ti->finalizer() != nullptr)
                            dn2cpp_register_finalizer(obj);
                        reinterpret_cast<InvokerFn>(b.invoker)(b.fnPtr, obj, callArgs, nullptr);
                        Slot v{};
                        v.ref = obj;
                        push(v);
                        break;
                    }
                    case 0x7B: // ldfld  (a = field import / patch field)
                    case 0x7E: // ldsfld
                    {
                        bool isStatic = insn.op == 0x7E;
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            if (isStatic)
                            {
                                push(load_patch_static(img, insn.a, insn.b, depth));
                                break;
                            }
                            uint32_t idx = patch_instance_index(img, insn.a, false);
                            push(load_patch_field(img, idx, pop().ref));
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, isStatic);
                        auto* obj = isStatic ? nullptr : field_receiver(pop().ref);
                        push(load_import_field(b, fi, obj));
                        break;
                    }
                    case 0x7D: // stfld  (a = field import / patch field)
                    case 0x80: // stsfld
                    {
                        bool isStatic = insn.op == 0x80;
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            if (isStatic)
                            {
                                Slot* addr = patch_static_addr(img, insn.a, insn.b, depth);
                                store_patch_static(img, insn.a, addr, pop());
                                break;
                            }
                            uint32_t idx = patch_instance_index(img, insn.a, true);
                            Slot v = pop();
                            store_patch_field(img, idx, pop().ref, v);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, isStatic);
                        Slot v = pop();
                        auto* obj = isStatic ? nullptr : field_receiver(pop().ref);
                        store_import_field(b, fi, obj, v);
                        break;
                    }
                    case 0x74: // castclass (a = type EntityRef — import or patch type)
                    case 0x75: // isinst
                    {
                        // The shared runtime type tests: both read the live
                        // object header and walk the base chain, so patch
                        // instances (whose headers carry loader-constructed
                        // type-infos with fully wired bases) and AOT instances
                        // resolve on one path. A failed castclass raises the
                        // runtime's catchable InvalidCastException.
                        const Dn2CppTypeInfo* ti = type_ref_at(img, insn.a);
                        Slot v = pop();
                        auto* obj = static_cast<Dn2CppObject*>(v.ref);
                        v.ref = insn.op == 0x75 ? dn2cpp_isinst(obj, ti)
                                                : dn2cpp_castclass(obj, ti);
                        push(v);
                        break;
                    }
                    case 0x8D: // newarr (a = SZArray type EntityRef, b = element kind)
                    {
                        const Dn2CppTypeInfo* ti = newarr_type_at(img, insn.a);
                        int32_t len = static_cast<int32_t>(pop().i);
                        push(new_array(ti, len, insn.b));
                        break;
                    }
                    case 0x8E: // ldlen
                    {
                        auto* arr = static_cast<Dn2CppArray*>(pop().ref);
                        if (arr == nullptr)
                            dn2cpp_throw_null_reference();
                        Slot v{};
                        v.i = arr->length;
                        push(v);
                        break;
                    }
                    case 0xA3: // ldelem (a = element storage kind; typed short
                               // forms are canonicalized at bake time)
                    case 0xA4: // stelem
                    {
                        Slot val{};
                        if (insn.op == 0xA4)
                            val = pop();
                        int32_t idx = static_cast<int32_t>(pop().i);
                        auto* arr = static_cast<Dn2CppArray*>(pop().ref);
                        dn2cpp_bounds_check(arr, idx);
                        if (insn.op == 0xA4)
                            store_array_element(arr, idx, insn.a, val);
                        else
                            push(load_array_element(arr, idx, insn.a));
                        break;
                    }
                    case 0x2A: // ret (a = 1 when returning a value)
                        if (insn.a & 1)
                            return { ExecKind::Return, pop() };
                        return { ExecKind::Return, Slot{} };
                    case 0xDD: // leave (a = target instruction index; empties the eval
                               // stack, then routes through the finallys it exits)
                        sp = 0;
                        leaveFrom = pc;
                        leaveTarget = branch_target(insn.a);
                        haveLeave = true;
                        break;
                    case 0xDC: // endfinally / endfault — hand control back to whoever
                               // ran this handler (a leave routing or the unwinder)
                        return { ExecKind::EndFinally, Slot{} };
                    case kEndFilter:
                        if (!filtering || sp != 1)
                            interp_fail("BPI: endfilter requires a single value in a running filter");
                        return { ExecKind::EndFilter, pop() };
                    case 0x7A: // throw — the runtime's own unwinding machine
                        dn2cpp_throw(static_cast<Dn2CppObject*>(pop().ref));
                    case 0xFE1A: // rethrow (a = the enclosing catch's method-relative
                                 // EH record index, baked by the converter)
                    {
                        if (insn.a >= m.ehCount)
                            interp_fail("BPI: rethrow record index out of bounds");
                        Dn2CppObject* exc = f.handlerExc[insn.a];
                        if (exc == nullptr)
                            interp_fail("interp: rethrow with no exception in flight");
                        // dn2cpp_rethrow, not dn2cpp_throw: IL rethrow preserves
                        // the original stack trace (AOT's bare C++ `throw;` gets
                        // that for free; this re-raise goes through the runtime).
                        dn2cpp_rethrow(exc);
                    }
                    default:
                        interp_fail("interp: unsupported opcode (outside the interpreted surface)");
                }
                if (haveLeave)
                    break;
                pc = next;
            }
            if (!haveLeave)
                interp_fail("BPI: method body fell off the end (missing ret)");
        }
        catch (const Dn2CppException& ex)
        {
            if (filtering)
                throw;
            ExecResult result = dispatch_exception(f, pc, ex.obj, interp_run);
            if (result.kind != ExecKind::Resume)
                return result;
        }
    }
}

// The register-format arm generators (interp_run_reg only). They evaluate
// through the stack loop's helpers (interp_binary / interp_cmp) with the
// operand kind and signedness promoted from the opcode, so the div/rem guards,
// wraparound, f32 widening and unordered float semantics are shared with the
// stack loop rather than re-implemented.
#define DN2CPP_REG_BIN(name, ilop, kind) \
    case name: \
        regs[r0] = interp_binary(ilop, kind, regs[r1], regs[r2]); \
        break;
#define DN2CPP_REG_CMP(name, kind, cmpop, un) \
    case name: \
        regs[r0].i = interp_cmp(kind, cmpop, un, regs[r1], regs[r2]) ? 1 : 0; \
        break;
#define DN2CPP_REG_BRCMP(name, kind, cmpop, un) \
    case name: \
        if (interp_cmp(kind, cmpop, un, regs[r0], regs[r1])) \
            next = branch_target(insn.a); \
        break;

// The twin of interp_run for images with Header.flags bit0 (docs/BPI-FORMAT.md
// "Register code format"), selected per image by interp_call. The outer
// structure mirrors interp_run; the difference is the frame model: f.frame is
// one flat register file — regs[0..argCount) = args, [..slotCount) = locals,
// regs[slotCount + d] = the eval temp at depth d — and f.stack/f.sp are unused.
// Register operands ride the record's pfx field (low byte = r0, high byte = r1;
// a C3 opcode's r2 in a's low byte). verify_reg_code has already validated every
// opcode, register operand, branch target and call window at load, so the arms
// trust the registers.
ExecResult interp_run_reg(InterpFrame& f, uint32_t pc, bool filtering = false)
{
    const Dn2CppInterpImage* img = f.img;
    const Dn2CppBpiMethod& m = *f.m;
    const Dn2CppBpiInsn* code = f.code;
    Slot* regs = f.frame;
    int32_t depth = f.depth;

    auto branch_target = [&](uint32_t t) -> uint32_t {
        if (t >= m.codeInsnCount)
            interp_fail("BPI: branch target out of bounds");
        return t;
    };

    // A pending leave, routed outside the dispatch loop's try for the same
    // reason as in interp_run. No eval stack exists to empty: temps above the
    // target's depth are dead by construction.
    bool haveLeave = false;
    uint32_t leaveFrom = 0;
    uint32_t leaveTarget = 0;

    for (;;)
    {
        if (haveLeave)
        {
            haveLeave = false;
            for (uint16_t i = 0; i < m.ehCount; i++)
            {
                const Dn2CppBpiEH& r = f.eh[i];
                if (r.kind != 2)
                    continue;
                if (!(r.tryStart <= leaveFrom && leaveFrom < r.tryEnd))
                    continue;
                if (r.tryStart <= leaveTarget && leaveTarget < r.tryEnd)
                    continue;
                ExecResult fin = interp_run_reg(f, r.handlerStart);
                if (fin.kind != ExecKind::EndFinally)
                    return fin;
            }
            pc = leaveTarget;
        }
        try
        {
            while (pc < m.codeInsnCount)
            {
                const Dn2CppBpiInsn& insn = code[pc];
                uint32_t next = pc + 1;
                // Register operands (a register image stores them in the pfx
                // field); r2 is meaningful for C3 opcodes only.
                const uint32_t r0 = insn.pfx & 0xFFu;
                const uint32_t r1 = insn.pfx >> 8;
                const uint32_t r2 = insn.a & 0xFFu;
                switch (insn.op)
                {
                    case R_MOV: // the one data-movement op: a whole-slot copy
                        regs[r0] = regs[r1];
                        break;
                    case R_LDNULL:
                    {
                        Slot v{};
                        v.ref = nullptr;
                        regs[r0] = v;
                        break;
                    }
                    case R_LDC_I32: // sign-extended into the slot
                        regs[r0].i = static_cast<int32_t>(insn.a);
                        break;
                    case R_LDC_I64: // a/b = lo/hi
                        regs[r0].i = static_cast<int64_t>(
                            static_cast<uint64_t>(insn.a) | (static_cast<uint64_t>(insn.b) << 32));
                        break;
                    case R_LDC_R4: // a = float bit pattern; widened into the slot
                    {
                        float fv;
                        uint32_t bits = insn.a;
                        std::memcpy(&fv, &bits, 4);
                        regs[r0].f = fv;
                        break;
                    }
                    case R_LDC_R8: // a/b = lo/hi of the double bit pattern
                    {
                        uint64_t bits = static_cast<uint64_t>(insn.a) | (static_cast<uint64_t>(insn.b) << 32);
                        double d;
                        std::memcpy(&d, &bits, 8);
                        regs[r0].f = d;
                        break;
                    }
                    case R_LDSTR: // a Dn2CppString aliasing the blob (zero-copy)
                    {
                        // As the stack loop's arm: widened and pointer-tested,
                        // because the uint32_t form of this compare wraps at
                        // 0xFFFFFFFC.
                        if (img->userStrings == nullptr
                            || static_cast<uint64_t>(insn.a) + 4 > img->userStringsLen)
                            interp_fail("BPI: user string out of bounds");
                        uint32_t charLen;
                        std::memcpy(&charLen, img->userStrings + insn.a, 4);
                        if (insn.a + 4 + static_cast<uint64_t>(charLen) * 2 > img->userStringsLen)
                            interp_fail("BPI: user string out of bounds");
                        regs[r0].ref = dn2cpp_string_literal(
                            reinterpret_cast<const char16_t*>(img->userStrings + insn.a + 4),
                            static_cast<int32_t>(charLen));
                        break;
                    }
                    // Binary arithmetic: r0 = dst, r1/r2 = operands.
                    DN2CPP_REG_BIN(R_ADD_I32, 0x58, kKindI32)
                    DN2CPP_REG_BIN(R_ADD_I64, 0x58, kKindI64)
                    DN2CPP_REG_BIN(R_SUB_I32, 0x59, kKindI32)
                    DN2CPP_REG_BIN(R_SUB_I64, 0x59, kKindI64)
                    DN2CPP_REG_BIN(R_MUL_I32, 0x5A, kKindI32)
                    DN2CPP_REG_BIN(R_MUL_I64, 0x5A, kKindI64)
                    DN2CPP_REG_BIN(R_DIV_I32, 0x5B, kKindI32)
                    DN2CPP_REG_BIN(R_DIV_I64, 0x5B, kKindI64)
                    DN2CPP_REG_BIN(R_DIV_UN_I32, 0x5C, kKindI32)
                    DN2CPP_REG_BIN(R_DIV_UN_I64, 0x5C, kKindI64)
                    DN2CPP_REG_BIN(R_REM_I32, 0x5D, kKindI32)
                    DN2CPP_REG_BIN(R_REM_I64, 0x5D, kKindI64)
                    DN2CPP_REG_BIN(R_REM_UN_I32, 0x5E, kKindI32)
                    DN2CPP_REG_BIN(R_REM_UN_I64, 0x5E, kKindI64)
                    DN2CPP_REG_BIN(R_AND_I32, 0x5F, kKindI32)
                    DN2CPP_REG_BIN(R_AND_I64, 0x5F, kKindI64)
                    DN2CPP_REG_BIN(R_OR_I32, 0x60, kKindI32)
                    DN2CPP_REG_BIN(R_OR_I64, 0x60, kKindI64)
                    DN2CPP_REG_BIN(R_XOR_I32, 0x61, kKindI32)
                    DN2CPP_REG_BIN(R_XOR_I64, 0x61, kKindI64)
                    DN2CPP_REG_BIN(R_ADD_F32, 0x58, kKindF32)
                    DN2CPP_REG_BIN(R_ADD_F64, 0x58, kKindF64)
                    DN2CPP_REG_BIN(R_SUB_F32, 0x59, kKindF32)
                    DN2CPP_REG_BIN(R_SUB_F64, 0x59, kKindF64)
                    DN2CPP_REG_BIN(R_MUL_F32, 0x5A, kKindF32)
                    DN2CPP_REG_BIN(R_MUL_F64, 0x5A, kKindF64)
                    DN2CPP_REG_BIN(R_DIV_F32, 0x5B, kKindF32)
                    DN2CPP_REG_BIN(R_DIV_F64, 0x5B, kKindF64)
                    DN2CPP_REG_BIN(R_REM_F32, 0x5D, kKindF32)
                    DN2CPP_REG_BIN(R_REM_F64, 0x5D, kKindF64)
                    // Shifts: the amount masks to the operand width, as in
                    // the stack loop.
                    case R_SHL_I32:
                    case R_SHR_I32:
                    case R_SHR_UN_I32:
                    {
                        int32_t sh = static_cast<int32_t>(regs[r2].i) & 31;
                        int32_t v = static_cast<int32_t>(regs[r1].i);
                        if (insn.op == R_SHL_I32)
                            regs[r0].i = static_cast<int32_t>(static_cast<uint32_t>(v) << sh);
                        else if (insn.op == R_SHR_I32)
                            regs[r0].i = v >> sh;
                        else
                            regs[r0].i = static_cast<int32_t>(static_cast<uint32_t>(v) >> sh);
                        break;
                    }
                    case R_SHL_I64:
                    case R_SHR_I64:
                    case R_SHR_UN_I64:
                    {
                        int32_t sh = static_cast<int32_t>(regs[r2].i) & 63;
                        int64_t v = regs[r1].i;
                        if (insn.op == R_SHL_I64)
                            regs[r0].i = static_cast<int64_t>(static_cast<uint64_t>(v) << sh);
                        else if (insn.op == R_SHR_I64)
                            regs[r0].i = v >> sh;
                        else
                            regs[r0].i = static_cast<int64_t>(static_cast<uint64_t>(v) >> sh);
                        break;
                    }
                    // Unary: r0 = dst, r1 = src.
                    case R_NEG_I32:
                        regs[r0].i = static_cast<int32_t>(0u - static_cast<uint32_t>(regs[r1].i));
                        break;
                    case R_NEG_I64:
                        regs[r0].i = static_cast<int64_t>(0ull - static_cast<uint64_t>(regs[r1].i));
                        break;
                    case R_NEG_F32:
                        regs[r0].f = -static_cast<float>(regs[r1].f);
                        break;
                    case R_NEG_F64:
                        regs[r0].f = -regs[r1].f;
                        break;
                    case R_NOT_I32:
                        regs[r0].i = static_cast<int32_t>(~static_cast<uint32_t>(regs[r1].i));
                        break;
                    case R_NOT_I64:
                        regs[r0].i = ~regs[r1].i;
                        break;
                    // Conversions: the stack loop's conv arms with the
                    // source-kind hint promoted into the opcode (target-major;
                    // _FROM_F covers both float widths — the slot is a widened
                    // double either way). conv.i4/conv.u4 share one body per
                    // source, as in the stack loop.
                    case R_CONV_I4_FROM_I32:
                    case R_CONV_I4_FROM_I64:
                    case R_CONV_U4_FROM_I32:
                    case R_CONV_U4_FROM_I64:
                        regs[r0].i = static_cast<int32_t>(regs[r1].i); // truncate, keep sign-extended
                        break;
                    // Float sources saturate with NaN -> 0, as compiled code does.
                    case R_CONV_I4_FROM_F:
                        regs[r0].i = dn2cpp_convert_to_integer_native<int32_t>(regs[r1].f);
                        break;
                    case R_CONV_U4_FROM_F:
                        regs[r0].i = static_cast<int32_t>(dn2cpp_convert_to_integer_native<uint32_t>(regs[r1].f));
                        break;
                    case R_CONV_I8_FROM_I32: // i32 slots are already sign-extended
                    case R_CONV_I8_FROM_I64:
                    case R_CONV_U8_FROM_I64:
                        regs[r0].i = regs[r1].i;
                        break;
                    case R_CONV_I8_FROM_F:
                        regs[r0].i = dn2cpp_convert_to_integer_native<int64_t>(regs[r1].f);
                        break;
                    case R_CONV_U8_FROM_I32: // zero-extends
                        regs[r0].i = static_cast<int64_t>(static_cast<uint32_t>(regs[r1].i));
                        break;
                    case R_CONV_U8_FROM_F:
                        regs[r0].i = static_cast<int64_t>(dn2cpp_convert_to_integer_native<uint64_t>(regs[r1].f));
                        break;
                    case R_CONV_R4_FROM_I32: // rounds to float32, kept widened
                        regs[r0].f = static_cast<float>(static_cast<int32_t>(regs[r1].i));
                        break;
                    case R_CONV_R4_FROM_I64:
                        regs[r0].f = static_cast<float>(regs[r1].i);
                        break;
                    case R_CONV_R4_FROM_F:
                        regs[r0].f = static_cast<float>(regs[r1].f);
                        break;
                    case R_CONV_R8_FROM_I32:
                        regs[r0].f = static_cast<double>(static_cast<int32_t>(regs[r1].i));
                        break;
                    case R_CONV_R8_FROM_I64:
                        regs[r0].f = static_cast<double>(regs[r1].i);
                        break;
                    case R_CONV_R8_FROM_F: // f32 slots are already widened
                        regs[r0].f = regs[r1].f;
                        break;
                    // Comparisons: r0 = dst (i32 0/1), r1/r2 = operands.
                    DN2CPP_REG_CMP(R_CEQ_I32, kKindI32, CmpOp::Eq, false)
                    DN2CPP_REG_CMP(R_CEQ_I64, kKindI64, CmpOp::Eq, false)
                    DN2CPP_REG_CMP(R_CEQ_F32, kKindF32, CmpOp::Eq, false)
                    DN2CPP_REG_CMP(R_CEQ_F64, kKindF64, CmpOp::Eq, false)
                    DN2CPP_REG_CMP(R_CGT_I32, kKindI32, CmpOp::Gt, false)
                    DN2CPP_REG_CMP(R_CGT_I64, kKindI64, CmpOp::Gt, false)
                    DN2CPP_REG_CMP(R_CGT_F32, kKindF32, CmpOp::Gt, false)
                    DN2CPP_REG_CMP(R_CGT_F64, kKindF64, CmpOp::Gt, false)
                    DN2CPP_REG_CMP(R_CGT_UN_I32, kKindI32, CmpOp::Gt, true)
                    DN2CPP_REG_CMP(R_CGT_UN_I64, kKindI64, CmpOp::Gt, true)
                    DN2CPP_REG_CMP(R_CGT_UN_F32, kKindF32, CmpOp::Gt, true)
                    DN2CPP_REG_CMP(R_CGT_UN_F64, kKindF64, CmpOp::Gt, true)
                    DN2CPP_REG_CMP(R_CLT_I32, kKindI32, CmpOp::Lt, false)
                    DN2CPP_REG_CMP(R_CLT_I64, kKindI64, CmpOp::Lt, false)
                    DN2CPP_REG_CMP(R_CLT_F32, kKindF32, CmpOp::Lt, false)
                    DN2CPP_REG_CMP(R_CLT_F64, kKindF64, CmpOp::Lt, false)
                    DN2CPP_REG_CMP(R_CLT_UN_I32, kKindI32, CmpOp::Lt, true)
                    DN2CPP_REG_CMP(R_CLT_UN_I64, kKindI64, CmpOp::Lt, true)
                    DN2CPP_REG_CMP(R_CLT_UN_F32, kKindF32, CmpOp::Lt, true)
                    DN2CPP_REG_CMP(R_CLT_UN_F64, kKindF64, CmpOp::Lt, true)
                    DN2CPP_REG_CMP(R_CEQ_REF, kKindRef, CmpOp::Eq, false)
                    DN2CPP_REG_CMP(R_CGT_UN_REF, kKindRef, CmpOp::Gt, true) // the "!= null" idiom
                    // Branches: a = the absolute instruction index.
                    case R_BR:
                        next = branch_target(insn.a);
                        break;
                    case R_BRTRUE_I32:
                        if (static_cast<int32_t>(regs[r0].i) != 0)
                            next = branch_target(insn.a);
                        break;
                    case R_BRTRUE_I64:
                        if (regs[r0].i != 0)
                            next = branch_target(insn.a);
                        break;
                    case R_BRTRUE_REF:
                        if (regs[r0].ref != nullptr)
                            next = branch_target(insn.a);
                        break;
                    case R_BRFALSE_I32:
                        if (static_cast<int32_t>(regs[r0].i) == 0)
                            next = branch_target(insn.a);
                        break;
                    case R_BRFALSE_I64:
                        if (regs[r0].i == 0)
                            next = branch_target(insn.a);
                        break;
                    case R_BRFALSE_REF:
                        if (regs[r0].ref == nullptr)
                            next = branch_target(insn.a);
                        break;
                    // Compare-branches: r0/r1 = operands; the _UN float forms
                    // take the branch on an unordered pair (the stack loop's
                    // semantics via interp_cmp).
                    DN2CPP_REG_BRCMP(R_BEQ_I32, kKindI32, CmpOp::Eq, false)
                    DN2CPP_REG_BRCMP(R_BEQ_I64, kKindI64, CmpOp::Eq, false)
                    DN2CPP_REG_BRCMP(R_BEQ_F32, kKindF32, CmpOp::Eq, false)
                    DN2CPP_REG_BRCMP(R_BEQ_F64, kKindF64, CmpOp::Eq, false)
                    DN2CPP_REG_BRCMP(R_BNE_UN_I32, kKindI32, CmpOp::Ne, true)
                    DN2CPP_REG_BRCMP(R_BNE_UN_I64, kKindI64, CmpOp::Ne, true)
                    DN2CPP_REG_BRCMP(R_BNE_UN_F32, kKindF32, CmpOp::Ne, true)
                    DN2CPP_REG_BRCMP(R_BNE_UN_F64, kKindF64, CmpOp::Ne, true)
                    DN2CPP_REG_BRCMP(R_BGE_I32, kKindI32, CmpOp::Ge, false)
                    DN2CPP_REG_BRCMP(R_BGE_I64, kKindI64, CmpOp::Ge, false)
                    DN2CPP_REG_BRCMP(R_BGE_F32, kKindF32, CmpOp::Ge, false)
                    DN2CPP_REG_BRCMP(R_BGE_F64, kKindF64, CmpOp::Ge, false)
                    DN2CPP_REG_BRCMP(R_BGT_I32, kKindI32, CmpOp::Gt, false)
                    DN2CPP_REG_BRCMP(R_BGT_I64, kKindI64, CmpOp::Gt, false)
                    DN2CPP_REG_BRCMP(R_BGT_F32, kKindF32, CmpOp::Gt, false)
                    DN2CPP_REG_BRCMP(R_BGT_F64, kKindF64, CmpOp::Gt, false)
                    DN2CPP_REG_BRCMP(R_BLE_I32, kKindI32, CmpOp::Le, false)
                    DN2CPP_REG_BRCMP(R_BLE_I64, kKindI64, CmpOp::Le, false)
                    DN2CPP_REG_BRCMP(R_BLE_F32, kKindF32, CmpOp::Le, false)
                    DN2CPP_REG_BRCMP(R_BLE_F64, kKindF64, CmpOp::Le, false)
                    DN2CPP_REG_BRCMP(R_BLT_I32, kKindI32, CmpOp::Lt, false)
                    DN2CPP_REG_BRCMP(R_BLT_I64, kKindI64, CmpOp::Lt, false)
                    DN2CPP_REG_BRCMP(R_BLT_F32, kKindF32, CmpOp::Lt, false)
                    DN2CPP_REG_BRCMP(R_BLT_F64, kKindF64, CmpOp::Lt, false)
                    DN2CPP_REG_BRCMP(R_BGE_UN_I32, kKindI32, CmpOp::Ge, true)
                    DN2CPP_REG_BRCMP(R_BGE_UN_I64, kKindI64, CmpOp::Ge, true)
                    DN2CPP_REG_BRCMP(R_BGE_UN_F32, kKindF32, CmpOp::Ge, true)
                    DN2CPP_REG_BRCMP(R_BGE_UN_F64, kKindF64, CmpOp::Ge, true)
                    DN2CPP_REG_BRCMP(R_BGT_UN_I32, kKindI32, CmpOp::Gt, true)
                    DN2CPP_REG_BRCMP(R_BGT_UN_I64, kKindI64, CmpOp::Gt, true)
                    DN2CPP_REG_BRCMP(R_BGT_UN_F32, kKindF32, CmpOp::Gt, true)
                    DN2CPP_REG_BRCMP(R_BGT_UN_F64, kKindF64, CmpOp::Gt, true)
                    DN2CPP_REG_BRCMP(R_BLE_UN_I32, kKindI32, CmpOp::Le, true)
                    DN2CPP_REG_BRCMP(R_BLE_UN_I64, kKindI64, CmpOp::Le, true)
                    DN2CPP_REG_BRCMP(R_BLE_UN_F32, kKindF32, CmpOp::Le, true)
                    DN2CPP_REG_BRCMP(R_BLE_UN_F64, kKindF64, CmpOp::Le, true)
                    DN2CPP_REG_BRCMP(R_BLT_UN_I32, kKindI32, CmpOp::Lt, true)
                    DN2CPP_REG_BRCMP(R_BLT_UN_I64, kKindI64, CmpOp::Lt, true)
                    DN2CPP_REG_BRCMP(R_BLT_UN_F32, kKindF32, CmpOp::Lt, true)
                    DN2CPP_REG_BRCMP(R_BLT_UN_F64, kKindF64, CmpOp::Lt, true)
                    DN2CPP_REG_BRCMP(R_BEQ_REF, kKindRef, CmpOp::Eq, false)
                    DN2CPP_REG_BRCMP(R_BNE_UN_REF, kKindRef, CmpOp::Ne, true)
                    case R_LDFTN:
                        regs[r0].ref = load_delegate_method(img, insn.a);
                        break;
                    case R_LDVIRTFTN:
                        regs[r0].ref = load_virtual_delegate_method(img, insn.a,
                            static_cast<Dn2CppObject*>(regs[r1].ref));
                        break;
                    case R_CALL:     // r0 = window base; a = method EntityRef; b bit0 =
                    case R_CALLVIRT: // hasResult (into regs[r0]), bit1 = null-check —
                                     // the stack loop's call/callvirt arms over a
                                     // contiguous register window instead of the
                                     // eval stack
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            Slot r = run_patch_call(img, m, decode_patch_call(img, insn.a), &regs[r0],
                                insn.b, insn.op == R_CALLVIRT, depth);
                            if (insn.b & 1)
                                regs[r0] = r;
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_METHOD);
                        Slot* window = &regs[r0];
                        BoxedReceiver boxed;
                        if (b.boxReceiver != nullptr)
                            box_receiver(b, window, &boxed);
                        switch (b.callShape)
                        {
                            case kShapeEmitted:
                            {
                                Slot r = run_patch_call(img, m, emitted_import(b), window,
                                    insn.b, insn.op == R_CALLVIRT, depth);
                                if (insn.b & 1)
                                    regs[r0] = r;
                                break;
                            }
                            case kShapeVoidStr:
                            {
                                // As the stack loop's arm above.
                                auto* a0 = static_cast<Dn2CppObject*>(window[0].ref);
                                if (!intrinsic_arg_ok(b.argKinds[0], a0))
                                    interp_fail(kIntrinsicArgFail);
                                reinterpret_cast<void (*)(Dn2CppString*)>(b.fnPtr)(
                                    reinterpret_cast<Dn2CppString*>(a0));
                                break;
                            }
                            case kShapeVoidEmpty:
                                reinterpret_cast<void (*)()>(b.fnPtr)();
                                break;
                            case kShapeVoidI4:
                            case kShapeVoidBool:
                                reinterpret_cast<void (*)(int32_t)>(b.fnPtr)(
                                    static_cast<int32_t>(window[0].i));
                                break;
                            case kShapeVoidI8:
                                reinterpret_cast<void (*)(int64_t)>(b.fnPtr)(window[0].i);
                                break;
                            case kShapeVoidR8:
                                reinterpret_cast<void (*)(double)>(b.fnPtr)(window[0].f);
                                break;
                            case kShapeRefRetObj: // instance intrinsic (e.g. Exception.get_Message)
                            {
                                auto* self = static_cast<Dn2CppObject*>(window[0].ref);
                                if (self == nullptr)
                                    dn2cpp_throw_null_reference();
                                // As the stack loop's arm above.
                                if (!intrinsic_receiver_ok(b.recvKind, self))
                                    interp_fail("interp: intrinsic call receiver is not an instance of the import's declared type");
                                Slot v{};
                                // Exception base.Message uses its own getter; callvirt
                                // still honors the receiver's Message override.
                                v.ref = insn.op == R_CALLVIRT
                                    && (b.fnPtr == reinterpret_cast<void*>(&intrinsic_exception_get_message)
                                        || b.fnPtr == reinterpret_cast<void*>(&intrinsic_aggregate_get_message))
                                    ? reinterpret_cast<Dn2CppObject*>(dn2cpp_exception_message(self))
                                    : reinterpret_cast<Dn2CppObject* (*)(Dn2CppObject*)>(b.fnPtr)(self);
                                if (insn.b & 1)
                                    regs[r0] = v;
                                break;
                            }
                            case kShapeRefRetStr: // static intrinsic (e.g. Type.GetType)
                            {
                                // As the stack loop's arm above.
                                auto* a0 = static_cast<Dn2CppObject*>(window[0].ref);
                                if (!intrinsic_arg_ok(b.argKinds[0], a0))
                                    interp_fail(kIntrinsicArgFail);
                                Slot v{};
                                v.ref = reinterpret_cast<Dn2CppObject* (*)(Dn2CppString*)>(b.fnPtr)(
                                    reinterpret_cast<Dn2CppString*>(a0));
                                if (insn.b & 1)
                                    regs[r0] = v;
                                break;
                            }
                            case kShapeRefRetRefN: // e.g. String.Concat
                            case kShapeI4RetRefN: // e.g. Delegate.op_Equality
                            {
                                // An instance row's receiver leads the array.
                                Dn2CppObject* refArgs[kMaxImportArgs + 1];
                                const uint32_t argBase = b.isInstance ? 1u : 0u;
                                for (uint32_t j = 0; j < argBase + b.argCount; j++)
                                    refArgs[j] = static_cast<Dn2CppObject*>(window[j].ref);
                                if (b.isInstance && refArgs[0] == nullptr)
                                    dn2cpp_throw_null_reference();
                                if (b.isInstance && !intrinsic_receiver_ok(b.recvKind, refArgs[0]))
                                    interp_fail("interp: intrinsic call receiver is not an instance of the import's declared type");
                                // As the stack loop's arm above.
                                for (uint32_t j = 0; j < b.argCount; j++)
                                    if (!intrinsic_arg_ok(b.argKinds[j], refArgs[argBase + j]))
                                        interp_fail(kIntrinsicArgFail);
                                Slot v{};
                                if (b.callShape == kShapeI4RetRefN)
                                    v.i = reinterpret_cast<int32_t (*)(Dn2CppObject* const*, bool)>(b.fnPtr)(
                                        refArgs, insn.op == R_CALLVIRT);
                                else
                                    v.ref = reinterpret_cast<Dn2CppObject* (*)(Dn2CppObject* const*)>(
                                        b.fnPtr)(refArgs);
                                if (insn.b & 1)
                                    regs[r0] = v;
                                break;
                            }
                            case kShapeDelegateInvoke:
                            {
                                // Invoke on a delegate: the window is [dg, args...];
                                // the raw argument slots feed the pre-emitted M2N
                                // invoke bridge exactly as in the stack loop.
                                auto* dg = static_cast<Dn2CppObject*>(window[0].ref);
                                if (dg == nullptr)
                                    dn2cpp_throw_null_reference();
                                // As the stack loop's arm above.
                                if (!import_receiver_ok(b, dg))
                                    interp_fail(kImportRecvFail);
                                using DgBridge = Dn2CppInterpSlot (*)(
                                    Dn2CppObject*, const Dn2CppInterpSlot*, int32_t);
                                Slot r = reinterpret_cast<DgBridge>(b.fnPtr)(dg, window + 1,
                                    static_cast<int32_t>(b.argCount));
                                if (insn.b & 1)
                                    regs[r0] = r;
                                break;
                            }
                            case kShapeInvoker:
                            {
                                // The generic path — the stack loop's invoker arm
                                // over the window: [this,] args in parameter order.
                                if (b.isCtor && insn.op == R_CALLVIRT)
                                    interp_fail("interp: a constructor import is not a callvirt target");
                                uint32_t argBase = b.isInstance ? 1u : 0u;
                                Dn2CppObject* callArgs[kMaxImportArgs];
                                for (uint32_t j = 0; j < b.argCount; j++)
                                    callArgs[j] = marshal_slot_to_object(b.arg(j), window[argBase + j]);
                                auto* self = b.isInstance ? static_cast<Dn2CppObject*>(window[0].ref) : b.context;
                                Dn2CppObject* r = invoke_import(b, self, callArgs, insn.op == R_CALLVIRT);
                                if (insn.b & 1)
                                    regs[r0] = marshal_object_to_slot(b.ret, r);
                                break;
                            }
                            case kShapeNullable:
                            {
                                // window[0] is the value's address.
                                if (window[0].ref == nullptr)
                                    dn2cpp_throw_null_reference();
                                Slot result = call_nullable(b, window[0].ref, window + 1);
                                if (insn.b & 1)
                                    regs[r0] = result;
                                break;
                            }
                            case kShapeExceptionNew:
                            {
                                // `base(message)` from an interpreted patch exception
                                // ctor — the register-window twin of the stack arm:
                                // window[0] is the half-built receiver, args at
                                // window[1..]. Do NOT allocate; seed + run the base
                                // ctor. See exc_seed_and_run_base_ctor.
                                if (insn.op == R_CALLVIRT)
                                    interp_fail("interp: a constructor import is not a callvirt target");
                                Dn2CppObject* callArgs[kMaxImportArgs];
                                for (uint32_t j = 0; j < b.argCount; j++)
                                    callArgs[j] = marshal_slot_to_object(b.arg(j), window[1 + j]);
                                auto* self = static_cast<Dn2CppObject*>(window[0].ref);
                                if (self == nullptr)
                                    dn2cpp_throw_null_reference();
                                // As the stack loop's arm above.
                                if (!import_receiver_ok(b, self))
                                    interp_fail(kImportRecvFail);
                                exc_seed_and_run_base_ctor(b, self, callArgs);
                                break;
                            }
                            default:
                                interp_fail("interp: unbound call import");
                        }
                        break;
                    }
                    case R_NEWOBJ: // r0 = window base; the constructed reference lands
                                   // in regs[r0] — the stack loop's newobj arm over
                                   // the window
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            regs[r0].ref = new_patch_object(decode_patch_call(img, insn.a), &regs[r0], depth);
                            break;
                        }
                        if (const auto* dti = delegate_newobj_type(img, insn.a))
                        {
                            Slot targetSlot = regs[r0];
                            Slot ftnSlot = regs[r0 + 1];
                            regs[r0].ref = bind_delegate(dti, targetSlot, ftnSlot);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_METHOD);
                        if (b.type != nullptr && (b.type->flags & DN2CPP_TF_ABSTRACT) != 0)
                            throw_abstract_instance();
                        if (b.callShape == kShapeEmitted)
                        {
                            regs[r0].ref = new_patch_object(emitted_import(b), &regs[r0], depth);
                            break;
                        }
                        if (b.callShape == kShapeNullable)
                        {
                            auto* box = new_struct(b.type);
                            call_nullable(b, box + 1, &regs[r0]);
                            regs[r0].ref = box;
                            break;
                        }
                        if (b.callShape == kShapeExceptionNew)
                        {
                            // Same prefix initialization as the stack newobj mouth.
                            Dn2CppObject* callArgs[kMaxImportArgs];
                            for (uint32_t j = 0; j < b.argCount; j++)
                                callArgs[j] = marshal_slot_to_object(b.arg(j), regs[r0 + j]);
                            Dn2CppString* message = b.excMsgArg >= 0
                                ? reinterpret_cast<Dn2CppString*>(callArgs[b.excMsgArg]) : nullptr;
                            Dn2CppObject* inner = b.excInnerArg >= 0
                                ? callArgs[b.excInnerArg] : nullptr;
                            dn2cpp_run_initializer(b.initializer);
                            Dn2CppObject* obj = dn2cpp_exception_new(b.type,
                                b.aggregateCtor ? nullptr : message, b.aggregateCtor ? nullptr : inner);
                            if (b.aggregateCtor)
                                exc_init_aggregate(b, obj, callArgs);
                            else if (b.fnPtr != nullptr)
                                reinterpret_cast<InvokerFn>(b.invoker)(b.fnPtr, obj, callArgs, nullptr);
                            regs[r0].ref = obj;
                            break;
                        }
                        if (!b.isCtor || b.callShape != kShapeInvoker)
                            interp_fail("interp: newobj target is not a bound constructor import");
                        Dn2CppObject* callArgs[kMaxImportArgs];
                        for (uint32_t j = 0; j < b.argCount; j++)
                            callArgs[j] = marshal_slot_to_object(b.arg(j), regs[r0 + j]);
                        dn2cpp_run_initializer(b.initializer);
                        if (b.gvmDispatcher != nullptr)
                        {
                            // The body stores the object it makes through its receiver argument.
                            Dn2CppObject* made = nullptr;
                            reinterpret_cast<InvokerFn>(b.invoker)(
                                b.gvmDispatcher, reinterpret_cast<Dn2CppObject*>(&made), callArgs, nullptr);
                            regs[r0].ref = made;
                            break;
                        }
                        const Dn2CppTypeInfo* ti = b.type;
                        if (b.allocationUnsupported)
                            dn2cpp_throw_allocation_unsupported();
                        if ((ti->flags & DN2CPP_TF_VALUETYPE) != 0)
                        {
                            // The constructor writes the payload, as a call by address does.
                            auto* box = new_struct(ti);
                            reinterpret_cast<InvokerFn>(b.invoker)(
                                b.fnPtr, reinterpret_cast<Dn2CppObject*>(box + 1), callArgs, nullptr);
                            regs[r0].ref = box;
                            break;
                        }
                        size_t sz = ti->instanceSize > static_cast<int32_t>(sizeof(Dn2CppObject))
                            ? static_cast<size_t>(ti->instanceSize)
                            : sizeof(Dn2CppObject);
                        auto* obj = static_cast<Dn2CppObject*>(dn2cpp_alloc(sz));
                        obj->type = ti;
                        if (ti->finalizer() != nullptr)
                            dn2cpp_register_finalizer(obj);
                        reinterpret_cast<InvokerFn>(b.invoker)(b.fnPtr, obj, callArgs, nullptr);
                        regs[r0].ref = obj;
                        break;
                    }
                    case R_LDFLD: // r0 = dst, r1 = obj; a/b = the stack encoding's
                                  // field operands
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            uint32_t idx = patch_instance_index(img, insn.a, false);
                            regs[r0] = load_patch_field(img, idx, regs[r1].ref);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, false);
                        auto* obj = field_receiver(regs[r1].ref);
                        regs[r0] = load_import_field(b, fi, obj);
                        break;
                    }
                    case R_STFLD: // r0 = obj, r1 = value; a/b = the stack encoding's
                                  // field operands
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            uint32_t idx = patch_instance_index(img, insn.a, true);
                            Slot v = regs[r1];
                            store_patch_field(img, idx, regs[r0].ref, v);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, false);
                        auto* obj = field_receiver(regs[r0].ref);
                        store_import_field(b, fi, obj, regs[r1]);
                        break;
                    }
                    case R_LDSFLD: // r0 = dst; a/b = the stack encoding's static-field
                                   // operands
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            regs[r0] = load_patch_static(img, insn.a, insn.b, depth);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, true);
                        regs[r0] = load_import_field(b, fi, nullptr);
                        break;
                    }
                    case R_STSFLD: // r0 = value; a/b = the stack encoding's
                                   // static-field operands
                    {
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            Slot* addr = patch_static_addr(img, insn.a, insn.b, depth);
                            store_patch_static(img, insn.a, addr, regs[r0]);
                            break;
                        }
                        const ImportBinding& b = import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD);
                        const auto fi = import_field_view(b, true);
                        store_import_field(b, fi, nullptr, regs[r0]);
                        break;
                    }
                    case R_CASTCLASS: // r0 = dst, r1 = src; a = type EntityRef
                    case R_ISINST:
                    {
                        const Dn2CppTypeInfo* ti = type_ref_at(img, insn.a);
                        auto* obj = static_cast<Dn2CppObject*>(regs[r1].ref);
                        // A boxed U passes a Nullable<U> test, as the box of one.
                        regs[r0].ref = obj != nullptr && dn2cpp_is_nullable_of(ti, obj->type) ? obj
                            : insn.op == R_ISINST ? dn2cpp_isinst(obj, ti) : dn2cpp_castclass(obj, ti);
                        break;
                    }
                    case R_NEWARR: // r0 = dst, r1 = length; a = SZArray type EntityRef,
                                   // b = element storage kind
                    {
                        const Dn2CppTypeInfo* ti = newarr_type_at(img, insn.a);
                        regs[r0] = new_array(ti, regs[r1].i, insn.b);
                        break;
                    }
                    case R_LDLEN: // r0 = dst, r1 = array
                    {
                        auto* arr = static_cast<Dn2CppArray*>(regs[r1].ref);
                        if (arr == nullptr)
                            dn2cpp_throw_null_reference();
                        regs[r0].i = arr->length;
                        break;
                    }
                    case R_LDELEM: // r0 = dst, r1 = array, r2 = index; b = element kind
                    {
                        auto* arr = static_cast<Dn2CppArray*>(regs[r1].ref);
                        if (arr == nullptr)
                            dn2cpp_throw_null_reference();
                        const int64_t idx = regs[r2].i;
                        if (idx < 0 || idx >= arr->length)
                            dn2cpp_throw_index_out_of_range();
                        regs[r0] = load_array_element(arr, static_cast<int32_t>(idx), insn.b);
                        break;
                    }
                    case R_STELEM: // r0 = array, r1 = index, r2 = value; b = element kind
                    {
                        auto* arr = static_cast<Dn2CppArray*>(regs[r0].ref);
                        if (arr == nullptr)
                            dn2cpp_throw_null_reference();
                        const int64_t idx = regs[r1].i;
                        if (idx < 0 || idx >= arr->length)
                            dn2cpp_throw_index_out_of_range();
                        Slot val = regs[r2];
                        store_array_element(arr, static_cast<int32_t>(idx), insn.b, val);
                        break;
                    }
                    case R_CONV: // r0 = dst, r1 = src; a = operand kind, b = target and mode bits
                        regs[r0] = interp_convert(insn.a, insn.b, regs[r1]);
                        break;
                    case R_BIN: // r0 = dst, r1/r2 = operands; b = IL opcode | operand kind << 16
                        regs[r0] = interp_general_binary(insn.b & 0xFFFFu, insn.b >> 16, regs[r1], regs[r2]);
                        break;
                    case R_SWITCH: // r0 = index; a = length of the jump table that follows
                        next += std::min(static_cast<uint32_t>(regs[r0].i), insn.a);
                        break;
                    case R_BOX: // r0 = dst, r1 = src; a = value type EntityRef
                    {
                        const MarshalDesc d = marshal_from_ref(img, insn.a);
                        auto* boxed = marshal_slot_to_object(d, regs[r1]);
                        // A struct's own box becomes the object; an empty Nullable<T> boxes as null.
                        regs[r0].ref = d.kind == kElemStruct ? dn2cpp_rebox_from_nullable(boxed) : boxed;
                        break;
                    }
                    case R_UNBOX_ANY: // r0 = dst, r1 = box; a = value type EntityRef
                    {
                        const MarshalDesc d = marshal_from_ref(img, insn.a);
                        auto* boxed = static_cast<Dn2CppObject*>(regs[r1].ref);
                        if (d.kind != kElemStruct)
                            regs[r0] = load_boxed(d.kind, dn2cpp_unbox(boxed, d.boxType));
                        else if (dn2cpp_nullable_underlying_ti(d.boxType) != nullptr)
                            regs[r0].ref = dn2cpp_rebox_to_nullable(boxed, dn2cpp_get_type_from_handle(d.boxType));
                        else
                            regs[r0].ref = box_struct(d.boxType, dn2cpp_unbox(boxed, d.boxType));
                        break;
                    }
                    case R_LDLOCA: // r0 = dst, r1 = the register whose address to take
                        regs[r0].ref = &regs[r1];
                        break;
                    case R_LDFLDA: // r0 = dst, r1 = obj; a/b = R_LDFLD's operands
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                            regs[r0].ref = patch_instance_addr(img, patch_instance_index(img, insn.a, false), regs[r1].ref);
                        else
                            regs[r0].ref = import_field_address(import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD), false,
                                field_receiver(regs[r1].ref));
                        break;
                    case R_LDSFLDA: // r0 = dst; a/b = R_LDSFLD's operands
                        if (DN2CPP_BPI_REF_TAG(insn.a) == DN2CPP_BPI_TAG_PATCH)
                        {
                            Slot* cell = patch_static_addr(img, insn.a, insn.b, depth);
                            regs[r0].ref = patch_static_storage(img, DN2CPP_BPI_REF_INDEX(insn.a), cell);
                        }
                        else
                            regs[r0].ref = import_field_address(import_at(img, insn.a, DN2CPP_BPI_IMPORT_FIELD), true, nullptr);
                        break;
                    case R_LDELEMA: // r0 = dst, r1 = array, r2 = index; b = the element type a
                                    // writable address to a reference needs, else none
                    {
                        auto* arr = static_cast<Dn2CppArray*>(regs[r1].ref);
                        if (arr == nullptr)
                            dn2cpp_throw_null_reference();
                        const int64_t idx = regs[r2].i;
                        if (idx < 0 || idx >= arr->length)
                            dn2cpp_throw_index_out_of_range();
                        regs[r0].ref = array_element_addr(img, arr, static_cast<int32_t>(idx), insn.b);
                        break;
                    }
                    case R_UNBOX: // r0 = dst, r1 = box; a = value type EntityRef
                    {
                        const Dn2CppTypeInfo* type = type_ref_at(img, insn.a);
                        auto* boxed = static_cast<Dn2CppObject*>(regs[r1].ref);
                        regs[r0].ref = dn2cpp_nullable_underlying_ti(type) != nullptr
                            ? dn2cpp_rebox_to_nullable(boxed, dn2cpp_get_type_from_handle(type)) + 1
                            : dn2cpp_unbox(boxed, type);
                        break;
                    }
                    case R_LDIND: // r0 = dst, r1 = address; b = storage kind | kIndirectRegister,
                                  // a = the type of a struct access
                        if (insn.b == kElemStruct)
                            regs[r0].ref = box_struct(type_ref_at(img, insn.a), indirect_addr(regs[r1], insn.b));
                        else
                            regs[r0] = load_indirect(insn.b & 0xFFu, indirect_addr(regs[r1], insn.b));
                        break;
                    case R_STIND: // r0 = address, r1 = value; a/b as R_LDIND's
                    {
                        Slot v = regs[r1];
                        if (insn.b == kElemStruct)
                            dn2cpp_gc_memmove_refs(indirect_addr(regs[r0], insn.b),
                                static_cast<Dn2CppObject*>(v.ref) + 1, struct_size(type_ref_at(img, insn.a)));
                        else
                            store_indirect(insn.b & 0xFFu, indirect_addr(regs[r0], insn.b), v);
                        break;
                    }
                    case R_CLONE: // r0 = dst, r1 = a private box
                    {
                        auto* box = field_receiver(regs[r1].ref);
                        regs[r0].ref = box_struct(box->type, box + 1);
                        break;
                    }
                    case R_BOXCOPY: // r0 = a private box, r1 = a box of the same type
                    {
                        auto* box = field_receiver(regs[r0].ref);
                        dn2cpp_gc_memmove_refs(box + 1, field_receiver(regs[r1].ref) + 1, struct_size(box->type));
                        break;
                    }
                    case R_NEWSTRUCT: // r0 = dst; a = type EntityRef
                        regs[r0].ref = new_struct(type_ref_at(img, insn.a));
                        break;
                    case R_BOXADDR: // r0 = dst, r1 = box
                        regs[r0].ref = field_receiver(regs[r1].ref) + 1;
                        break;
                    case R_INITOBJ: // r0 = address; a = type EntityRef
                        std::memset(indirect_addr(regs[r0], 0), 0, struct_size(type_ref_at(img, insn.a)));
                        break;
                    case R_SIZEOF: // r0 = dst; a = type EntityRef
                        regs[r0].i = type_size(type_ref_at(img, insn.a));
                        break;
                    case R_LDTOKEN: // r0 = dst; a = EntityRef, b = 0 for its Type, 1 for its MethodBase
                        regs[r0].ref = insn.b != 0
                            ? reinterpret_cast<Dn2CppObject*>(dn2cpp_make_methodref(method_ref_at(img, insn.a), nullptr))
                            : reinterpret_cast<Dn2CppObject*>(dn2cpp_get_type_from_handle(type_ref_at(img, insn.a)));
                        break;
                    case R_RET_VOID:
                        return { ExecKind::Return, Slot{} };
                    case R_RET: // return regs[r0]
                        return { ExecKind::Return, regs[r0] };
                    case R_LEAVE: // a = target; routes through the finallys it exits
                        leaveFrom = pc;
                        leaveTarget = branch_target(insn.a);
                        haveLeave = true;
                        break;
                    case R_ENDFINALLY: // hand control back to whoever ran this handler
                        return { ExecKind::EndFinally, Slot{} };
                    case R_ENDFILTER:
                        if (!filtering)
                            interp_fail("BPI: endfilter outside a running filter");
                        return { ExecKind::EndFilter, regs[r0] };
                    case R_THROW: // throw regs[r0] — the runtime's own unwinding machine
                        dn2cpp_throw(static_cast<Dn2CppObject*>(regs[r0].ref));
                    case R_RETHROW: // a = the enclosing catch's method-relative EH index
                    {
                        if (insn.a >= m.ehCount)
                            interp_fail("BPI: rethrow record index out of bounds");
                        Dn2CppObject* exc = f.handlerExc[insn.a];
                        if (exc == nullptr)
                            interp_fail("interp: rethrow with no exception in flight");
                        // dn2cpp_rethrow, not dn2cpp_throw: IL rethrow preserves
                        // the original stack trace (AOT's bare C++ `throw;` gets
                        // that for free; this re-raise goes through the runtime).
                        dn2cpp_rethrow(exc);
                    }
                    default:
                        // R_INVALID, R_EXT, out-of-table values: the verifier
                        // rejects them at load; this is the runtime backstop.
                        interp_fail("interp: invalid register opcode");
                }
                if (haveLeave)
                    break;
                pc = next;
            }
            if (!haveLeave)
                interp_fail("BPI: method body fell off the end (missing ret)");
        }
        catch (const Dn2CppException& ex)
        {
            if (filtering)
                throw;
            ExecResult result = dispatch_exception(f, pc, ex.obj, interp_run_reg);
            if (result.kind != ExecKind::Resume)
                return result;
        }
    }
}

#undef DN2CPP_REG_BIN
#undef DN2CPP_REG_CMP
#undef DN2CPP_REG_BRCMP

// The interpreter's conditional twin of Dn2CppShadowFrame (whose ctor pushes
// unconditionally). RAII for the same reason as the AOT guard: the dispatch
// loops re-raise with a bare `throw;`, so a destructor is the only construct
// guaranteed to pop on unwind.
struct InterpShadowFrame
{
    Dn2CppShadowStack* s = nullptr;
    ~InterpShadowFrame() { if (s != nullptr) s->depth--; }
};

// Register-format frame: one flat register file — args, locals, then the eval-temp
// region. Zero-initialized like the stack loop's frame (IL initlocals) and
// native-stack-resident, so reference registers stay visible to the conservative
// collector; the frame's stack/sp members are unused under this format. A method of
// few registers, the common one, keeps a small native frame.
constexpr uint32_t kInlineRegisters = 128;

template <uint32_t Registers>
DN2CPP_NOINLINE Slot run_register_frame(const Dn2CppInterpImage* img, const Dn2CppBpiMethod& m,
    const Dn2CppBpiInsn* code, const Dn2CppBpiEH* eh, const Slot* args, int32_t depth)
{
    Slot regs[Registers] = {};
    for (uint32_t i = 0; i < m.argCount; i++)
        regs[i] = args[i];
    Dn2CppObject* handlerExc[kMaxEH] = {};
    InterpFrame f{ img, &m, code, eh, regs, nullptr, handlerExc, 0, depth };
    ExecResult r = interp_run_reg(f, 0);
    if (r.kind != ExecKind::Return)
        interp_fail("BPI: endfinally outside a running finally handler");
    return r.value;
}

// Executes one patch method. `args` holds argCount slots in parameter order;
// the frame (args + zero-initialized locals, per the LocalSigTable run), the
// eval stack, and the per-EH-record caught-exception slots are native-stack
// arrays, conservatively scanned by the collector. Returns the ret-popped
// slot (zero for void).
Slot interp_call(const Dn2CppInterpImage* img, uint32_t methodIdx, const Slot* args, int32_t depth)
{
    if (methodIdx >= img->methodCount)
        interp_fail("interp: method index out of range");
    if (depth > kMaxCallDepth)
        interp_fail("interp: patch call depth limit exceeded");
    const Dn2CppBpiMethod& m = img->methods[methodIdx];
    if (m.codeInsnCount == 0)
        throw_abstract_call();
    // Every dispatch-loop caller passes a stack array, but the .cctor driver
    // passes a literal nullptr on the strength of "a .cctor takes no arguments",
    // which is the image's claim and not a checked one. Check it here, once, for
    // all of them: the frame fills below copy argCount slots out of `args`.
    if (args == nullptr && m.argCount != 0)
        interp_fail("interp: a patch method with parameters called without arguments");
    // Push this interpreted frame onto the shadow stack, above the shape checks
    // and both frame formats so one guard covers everything below. The
    // frameNames predicate is mandatory, not an optimization:
    // dn2cpp_exc_stamp_trace stamps a kind-1 trace whenever shadow depth > 0, so
    // an unconditional push in a plain hotupdate build (no AOT guards planted)
    // would replace the AOT frames' kind-0 PC trace with an interp-only one.
    InterpShadowFrame __shadowFrame;
    if (img->frameNames != nullptr)
    {
        Dn2CppShadowStack* st = dn2cpp_shadow_tls;
        if (st == nullptr)
            st = dn2cpp_shadow_stack_acquire();
        if (st->depth < st->cap)
            st->frames[st->depth] = img->frameNames[methodIdx];
        st->depth++;
        __shadowFrame.s = st;
    }
    uint64_t slotCount = static_cast<uint64_t>(m.argCount) + m.localCount;
    if (img->regCode)
    {
        if (m.argCount > kRegArgLimit || slotCount + m.maxStack > kRegLimit)
            interp_fail("BPI: register frame exceeds the 64-argument/254-register limits");
    }
    else
    {
        if (slotCount > static_cast<uint32_t>(kMaxFrame))
            interp_fail("interp: frame larger than 64 slots needs a later slice (arena frames)");
        if (m.maxStack > kMaxStack)
            interp_fail("interp: eval stack deeper than 64 needs a later slice (arena frames)");
    }
    // The LocalSigTable run is the frame's authority: every arg/local slot has
    // a pre-resolved type reference.
    if (slotCount > 0
        && static_cast<uint64_t>(m.localSigOff) + slotCount > img->localSigCount)
        interp_fail("BPI: local-sig run out of bounds");
    if (m.codeOff % sizeof(Dn2CppBpiInsn) != 0)
        interp_fail("BPI: misaligned code offset");
    uint32_t first = m.codeOff / sizeof(Dn2CppBpiInsn);
    if (first + static_cast<uint64_t>(m.codeInsnCount) > img->insnCount)
        interp_fail("BPI: method code out of bounds");
    const Dn2CppBpiInsn* code = img->code + first;

    // The loader validates EH ranges. An unused method need not fit this frame.
    if (m.ehCount > kMaxEH)
        interp_fail("interp: more than 32 EH records per method needs a later slice");
    const Dn2CppBpiEH* eh = m.ehCount == 0 ? nullptr : img->eh + m.ehStart;

    if (img->regCode)
    {
        return slotCount + m.maxStack <= kInlineRegisters
            ? run_register_frame<kInlineRegisters>(img, m, code, eh, args, depth)
            : run_register_frame<kRegLimit>(img, m, code, eh, args, depth);
    }

    Slot frame[kMaxFrame] = {}; // args, then locals (zero-initialized: IL initlocals)
    for (uint32_t i = 0; i < m.argCount; i++)
        frame[i] = args[i];
    Slot stack[kMaxStack];
    Dn2CppObject* handlerExc[kMaxEH] = {};
    InterpFrame f{ img, &m, code, eh, frame, stack, handlerExc, 0, depth };
    ExecResult r = interp_run(f, 0);
    if (r.kind != ExecKind::Return)
        interp_fail("BPI: endfinally outside a running finally handler");
    return r.value;
}

const Dn2CppTypeInfo* patch_metadata_type(const Dn2CppInterpImage* img, uint32_t reference)
{
    if (DN2CPP_BPI_REF_TAG(reference) == DN2CPP_BPI_TAG_PRIM)
    {
        if (const Dn2CppTypeInfo* type = primitive_desc(DN2CPP_BPI_REF_INDEX(reference)).boxType)
            return type;
    }
    else if (DN2CPP_BPI_REF_TAG(reference) == DN2CPP_BPI_TAG_IMPORT)
    {
        uint32_t index = DN2CPP_BPI_REF_INDEX(reference);
        if (index < img->importCount && img->imports[index].kind == DN2CPP_BPI_IMPORT_TYPE
            && img->bindings[index].type != nullptr)
            return img->bindings[index].type;
    }
    else if (DN2CPP_BPI_REF_TAG(reference) == DN2CPP_BPI_TAG_PATCH)
    {
        uint32_t index = DN2CPP_BPI_REF_INDEX(reference);
        if (index < img->typeCount && img->patchTypes != nullptr && img->patchTypes[index] != nullptr)
            return img->patchTypes[index];
    }
    interp_fail("BPI: unresolved method metadata signature type");
}

const char* patch_metadata_name(const Dn2CppInterpImage* img, uint32_t offset)
{
    if (offset == DN2CPP_BPI_REF_NONE)
        return nullptr;
    uint32_t length;
    const char* value = pool_name(img, offset, &length);
    char* copy = static_cast<char*>(dn2cpp_alloc_atomic(length + 1));
    std::memcpy(copy, value, length);
    copy[length] = '\0';
    return copy;
}

// Runs a method entered from native code.
Slot enter_patch_method(PatchTarget target, const Slot* args)
{
    interp_ensure_cctor(target.img, target.method().declTypeIdx, 0);
    return interp_call(target.img, target.methodIdx, args, 0);
}

Dn2CppObject* invoke_patch_method(void* function, Dn2CppObject* receiver,
    Dn2CppObject** arguments, const Dn2CppTypeInfo*)
{
    const auto* context = static_cast<const PatchMethodContext*>(function);
    const auto* img = context->image;
    const auto& metadata = *context->metadata;
    const uint32_t self = (metadata.attrs & 0x10u) == 0 ? 1u : 0u;
    if (self != 0 && receiver != nullptr && !patch_receiver_ok(img, context->methodIdx, receiver))
        interp_fail(kPatchRecvFail);
    PatchTarget selected{ img, context->methodIdx };
    if (self != 0 && receiver != nullptr && try_interp_type_info(receiver->type) != nullptr)
        selected = resolve_virtual(selected, receiver->type);
    Slot frame[kMaxFrame];
    if (self != 0)
        frame[0].ref = receiver;
    for (uint32_t i = 0; i < metadata.parameterCount; i++)
    {
        const MarshalDesc d = marshal_from_ref(img, img->parameterMetadata[metadata.parameterStart + i].typeRef);
        // The caller keeps its boxes, and the callee may write its parameters.
        if (d.kind == kElemStruct)
            frame[self + i].ref = copied_struct(d.boxType, arguments[i]);
        else // null passes the default of a value type
            frame[self + i] = arguments[i] == nullptr ? Slot{} : marshal_object_to_slot(d, arguments[i]);
    }
    Slot result = enter_patch_method(selected, frame);
    const auto ret = marshal_from_ref(img, metadata.returnRef);
    return ret.kind == kElemVoid ? nullptr : marshal_slot_to_object(ret, result);
}

Dn2CppInterfaceMethodTarget patch_slot_method(const Dn2CppTypeInfo* receiver, int32_t slot)
{
    const PatchTarget target = slot < 0 ? PatchTarget{} : virtual_target(receiver, static_cast<uint32_t>(slot));
    if (target.img == nullptr)
        return {};
    const auto& row = target.img->patchMethods[target.methodIdx];
    if (row.declaringType != nullptr)
        return { row.declaringType, row.metadataToken, &row };
    // A file patch keeps no row of a plain override. Its index is no token of a row.
    return { target.img->patchTypes[target.method().declTypeIdx], static_cast<int32_t>(target.methodIdx) };
}

Dn2CppMetadataHandle<Dn2CppMethodInfo> patch_virtual_method(const Dn2CppTypeInfo* receiver, int32_t slot)
{
    return patch_slot_method(receiver, slot).method;
}

// What an emitted row records for a by-ref position, which itself reads Object.
const Dn2CppBindingSignature* by_ref_signature(const Dn2CppTypeInfo* referent)
{
    auto* nodes = static_cast<Dn2CppBindingSignature*>(dn2cpp_alloc(2 * sizeof(Dn2CppBindingSignature)));
    nodes[0] = { 2, nullptr, 0, &nodes[1], 1, nullptr };
    nodes[1] = { 0, referent, 0, nullptr, 0, nullptr };
    dn2cpp_gc_write_barrier(nodes);
    return nodes;
}

void materialize_patch_methods(Dn2CppInterpImage* img)
{
    for (uint32_t i = 0; i < img->methodMetadataCount; i++)
    {
        const auto& metadata = img->methodMetadata[i];
        const auto& method = img->methods[metadata.methodIdx];
        if (method.declTypeIdx >= img->typeCount || metadata.parameterCount >= kMaxFrame)
            interp_fail("BPI: method metadata declaring type or frame out of bounds");
        auto* context = static_cast<PatchMethodContext*>(dn2cpp_alloc(sizeof(PatchMethodContext)));
        *context = { img, metadata.methodIdx, &metadata };
        auto* parameters = static_cast<Dn2CppParamInfo*>(
            dn2cpp_alloc(metadata.parameterCount * sizeof(Dn2CppParamInfo)));
        for (uint32_t j = 0; j < metadata.parameterCount; j++)
        {
            const auto& baked = img->parameterMetadata[metadata.parameterStart + j];
            const auto* type = patch_metadata_type(img, baked.typeRef);
            parameters[j].paramType = type;
            if (dn2cpp_signature_kind(type) != 0)
            {
                parameters[j].paramType = &dn2cpp_object_type;
                parameters[j].passKind = DN2CPP_PASS_BYREF;
                parameters[j].passType = type->elementType;
                parameters[j].reflectionSignature = by_ref_signature(type->elementType);
            }
            parameters[j].name = patch_metadata_name(img, baked.nameOff);
            parameters[j].ilAttrs = static_cast<int32_t>(baked.attrs);
            parameters[j].customAttrCount = -1;
        }
        auto& row = img->patchMethods[metadata.methodIdx];
        row.name = patch_metadata_name(img, method.nameOff);
        row.declaringType = img->patchTypes[method.declTypeIdx];
        row.returnType = patch_metadata_type(img, metadata.returnRef);
        row.parameters = parameters;
        row.paramCount = static_cast<int32_t>(metadata.parameterCount);
        row.attrs = ((metadata.attrs & 0x10u) != 0 ? DN2CPP_MTHA_STATIC : 0)
            | ((metadata.attrs & 7u) == 6u ? DN2CPP_MTHA_PUBLIC : 0)
            | ((metadata.attrs & 7u) == 1u ? DN2CPP_MTHA_PRIVATE : 0)
            | ((metadata.attrs & 0x800u) != 0 ? DN2CPP_MTHA_SPECIALNAME : 0)
            | DN2CPP_MTHA_NULLSAFE;
        if (const auto* referent = row.returnType->elementType; dn2cpp_signature_kind(row.returnType) != 0)
        {
            row.returnType = &dn2cpp_object_type;
            row.attrs |= DN2CPP_MTHA_RETURN_BYREF;
            row.returnPassType = referent;
            row.returnReflectionSignature = by_ref_signature(referent);
        }
        row.vtableSlot = method.vtableSlot == 0xFFFFu ? -1 : static_cast<int32_t>(method.vtableSlot);
        row.fnPtr = context;
        row.invoker = reinterpret_cast<void*>(&invoke_patch_method);
        row.sigShape = patch_metadata_name(img, method.sigShapeOff);
        row.ilAttrs = static_cast<int32_t>(metadata.attrs);
        row.ilImplAttrs = static_cast<int32_t>(metadata.implAttrs);
        row.metadataToken = static_cast<int32_t>(metadata.token);
        row.customAttrCount = row.returnCustomAttrCount = -1;
        uint32_t self = (metadata.attrs & 0x10u) == 0 ? 1u : 0u;
        if (static_cast<uint64_t>(method.localSigOff) + method.argCount > img->localSigCount)
            interp_fail("BPI: method metadata frame signature out of bounds");
        for (uint32_t j = 0; j < metadata.parameterCount; j++)
            if (img->localSigs[method.localSigOff + self + j]
                != img->parameterMetadata[metadata.parameterStart + j].typeRef)
                interp_fail("BPI: method metadata does not match its frame signature");
        dn2cpp_gc_write_barrier(context);
        dn2cpp_gc_write_barrier(parameters);
    }
    for (uint32_t i = 0; i < img->typeCount; i++)
    {
        const auto* type = img->patchTypes[i];
        int32_t count;
        const auto* entries = dn2cpp_type_interfaces(type, &count);
        for (int32_t j = 0; j < count; j++)
        {
            const auto& entry = entries[j];
            const auto* targets = patch_interface_method_targets(type, &entry);
            if (targets == nullptr)
                continue;
            const auto reflection = entry.itf->reflection();
            for (int32_t k = 0; k < reflection.methodCount; k++)
            {
                const auto declaration = reflection.methods[k];
                if (declaration->vtableSlot < 0)
                    continue;
                const auto& target = targets[declaration->vtableSlot];
                if (!target.method)
                    continue;
                const auto selected = target.method.operator->();
                if ((selected->attrs & DN2CPP_MTHA_STATIC) != 0
                    || selected->returnType != declaration->returnType
                    || ((selected->attrs ^ declaration->attrs) & DN2CPP_MTHA_RETURN_BYREF) != 0
                    || selected->paramCount != declaration->paramCount)
                    interp_fail("BPI: interface implementation metadata signature mismatch");
                for (int32_t p = 0; p < selected->paramCount; p++)
                    if (selected->parameters[p]->paramType != declaration->parameters[p]->paramType
                        || ((selected->parameters[p]->passKind ^ declaration->parameters[p]->passKind)
                            & DN2CPP_PASS_BYREF) != 0)
                        interp_fail("BPI: interface implementation metadata signature mismatch");
            }
        }
    }
    dn2cpp_gc_write_barrier(img->patchMethods);
}

} // namespace

Dn2CppInterpSlot dn2cpp_interp_vcall(int32_t slot, const Dn2CppInterpSlot* args, int32_t argCount)
{
    // Called only from the emitted N2M trampolines: the receiver reached a
    // patched vtable slot, so its type is a loader-constructed patch type-info
    // (only those ever hold trampolines) and the AOT call site has already
    // dereferenced it. The magic check turns a violated invariant into a
    // diagnosable failure.
    if (args == nullptr || argCount < 1)
        interp_fail("interp: vtable dispatch without a receiver");
    auto* self = static_cast<Dn2CppObject*>(args[0].ref);
    if (self == nullptr || self->type == nullptr)
        interp_fail("interp: vtable dispatch on a null receiver");
    const auto* iti = try_interp_type_info(self->type);
    if (iti == nullptr || iti->magic != kInterpTypeInfoMagic)
        interp_fail("interp: vtable dispatch receiver is not an interpreter-constructed type");
    const PatchTarget target = virtual_target(iti, static_cast<uint32_t>(slot));
    if (target.img == nullptr)
        interp_fail("interp: vtable slot has no interpreted override");
    if (target.method().argCount != static_cast<uint32_t>(argCount))
        interp_fail("interp: vtable dispatch argument count mismatch");

    // The trampoline's args array lives on the native stack (conservatively
    // scanned), and interp_call copies it into its own frame; the interpreted
    // override runs like any patch method — an exception it throws unwinds
    // through the trampoline and the AOT caller frame on the one machine.
    return enter_patch_method(target, args);
}

Dn2CppInterpSlot dn2cpp_interp_itfcall(const Dn2CppTypeInfo* itf, int32_t slot,
    const Dn2CppInterpSlot* args, int32_t argCount)
{
    // Called only from the emitted N2M interface trampolines: the receiver
    // reached a patch type's interface-dispatch slot, so its type is a
    // loader-constructed patch type-info. (itf, slot) identifies the interface
    // method, and the nearest map that has the interface names its implementation.
    if (args == nullptr || argCount < 1)
        interp_fail("interp: interface dispatch without a receiver");
    auto* self = static_cast<Dn2CppObject*>(args[0].ref);
    if (self == nullptr || self->type == nullptr)
        interp_fail("interp: interface dispatch on a null receiver");
    const auto* iti = try_interp_type_info(self->type);
    if (iti == nullptr || iti->magic != kInterpTypeInfoMagic)
        interp_fail("interp: interface dispatch receiver is not an interpreter-constructed type");
    const PatchTarget target = interface_target(iti, itf, static_cast<uint32_t>(slot));
    if (target.img == nullptr)
        interp_fail("interp: interface slot has no interpreted implementation");
    if (target.method().argCount != static_cast<uint32_t>(argCount))
        interp_fail("interp: interface dispatch argument count mismatch");
    return enter_patch_method(target, args);
}

namespace
{

MarshalDesc marshal_from_type(const Dn2CppTypeInfo* type)
{
    if (type == &dn2cpp_void_type)
        return primitive_desc(kPrimVoid);
    if ((type->flags & DN2CPP_TF_VALUETYPE) == 0)
        return { kElemRef, type };
    return value_desc(type);
}

// Runs a bind node over the raw argument slots. A patch method takes them as its frame;
// a base-image one goes through its boxed invoker.
Slot invoke_bind_node(Dn2CppReflBind* bind, const Slot* args, int32_t argCount)
{
    if (argCount < 0 || argCount > kMaxFrame - 1)
        interp_fail("interp: delegate dispatch argument count out of range");
    Slot frame[kMaxFrame];
    int32_t count = 0;
    if (bind->mode == DN2CPP_DGBIND_CLOSED_INSTANCE || bind->mode == DN2CPP_DGBIND_CLOSED_STATIC)
        frame[count++].ref = bind->target;
    for (int32_t i = 0; i < argCount; i++)
        frame[count++] = args[i];
    const int32_t first = bind->mode == DN2CPP_DGBIND_CLOSED_INSTANCE || bind->mode == DN2CPP_DGBIND_OPEN_INSTANCE ? 1 : 0;
    auto* self = first != 0 ? static_cast<Dn2CppObject*>(frame[0].ref) : nullptr;

    if ((bind->declaring->flags & (DN2CPP_TF_PATCH | DN2CPP_TF_INTERFACE)) == DN2CPP_TF_PATCH
        && (self != nullptr || bind->fault == DN2CPP_DGBIND_FAULT_NONE))
    {
        const Dn2CppMethodInfo* row = bind->method.native();
        if (bind->virtualRow != 0 && self != nullptr)
            if (const auto selected = patch_virtual_method(self->type, row->vtableSlot))
                row = selected.native();
        const auto* context = static_cast<const PatchMethodContext*>(row->fnPtr);
        if (self != nullptr && !patch_receiver_ok(context->image, context->methodIdx, self))
            interp_fail(kPatchRecvFail);
        interp_ensure_cctor(context->image, context->image->methods[context->methodIdx].declTypeIdx, 0);
        return interp_call(context->image, context->methodIdx, frame, 0);
    }

    const Dn2CppMethodInfo row = *bind->method;
    Dn2CppObject* boxed[kMaxFrame];
    for (int32_t i = 0; i < row.paramCount; i++)
        boxed[i] = marshal_slot_to_object(marshal_from_type(row.parameters[i]->paramType), frame[first + i]);
    auto* result = dn2cpp_reflbind_invoke(bind, self, boxed);
    const MarshalDesc ret = marshal_from_type(row.returnType);
    return ret.kind == kElemVoid ? Slot{} : marshal_object_to_slot(ret, result);
}

} // namespace

Dn2CppInterpSlot dn2cpp_interp_dgcall(Dn2CppObject* closureObj,
    const Dn2CppInterpSlot* args, int32_t argCount)
{
    if (closureObj != nullptr && closureObj->type == &dn2cpp_reflbind_type)
        return invoke_bind_node(reinterpret_cast<Dn2CppReflBind*>(closureObj), args, argCount);
    // Called only from the emitted delegate thunks: past the bind nodes, closureObj is
    // the closure a file patch's method bound into a delegate carries (image + patch
    // method + bound this), args the marshalled invoke arguments (excluding the bound this).
    // Prepend the captured receiver for an instance patch method, then run the
    // method as an ordinary interpreted frame — an exception it throws unwinds
    // through the thunk and the AOT caller frame on the one machine.
    auto* c = reinterpret_cast<Dn2CppInterpDgFtn*>(closureObj);
    if (c == nullptr || c->magic != kDgFtnMagic || c->kind != kDgFtnPatch)
        interp_fail("interp: delegate dispatch on a non-interpreter closure");
    const Dn2CppInterpImage* img = c->img;
    uint32_t methodIdx = c->methodIdx;
    if (img == nullptr || methodIdx >= img->methodCount)
        interp_fail("BPI: delegate dispatch method index out of bounds");
    if (argCount < 0 || argCount > kMaxFrame - 1)
        interp_fail("interp: delegate dispatch argument count out of range");
    uint32_t need = img->methods[methodIdx].argCount;
    Slot buf[kMaxFrame];
    if (need == static_cast<uint32_t>(argCount) + 1)
    {
        // An instance patch method: the captured receiver leads the frame, so it
        // answers the receiver question. A null one is left alone — the degrade
        // for an absent Invoke row on the delegate the capture was made against,
        // where the interpreted body's own guards raise the catchable NRE.
        if (c->boundThis != nullptr && !patch_receiver_ok(img, methodIdx, c->boundThis))
            interp_fail(kPatchRecvFail);
        buf[0].ref = c->boundThis;
        for (int32_t i = 0; i < argCount; i++)
            buf[1 + i] = args[i];
    }
    else if (need == static_cast<uint32_t>(argCount))
    {
        // A STATIC frame, derived from arity alone (the MethodTable record
        // carries no static bit). A captured receiver here is a contradiction —
        // the `newobj` recorded a `this` and this frame has no slot for one — so
        // the arity that chose this branch is not the arity the capture was made
        // against, which is what a relabelled delegate TYPE import produces. The
        // consequence is not a dropped argument: the calling thunk packed one
        // argument too many, so args[0] is whatever the caller's ABI left in the
        // register and it lands in the slot the body reads as its first
        // parameter. Refuse here rather than at whichever `ldfld`/`call` first
        // dereferences it.
        if (c->boundThis != nullptr)
            interp_fail("interp: a delegate closure with a captured receiver reached a static patch frame");
        for (int32_t i = 0; i < argCount; i++)
            buf[i] = args[i];
    }
    else
    {
        interp_fail("interp: delegate dispatch argument count mismatch");
    }
    return enter_patch_method({ img, methodIdx }, buf);
}

void dn2cpp_interp_exec(const Dn2CppInterpImage* img, uint32_t methodIdx)
{
    if (img == nullptr || methodIdx >= img->methodCount)
        interp_fail("interp: method index out of range");
    if (img->methods[methodIdx].argCount != 0)
        interp_fail("interp: the entry method must be parameterless");
    // Entering from outside any patch type: the target type's static
    // constructor runs first, like any other call into the type.
    enter_patch_method({ img, methodIdx }, nullptr);
}

namespace
{

// UTF-8 copy of a managed path string, NUL-terminated. Atomic GC memory: the
// copy holds no pointers and dies with the call. A null path is the
// ArgumentNullException naming the HotUpdate parameter `paramName`.
char* hotupdate_path_utf8(Dn2CppString* path, const char* paramName)
{
    if (path == nullptr)
        dn2cpp_throw_argument_null_param(paramName);
    int32_t utf8Len = dn2cpp_string_to_utf8(path, nullptr, 0);
    char* buf = static_cast<char*>(dn2cpp_alloc_atomic(static_cast<size_t>(utf8Len) + 1));
    if (utf8Len > 0)
        dn2cpp_string_to_utf8(path, buf, utf8Len);
    buf[utf8Len] = '\0';
    return buf;
}

// Whole-reads the file at `path` into a fresh GC buffer, or returns null with
// *err set to the failure message (the caller decides whether that fails the
// load or skips the file). GC memory: interpreted strings alias the blob, so
// it must be a collector object kept alive through the image (the loader
// chains the image into the static root list). Pointer-free (atomic): the
// blob holds no pointers, so it need not be scanned.
uint8_t* hotupdate_read_file(const char* path, size_t* outLen, const char** err)
{
    *outLen = 0;
    FILE* fp = std::fopen(path, "rb");
    if (fp == nullptr)
    {
        *err = "hotupdate: cannot open the BPI file";
        return nullptr;
    }
    std::fseek(fp, 0, SEEK_END);
    long size = std::ftell(fp);
    std::rewind(fp);
    if (size <= 0)
    {
        std::fclose(fp);
        *err = "hotupdate: empty BPI file";
        return nullptr;
    }
    // fread into a malloc'd staging buffer, then copy into the GC block — NEVER
    // fread straight into GC memory. A large fread issues read(2) directly, and
    // under the incremental collector a kernel write into a write-protected heap
    // page returns EFAULT instead of faulting into bdwgc's handler (mechanism at
    // dn2cpp_gc_kernel_write_unsafe); incremental is the default in the Godot
    // lane, which is where hot-update runs. The memcpy below is an ordinary
    // user-space store, which does fault and is handled.
    auto* staging = static_cast<uint8_t*>(std::malloc(static_cast<size_t>(size)));
    if (staging == nullptr)
    {
        std::fclose(fp);
        *err = "hotupdate: out of memory reading the BPI file";
        return nullptr;
    }
    size_t got = std::fread(staging, 1, static_cast<size_t>(size), fp);
    std::fclose(fp);
    if (got != static_cast<size_t>(size))
    {
        std::free(staging);
        *err = "hotupdate: short read on the BPI file";
        return nullptr;
    }
    auto* blob = static_cast<uint8_t*>(dn2cpp_alloc_atomic(static_cast<size_t>(size)));
    std::memcpy(blob, staging, static_cast<size_t>(size));
    std::free(staging);
    *outLen = static_cast<size_t>(size);
    return blob;
}

// Shared managed-path front end of the single-file drivers: UTF-8 conversion,
// whole read, load. File errors are ordinary managed faults, including when
// user code calls this API inside an exception filter.
Dn2CppInterpImage* hotupdate_load_path(Dn2CppString* bpiPath)
{
    char* path = hotupdate_path_utf8(bpiPath, "bpiPath");
    size_t len = 0;
    const char* err = nullptr;
    uint8_t* blob = hotupdate_read_file(path, &len, &err);
    if (blob == nullptr)
        dn2cpp_throw_not_supported_msg(err);
    return dn2cpp_patch_load(blob, len);
}

} // namespace

void dn2cpp_hotupdate_run(Dn2CppString* bpiPath)
{
    dn2cpp_patch_run_entry(hotupdate_load_path(bpiPath));
}

void dn2cpp_patch_run_entry(Dn2CppInterpImage* img)
{
    if (img->entryMethodIdx == DN2CPP_BPI_REF_NONE)
        dn2cpp_throw_not_supported_msg("hotupdate: the BPI has no entry method");
    dn2cpp_interp_exec(img, img->entryMethodIdx);
}

void dn2cpp_hotupdate_load(Dn2CppString* bpiPath)
{
    Dn2CppInterpImage* img = hotupdate_load_path(bpiPath);
    // Unlike the run driver, the entry method is optional: a registration-only
    // BPI (types/overrides, no installer code) is a valid deployment unit.
    if (img->entryMethodIdx != DN2CPP_BPI_REF_NONE)
        dn2cpp_interp_exec(img, img->entryMethodIdx);
}

int32_t dn2cpp_hotupdate_load_dir(Dn2CppString* dirPath)
{
    char* dir = hotupdate_path_utf8(dirPath, "dirPath");

    // A missing or unopenable patch directory is the normal fresh-install
    // state — nothing deployed yet — not an error.
    DIR* dp = opendir(dir);
    if (dp == nullptr)
        return 0;

    // Candidate accumulator. Load-time allocation is fine (only interpreter
    // *execution* is allocation-free); the array is GC-scanned so its blob
    // pointers keep the blobs alive until they are chained into images.
    struct Candidate
    {
        uint8_t* blob;
        size_t len;
        uint32_t version;
        char* name; // filename copy: the deterministic sort tie-break
    };
    size_t count = 0;
    size_t cap = 8;
    auto* cands = static_cast<Candidate*>(dn2cpp_alloc(cap * sizeof(Candidate)));

    size_t dirLen = std::strlen(dir);
    for (struct dirent* e = readdir(dp); e != nullptr; e = readdir(dp))
    {
        // Only regular files named `*.bpi` (byte-wise, lowercase) are
        // deployment candidates; everything else in the directory is ignored.
        const char* name = e->d_name;
        size_t nameLen = std::strlen(name);
        if (nameLen < 4 || std::memcmp(name + nameLen - 4, ".bpi", 4) != 0)
            continue;
        char* full = static_cast<char*>(dn2cpp_alloc_atomic(dirLen + 1 + nameLen + 1));
        std::memcpy(full, dir, dirLen);
        full[dirLen] = '/';
        std::memcpy(full + dirLen + 1, name, nameLen + 1);
        struct stat st;
        if (stat(full, &st) != 0 || !S_ISREG(st.st_mode))
            continue;

        // Read once, then pre-validate the HEADER only. Anything failing here
        // is the routine stale-deployment state (e.g. patches baked against a
        // previous base build): skip it with a diagnostic — on stderr, since
        // stale patches must never block startup and stdout belongs to the
        // program. Failures past this header check throw hard below.
        size_t len = 0;
        const char* skip = nullptr;
        uint8_t* blob = hotupdate_read_file(full, &len, &skip);
        const auto* h = reinterpret_cast<const Dn2CppBpiHeader*>(blob);
        if (blob != nullptr)
            skip = check_bpi_header(h, len).skipReason;
        if (skip != nullptr)
        {
            std::fprintf(stderr, "dn2cpp hotupdate: skipping %s: %s\n", full, skip);
            continue;
        }

        if (count == cap)
        {
            cap *= 2;
            auto* grown = static_cast<Candidate*>(dn2cpp_alloc(cap * sizeof(Candidate)));
            dn2cpp_gc_memmove_refs(grown, cands, count * sizeof(Candidate)); // entries carry GC name pointers
            cands = grown;
        }
        char* nameCopy = static_cast<char*>(dn2cpp_alloc_atomic(nameLen + 1));
        std::memcpy(nameCopy, name, nameLen + 1);
        cands[count].blob = blob;
        cands[count].len = len;
        cands[count].version = h->patchVersion;
        cands[count].name = nameCopy;
        dn2cpp_gc_write_barrier(&cands[count]); // `name` above is a plain store
        count++;
    }
    closedir(dp);

    // Deterministic apply order — never trust readdir order: ascending
    // patchVersion, byte-wise filename comparison as the tie-break. The
    // highest version therefore registers last and wins name lookups
    // (append-only newest-wins registry).
    for (size_t i = 1; i < count; i++)
    {
        Candidate c = cands[i];
        size_t j = i;
        while (j > 0 && (cands[j - 1].version > c.version ||
                         (cands[j - 1].version == c.version &&
                          std::strcmp(cands[j - 1].name, c.name) > 0)))
        {
            cands[j] = cands[j - 1];
            j--;
        }
        cands[j] = c;
    }

    // Apply in order. Past the header pre-validation, a failure is corruption
    // or a converter bug — not staleness — so it throws like a single-file
    // load; a mid-directory throw leaves the earlier images published (loading
    // is per-BPI atomic, append-only).
    for (size_t i = 0; i < count; i++)
    {
        Dn2CppInterpImage* img = dn2cpp_patch_load(cands[i].blob, cands[i].len);
        if (img->entryMethodIdx != DN2CPP_BPI_REF_NONE)
            dn2cpp_interp_exec(img, img->entryMethodIdx);
    }
    return static_cast<int32_t>(count);
}

// Retained definitions use private images. The registry must never see a
// second type with the open definition's name.
Dn2CppILProjection dn2cpp_patch_project(Dn2CppInterpImage* img, Dn2CppArrayI4* metadata)
{
    if (img->typeCount != 1 || img->methodMetadataCount != img->methodCount
        || static_cast<uint32_t>(metadata->length) != img->fieldCount * 2)
        interp_fail("RunIL: incomplete retained member metadata");
    auto* fields = static_cast<Dn2CppFieldInfo*>(dn2cpp_alloc(sizeof(Dn2CppFieldInfo) * img->fieldCount));
    for (uint32_t i = 0; i < img->fieldCount; ++i)
    {
        const auto& source = img->fields[i];
        auto& row = fields[i];
        row.name = patch_metadata_name(img, source.nameOff);
        row.declaringType = img->patchTypes[0];
        row.fieldType = patch_metadata_type(img, source.typeRef);
        row.ilAttrs = metadata->data[2 * i + 1];
        row.attrs = ((row.ilAttrs & 7) == 6 ? DN2CPP_FLDA_PUBLIC : 0)
            | ((row.ilAttrs & 7) == 1 ? DN2CPP_FLDA_PRIVATE : 0)
            | ((row.ilAttrs & 0x20) != 0 ? DN2CPP_FLDA_INITONLY : 0)
            | (source.staticSlot != DN2CPP_BPI_REF_NONE ? DN2CPP_FLDA_STATIC : 0);
        row.metadataToken = metadata->data[2 * i];
        dn2cpp_gc_write_barrier(&row);
    }
    dn2cpp_set_patch_virtual_method_resolver(&patch_slot_method);
    dn2cpp_set_patch_interface_method_resolver(&patch_interface_method_targets);
    return { img, const_cast<Dn2CppTypeInfo*>(img->patchTypes[0]), img->patchMethods, fields,
        static_cast<int32_t>(img->methodCount), static_cast<int32_t>(img->fieldCount), &img->ensureRetained };
}

Dn2CppObject* dn2cpp_patch_get_field(Dn2CppInterpImage* img, int32_t index, Dn2CppObject* receiver)
{
    const auto& field = img->fields[index];
    auto value = field.staticSlot == DN2CPP_BPI_REF_NONE
        ? load_patch_field(img, index, receiver) : load_patch_static(img, index, 0, 0);
    return marshal_slot_to_object(marshal_from_ref(img, field.typeRef), value);
}

void dn2cpp_patch_set_field(Dn2CppInterpImage* img, int32_t index, Dn2CppObject* receiver, Dn2CppObject* value)
{
    const auto& field = img->fields[index];
    auto slot = marshal_object_to_slot(marshal_from_ref(img, field.typeRef), value);
    if (field.staticSlot == DN2CPP_BPI_REF_NONE)
        store_patch_field(img, index, receiver, slot);
    else
        store_patch_static(img, index, patch_static_addr(img, index, 0, 0), slot);
}

void dn2cpp_patch_initializer(Dn2CppInterpImage* img)
{
    interp_call(img, img->types[0].methodStart, nullptr, 0);
}

// ---- Emitted images: reflection over the types of an image built in this process ----

namespace
{

// The image, type and index behind an emitted field row.
struct EmittedField
{
    const Dn2CppInterpImage* img;
    uint32_t type;
    uint32_t index;

    explicit EmittedField(const Dn2CppFieldInfo* row)
    {
        const auto* owner = try_interp_type_info(row->declaringType);
        img = owner->img;
        type = owner->typeIdx;
        index = static_cast<uint32_t>(row - img->fieldRows);
    }
    bool is_static() const { return img->fields[index].staticSlot != DN2CPP_BPI_REF_NONE; }
    MarshalDesc desc() const { return marshal_from_ref(img, img->fields[index].typeRef); }
};

void* emitted_field_address(const Dn2CppFieldInfo* row, Dn2CppObject* receiver)
{
    const EmittedField field(row);
    return field.is_static()
        ? patch_static_storage(field.img, field.index, patch_static_addr(field.img, field.index, field.type, 0))
        : patch_instance_addr(field.img, field.index, receiver);
}

Dn2CppObject* emitted_get_field(const Dn2CppFieldInfo* row, Dn2CppObject* receiver)
{
    const EmittedField field(row);
    return marshal_slot_to_object(field.desc(), field.is_static()
        ? load_patch_static(field.img, field.index, field.type, 0) : load_patch_field(field.img, field.index, receiver));
}

void emitted_set_field(const Dn2CppFieldInfo* row, Dn2CppObject* receiver, Dn2CppObject* value)
{
    const EmittedField field(row);
    const Slot slot = marshal_object_to_slot(field.desc(), value);
    if (field.is_static())
        store_patch_static(field.img, field.index, patch_static_addr(field.img, field.index, field.type, 0), slot);
    else
        store_patch_field(field.img, field.index, receiver, slot);
}

const Dn2CppTypeInfo* emitted_declaring_type(const Dn2CppTypeInfo* type)
{
    return try_interp_type_info(type)->enclosing;
}

Dn2CppObject* emitted_delegate_method(const Dn2CppMethodInfo* row)
{
    return static_cast<const PatchMethodContext*>(row->fnPtr)->image->methodIdentity;
}

// Types of a file patch come here too: they carry the same handle.
void emitted_initialize(const Dn2CppTypeInfo* type)
{
    const auto* emitted = try_interp_type_info(type);
    if (emitted->img != nullptr)
        interp_ensure_cctor(emitted->img, emitted->typeIdx, 0);
}

// The types created so far in the dynamic assemblies of a name, oldest first.
Dn2CppArrayRef* emitted_types(const char* assembly)
{
    std::vector<const Dn2CppInterpImage*> images;
    int32_t count = 0;
    for (const auto* img = __atomic_load_n(&g_loadedImages, __ATOMIC_ACQUIRE); img != nullptr; img = img->nextLoaded)
        if (img->operands != nullptr && img->typeCount != 0
            && std::strcmp(img->patchTypes[0]->reflection().assemblyName, assembly) == 0)
        {
            images.push_back(img);
            count += static_cast<int32_t>(img->typeCount);
        }
    auto* types = dn2cpp_newarr_ref(count);
    for (auto img = images.rbegin(); img != images.rend(); ++img)
        for (uint32_t t = 0; t < (*img)->typeCount; t++)
            dn2cpp_gc_store_ref(&types->data[types->length - count--],
                reinterpret_cast<Dn2CppObject*>(dn2cpp_get_type_from_handle((*img)->patchTypes[t])));
    return types;
}

const Dn2CppEmittedRows emitted_rows{ &emitted_get_field, &emitted_set_field,
    &emitted_declaring_type, &emitted_delegate_method, &find_dg_thunk, &emitted_initialize, &emitted_types };

// DN2CPP_MTHA_* and DN2CPP_FLDA_* visibility and staticness of a method, 4 for a missing one.
int32_t accessor_attrs(const Dn2CppMethodInfo* method)
{
    return method == nullptr ? DN2CPP_MTHA_PRIVATE
        : method->attrs & (DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PUBLIC | DN2CPP_MTHA_PRIVATE);
}

const char* emitted_text(const Dn2CppEmittedImage& emitted, int32_t index)
{
    if (index < 0 || index >= emitted.names->length)
        interp_fail("Emit: metadata name index out of bounds");
    auto* value = reinterpret_cast<Dn2CppString*>(emitted.names->data[index]);
    int32_t size = dn2cpp_string_to_utf8(value, nullptr, 0);
    char* copy = static_cast<char*>(dn2cpp_alloc_atomic(size + 1));
    dn2cpp_string_to_utf8(value, copy, size);
    copy[size] = '\0';
    return copy;
}

// ---- The class model of emitted types ----

// The slots every vtable starts with. The members also have entries of their own in the
// type-info, which is where AOT code enters them.
enum : int32_t
{
    kSlotFinalize = 0,
    kSlotToString = 1,
    kSlotEquals = 2,
    kSlotGetHashCode = 3,
    kObjectSlots = 4,
};

Dn2CppString* emitted_tostring(Dn2CppObject* self)
{
    Slot args[1];
    args[0].ref = self;
    return static_cast<Dn2CppString*>(dn2cpp_interp_vcall(kSlotToString, args, 1).ref);
}

int32_t emitted_equals(Dn2CppObject* self, Dn2CppObject* other)
{
    Slot args[2];
    args[0].ref = self;
    args[1].ref = other;
    return dn2cpp_interp_vcall(kSlotEquals, args, 2).i != 0;
}

int32_t emitted_gethashcode(Dn2CppObject* self)
{
    Slot args[1];
    args[0].ref = self;
    return static_cast<int32_t>(dn2cpp_interp_vcall(kSlotGetHashCode, args, 1).i);
}

void emitted_finalize(Dn2CppObject* self)
{
    Slot args[1];
    args[0].ref = self;
    dn2cpp_interp_vcall(kSlotFinalize, args, 1);
}

// What the side table says about the inheritance of one type.
struct EmittedLinks
{
    int32_t vtableLength;       // of the nearest AOT ancestor, -1 when its layout is unknown
    const int32_t* interfaces;  // type EntityRefs
    int32_t interfaceCount;
    const int32_t* impls;       // pairs: the declaration's EntityRef, the body's method index
    int32_t implCount;
    const int32_t* abstracts;   // pairs: an abstract slot of the AOT ancestor, its name index
    int32_t abstractCount;
};

[[noreturn]] void throw_missing_body(const char* method, const Dn2CppTypeInfo* type)
{
    const std::string message = std::string("Method '") + method + "' in type '" + type->name
        + "' from assembly '" + dn2cpp_assembly_display_name_utf8(type->reflection().assemblyName)
        + "' does not have an implementation.";
    dn2cpp_throw_of_msg(&dn2cpp_type_load_exception_type, message.c_str());
}

[[noreturn]] void throw_sealed_parent(const Dn2CppEmittedImage& emitted, uint32_t type)
{
    const std::string message = std::string("Could not load type '") + emitted_text(emitted, static_cast<int32_t>(type) + 1)
        + "' from assembly '" + dn2cpp_assembly_display_name_utf8(emitted_text(emitted, 0))
        + "' because the parent type is sealed.";
    dn2cpp_throw_of_msg(&dn2cpp_type_load_exception_type, message.c_str());
}

[[noreturn]] void throw_foreign_declaration(const char* method, const Dn2CppTypeInfo* type)
{
    const std::string message = std::string("Type '") + type->name + "' from assembly '"
        + dn2cpp_assembly_display_name_utf8(type->reflection().assemblyName) + "' tried to override method '" + method
        + "' but does not implement or inherit that method.";
    dn2cpp_throw_of_msg(&dn2cpp_type_load_exception_type, message.c_str());
}

[[noreturn]] void refuse_type(const Dn2CppTypeInfo* type, const std::string& reason)
{
    dn2cpp_throw_not_supported_msg((std::string("Emitted type '") + type->name + "' " + reason).c_str());
}

// A by-ref position is an Object in a row, which names the referent apart.
bool same_signature(const Dn2CppMethodInfo& a, const Dn2CppMethodInfo& b)
{
    const int32_t byRef = a.attrs & DN2CPP_MTHA_RETURN_BYREF;
    if (a.returnType != b.returnType || a.paramCount != b.paramCount || a.genericParamCount != b.genericParamCount
        || (b.attrs & DN2CPP_MTHA_RETURN_BYREF) != byRef || (byRef != 0 && a.returnPassType != b.returnPassType))
        return false;
    for (int32_t i = 0; i < a.paramCount; i++)
    {
        const auto x = a.parameters[i], y = b.parameters[i];
        if (x->paramType != y->paramType || ((x->passKind ^ y->passKind) & DN2CPP_PASS_BYREF) != 0
            || ((x->passKind & DN2CPP_PASS_BYREF) != 0 && x->passType != y->passType))
            return false;
    }
    return true;
}

// Baked for an override whose slot of the AOT ancestor names alone do not tell.
constexpr uint16_t kSlotByType = 0xFFFEu;

// The slot of an inherited virtual method that `row` overrides, or -1. The converter found
// the one of the AOT ancestor; a nearer emitted declaration hides it.
int32_t overridden_slot(const Dn2CppInterpImage* img, const InterpTypeInfo* type, uint32_t methodIdx,
    const EmittedLinks& links)
{
    const auto& row = img->patchMethods[methodIdx];
    const Dn2CppTypeInfo* level = type->base;
    for (; try_interp_type_info(level) != nullptr; level = level->base)
    {
        const auto* emitted = try_interp_type_info(level);
        const auto& source = emitted->img->types[emitted->typeIdx];
        for (uint32_t i = source.methodStart; i < source.methodStart + source.methodCount; i++)
        {
            const auto& candidate = emitted->img->patchMethods[i];
            if (candidate.vtableSlot >= 0 && std::strcmp(candidate.name, row.name) == 0 && same_signature(candidate, row))
                return candidate.vtableSlot;
        }
    }
    const uint16_t baked = img->methods[methodIdx].vtableSlot;
    if (baked < kSlotByType)
        return baked;
    if (baked != kSlotByType && links.vtableLength >= 0)
        return -1;
    bool named = false;
    for (; level != nullptr; level = level->base)
    {
        const auto table = level->reflection();
        for (int32_t i = 0; i < table.methodCount; i++)
        {
            const auto candidate = table.methods[i];
            if ((candidate->ilAttrs & DN2CPP_MA_VIRTUAL) == 0 || std::strcmp(candidate->name, row.name) != 0)
                continue;
            if (links.vtableLength < 0)
                refuse_type(type, std::string("cannot override '") + row.name + "': the base image has no vtable layout for '"
                    + dn2cpp_diagnostic_type_name(level) + "'");
            if (candidate->vtableSlot >= 0 && same_signature(*candidate, row))
                return candidate->vtableSlot;
            named = true;
        }
    }
    if (baked == kSlotByType && !named)
        refuse_type(type, std::string("cannot override '") + row.name + "': the base image keeps no metadata of the method");
    return -1;
}

int32_t declared_slot(const Dn2CppMethodInfo& declaration)
{
    if (declaration.declaringType == &dn2cpp_object_type)
        return std::strcmp(declaration.name, "ToString") == 0 ? kSlotToString
            : std::strcmp(declaration.name, "Equals") == 0 ? kSlotEquals
            : std::strcmp(declaration.name, "GetHashCode") == 0 ? kSlotGetHashCode
            : std::strcmp(declaration.name, "Finalize") == 0 ? kSlotFinalize : -1;
    return declaration.vtableSlot;
}

// Gives an emitted type its virtual slots: those of its base, then one per new virtual
// method. Every body a virtual call can reach is selected here.
void link_virtual_slots(Dn2CppInterpImage* img, InterpTypeInfo* type, const EmittedLinks& links,
    const Dn2CppEmittedImage& emitted)
{
    // A base of this image overrode its slots after the loader had built every type.
    inherit_class_entries(type);
    const auto& source = img->types[type->typeIdx];
    const auto* base = try_interp_type_info(type->base);
    uint32_t count = base != nullptr ? base->slotCount
        : static_cast<uint32_t>(std::max<int32_t>(links.vtableLength, kObjectSlots));
    // A row of the base image can name a slot past the known ones when its layout is unknown.
    if (base == nullptr && links.vtableLength < 0)
        for (const auto* level = type->base; level != nullptr; level = level->base)
        {
            const auto table = level->reflection();
            for (int32_t i = 0; i < table.methodCount; i++)
                count = std::max(count, static_cast<uint32_t>(table.methods[i]->vtableSlot + 1));
        }
    auto* targets = static_cast<PatchTarget*>(
        dn2cpp_alloc((count + source.methodCount) * sizeof(PatchTarget)));
    if (base != nullptr)
        std::memcpy(targets, base->targets, count * sizeof(PatchTarget));

    const void** vtable = nullptr;
    auto override_slot = [&](int32_t slot, uint32_t methodIdx) {
        const PatchTarget inherited = base != nullptr && static_cast<uint32_t>(slot) < base->slotCount
            ? base->targets[slot] : PatchTarget{};
        const Dn2CppMetadataHandle<Dn2CppMethodInfo> declared = inherited.img != nullptr
            ? &inherited.img->patchMethods[inherited.methodIdx] : compiled_slot_row(type, slot);
        if (declared && (declared->ilAttrs & DN2CPP_MA_FINAL) != 0)
        {
            const std::string message = std::string("Declaration referenced in a method implementation cannot be a final method.  Type: '")
                + type->name + "'.  Assembly: '" + dn2cpp_assembly_display_name_utf8(type->reflection().assemblyName) + "'.";
            dn2cpp_throw_of_msg(&dn2cpp_type_load_exception_type, message.c_str());
        }
        targets[slot] = { img, methodIdx };
        switch (slot)
        {
            case kSlotFinalize: type->set_finalizer(&emitted_finalize); break;
            case kSlotToString: type->tostring = &emitted_tostring; break;
            case kSlotEquals: type->equals = &emitted_equals; break;
            case kSlotGetHashCode: type->gethashcode = &emitted_gethashcode; break;
        }
        // Only the Finalize entry above ever runs a finalizer.
        if (type->base->vtable == nullptr || slot == kSlotFinalize
            || (links.vtableLength >= 0 && slot >= links.vtableLength))
            return;
        if (links.vtableLength < 0)
            refuse_type(type, std::string("cannot override '") + img->patchMethods[methodIdx].name
                + "': the base image has no vtable layout for its base class");
        if (vtable == nullptr)
        {
            vtable = static_cast<const void**>(dn2cpp_alloc_atomic(links.vtableLength * sizeof(const void*)));
            std::memcpy(vtable, type->base->vtable, links.vtableLength * sizeof(const void*));
        }
        vtable[slot] = vtable_trampoline(img, methodIdx, static_cast<uint32_t>(slot),
            inherited.img != nullptr ? compiled_slot_row(type, slot) : declared);
    };

    for (uint32_t i = source.methodStart; i < source.methodStart + source.methodCount; i++)
    {
        auto& row = img->patchMethods[i];
        row.vtableSlot = -1;
        if ((row.ilAttrs & DN2CPP_MA_VIRTUAL) == 0)
            continue;
        int32_t slot = (row.ilAttrs & DN2CPP_MA_NEWSLOT) != 0 ? -1 : overridden_slot(img, type, i, links);
        if (slot >= 0)
            override_slot(slot, i);
        else
        {
            slot = static_cast<int32_t>(count++);
            targets[slot] = { img, i };
        }
        row.vtableSlot = slot;
    }
    for (int32_t i = 0; i < links.implCount; i++)
    {
        const auto declaration = method_ref_at(img, static_cast<uint32_t>(links.impls[2 * i]));
        if ((declaration->declaringType->flags & DN2CPP_TF_INTERFACE) != 0)
            continue;
        const int32_t slot = declared_slot(*declaration);
        if (slot < 0 || static_cast<uint32_t>(slot) >= count)
            refuse_type(type, std::string("cannot override '") + declaration->name + "': it has no virtual slot");
        override_slot(slot, static_cast<uint32_t>(links.impls[2 * i + 1]));
    }

    if ((type->flags & DN2CPP_TF_ABSTRACT) == 0)
    {
        for (int32_t i = 0; i < links.abstractCount; i++)
            if (targets[links.abstracts[2 * i]].img == nullptr)
                throw_missing_body(emitted_text(emitted, links.abstracts[2 * i + 1]), type);
        for (uint32_t i = 0; i < count; i++)
            if (targets[i].img != nullptr
                && (targets[i].img->patchMethods[targets[i].methodIdx].ilAttrs & DN2CPP_MA_ABSTRACT) != 0)
                throw_missing_body(targets[i].img->patchMethods[targets[i].methodIdx].name, type);
    }
    dn2cpp_gc_write_barrier(targets);
    dn2cpp_gc_store_ref(&type->targets, static_cast<const PatchTarget*>(targets));
    type->slotCount = count;
    if (vtable != nullptr)
        dn2cpp_gc_store_ref(&type->vtable, vtable);
}

// The public virtual method of `level` itself that implements `declaration` by name.
Dn2CppMetadataHandle<Dn2CppMethodInfo> named_implementation(const Dn2CppTypeInfo* level,
    const Dn2CppMethodInfo& declaration)
{
    const auto table = level->reflection();
    for (int32_t i = 0; i < table.methodCount; i++)
    {
        const auto row = table.methods[i];
        if ((row->ilAttrs & (DN2CPP_MA_VIRTUAL | 7)) == (DN2CPP_MA_VIRTUAL | 6)
            && std::strcmp(row->name, declaration.name) == 0 && same_signature(*row, declaration))
            return row;
    }
    return nullptr;
}

// The entry of the virtual method of System.Object that implements `declaration` by name.
// Object lists no row for them.
const void* object_implementation(const Dn2CppMethodInfo& declaration)
{
    auto declares = [&](const char* name, const Dn2CppTypeInfo* result, int32_t arguments) {
        return declaration.returnType == result && declaration.paramCount == arguments
            && declaration.genericParamCount == 0 && std::strcmp(declaration.name, name) == 0
            && (arguments == 0 || (declaration.parameters[0]->paramType == &dn2cpp_object_type
                && (declaration.parameters[0]->passKind & DN2CPP_PASS_BYREF) == 0));
    };
    return declares("ToString", &dn2cpp_string_type, 0) ? reinterpret_cast<const void*>(&dn2cpp_object_tostring)
        : declares("Equals", &dn2cpp_bool_type, 1) ? reinterpret_cast<const void*>(&dn2cpp_object_equals_virtual)
        : declares("GetHashCode", &dn2cpp_int32_type, 0) ? reinterpret_cast<const void*>(&dn2cpp_object_gethashcode)
        : nullptr;
}

bool extends(const Dn2CppTypeInfo* itf, const Dn2CppTypeInfo* parent)
{
    return dn2cpp_type_is_assignable_from(dn2cpp_get_type_from_handle(parent), dn2cpp_get_type_from_handle(itf)) != 0;
}

void append_interfaces(std::vector<const Dn2CppTypeInfo*>& list, const Dn2CppTypeInfo* type)
{
    const auto* implemented = dn2cpp_type_get_interfaces(dn2cpp_get_type_from_handle(type));
    for (int32_t i = 0; i < implemented->length; i++)
        list.push_back(dn2cpp_type_require(reinterpret_cast<const Dn2CppType*>(implemented->data[i])));
}

// The body the interfaces of a type give a member of one of them, or null: the member's own,
// unless a more derived interface states an override.
Dn2CppMetadataHandle<Dn2CppMethodInfo> default_implementation(const Dn2CppTypeInfo* type,
    const std::vector<const Dn2CppTypeInfo*>& interfaces, const Dn2CppTypeInfo* itf, int32_t slot,
    const Dn2CppMetadataHandle<Dn2CppMethodInfo>& declaration)
{
    std::vector<const Dn2CppInterfaceMethodTarget*> overrides;
    for (const auto* candidate : interfaces)
    {
        int32_t count;
        const auto* rows = dn2cpp_type_interfaces(candidate, &count);
        for (int32_t i = 0; i < count; i++)
            if (const auto* stated = rows[i].itf == itf ? dn2cpp_aot_interface_method_targets(&rows[i]) : nullptr;
                stated != nullptr && stated[slot].declaringType != nullptr)
                overrides.push_back(&stated[slot]);
    }
    const Dn2CppInterfaceMethodTarget* selected = nullptr;
    for (const auto* row : overrides)
    {
        if (std::any_of(overrides.begin(), overrides.end(), [row](const auto* other) {
                return other->declaringType != row->declaringType && extends(other->declaringType, row->declaringType); }))
            continue;
        if (selected != nullptr && selected->declaringType != row->declaringType)
            refuse_type(type, "inherits several default implementations of '" + dn2cpp_diagnostic_type_name(itf)
                + "." + declaration->name + "'");
        selected = row;
    }
    Dn2CppMetadataHandle<Dn2CppMethodInfo> body = declaration;
    if (selected != nullptr)
    {
        body = nullptr;
        const auto table = selected->declaringType->reflection();
        for (int32_t i = 0; i < table.methodCount && !body; i++)
            if (table.methods[i]->metadataToken == selected->metadataToken)
                body = table.methods[i];
    }
    if (!body || (body->fnPtr == nullptr && (body->ilAttrs & DN2CPP_MA_ABSTRACT) == 0))
        refuse_type(type, "cannot implement '" + dn2cpp_diagnostic_type_name(itf) + "." + declaration->name
            + "': the image keeps no body for its default implementation");
    return (body->ilAttrs & DN2CPP_MA_ABSTRACT) != 0 ? nullptr : body;
}

// Builds the interface map of an emitted type by the rules of the CLR. A member takes its
// explicit implementation, then a method of the type itself, what its base answers, a
// method the type inherits, and the interface's own body. The type's own methods count for
// an interface it lists or adds and for a member an abstract base left open, but not for an
// inherited interface that another one merely implies.
void link_interfaces(Dn2CppInterpImage* img, InterpTypeInfo* type, const EmittedLinks& links)
{
    std::vector<const Dn2CppTypeInfo*> interfaces;
    for (int32_t e = 0; e < links.interfaceCount; e++)
    {
        const auto* itf = type_ref_at(img, static_cast<uint32_t>(links.interfaces[e]));
        if ((itf->flags & DN2CPP_TF_INTERFACE) == 0)
            interp_fail("Emit: an implemented type is not an interface");
        interfaces.push_back(itf);
    }
    const size_t listed = interfaces.size();
    for (size_t i = 0; i < listed; i++)
        append_interfaces(interfaces, interfaces[i]);
    const size_t named = interfaces.size();
    append_interfaces(interfaces, type->base);
    for (int32_t i = 0; i < links.implCount; i++)
    {
        const auto declaration = method_ref_at(img, static_cast<uint32_t>(links.impls[2 * i]));
        const auto* owner = declaration->declaringType;
        if ((owner->flags & DN2CPP_TF_INTERFACE) != 0
            && std::find(interfaces.begin(), interfaces.end(), owner) == interfaces.end())
            throw_foreign_declaration(declaration->name, type);
    }

    const bool abstractBase = (type->base->flags & DN2CPP_TF_ABSTRACT) != 0;
    InterfaceMap map(type, static_cast<int32_t>(interfaces.size()));
    for (size_t position = 0; position < interfaces.size(); position++)
    {
        const auto* itf = interfaces[position];
        const auto table = itf->reflection();
        const auto* inherited = dispatching_row(type->base, itf);
        // The rows of an interface the type does not name stay the base's unless the type
        // implements a member.
        bool changed = position < named;
        if (map.lists(itf) || (!changed && (inherited == nullptr || (!abstractBase && links.implCount == 0))))
            continue;
        if ((itf->flags & DN2CPP_TF_METADATA_STRIPPED) != 0)
        {
            if (!changed)
                continue;
            refuse_type(type, "cannot implement '" + dn2cpp_diagnostic_type_name(itf) + "': the image keeps no metadata for it");
        }
        const int32_t slotCount = interface_slot_count(itf);
        const auto* known = inherited == nullptr ? nullptr : patch_interface_method_targets(type->base, inherited);
        auto** slots = static_cast<const void**>(dn2cpp_alloc_atomic((slotCount + 1) * sizeof(const void*)));
        auto* targets = static_cast<Dn2CppInterfaceMethodTarget*>(
            dn2cpp_alloc((slotCount + 1) * sizeof(Dn2CppInterfaceMethodTarget)));
        std::fill_n(slots, slotCount + 1, reinterpret_cast<const void*>(&missing_interface_body));
        std::fill_n(targets, slotCount + 1, Dn2CppInterfaceMethodTarget{});
        for (int32_t s = 0; s < slotCount; s++)
        {
            const bool implemented = inherited != nullptr && (known == nullptr || known[s].classSlot >= 0
                || known[s].declaringType == &dn2cpp_object_type);
            const bool open = abstractBase && !implemented;
            // A body the base took from an interface is chosen again where the type names the
            // interface.
            const bool settled = implemented
                || (position >= named && (!abstractBase || known[s].declaringType != nullptr));
            if (inherited != nullptr)
            {
                slots[s] = inherited->slots[s];
                if (known != nullptr)
                    targets[s] = known[s];
                map.enter_override(slots[s], targets[s]);
            }
            bool dispatched = false;
            for (int32_t r = 0; r < dn2cpp_n2m_itf_trampoline_count && !dispatched; r++)
                dispatched = dn2cpp_n2m_itf_trampolines[r].itf == itf && dn2cpp_n2m_itf_trampolines[r].slot == s;
            if (!dispatched)
                continue;
            Dn2CppMetadataHandle<Dn2CppMethodInfo> declaration;
            for (int32_t i = 0; i < table.methodCount && !declaration; i++)
                if (table.methods[i]->vtableSlot == s)
                    declaration = table.methods[i];
            if (!declaration)
            {
                if (position >= named)
                    continue;
                refuse_type(type, "cannot implement '" + dn2cpp_diagnostic_type_name(itf) + "': the image keeps no metadata for all of its members");
            }

            Dn2CppMetadataHandle<Dn2CppMethodInfo> body;
            for (int32_t i = 0; i < links.implCount && !body; i++)
                if (method_ref_at(img, static_cast<uint32_t>(links.impls[2 * i])) == declaration)
                    body = &img->patchMethods[links.impls[2 * i + 1]];
            if (!body && (position < listed || inherited == nullptr || open))
                body = named_implementation(type, *declaration);
            for (const auto* level = type->base; inherited == nullptr && level != nullptr && !body; level = level->base)
                body = named_implementation(level, *declaration);
            if (!body && settled)
                continue;
            if (const void* entry = !body && inherited == nullptr ? object_implementation(*declaration) : nullptr)
            {
                slots[s] = entry;
                targets[s] = { &dn2cpp_object_type, 0 };
                continue;
            }
            if (!body)
                body = default_implementation(type, interfaces, itf, s, declaration);
            if (!body)
            {
                if ((type->flags & DN2CPP_TF_ABSTRACT) == 0)
                    throw_missing_body(declaration->name, type);
                slots[s] = reinterpret_cast<const void*>(&missing_interface_body);
                targets[s] = {};
                continue;
            }
            const int32_t classSlot = (body->declaringType->flags & DN2CPP_TF_INTERFACE) == 0 ? body->vtableSlot : -1;
            // Another method can have taken the slot of the one the name finds.
            if (const auto current = patch_virtual_method(type, classSlot))
                body = current;
            targets[s] = { body->declaringType, body->metadataToken, body, nullptr, 0, classSlot };
            slots[s] = row_target(*body).img != nullptr ? find_itf_trampoline(itf, static_cast<uint32_t>(s))
                : classSlot >= 0 ? type->vtable[classSlot] : body->fnPtr;
            if (slots[s] == nullptr)
                refuse_type(type, "cannot implement '" + dn2cpp_diagnostic_type_name(itf) + "." + declaration->name
                    + "': the image has no entry for its signature");
            changed = true;
        }
        for (int32_t i = 0; position < named && slotCount == 0 && i < table.methodCount; i++)
            if ((table.methods[i]->attrs & DN2CPP_MTHA_STATIC) == 0)
                refuse_type(type, "cannot implement '" + dn2cpp_diagnostic_type_name(itf) + "': the image has no dispatch code for it");
        dn2cpp_gc_write_barrier(targets);
        if (changed)
            map.add(itf, slots, targets);
    }
    map.inherit();
    map.install();
}

// Every image numbers its rows from one, while a dynamic module has one row per member of all
// its types. Programs tell members apart by their tokens, so an image continues the last one.
void number_emitted_rows(Dn2CppInterpImage* img)
{
    auto visit = [img](auto&& token) {
        for (uint32_t t = 0; t < img->typeCount; t++)
        {
            auto* table = const_cast<Dn2CppTypeReflection*>(img->patchTypes[t]->reflectionData.native());
            token(table->metadataToken);
            for (int32_t i = 0; i < table->propCount; i++)
                token(const_cast<Dn2CppPropInfo&>(*table->props[i].native()).metadataToken);
            for (int32_t i = 0; i < table->eventCount; i++)
                token(const_cast<Dn2CppEventInfo&>(*table->events[i].native()).metadataToken);
        }
        for (uint32_t i = 0; i < img->fieldCount; i++)
            token(img->fieldRows[i].metadataToken);
        for (uint32_t i = 0; i < img->methodCount; i++)
            token(img->patchMethods[i].metadataToken);
    };
    constexpr int32_t kRowMask = 0xFFFFFF;
    static std::atomic<int64_t> numbered{0};
    int32_t rows = 0;
    visit([&](int32_t& token) { rows = std::max(rows, token & kRowMask); });
    const int64_t first = numbered.fetch_add(rows, std::memory_order_relaxed);
    if (first + rows <= kRowMask)
        visit([&](int32_t& token) { token += static_cast<int32_t>(first); });
}

// Gives every type of the image the flags, name and rows an AOT type has. They are found
// through the type alone: an emitted type has no entry in the name registry.
void attach_emitted_types(Dn2CppInterpImage* img, const Dn2CppEmittedImage& emitted)
{
    if (img->methodMetadataCount != img->methodCount
        || static_cast<uint32_t>(emitted.fields->length) != img->fieldCount * 2)
        interp_fail("Emit: incomplete member metadata");
    auto text = [&](int32_t index) { return emitted_text(emitted, index); };
    const int32_t* record = emitted.types->data;
    const int32_t* const end = record + emitted.types->length;
    auto take = [&](int32_t count) {
        if (count < 0 || end - record < count)
            interp_fail("Emit: truncated type metadata");
        const int32_t* taken = record;
        record += count;
        return taken;
    };
    auto accessor = [&](int32_t index) -> Dn2CppMethodInfo* {
        return index >= 0 && static_cast<uint32_t>(index) < img->methodCount ? &img->patchMethods[index] : nullptr;
    };

    const char* assembly = text(0);
    std::vector<EmittedLinks> links(img->typeCount);
    if (img->fieldCount != 0)
        dn2cpp_gc_store_ref(&img->fieldRows,
            static_cast<Dn2CppFieldInfo*>(dn2cpp_alloc(img->fieldCount * sizeof(Dn2CppFieldInfo))));
    for (uint32_t t = 0; t < img->typeCount; t++)
    {
        const Dn2CppBpiType& source = img->types[t];
        const int32_t* header = take(8);
        const int32_t attributes = header[1], properties = header[6], eventCount = header[7];
        auto& link = links[t];
        link = { header[2], nullptr, header[3], nullptr, header[4], nullptr, header[5] };
        link.interfaces = take(link.interfaceCount);
        link.impls = take(2 * link.implCount);
        link.abstracts = take(2 * link.abstractCount);
        auto* type = static_cast<InterpTypeInfo*>(const_cast<Dn2CppTypeInfo*>(img->patchTypes[t]));
        type->name = text(static_cast<int32_t>(t) + 1);
        type->flags |= ((attributes & 0x80) != 0 ? DN2CPP_TF_ABSTRACT : 0)
            | ((attributes & 0x100) != 0 ? DN2CPP_TF_SEALED : 0)
            | ((attributes & 7) > 1 ? DN2CPP_TF_NESTED : 0);

        auto* table = new (dn2cpp_alloc(sizeof(Dn2CppTypeReflection))) Dn2CppTypeReflection{};
        table->assemblyName = assembly;
        table->metadataToken = header[0];
        table->ilAttrs = static_cast<uint32_t>(attributes);

        // The converter puts the type initializer and the constructors first.
        auto* methods = img->patchMethods + source.methodStart;
        int32_t count = static_cast<int32_t>(source.methodCount), ctors = 0;
        while (ctors < count && (std::strcmp(methods[ctors].name, ".ctor") == 0
                || std::strcmp(methods[ctors].name, ".cctor") == 0))
            ++ctors;
        table->ctors = methods;
        table->ctorCount = ctors;
        table->methods = methods + ctors;
        table->methodCount = count - ctors;
        if (ctors != 0 && std::strcmp(methods[0].name, ".cctor") == 0)
            table->initializer = methods;

        const uint32_t fieldStart = source.fieldStartCount >> 16;
        table->fieldCount = static_cast<int32_t>(source.fieldStartCount & 0xFFFFu);
        table->fields = img->fieldRows + fieldStart;
        for (uint32_t i = fieldStart; i < fieldStart + table->fieldCount; i++)
        {
            const auto& baked = img->fields[i];
            auto& row = img->fieldRows[i];
            row.name = patch_metadata_name(img, baked.nameOff);
            row.declaringType = type;
            row.fieldType = patch_metadata_type(img, baked.typeRef);
            row.ilAttrs = emitted.fields->data[2 * i + 1];
            row.attrs = ((row.ilAttrs & 7) == 6 ? DN2CPP_FLDA_PUBLIC : 0)
                | ((row.ilAttrs & 7) == 1 ? DN2CPP_FLDA_PRIVATE : 0)
                | ((row.ilAttrs & 0x20) != 0 ? DN2CPP_FLDA_INITONLY : 0)
                | (baked.staticSlot != DN2CPP_BPI_REF_NONE ? DN2CPP_FLDA_STATIC : 0);
            row.metadataToken = 0x04000001 + emitted.fields->data[2 * i];
            row.getter = &dn2cpp_emitted_field_getter;
            row.setter = &dn2cpp_emitted_field_setter;
            dn2cpp_gc_write_barrier(&row);
        }

        table->propCount = properties;
        auto* props = static_cast<Dn2CppPropInfo*>(dn2cpp_alloc(properties * sizeof(Dn2CppPropInfo)));
        for (int32_t i = 0; i < properties; i++)
        {
            const int32_t* baked = take(6);
            auto* getter = accessor(baked[4]);
            auto* setter = accessor(baked[5]);
            auto& row = props[i];
            row.name = text(baked[0]);
            row.declaringType = type;
            row.propType = patch_metadata_type(img, static_cast<uint32_t>(baked[3]));
            if (dn2cpp_signature_kind(row.propType) != 0)
                row.propType = &dn2cpp_object_type; // an accessor states the by-ref type
            row.getter = getter;
            row.setter = setter;
            const int32_t get = accessor_attrs(getter), set = accessor_attrs(setter);
            row.attrs = ((get | set) & (DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PUBLIC)) | (get & set & DN2CPP_MTHA_PRIVATE)
                | baked[1] << 16;
            row.metadataToken = baked[2];
        }
        dn2cpp_gc_write_barrier(props);
        table->props = props;

        table->eventCount = eventCount;
        auto* events = static_cast<Dn2CppEventInfo*>(dn2cpp_alloc(eventCount * sizeof(Dn2CppEventInfo)));
        for (int32_t i = 0; i < eventCount; i++)
        {
            const int32_t* baked = take(7);
            auto& row = events[i];
            row.name = text(baked[0]);
            row.declaringType = type;
            row.handlerType = patch_metadata_type(img, static_cast<uint32_t>(baked[3]));
            int32_t any = 0, all = DN2CPP_MTHA_PRIVATE;
            Dn2CppMetadataHandle<Dn2CppMethodInfo>* const slots[] = { &row.adder, &row.remover, &row.raiser };
            for (int32_t s = 0; s < 3; s++)
                if (auto* method = accessor(baked[4 + s]))
                {
                    *slots[s] = method;
                    any |= accessor_attrs(method);
                    all &= accessor_attrs(method);
                }
            row.accessorAttrs = (any & (DN2CPP_MTHA_STATIC | DN2CPP_MTHA_PUBLIC)) | (all & DN2CPP_MTHA_PRIVATE);
            row.eventAttributes = baked[1];
            row.metadataToken = baked[2];
        }
        dn2cpp_gc_write_barrier(events);
        table->events = events;

        dn2cpp_gc_write_barrier(table);
        type->reflectionData = table;
        dn2cpp_gc_write_barrier(type);
    }

    // The rest names what declares custom attributes, a parameter with the top bit, and the
    // methods with custom modifiers, with the next one: those rows refuse to list them.
    const std::unordered_set<int32_t> attributed(record, end);
    for (uint32_t t = 0; t < img->typeCount; t++)
    {
        auto* table = const_cast<Dn2CppTypeReflection*>(img->patchTypes[t]->reflectionData.native());
        auto mark = [&](int32_t token) { return attributed.count(token) != 0 ? -1 : 0; };
        table->customAttrCount = mark(table->metadataToken);
        for (int32_t i = 0; i < table->propCount; i++)
        {
            auto& row = const_cast<Dn2CppPropInfo&>(*table->props[i].native());
            row.customAttrCount = mark(row.metadataToken);
        }
        for (int32_t i = 0; i < table->eventCount; i++)
        {
            auto& row = const_cast<Dn2CppEventInfo&>(*table->events[i].native());
            row.customAttrCount = mark(row.metadataToken);
        }
    }
    for (uint32_t i = 0; i < img->fieldCount; i++)
        img->fieldRows[i].customAttrCount = attributed.count(img->fieldRows[i].metadataToken) != 0 ? -1 : 0;
    for (uint32_t i = 0; i < img->methodCount; i++)
    {
        auto& row = img->patchMethods[i];
        row.customAttrCount = attributed.count(row.metadataToken) != 0 ? -1 : 0;
        row.returnCustomAttrCount = attributed.count(row.metadataToken | INT32_MIN) != 0 ? -1 : 0;
        row.returnCustomModifiersKnown = attributed.count(row.metadataToken | 1 << 30) == 0;
        for (int32_t p = 0; p < row.paramCount; p++)
        {
            auto& parameter = const_cast<Dn2CppParamInfo&>(*row.parameters[p].native());
            parameter.customAttrCount = row.returnCustomAttrCount;
            parameter.customModifiersKnown = row.returnCustomModifiersKnown;
        }
    }
    number_emitted_rows(img);
    for (uint32_t t = 0; t < img->typeCount; t++)
    {
        auto* type = static_cast<InterpTypeInfo*>(const_cast<Dn2CppTypeInfo*>(img->patchTypes[t]));
        link_virtual_slots(img, type, links[t], emitted);
        link_interfaces(img, type, links[t]);
    }

    // A nested type's name continues its encloser's.
    for (uint32_t t = 0; t < img->typeCount; t++)
    {
        const char* name = img->patchTypes[t]->name;
        const size_t length = std::strlen(name);
        auto** nested = static_cast<const Dn2CppTypeInfo**>(
            dn2cpp_alloc(img->typeCount * sizeof(const Dn2CppTypeInfo*)));
        int32_t count = 0;
        for (uint32_t n = 0; n < img->typeCount; n++)
        {
            const char* inner = img->patchTypes[n]->name;
            if (std::strncmp(inner, name, length) != 0 || inner[length] != '+'
                || std::strchr(inner + length + 1, '+') != nullptr)
                continue;
            nested[count++] = img->patchTypes[n];
            auto* type = static_cast<InterpTypeInfo*>(const_cast<Dn2CppTypeInfo*>(img->patchTypes[n]));
            dn2cpp_gc_store_ref(&type->enclosing, img->patchTypes[t]);
        }
        dn2cpp_gc_write_barrier(nested);
        auto* table = const_cast<Dn2CppTypeReflection*>(img->patchTypes[t]->reflectionData.native());
        dn2cpp_gc_store_ref(&table->nestedTypes, static_cast<const Dn2CppTypeInfo* const*>(nested));
        table->nestedCount = count;
    }
}

} // namespace

const Dn2CppType* dn2cpp_patch_declare(Dn2CppString* name)
{
    int32_t size = dn2cpp_string_to_utf8(name, nullptr, 0);
    char* copy = static_cast<char*>(dn2cpp_alloc_atomic(size + 1));
    dn2cpp_string_to_utf8(name, copy, size);
    copy[size] = '\0';
    auto* type = new_interp_type_info();
    type->pending = 1;
    dn2cpp_gc_store_ref(&type->name, static_cast<const char*>(copy));
    type->base = &dn2cpp_object_type;
    type->instanceSize = static_cast<int32_t>(sizeof(Dn2CppObject));
    return dn2cpp_get_type_from_handle(type);
}

Dn2CppArrayRef* dn2cpp_patch_types(const Dn2CppInterpImage* img)
{
    auto* types = dn2cpp_newarr_ref(static_cast<int32_t>(img->typeCount));
    for (uint32_t t = 0; t < img->typeCount; t++)
        dn2cpp_gc_store_ref(&types->data[t],
            reinterpret_cast<Dn2CppObject*>(dn2cpp_get_type_from_handle(img->patchTypes[t])));
    return types;
}

void dn2cpp_emit_set_identity(Dn2CppMethodRef* live, Dn2CppObject* identity)
{
    const auto* context = static_cast<const PatchMethodContext*>(live->method->fnPtr);
    dn2cpp_gc_store_ref(&const_cast<Dn2CppInterpImage*>(context->image)->methodIdentity, identity);
}
