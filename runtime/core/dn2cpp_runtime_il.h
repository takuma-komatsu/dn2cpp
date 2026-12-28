#pragma once

#include "dn2cpp_core.h"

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

struct Dn2CppInterpImage;
struct Dn2CppILBindings
{
    Dn2CppArrayRef* imports;
    const Dn2CppTypeInfo* (*type)(Dn2CppArrayRef*);
    Dn2CppArrayRef* (*arguments)(Dn2CppArrayRef*, int32_t);
    decltype(&dn2cpp_bind_generic_method) method;
    const Dn2CppTypeInfo* existing;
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
