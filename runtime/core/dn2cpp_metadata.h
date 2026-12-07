#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <new>
#include <type_traits>

struct Dn2CppString;
struct Dn2CppTypeReflection;
struct Dn2CppFieldInfo;
struct Dn2CppMethodInfo;
struct Dn2CppParamInfo;
struct Dn2CppPropInfo;
struct Dn2CppEventInfo;
struct Dn2CppAttrInfo;
struct Dn2CppEnumMember;

// Shaped images retain this symbol so linking a pre-shape runtime fails
// instead of exposing the negative shape marker as a MethodDef token.
extern const uint8_t dn2cpp_packed_method_shape_v1;

// No pointers: even equal-shaped methods keep their own declaring type and invoke target.
struct Dn2CppPackedMethodShape
{
    uint32_t nameAndModifierFlag;
    int32_t metadataToken;
    int32_t vtableSlot;
    uint16_t ilAttrs, ilImplAttrs, paramCount, genericParamCount;
};

// Generated name/display fields index one image-wide table each. The high bit
// of a display offset selects encoded bytes instead of the UTF-8 name pool.
struct Dn2CppMetadataText
{
    const char* const* displayTokens;
    const char* names = nullptr;
    const char* displays = nullptr;
    const uint32_t* nameOffsets = nullptr;
    std::size_t nameCount = 0;
    const uint32_t* displayOffsets = nullptr;
    std::size_t displayCount = 0;
    const Dn2CppPackedMethodShape* methodShapes = nullptr;
    std::size_t methodShapeCount = 0;
};

struct Dn2CppMetadataBlock
{
    const void* pointers;
    const Dn2CppMetadataText* text;
    // The block's emitted method and constructor tables: the packed records
    // known to live as long as the image.
    const uint8_t* methodRecords = nullptr;
    std::size_t methodRecordsSize = 0;
    const uint8_t* ctorRecords = nullptr;
    std::size_t ctorRecordsSize = 0;
};
extern const Dn2CppMetadataBlock dn2cpp_metadata_blocks[];
extern const std::size_t dn2cpp_metadata_block_count;

enum class Dn2CppMetadataKind : unsigned char
{
    Type, Field, Method, Parameter, Property, Attribute, EnumMember, Event
};
template<class Row> struct Dn2CppMetadataTraits;
#define DN2CPP_METADATA_KIND(Row, Kind) \
    template<> struct Dn2CppMetadataTraits<Row> \
    { static constexpr auto kind = Dn2CppMetadataKind::Kind; }
DN2CPP_METADATA_KIND(Dn2CppTypeReflection, Type);
DN2CPP_METADATA_KIND(Dn2CppFieldInfo, Field);
DN2CPP_METADATA_KIND(Dn2CppMethodInfo, Method);
DN2CPP_METADATA_KIND(Dn2CppParamInfo, Parameter);
DN2CPP_METADATA_KIND(Dn2CppPropInfo, Property);
DN2CPP_METADATA_KIND(Dn2CppEventInfo, Event);
DN2CPP_METADATA_KIND(Dn2CppAttrInfo, Attribute);
DN2CPP_METADATA_KIND(Dn2CppEnumMember, EnumMember);
#undef DN2CPP_METADATA_KIND

// Static records are even-aligned; the stored pointer is one byte past their
// start. Native rows and dynamic method and constructor deltas keep untagged real
// addresses.
// Records carry ULEB block id, padded byte length and presence bits, followed by
// schema-ordered ULEBs: signed values use zigzag, references use one-based pool ids.
// Image string ids resolve through block zero; adjacent blocks keep their local pointers.
// Block id UINT64_MAX inserts a backward offset before the presence mask, naming
// an adjacent block instead of the generated image's global block registry.
// Packed views decode on the stack; native views borrow the row. Identity always
// belongs to the original handle.
void dn2cpp_metadata_decode(void* destination, Dn2CppMetadataKind kind, const void* handle);
const void* dn2cpp_metadata_at(const void* table, Dn2CppMetadataKind kind, std::size_t stride, std::size_t index);
bool dn2cpp_metadata_is_image_method(const void* handle);

inline bool dn2cpp_metadata_is_method_delta(const void* data)
{
    uintptr_t marker;
    std::memcpy(&marker, data, sizeof(marker));
    return marker == 1;
}

