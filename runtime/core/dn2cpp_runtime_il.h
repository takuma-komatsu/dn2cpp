#pragma once

#include "dn2cpp_core.h"
#include <atomic>

// Only the generated opt-in base takes the address of the converter. Runtime
// archives used by ordinary programs need no reference to the interpreter.
using Dn2CppILConverter = Dn2CppArrayRef* (*)(Dn2CppArrayN*, Dn2CppArrayRef*, Dn2CppString*,
    Dn2CppString*, Dn2CppArrayRef*, Dn2CppString*, uint64_t);

struct Dn2CppRetainedIL
{
    const Dn2CppTypeInfo* owner;
    const char* method;
    int32_t firstMethod;
    int32_t firstField;
    const uint8_t* bytes;
    int32_t size;
    const char* sharedShape;
};

void dn2cpp_runtime_il_install(Dn2CppILConverter converter, const uint8_t* manifest, int32_t size,
    const Dn2CppRetainedIL* definitions, int32_t count);

using Dn2CppILMethod = Dn2CppMetadataHandle<Dn2CppMethodInfo>;
struct Dn2CppILFallback
{
    const Dn2CppTypeInfo* (*type)(const Dn2CppTypeInfo*, const Dn2CppTypeInfo* const*, int32_t, bool create);
    Dn2CppILMethod (*method)(const Dn2CppTypeInfo*, int32_t, const Dn2CppTypeInfo* const*, int32_t);
    Dn2CppILMethod (*body)(Dn2CppILMethod);
};

extern const Dn2CppILFallback* dn2cpp_il_fallback;
Dn2CppILMethod dn2cpp_bind_shared_method(const Dn2CppRetainedIL& source,
    const Dn2CppTypeInfo* const* args, int32_t count);
Dn2CppILMethod dn2cpp_bind_generic_method(const Dn2CppTypeInfo* owner, const char* name,
    int32_t length, Dn2CppArrayRef* arguments);

// What an image built in this process hands over beside its blob, laid out as the
// converter's EmittedImage. Its import array holds the reflection objects themselves;
// `resolve` maps one that was still a builder to its live member. `declared` holds, per
// type record, the handle other images already have of the type, or null.
struct Dn2CppEmittedImage
{
    Dn2CppArrayI4* fields;
    Dn2CppArrayI4* types;
    Dn2CppArrayRef* names;
    Dn2CppArrayRef* declared;
    Dn2CppObject* (*resolve)(Dn2CppObject*);
};

// An emitted row has no code of its own, so reflection asks the image behind it.
// Null until the first emitted image is loaded.
struct Dn2CppEmittedRows
{
    Dn2CppObject* (*getField)(const Dn2CppFieldInfo*, Dn2CppObject*);
    void (*setField)(const Dn2CppFieldInfo*, Dn2CppObject*, Dn2CppObject*);
    const Dn2CppTypeInfo* (*declaringType)(const Dn2CppTypeInfo*);
    Dn2CppObject* (*delegateMethod)(const Dn2CppMethodInfo*);
    void* (*delegateThunk)(const Dn2CppTypeInfo*);
    void (*initialize)(const Dn2CppTypeInfo*);
    Dn2CppArrayRef* (*types)(const char* assembly);
};
extern std::atomic<const Dn2CppEmittedRows*> dn2cpp_emitted_rows;
// `reflected` is the type the member was obtained through, null for the row's own.
Dn2CppMethodRef* dn2cpp_make_methodref(Dn2CppMetadataHandle<Dn2CppMethodInfo> mi, const Dn2CppTypeInfo* reflected);
Dn2CppObject* dn2cpp_delegate_bind_row(const Dn2CppTypeInfo* dti, void* entry, Dn2CppObject* target,
    Dn2CppMetadataHandle<Dn2CppMethodInfo> mi, const Dn2CppTypeInfo* reflected, bool exact);
Dn2CppObject* dn2cpp_invoke_context_arg(const Dn2CppTypeInfo* declaring, const Dn2CppTypeInfo* reflected);
void dn2cpp_delegate_select_identity(Dn2CppMetadataHandle<Dn2CppMethodInfo> mi, Dn2CppObject* receiver,
    Dn2CppDelegateMethodIdentity& identity);
// Every emitted field row carries this accessor pair, which marks it and never runs.
Dn2CppObject* dn2cpp_emitted_field_getter(Dn2CppObject*);
void dn2cpp_emitted_field_setter(Dn2CppObject*, Dn2CppObject*);

// The code behind a member whose row the runtime answers: what a callvirt enters and what a
// call runs. Each is null when there is none.
using Dn2CppMemberAnswer = Dn2CppObject* (*)(const Dn2CppTypeInfo* const* args, Dn2CppObject* receiver,
    Dn2CppObject** argv);
struct Dn2CppAnsweredMember
{
    Dn2CppMemberAnswer dispatch;
    Dn2CppMemberAnswer body;
};
Dn2CppAnsweredMember dn2cpp_answered_member(const Dn2CppMethodInfo* row);

struct Dn2CppInterpImage;
struct Dn2CppILBindings
{
    Dn2CppArrayRef* imports;
    const Dn2CppTypeInfo* (*type)(Dn2CppArrayRef*);
    Dn2CppArrayRef* (*arguments)(Dn2CppArrayRef*, int32_t);
    decltype(&dn2cpp_bind_generic_method) method;
    const Dn2CppTypeInfo* existing;
    const Dn2CppEmittedImage* emitted = nullptr;
};

struct Dn2CppILProjection
{
    Dn2CppInterpImage* image;
    Dn2CppTypeInfo* type;
    Dn2CppMethodInfo* methods;
    Dn2CppFieldInfo* fields;
    int32_t methodCount;
    int32_t fieldCount;
    void (**ensure)();
};

Dn2CppInterpImage* dn2cpp_patch_prepare(const void* blob, size_t length, const Dn2CppILBindings* bindings);
void dn2cpp_patch_publish(Dn2CppInterpImage* image);
void dn2cpp_patch_run_entry(Dn2CppInterpImage* image);
Dn2CppILProjection dn2cpp_patch_project(Dn2CppInterpImage* image, Dn2CppArrayI4* fields);
Dn2CppObject* dn2cpp_patch_get_field(Dn2CppInterpImage* image, int32_t index, Dn2CppObject* receiver);
void dn2cpp_patch_set_field(Dn2CppInterpImage* image, int32_t index, Dn2CppObject* receiver, Dn2CppObject* value);
void dn2cpp_patch_initializer(Dn2CppInterpImage* image);
Dn2CppArrayRef* dn2cpp_patch_types(const Dn2CppInterpImage* image);
const Dn2CppType* dn2cpp_patch_declare(Dn2CppString* name);
