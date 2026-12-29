// Runtime conversion is a cold path. AOT calls and the interpreter loops
// only see closed method rows, prebound imports and the usual invoker ABI.
#include "dn2cpp_runtime_il.h"
#include "dn2cpp_interp.h"

#include <algorithm>
#include <array>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <mutex>
#include <string>
#include <utility>

namespace
{
Dn2CppILConverter convert;
const Dn2CppRetainedIL* sources;
int32_t sourceCount;
const uint8_t* abiBytes;
int32_t abiSize;
DN2CPP_GC_STATIC_ROOT Dn2CppString* manifest;

// Serializes the converter's model state and publication, never execution.
// A nested import may close another definition on the same thread.
std::recursive_mutex& conversionLock = dn2cpp_never_destroyed<std::recursive_mutex>();

std::string utf8(Dn2CppObject* value)
{
    auto* text = reinterpret_cast<Dn2CppString*>(value);
    int32_t size = dn2cpp_string_to_utf8(text, nullptr, 0);
    std::string result(size, '\0');
    dn2cpp_string_to_utf8(text, result.data(), size);
    return result;
}

Dn2CppString* managed(const char* value)
{
    return dn2cpp_string_from_utf8(value, static_cast<int32_t>(std::strlen(value)));
}

Dn2CppType* resolve(Dn2CppArrayRef* binding, int32_t i)
{
    const auto assembly = utf8(binding->data[i]);
    auto* name = reinterpret_cast<Dn2CppString*>(binding->data[i + 1]);
    // A TypeRef's resolution scope may be a forwarding facade. An explicit
    // assembly qualifier follows forwarders without falling back to a namesake.
    auto* type = assembly.empty() ? dn2cpp_type_get_by_name(name, 0)
        : dn2cpp_type_get_by_name(managed((utf8(name) + ", " + assembly).c_str()), 0, 0, assembly.c_str());
    if (type == nullptr)
        dn2cpp_throw_not_supported_msg(("RunIL: missing metadata for " + assembly + "::"
            + utf8(binding->data[i + 1]) + ", use --retain-il or --hotupdate-refs").c_str());
    return type;
}

Dn2CppArrayRef* arguments(Dn2CppArrayRef* binding, int32_t start)
{
    auto* args = dn2cpp_newarr_ref((binding->length - start) / 2);
    for (int32_t i = 0; i < args->length; ++i)
        dn2cpp_gc_store_ref(&args->data[i], static_cast<Dn2CppObject*>(resolve(binding, start + 2 * i)));
    return args;
}

const Dn2CppTypeInfo* bind_type(Dn2CppArrayRef* binding)
{
    auto* owner = resolve(binding, 0);
    return dn2cpp_type_require(binding->length == 2 ? owner : dn2cpp_type_make_generic(owner, arguments(binding, 2), true));
}

Dn2CppString* base_manifest()
{
    if (manifest == nullptr)
        manifest = dn2cpp_string_from_utf8(reinterpret_cast<const char*>(abiBytes), abiSize);
    return manifest;
}

// Image sections are interior pointers. Keep an allocation base even on
// collectors that only trace exact pointers, and isolate caller storage.
const void* own_bytes(const Dn2CppArrayN* image)
{
    auto* bytes = dn2cpp_alloc_atomic(image->length);
    std::memcpy(bytes, image->data, image->length);
    return bytes;
}

Dn2CppInterpImage* prepare(Dn2CppArrayN* image, Dn2CppArrayRef* refs, Dn2CppString* abi,
    Dn2CppString* entry, Dn2CppArrayRef* args, const Dn2CppTypeInfo* existing,
    Dn2CppArrayI4** fields = nullptr)
{
    auto* result = convert(image, refs, abi != nullptr ? abi : base_manifest(), entry, args,
        existing != nullptr ? managed(existing->name) : nullptr, dn2cpp_base_image_abi_hash);
    if (fields != nullptr)
        *fields = reinterpret_cast<Dn2CppArrayI4*>(result->data[2]);
    auto* bpi = reinterpret_cast<Dn2CppArrayN*>(result->data[0]);
    Dn2CppILBindings bindings{ reinterpret_cast<Dn2CppArrayRef*>(result->data[1]),
        bind_type, arguments, dn2cpp_bind_generic_method, existing };
    return dn2cpp_patch_prepare(own_bytes(bpi), bpi->length, &bindings);
}

// Field accessors and ensureInitializer are the only callbacks here with
// neither a method context nor an owner argument. A slot is never reused.
struct Callback
{
    Dn2CppInterpImage* image;
    int32_t field;
    std::atomic<int8_t> initialized;
    const char* name;
};

constexpr size_t capacity = 64;
Callback callbacks[capacity]{};
size_t used;

struct Functions
{
    decltype(Dn2CppFieldInfo::getter) get;
    decltype(Dn2CppFieldInfo::setter) set;
    void (*ensure)();
};

template<size_t I> constexpr Functions functions()
{
    return {
        [](Dn2CppObject* obj) { return dn2cpp_patch_get_field(callbacks[I].image, callbacks[I].field, obj); },
        [](Dn2CppObject* obj, Dn2CppObject* value) {
            dn2cpp_patch_set_field(callbacks[I].image, callbacks[I].field, obj, value);
        },
        []() {
            auto& slot = callbacks[I];
            if (!slot.initialized.load(std::memory_order_acquire))
                dn2cpp_cctor_run_once(&slot.initialized, []() { dn2cpp_patch_initializer(callbacks[I].image); }, slot.name);
        }
    };
}

template<size_t... I> constexpr auto make_functions(std::index_sequence<I...>)
{
    return std::array<Functions, sizeof...(I)>{ functions<I>()... };
}
constexpr auto bridges = make_functions(std::make_index_sequence<capacity>{});

struct Instance
{
    const Dn2CppRetainedIL* source;
    const Dn2CppTypeInfo* existing;
    const Dn2CppTypeInfo** args;
    int32_t count;
    Dn2CppILProjection patch;
    Instance* next;
};

DN2CPP_GC_STATIC_ROOT Instance* instances;
DN2CPP_GC_STATIC_ROOT Instance* constructing;

[[noreturn]] void refuse(const Dn2CppRetainedIL& source, const char* reason)
{
    std::string member(source.owner->name);
    if (source.method[0] != 0)
        member += std::string("::") + source.method;
    dn2cpp_throw_not_supported_msg(("RunIL: " + member + ": " + reason + ", pre-generate with --hotupdate-refs").c_str());
}

void attach(Instance* instance)
{
    auto& patch = instance->patch;
    const auto& source = *instance->source;
    const auto definition = source.owner->reflection();
    for (int32_t i = 0; i < patch.methodCount; ++i)
        patch.methods[i].metadataToken += source.firstMethod - 0x06000001;
    if (source.method[0] != 0)
    {
        if (patch.methodCount != 1)
            refuse(source, "expected one generic method");
        auto& row = patch.methods[0];
        row.attrs |= DN2CPP_MTHA_GENERIC;
        row.genericParamCount = instance->count;
        row.genericArgs = instance->args;
        // A delegate can enter the patch directly, bypassing the import row.
        row.initializer = *patch.ensure = definition.ensureInitializer;
        dn2cpp_gc_write_barrier(&row);
        return;
    }
    if (instance->existing != nullptr)
    {
        *patch.ensure = instance->existing->reflection().ensureInitializer;
        // Only the contextual invoker can consume a PatchMethodContext.
        // Dispatch on an AOT vtable would substitute a native code pointer.
        for (int32_t i = 0; i < patch.methodCount; ++i)
            patch.methods[i].vtableSlot = -1;
        return;
    }
    auto* type = patch.type;
    type->genericDef = source.owner;
    type->genericArgs = instance->args;
    type->genericArgCount = instance->count;
    type->flags |= source.owner->flags & DN2CPP_TF_SEALED;
    auto* table = new (dn2cpp_alloc(sizeof(Dn2CppTypeReflection))) Dn2CppTypeReflection{};
    table->assemblyName = definition.assemblyName;
    table->metadataToken = definition.metadataToken;
    table->ilAttrs = definition.ilAttrs;
    int32_t ctors = 0;
    while (ctors < patch.methodCount && (std::strcmp(patch.methods[ctors].name, ".ctor") == 0
            || std::strcmp(patch.methods[ctors].name, ".cctor") == 0))
        ++ctors;
    table->ctors = patch.methods;
    table->ctorCount = ctors;
    table->methods = patch.methods + ctors;
    table->methodCount = patch.methodCount - ctors;
    table->fieldCount = patch.fieldCount;
    table->fields = patch.fields;
    bool initializer = ctors != 0 && std::strcmp(patch.methods[0].name, ".cctor") == 0;
    if (static_cast<size_t>(patch.fieldCount) + initializer > capacity - used)
        refuse(source, "field/initializer trampoline slots exhausted");
    for (int32_t i = 0; i < patch.fieldCount; ++i)
    {
        auto& field = patch.fields[i];
        field.metadataToken += source.firstField;
        callbacks[used].image = patch.image;
        callbacks[used].field = i;
        field.getter = bridges[used].get;
        field.setter = bridges[used++].set;
    }
    if (initializer)
    {
        callbacks[used].image = patch.image;
        callbacks[used].name = type->name;
        table->initializer = patch.methods;
        table->ensureInitializer = *patch.ensure = bridges[used++].ensure;
    }
    type->reflectionData = table;
    dn2cpp_gc_write_barrier(table);
    dn2cpp_gc_write_barrier(type);
}

Instance* close(const Dn2CppRetainedIL& source, const Dn2CppTypeInfo* existing,
    const Dn2CppTypeInfo* const* args, int32_t count, bool create = true)
{
    if (count <= 0 || (existing != nullptr && existing->name == nullptr))
        refuse(source, "missing closed type metadata");
    std::lock_guard<std::recursive_mutex> lock(conversionLock);
    auto matches = [&](Instance* item) {
        return item->source == &source && item->existing == existing && item->count == count
            && std::equal(args, args + count, item->args);
    };
    for (auto* item = instances; item != nullptr; item = item->next)
        if (matches(item))
            return item;
    if (!create)
        return nullptr;
    for (auto* item = constructing; item != nullptr; item = item->next)
        if (matches(item))
            refuse(source, "cyclic import between retained definitions");

    auto* item = new (dn2cpp_alloc(sizeof(Instance))) Instance{};
    item->source = &source;
    item->existing = existing;
    item->args = static_cast<const Dn2CppTypeInfo**>(dn2cpp_alloc(count * sizeof(*args)));
    item->count = count;
    auto* names = dn2cpp_newarr_ref(count);
    for (int32_t i = 0; i < count; ++i)
    {
        auto* arg = args[i];
        if (arg->name == nullptr || arg->genericArgCount != 0 || (arg->flags & (DN2CPP_TF_ARRAY | DN2CPP_TF_PATCH)) != 0
            || ((arg->flags & DN2CPP_TF_VALUETYPE) != 0
                && (arg->flags & (DN2CPP_TF_PRIMITIVE | DN2CPP_TF_ENUM)) == 0))
            refuse(source, "unsupported generic argument ABI");
        std::string name = arg->name;
        if ((arg->flags & DN2CPP_TF_PRIMITIVE) == 0 && arg != &dn2cpp_string_type && arg != &dn2cpp_object_type)
        {
            // Named signature leaves use the base registry. Never substitute a
            // same-named type from a different module in a closed signature.
            if (dn2cpp_type_registry_find(arg->name, static_cast<int32_t>(std::strlen(arg->name))) != arg)
                refuse(source, "ambiguous or missing type argument metadata");
            if (const char* assembly = dn2cpp_ti_assembly_name(arg))
                name = name + ", " + assembly;
        }
        dn2cpp_gc_store_ref(&item->args[i], arg);
        dn2cpp_gc_store_ref(&names->data[i], reinterpret_cast<Dn2CppObject*>(managed(name.c_str())));
    }
    auto* image = dn2cpp_newarr_n(source.size, 1);
    std::memcpy(image->data, source.bytes, source.size);
    item->next = constructing;
    constructing = item;
    struct Restore
    {
        Instance* previous;
        ~Restore() { constructing = previous; }
    } restore{item->next};
    auto* entry = source.method[0] != 0 ? managed(source.method) : nullptr;
    using Clock = std::chrono::steady_clock;
    const bool trace = std::getenv("DN2CPP_RUNTIME_IL_TRACE") != nullptr;
    const auto start = trace ? Clock::now() : Clock::time_point{};
    Dn2CppArrayI4* fields;
    auto* patch = prepare(image, nullptr, nullptr, entry, names, existing, &fields);
    item->patch = dn2cpp_patch_project(patch, fields);
    attach(item);
    if (trace)
        std::fprintf(stderr, "RunIL: %s::%s <%s> %lld us, slots %zu/%zu\n",
            source.owner->name, source.method, args[0]->name,
            static_cast<long long>(std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - start).count()),
            used, capacity);
    item->next = instances;
    dn2cpp_gc_write_barrier(item);
    instances = item;
    return item;
}