inline const void* dn2cpp_metadata_native(Dn2CppMetadataKind kind, const void* data)
{
    if (data == nullptr || (reinterpret_cast<uintptr_t>(data) & 1) != 0
        || (kind == Dn2CppMetadataKind::Method && dn2cpp_metadata_is_method_delta(data)))
        return nullptr;
    return data;
}

template<class Row> class Dn2CppMetadataHandle
{
    const void* data_ = nullptr;
    struct View
    {
        // Native reads never initialize an expanded row. Decoded views own their
        // row without storing its address, so copying a view cannot dangle.
        union { Row value; };
        const Row* native;
        explicit View(const void* data)
            : native(static_cast<const Row*>(dn2cpp_metadata_native(Dn2CppMetadataTraits<Row>::kind, data)))
        {
            static_assert(std::is_trivially_destructible_v<Row>);
            if (native == nullptr)
            {
                new (&value) Row;
                dn2cpp_metadata_decode(&value, Dn2CppMetadataTraits<Row>::kind, data);
            }
        }
        View(const View& other) : native(other.native)
        {
            if (native == nullptr)
                new (&value) Row(other.value);
        }
        View(View&& other) : View(other) {}
        ~View() {}
        const Row* operator->() const { return native != nullptr ? native : &value; }
    };
public:
    constexpr Dn2CppMetadataHandle() = default;
    constexpr Dn2CppMetadataHandle(const Row* data) : data_(data) {}
    static constexpr Dn2CppMetadataHandle from_static(const uint8_t* data)
    {
        Dn2CppMetadataHandle result;
        result.data_ = data + 1;
        return result;
    }
    static constexpr Dn2CppMetadataHandle from_raw(const void* data)
    {
        Dn2CppMetadataHandle result;
        result.data_ = data;
        return result;
    }
    constexpr const void* identity() const { return data_; }
    constexpr explicit operator bool() const { return data_ != nullptr; }
    const Row* native() const
    { return static_cast<const Row*>(dn2cpp_metadata_native(Dn2CppMetadataTraits<Row>::kind, data_)); }
    View operator->() const { return View(data_); }
    Row operator*() const { return *View(data_).operator->(); }
    friend constexpr bool operator==(Dn2CppMetadataHandle a, Dn2CppMetadataHandle b)
    { return a.data_ == b.data_; }
    friend constexpr bool operator!=(Dn2CppMetadataHandle a, Dn2CppMetadataHandle b)
    { return a.data_ != b.data_; }
};

template<class Row> class Dn2CppMetadataTable
{
    const void* data_ = nullptr;
public:
    constexpr Dn2CppMetadataTable() = default;
    constexpr Dn2CppMetadataTable(const Row* data) : data_(data) {}
    static constexpr Dn2CppMetadataTable from_static(const uint8_t* data)
    {
        Dn2CppMetadataTable result;
        result.data_ = data + 1;
        return result;
    }
    static constexpr Dn2CppMetadataTable from_raw(const void* data)
    {
        Dn2CppMetadataTable result;
        result.data_ = data;
        return result;
    }
    constexpr const void* identity() const { return data_; }
    constexpr explicit operator bool() const { return data_ != nullptr; }
    Dn2CppMetadataHandle<Row> operator[](std::size_t index) const
    {
        return Dn2CppMetadataHandle<Row>::from_raw(dn2cpp_metadata_at(data_, Dn2CppMetadataTraits<Row>::kind, sizeof(Row), index));
    }
    friend constexpr bool operator==(Dn2CppMetadataTable a, Dn2CppMetadataTable b)
    { return a.data_ == b.data_; }
    friend constexpr bool operator!=(Dn2CppMetadataTable a, Dn2CppMetadataTable b)
    { return a.data_ != b.data_; }
};

static_assert(sizeof(Dn2CppMetadataHandle<Dn2CppMethodInfo>) == sizeof(void*));
static_assert(sizeof(Dn2CppMetadataTable<Dn2CppMethodInfo>) == sizeof(void*));
static_assert(std::is_trivially_copyable_v<Dn2CppMetadataHandle<Dn2CppMethodInfo>>);
static_assert(std::is_trivially_copyable_v<Dn2CppMetadataTable<Dn2CppMethodInfo>>);

// Invalid UTF-8 prefixes mark displays: 0xff tokens, 0xfe length-prefixed UTF-16.
Dn2CppString* dn2cpp_metadata_string(const char* display);
