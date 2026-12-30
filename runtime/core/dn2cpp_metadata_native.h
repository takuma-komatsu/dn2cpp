#pragma once

#include "dn2cpp_core.h"
#include <array>
#include <utility>

constexpr Dn2CppTypeReflection dn2cpp_native_type_identity(
    const char* assemblyName, int32_t activation = 0, uint32_t ilAttrs = 0)
{
    Dn2CppTypeReflection reflection{};
    reflection.assemblyName = assemblyName;
    reflection.ilAttrs = ilAttrs;
    reflection.activation = activation;
    return reflection;
}

constexpr Dn2CppTypeReflection dn2cpp_native_type_reflection_with_attrs(
    Dn2CppTypeReflection reflection, uint32_t ilAttrs)
{
    reflection.ilAttrs = ilAttrs;
    return reflection;
}

inline constexpr uint32_t DN2CPP_TA_SEQUENTIAL_VALUETYPE = 0x00100109u;
inline constexpr uint32_t DN2CPP_TA_SEQUENTIAL_SERIALIZABLE_VALUETYPE = 0x00102109u;
inline constexpr uint32_t DN2CPP_TA_NESTED_PUBLIC_SEQUENTIAL_VALUETYPE = 0x0010010Au;
inline constexpr uint32_t DN2CPP_TA_SERIALIZABLE = 0x00102001u;
inline constexpr uint32_t DN2CPP_TA_SEALED_SERIALIZABLE = 0x00102101u;
inline constexpr uint32_t DN2CPP_TA_INTERNAL_SEALED = 0x00100100u;
inline constexpr uint32_t DN2CPP_TA_NESTED_PRIVATE_SEALED = 0x00100103u;

// These runtime-owned types declare a public default constructor without a row.
inline constexpr Dn2CppTypeReflection dn2cpp_default_ctor_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_default_ctor_reflection{
    dn2cpp_default_ctor_reflection_rows };
inline constexpr Dn2CppTypeReflection dn2cpp_default_ctor_with_cctor_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr,
        DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_default_ctor_with_cctor_reflection{
    dn2cpp_default_ctor_with_cctor_reflection_rows };
inline constexpr Dn2CppTypeReflection dn2cpp_cctor_only_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_cctor_only_reflection{
    dn2cpp_cctor_only_reflection_rows };
inline constexpr Dn2CppTypeReflection dn2cpp_nonpublic_default_ctor_with_cctor_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr,
        DN2CPP_TA_OMITTED_NONPUBLIC_DEFAULT_CTOR | DN2CPP_TA_DECLARED_NONPUBLIC_CCTOR) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_nonpublic_default_ctor_with_cctor_reflection{
    dn2cpp_nonpublic_default_ctor_with_cctor_reflection_rows };
inline constexpr Dn2CppTypeReflection dn2cpp_internal_sealed_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, 0, DN2CPP_TA_INTERNAL_SEALED) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_internal_sealed_reflection{
    dn2cpp_internal_sealed_reflection_rows };
inline constexpr Dn2CppTypeReflection dn2cpp_sequential_valuetype_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, 0, DN2CPP_TA_SEQUENTIAL_VALUETYPE) };
inline constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_sequential_valuetype_reflection{
    dn2cpp_sequential_valuetype_reflection_rows };