const Dn2CppTypeInfo* close_type(const Dn2CppTypeInfo* owner, const Dn2CppTypeInfo* const* args, int32_t count, bool create)
{
    for (int32_t i = 0; i < sourceCount; ++i)
        if (sources[i].owner == owner && sources[i].method[0] == 0)
            if (auto* item = close(sources[i], nullptr, args, count, create))
                return item->patch.type;
    return nullptr;
}

Dn2CppILMethod close_method(const Dn2CppTypeInfo* owner, int32_t token,
    const Dn2CppTypeInfo* const* args, int32_t count)
{
    for (int32_t i = 0; i < sourceCount; ++i)
    {
        const auto& source = sources[i];
        if (source.owner != owner || source.method[0] == 0 || source.firstMethod != token)
            continue;
        if (source.sharedShape != nullptr && std::all_of(args, args + count, [](const Dn2CppTypeInfo* t) {
                return t->genericArgCount == 0 && (t->flags & (DN2CPP_TF_VALUETYPE | DN2CPP_TF_ARRAY | DN2CPP_TF_PATCH)) == 0;
            }))
        {
            if (auto shared = dn2cpp_bind_shared_method(source, args, count))
            {
                if (std::getenv("DN2CPP_RUNTIME_IL_TRACE") != nullptr)
                    std::fprintf(stderr, "RunIL: %s::%s <%s> shared AOT\n", owner->name, source.method, args[0]->name);
                return shared;
            }
        }
        return close(source, owner, args, count)->patch.methods;
    }
    return nullptr;
}