// Adjacent local blocks keep each record's pointer dependencies together without
// rooting metadata or accessor thunks belonging to unrelated blocks.
namespace dn2cpp_native_metadata {
using Getter = Dn2CppObject* (*)(Dn2CppObject*);
using Setter = void (*)(Dn2CppObject*, Dn2CppObject*);
using Initializer = void (*)();
union Pointer
{
    const void* object;
    Getter getter;
    Setter setter;
    Initializer initializer;
    constexpr Pointer() : object(nullptr) {}
    constexpr Pointer(const void* p) : object(p) {}
    constexpr Pointer(Getter p) : getter(p) {}
    constexpr Pointer(Setter p) : setter(p) {}
    constexpr Pointer(Initializer p) : initializer(p) {}
};
static_assert(sizeof(Pointer) == sizeof(void*));

struct Source
{
    const void* object = nullptr;
    Getter getter = nullptr;
    Setter setter = nullptr;
    const char* text = nullptr;
    Initializer initializer = nullptr;
    unsigned kind = 0;
    constexpr Source() = default;
    constexpr Source(const void* p) : object(p) {}
    constexpr Source(const char* p) : text(p), kind(3) {}
    constexpr Source(Getter p) : getter(p), kind(1) {}
    constexpr Source(Setter p) : setter(p), kind(2) {}
    constexpr Source(Initializer p) : initializer(p), kind(4) {}
    constexpr bool empty() const
    {
        return object == nullptr && getter == nullptr && setter == nullptr && text == nullptr
            && initializer == nullptr;
    }
    constexpr bool operator==(const Source& other) const
    {
        if (kind != other.kind)
            return false;
        if (kind == 3)
        {
            if (text == nullptr || other.text == nullptr)
                return text == nullptr && other.text == nullptr;
            std::size_t i = 0;
            while (text[i] != 0 && text[i] == other.text[i]) i++;
            return text[i] == other.text[i];
        }
        return object == other.object && getter == other.getter && setter == other.setter
            && initializer == other.initializer;
    }
    constexpr Pointer pointer() const
    {
        return kind == 1 ? Pointer(getter) : kind == 2 ? Pointer(setter)
            : kind == 3 ? Pointer(static_cast<const void*>(text))
            : kind == 4 ? Pointer(initializer) : Pointer(object);
    }
};

struct Value
{
    uint64_t scalar = 0;
    Source pointer{};
    bool isPointer = false;
    constexpr Value() = default;
    constexpr Value(int64_t value)
        : scalar(value < 0 ? ((~uint64_t(value)) << 1) | 1 : uint64_t(value) << 1) {}
    constexpr Value(uint32_t value) : scalar(value) {}
    constexpr Value(Source value) : pointer(value), isPointer(true) {}
    constexpr bool present() const { return isPointer ? !pointer.empty() : scalar != 0; }
};
constexpr Value pointer(const char* p) { return Value(Source(p)); }
constexpr Value pointer(const void* p) { return Value(Source(p)); }
constexpr Value scalar(int64_t value) { return Value(value); }

constexpr std::size_t field_count(const Dn2CppFieldInfo&) { return 13; }
constexpr Value value(const Dn2CppFieldInfo& row, std::size_t field)
{
    switch (field)
    {
        case 0: return pointer(row.name);
        case 1: return pointer(row.declaringType);
        case 2: return pointer(row.fieldType);
        case 3: return scalar(row.attrs);
        case 4: return Value(Source(row.getter));
        case 5: return Value(Source(row.setter));
        case 6: return pointer(row.customAttrs.identity());
        case 7: return scalar(row.customAttrCount);
        case 8: return scalar(row.ilAttrs);
        case 9: return scalar(row.metadataToken);
        case 10: return scalar(row.literalValue);
        case 11: return Value(Source(row.valueCheck));
        case 12: return pointer(row.reflectionSignature);
    }
    return {};
}
constexpr std::size_t field_count(const Dn2CppTypeReflection&) { return 28; }
constexpr Value value(const Dn2CppTypeReflection& row, std::size_t field)
{
    switch (field)
    {
        case 0: return pointer(row.fields.identity());
        case 1: return scalar(row.fieldCount);
        case 2: return pointer(row.methods.identity());
        case 3: return scalar(row.methodCount);
        case 4: return pointer(row.ctors.identity());
        case 5: return scalar(row.ctorCount);
        case 6: return pointer(row.props.identity());
        case 7: return scalar(row.propCount);
        case 8: return pointer(row.customAttrs.identity());
        case 9: return scalar(row.customAttrCount);
        case 10: return pointer(row.enumMembers.identity());
        case 11: return scalar(row.enumMemberCount);
        case 12: return pointer(row.nestedTypes);
        case 13: return scalar(row.nestedCount);
        case 14: return pointer(row.assemblyName);
        case 15: return Value(row.ilAttrs);
        case 16: return scalar(row.metadataToken);
        case 17: return pointer(row.defaultMemberName);
        case 18: return scalar(row.marshalSize);
        case 19: return pointer(row.eventSourceName);
        case 20: return pointer(row.eventSourceGuid);
        case 21: return pointer(row.genericParamNames);
        case 22: return pointer(row.initializer.identity());
        case 23: return pointer(row.genericMetadata);
        case 24: return pointer(row.events.identity());
        case 25: return scalar(row.eventCount);
        case 26: return scalar(row.activation);
        case 27: return Value(Source(row.ensureInitializer));
    }
    return {};
}

constexpr bool present(const Dn2CppTypeReflection& row, std::size_t field)
{
    return value(row, field).present();
}
constexpr bool present(const Dn2CppFieldInfo& row, std::size_t field)
{
    if (field != 3)
        return value(row, field).present();
    int32_t derived = (row.ilAttrs & 0x10) != 0 ? DN2CPP_FLDA_STATIC : 0;
    if ((row.ilAttrs & 7) == 6) derived |= DN2CPP_FLDA_PUBLIC;
    if ((row.ilAttrs & 7) == 1) derived |= DN2CPP_FLDA_PRIVATE;
    if ((row.ilAttrs & 0x20) != 0) derived |= DN2CPP_FLDA_INITONLY;
    if ((row.ilAttrs & 0x40) != 0) derived |= DN2CPP_FLDA_LITERAL;
    return row.attrs != derived;
}

constexpr std::size_t field_count(const Dn2CppEventInfo&) { return 14; }
constexpr Value value(const Dn2CppEventInfo& row, std::size_t field)
{
    switch (field)
    {
        case 0: return pointer(row.name);
        case 1: return pointer(row.declaringType);
        case 2: return pointer(row.handlerType);
        case 3: return pointer(row.adder.identity());
        case 4: return pointer(row.remover.identity());
        case 5: return pointer(row.raiser.identity());
        case 6: return pointer(row.others);
        case 7: return scalar(row.otherCount);
        case 8: return scalar(row.accessorAttrs);
        case 9: return scalar(row.eventAttributes);
        case 10: return pointer(row.customAttrs.identity());
        case 11: return scalar(row.customAttrCount);
        case 12: return scalar(row.metadataToken);
        case 13: return pointer(row.handlerRecipe);
    }
    return {};
}
constexpr bool present(const Dn2CppEventInfo& row, std::size_t field)
{
    return value(row, field).present();
}

template<std::size_t Capacity> struct Sources
{
    std::array<Source, Capacity> entries{};
    std::size_t count = 0;
    constexpr std::size_t index(Source source) const
    {
        for (std::size_t i = 0; i < count; i++)
            if (entries[i] == source)
                return i + 1;
        return 0;
    }
};

template<auto& Rows> constexpr auto make_sources()
{
    constexpr auto rowCount = sizeof(Rows) / sizeof(Rows[0]);
    Sources<rowCount * field_count(Rows[0])> result;
    for (std::size_t r = 0; r < rowCount; r++)
        for (std::size_t f = 0; f < field_count(Rows[r]); f++)
        {
            auto v = value(Rows[r], f);
            if (v.isPointer && v.present() && result.index(v.pointer) == 0)
                result.entries[result.count++] = v.pointer;
        }
    return result;
}
template<auto& Rows> inline constexpr auto sources = make_sources<Rows>();

template<std::size_t Count> struct PointerArray
{
    Pointer values[Count != 0 ? Count : 1];
};

template<std::size_t Pointers, std::size_t Bytes> struct Block
{
    Dn2CppMetadataBlock block;
    PointerArray<Pointers> pointers;
    alignas(2) std::array<uint8_t, Bytes> records;
};

constexpr std::size_t unsigned_size(uint64_t value)
{
    std::size_t size = 1;
    while (value >= 128) { value >>= 7; size++; }
    return size;
}
template<auto& Rows> constexpr uint64_t presence(std::size_t row)
{
    uint64_t bits = 0;
    for (std::size_t f = 0; f < field_count(Rows[row]); f++)
        if (present(Rows[row], f))
            bits |= uint64_t(1) << f;
    return bits;
}
template<auto& Rows> constexpr std::size_t record_size(std::size_t row, std::size_t offset)
{
    std::size_t size = 10 + unsigned_size(offset) + unsigned_size(presence<Rows>(row));
    for (std::size_t f = 0; f < field_count(Rows[row]); f++)
    {
        auto v = value(Rows[row], f);
        if (present(Rows[row], f))
            size += unsigned_size(v.isPointer ? sources<Rows>.index(v.pointer) : v.scalar);
    }
    std::size_t total = size + 1;
    while (true)
    {
        std::size_t next = (size + unsigned_size(total) + 1) & ~std::size_t(1);
        if (next == total)
            return total;
        total = next;
    }
}
template<auto& Rows> constexpr std::size_t byte_count()
{
    using Storage = Block<sources<Rows>.count, 1>;
    constexpr std::size_t base = offsetof(Storage, records);
    std::size_t bytes = 0;
    for (std::size_t r = 0; r < sizeof(Rows) / sizeof(Rows[0]); r++)
        bytes += record_size<Rows>(r, base + bytes);
    return bytes;
}
template<auto& Rows> using Storage = Block<sources<Rows>.count, byte_count<Rows>()>;

template<auto& Rows, std::size_t... I> constexpr auto make_pointers(std::index_sequence<I...>)
{
    return PointerArray<sizeof...(I)>{ { sources<Rows>.entries[I].pointer()... } };
}
template<std::size_t Size> constexpr void write_unsigned(
    std::array<uint8_t, Size>& bytes, std::size_t& cursor, uint64_t value)
{
    do
    {
        uint8_t byte = static_cast<uint8_t>(value & 127);
        value >>= 7;
        bytes[cursor++] = byte | (value != 0 ? 128 : 0);
    } while (value != 0);
}
template<auto& Rows> constexpr auto make_bytes()
{
    using Local = Storage<Rows>;
    constexpr std::size_t base = offsetof(Local, records);
    std::array<uint8_t, byte_count<Rows>()> bytes{};
    std::size_t cursor = 0;
    for (std::size_t r = 0; r < sizeof(Rows) / sizeof(Rows[0]); r++)
    {
        std::size_t start = cursor;
        std::size_t size = record_size<Rows>(r, base + start);
        write_unsigned(bytes, cursor, UINT64_MAX);
        write_unsigned(bytes, cursor, size);
        write_unsigned(bytes, cursor, base + start);
        write_unsigned(bytes, cursor, presence<Rows>(r));
        for (std::size_t f = 0; f < field_count(Rows[r]); f++)
        {
            auto v = value(Rows[r], f);
            if (present(Rows[r], f))
                write_unsigned(bytes, cursor, v.isPointer ? sources<Rows>.index(v.pointer) : v.scalar);
        }
        cursor = start + size;
    }
    return bytes;
}
}