Dn2CppILMethod complete_body(Dn2CppILMethod method)
{
    auto* owner = method->declaringType;
    if (owner == nullptr || (method->attrs & DN2CPP_MTHA_METAANSWER) != 0
        || (method->ilAttrs & DN2CPP_MA_ABSTRACT) != 0)
        return nullptr;
    if (method->genericArgs != nullptr)
        return close_method(owner, method->metadataToken, method->genericArgs, method->genericParamCount);
    if (owner->genericDef == nullptr || method->genericParamCount != 0)
        return nullptr;
    for (int32_t i = 0; i < sourceCount; ++i)
    {
        if (sources[i].owner != owner->genericDef)
            continue;
        const auto& patch = close(sources[i], owner, owner->genericArgs, owner->genericArgCount)->patch;
        for (int32_t j = 0; j < patch.methodCount; ++j)
            if (patch.methods[j].metadataToken == method->metadataToken)
                return &patch.methods[j];
    }
    return nullptr;
}

const Dn2CppILFallback fallback{ close_type, close_method, complete_body };
}

void dn2cpp_runtime_il_install(Dn2CppILConverter converter, const uint8_t* abi, int32_t length,
    const Dn2CppRetainedIL* definitions, int32_t count)
{
    convert = converter;
    abiBytes = abi;
    abiSize = length;
    sources = definitions;
    sourceCount = count;
    if (count != 0)
        dn2cpp_il_fallback = &fallback;
}