#define DN2CPP_NATIVE_METADATA_STORAGE(Name) \
    static constexpr dn2cpp_native_metadata::Storage<Name##_rows> Name##_storage = { \
        { Name##_storage.pointers.values, nullptr }, \
        dn2cpp_native_metadata::make_pointers<Name##_rows>( \
            std::make_index_sequence<dn2cpp_native_metadata::sources<Name##_rows>.count>{}), \
        dn2cpp_native_metadata::make_bytes<Name##_rows>() }

// Shared runtime metadata stays native across application emission policies.
#define DN2CPP_NATIVE_FIELDS(Name, ...) \
    static constexpr Dn2CppFieldInfo Name##_rows[] = { __VA_ARGS__ }; \
    static constexpr Dn2CppMetadataTable<Dn2CppFieldInfo> Name{ Name##_rows }

#define DN2CPP_NATIVE_TYPE_REFLECTION(Name, ...) \
    static constexpr Dn2CppTypeReflection Name##_rows[] = { { __VA_ARGS__ } }; \
    static constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> Name{ Name##_rows }

#define DN2CPP_NATIVE_TYPE_REFLECTION_ATTRS(Name, Attrs, ...) \
    static constexpr Dn2CppTypeReflection Name##_rows[] = { \
        dn2cpp_native_type_reflection_with_attrs(Dn2CppTypeReflection{ __VA_ARGS__ }, (Attrs)) }; \
    static constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> Name{ Name##_rows }