void dn2cpp_hotupdate_run_il(Dn2CppArrayN* image, Dn2CppString* entry, Dn2CppArrayRef* refs, Dn2CppString* abi)
{
    Dn2CppInterpImage* patch;
    {
        std::lock_guard<std::recursive_mutex> lock(conversionLock);
        patch = prepare(image, refs, abi, entry, nullptr, nullptr);
        dn2cpp_patch_publish(patch);
    }
    dn2cpp_patch_run_entry(patch);
}

Dn2CppString* dn2cpp_emit_manifest()
{
    std::lock_guard<std::recursive_mutex> lock(conversionLock);
    return base_manifest();
}

uint64_t dn2cpp_emit_abi_hash()
{
    return dn2cpp_base_image_abi_hash;
}

Dn2CppObject* dn2cpp_emit_declare(Dn2CppString* name)
{
    return reinterpret_cast<Dn2CppObject*>(const_cast<Dn2CppType*>(dn2cpp_patch_declare(name)));
}

Dn2CppArrayRef* dn2cpp_emit_load(Dn2CppArrayN* image, Dn2CppArrayRef* operands, Dn2CppArrayI4* fields,
    Dn2CppArrayI4* types, Dn2CppArrayRef* names, Dn2CppArrayRef* declared, Dn2CppObject* (*resolve)(Dn2CppObject*))
{
    const Dn2CppEmittedImage emitted{ fields, types, names, declared, resolve };
    const Dn2CppILBindings bindings{ operands, nullptr, nullptr, nullptr, nullptr, &emitted };
    auto* patch = dn2cpp_patch_prepare(own_bytes(image), image->length, &bindings);
    dn2cpp_patch_publish(patch);
    return dn2cpp_patch_types(patch);
}
