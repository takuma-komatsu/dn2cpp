#include "dn2cpp_metadata_native.h"
// dn2cpp_system_text.cpp — System.Text intrinsics.
//
// System.Text.StringBuilder is bound to this growable UTF-16 buffer instead of
// the BCL's StringBuilder IL. Append/insert/remove/replace and the final
// ToString materialization match real .NET, capacity growth included.
#include "dn2cpp_core.h"

#include <algorithm>
#include <cstdint>
#include <cstring>

// ---- System.Text.StringBuilder ----

// Each static type-info bakes its interned Type companion in (lock-free typeof/GetType).
extern const Dn2CppType dn2cpp_stringbuilder_type_obj;
static constexpr Dn2CppTypeReflection dn2cpp_stringbuilder_type_reflection_rows[] = {
    dn2cpp_native_type_identity(nullptr, DN2CPP_TA_OMITTED_PUBLIC_DEFAULT_CTOR, DN2CPP_TA_SEALED_SERIALIZABLE) };
static constexpr Dn2CppMetadataHandle<Dn2CppTypeReflection> dn2cpp_stringbuilder_type_reflection{
    dn2cpp_stringbuilder_type_reflection_rows };
const Dn2CppTypeInfo dn2cpp_stringbuilder_type =
    dn2cpp_ti_with_typeobject({ "System.Text.StringBuilder", nullptr, nullptr, nullptr, 0, 0, 0, 0, 0, 0, 0, 0, 0, (int32_t)sizeof(Dn2CppStringBuilder), 0, DN2CPP_TF_SEALED, 0, 0, 0, dn2cpp_stringbuilder_type_reflection }, &dn2cpp_stringbuilder_type_obj);
const Dn2CppType dn2cpp_stringbuilder_type_obj = { { &dn2cpp_type_type }, &dn2cpp_stringbuilder_type };

// Earlier chunks need only their logical ends and capacities. The UTF-16 data
// stays contiguous for marshalling; the active chunk ends at builder.length.
struct Dn2CppSbChunk
{
    int32_t end;
    int32_t capacity;
};

static int32_t dn2cpp_sb_chunk_start(const Dn2CppStringBuilder* sb, int32_t chunk)
{
    return chunk == 0 ? 0 : sb->previousChunks[chunk - 1].end;
}

static int32_t dn2cpp_sb_find_chunk(const Dn2CppStringBuilder* sb, int32_t index)
{
    if (index >= dn2cpp_sb_chunk_start(sb, sb->previousCount))
        return sb->previousCount;
    auto* chunk = std::upper_bound(sb->previousChunks, sb->previousChunks + sb->previousCount, index,
        [](int32_t i, const Dn2CppSbChunk& c) { return i < c.end; });
    return static_cast<int32_t>(chunk - sb->previousChunks);
}

template<class T>
static T* dn2cpp_sb_allocate_records(int32_t slots)
{
    if (static_cast<uint64_t>(slots) * sizeof(T) > SIZE_MAX)
        dn2cpp_throw_out_of_memory();
    return static_cast<T*>(dn2cpp_alloc_atomic(static_cast<size_t>(slots) * sizeof(T)));
}

static void dn2cpp_sb_reserve_chunks(Dn2CppStringBuilder* sb, int32_t extra = 1)
{
    if (extra <= sb->previousSlots - sb->previousCount)
        return;
    if (extra > INT32_MAX - sb->previousCount)
        dn2cpp_throw_out_of_memory();
    int32_t growth = std::min(std::max(4, sb->previousCount), INT32_MAX - sb->previousCount);
    int32_t slots = sb->previousCount + std::max(growth, extra);
    auto* chunks = dn2cpp_sb_allocate_records<Dn2CppSbChunk>(slots);
    if (sb->previousCount != 0)
        std::memcpy(chunks, sb->previousChunks, static_cast<size_t>(sb->previousCount) * sizeof(*chunks));
    dn2cpp_gc_store_ref(&sb->previousChunks, chunks);
    sb->previousSlots = slots;
}

static thread_local Dn2CppSbFormatScope* t_sb_format_scope = nullptr;

char16_t* Dn2CppSbFormatScope::borrow(Dn2CppStringBuilder* sb)
{
    if (builder == nullptr)
    {
        previous = t_sb_format_scope;
        t_sb_format_scope = this;
    }
    builder = sb;
    buffer = sb->buf;
    start = sb->length;
    available = sb->capacity - start;
    retained = false;
    return buffer + start;
}

void Dn2CppSbFormatScope::commit(Dn2CppStringBuilder* sb, int32_t newLength)
{
    if (newLength < dn2cpp_sb_chunk_start(sb, sb->previousCount) || newLength > sb->capacity)
        dn2cpp_throw_sr0(&dn2cpp_argument_out_of_range_exception_type, DN2CPP_SR_CONCURRENT_OPERATIONS);
    int32_t written = newLength - sb->length;
    if (retained && builder == sb && buffer != sb->buf && written > 0 && written <= available && start <= sb->length - written)
        std::memcpy(sb->buf + start, buffer + start, static_cast<size_t>(written) * sizeof(char16_t));
    sb->length = newLength;
}

Dn2CppSbFormatScope::~Dn2CppSbFormatScope()
{
    if (builder != nullptr)
        t_sb_format_scope = previous;
}

static char16_t* dn2cpp_sb_buffer(int32_t capacity, int32_t length = 0)
{
    static char16_t empty;
    if (capacity == 0)
        return &empty;
    auto* buffer = static_cast<char16_t*>(dn2cpp_alloc_atomic(static_cast<size_t>(capacity) * sizeof(char16_t)));
    // TryFormat can observe the unused tail through RemainingCurrentChunk.
    std::fill(buffer + length, buffer + capacity, char16_t{});
    return buffer;
}

// A removal can make any earlier chunk the first one. Clear reuses that
// chunk's capacity without allocating, even after an explicit Capacity shrink.
static int32_t dn2cpp_sb_required_buffer_size(const Dn2CppStringBuilder* sb, int32_t size)
{
    if (size < sb->bufferSize)
        for (int32_t i = 0; i < sb->previousCount; ++i)
            size = std::max(size, sb->previousChunks[i].capacity);
    return size;
}

static void dn2cpp_sb_resize_buffer(Dn2CppStringBuilder* sb, int32_t size)
{
    auto* buf = dn2cpp_sb_buffer(size, sb->length);
    if (sb->length != 0)
        std::memcpy(buf, sb->buf, static_cast<size_t>(sb->length) * sizeof(char16_t));
    dn2cpp_gc_store_ref(&sb->buf, buf);
    sb->bufferSize = size;
}

// CLR inserts can raise the reported Capacity by one. Reserve storage
// geometrically so that repeated inserts need not recopy the whole buffer.
static void dn2cpp_sb_grow(Dn2CppStringBuilder* sb, int32_t capacity, int32_t newChunkCapacity = 0)
{
    int32_t size = std::max(capacity, newChunkCapacity);
    if (size > sb->bufferSize)
    {
        int32_t extra = std::min(sb->bufferSize, INT32_MAX - sb->bufferSize);
        int32_t reserve = std::min(sb->maxCapacity, sb->bufferSize + extra);
        dn2cpp_sb_resize_buffer(sb, std::max(size, reserve));
    }
    sb->capacity = capacity;
}

static void dn2cpp_sb_ensure(Dn2CppStringBuilder* sb, int32_t needed,
                             const char* param = "valueCount", const char* message = DN2CPP_SR_LENGTH_GREATER_THAN_CAPACITY,
                             const char16_t* chars = nullptr, char16_t fill = 0)
{
    if (needed <= sb->capacity - sb->length)
        return;
    if (needed > sb->maxCapacity - sb->length)
        dn2cpp_throw_argument_out_of_range_param(message, param);
    // The CLR limits requested length on expansion. Spare space in the new
    // chunk can exceed MaxCapacity and can subsequently accept small appends.
    int32_t growth = std::max(needed - (sb->capacity - sb->length), std::min(sb->capacity, 8000));
    if (growth > INT32_MAX - sb->capacity)
        dn2cpp_throw_out_of_memory();
    char16_t* oldBuffer = sb->buf;
    int32_t available = sb->capacity - sb->length;
    int32_t oldEnd = sb->capacity;
    int32_t oldSize = oldEnd - dn2cpp_sb_chunk_start(sb, sb->previousCount);
    if (oldSize != 0)
        dn2cpp_sb_reserve_chunks(sb);
    dn2cpp_sb_grow(sb, sb->capacity + growth);
    if (oldSize != 0)
        sb->previousChunks[sb->previousCount++] = {oldEnd, oldSize};
    // The CLR fills the old chunk before linking a new one. A formatter
    // holding the old span can still read and write those characters.
    for (auto* scope = t_sb_format_scope; scope != nullptr; scope = scope->previous)
    {
        if (scope->builder != sb || scope->buffer != oldBuffer)
            continue;
        scope->retained = true;
        if (available != 0 && oldBuffer != sb->buf)
        {
            if (chars != nullptr)
                std::memmove(oldBuffer + sb->length, chars, static_cast<size_t>(available) * sizeof(char16_t));
            else
                std::fill_n(oldBuffer + sb->length, available, fill);
            available = 0;
        }
    }
}

Dn2CppStringBuilder* dn2cpp_sb_new_bounded(int32_t capacity, int32_t maxCapacity)
{
    if (capacity > maxCapacity)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_CAPACITY, "capacity");
    if (maxCapacity <= 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE_NON_ZERO, "maxCapacity", maxCapacity);
    if (capacity < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "capacity", capacity);
    auto* sb = static_cast<Dn2CppStringBuilder*>(dn2cpp_alloc(sizeof(Dn2CppStringBuilder)));
    sb->type = &dn2cpp_stringbuilder_type;
    sb->length = 0;
    sb->previousChunks = nullptr;
    sb->previousCount = 0;
    sb->previousSlots = 0;
    sb->maxCapacity = maxCapacity;
    sb->capacity = capacity == 0 ? std::min(16, maxCapacity) : capacity;
    dn2cpp_sb_resize_buffer(sb, sb->capacity);
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_new_cap(int32_t capacity)
{
    return dn2cpp_sb_new_bounded(capacity, INT32_MAX);
}

Dn2CppStringBuilder* dn2cpp_sb_new()
{
    return dn2cpp_sb_new_cap(16);
}

Dn2CppStringBuilder* dn2cpp_sb_append_str(Dn2CppStringBuilder* sb, Dn2CppString* s)
{
    if (s != nullptr)
        dn2cpp_sb_append_chars(sb, s->chars, s->length);
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_append_str_range(Dn2CppStringBuilder* sb, Dn2CppString* value,
                                            int32_t startIndex, int32_t count)
{
    if (startIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", startIndex);
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "count", count);
    if (value == nullptr)
    {
        if (startIndex == 0 && count == 0)
            return sb;
        dn2cpp_throw_argument_null_param("value");
    }
    if (count == 0)
        return sb;
    if (startIndex > value->length - count)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "startIndex");
    return dn2cpp_sb_append_chars(sb, value->chars + startIndex, count);
}

Dn2CppStringBuilder* dn2cpp_sb_new_str_range(Dn2CppString* value, int32_t startIndex, int32_t length, int32_t capacity)
{
    if (capacity < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "capacity", capacity);
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length", length);
    if (startIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", startIndex);
    if (startIndex > (value == nullptr ? 0 : value->length) - length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_LENGTH, "length");
    auto* sb = dn2cpp_sb_new_cap(std::max(capacity == 0 ? 16 : capacity, length));
    if (length != 0)
        dn2cpp_sb_append_chars(sb, value->chars + startIndex, length);
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_new_str_cap(Dn2CppString* s, int32_t capacity)
{
    return dn2cpp_sb_new_str_range(s, 0, s == nullptr ? 0 : s->length, capacity);
}

Dn2CppStringBuilder* dn2cpp_sb_new_str(Dn2CppString* s)
{
    return dn2cpp_sb_new_str_cap(s, 16);
}

Dn2CppStringBuilder* dn2cpp_sb_move_chunks(Dn2CppStringBuilder* source)
{
    if (source == nullptr)
        dn2cpp_throw_argument_null_param("source");
    auto* moved = static_cast<Dn2CppStringBuilder*>(dn2cpp_alloc(sizeof(Dn2CppStringBuilder)));
    moved->type = &dn2cpp_stringbuilder_type;
    moved->length = source->length;
    moved->capacity = source->capacity;
    moved->bufferSize = source->bufferSize;
    moved->maxCapacity = source->maxCapacity;
    dn2cpp_gc_store_ref(&moved->buf, source->buf);
    dn2cpp_gc_store_ref(&moved->previousChunks, source->previousChunks);
    moved->previousCount = source->previousCount;
    moved->previousSlots = source->previousSlots;
    source->length = 0;
    source->capacity = 0;
    source->bufferSize = 0;
    source->previousCount = 0;
    source->previousSlots = 0;
    dn2cpp_gc_store_ref(&source->previousChunks, static_cast<Dn2CppSbChunk*>(nullptr));
    dn2cpp_gc_store_ref(&source->buf, dn2cpp_sb_buffer(0));
    return moved;
}

Dn2CppStringBuilder* dn2cpp_sb_append_char(Dn2CppStringBuilder* sb, char16_t c)
{
    if (sb->length == sb->capacity)
        dn2cpp_sb_ensure(sb, 1, "requiredLength", DN2CPP_SR_SMALL_CAPACITY);
    sb->buf[sb->length++] = c;
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_append_uint(Dn2CppStringBuilder* sb, uint64_t v)
{
    char16_t text[20];
    char16_t* end = text + 20;
    char16_t* start = dn2cpp_write_decimal(end, v);
    return dn2cpp_sb_append_chars(sb, start, static_cast<int32_t>(end - start));
}

Dn2CppStringBuilder* dn2cpp_sb_append_int(Dn2CppStringBuilder* sb, int64_t v)
{
    if (v >= 0)
        return dn2cpp_sb_append_uint(sb, static_cast<uint64_t>(v));
    int32_t written;
    if (!dn2cpp_try_format_int_c(v, 8, nullptr, sb->buf + sb->length, sb->capacity - sb->length, &written, nullptr))
        return dn2cpp_sb_append_str(sb, dn2cpp_format_int(v, 8, nullptr)); // one append, for Capacity
    sb->length += written;
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_append_repeat(Dn2CppStringBuilder* sb, char16_t value, int32_t repeatCount)
{
    if (repeatCount < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "repeatCount", repeatCount);
    dn2cpp_sb_ensure(sb, repeatCount, "repeatCount", DN2CPP_SR_LENGTH_GREATER_THAN_CAPACITY, nullptr, value);
    std::fill_n(sb->buf + sb->length, repeatCount, value);
    sb->length += repeatCount;
    return sb;
}

// Environment.NewLine: "\r\n" on Windows, "\n" elsewhere — same convention as
// the Console.WriteLine terminator (dn2cpp_write_newline in dn2cpp_runtime.cpp),
// kept as its own small helper here since StringBuilder's buffer is char16_t
// (not a std::FILE*) and a bare append_char('\n') cannot express a 2-char
// terminator.
Dn2CppStringBuilder* dn2cpp_sb_append_newline(Dn2CppStringBuilder* sb)
{
#ifdef _WIN32
    return dn2cpp_sb_append_chars(sb, u"\r\n", 2);
#else
    return dn2cpp_sb_append_chars(sb, u"\n", 1);
#endif
}

Dn2CppString* dn2cpp_sb_tostring(Dn2CppStringBuilder* sb)
{
    char16_t* dst;
    Dn2CppString* s = dn2cpp_string_alloc(&dst, sb->length);
    dn2cpp_copy_chars(dst, sb->buf, sb->length);
    return s; // no reset: ToString may be called repeatedly
}

int32_t dn2cpp_sb_capacity(Dn2CppStringBuilder* sb)
{
    return sb->capacity;
}

void dn2cpp_sb_set_capacity(Dn2CppStringBuilder* sb, int32_t value)
{
    if (value < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "value", value);
    if (value > sb->maxCapacity)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_CAPACITY, "value");
    if (value < sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_SMALL_CAPACITY, "value");
    if (sb->capacity != value)
    {
        dn2cpp_sb_resize_buffer(sb, dn2cpp_sb_required_buffer_size(sb, value));
        sb->capacity = value;
    }
}

bool dn2cpp_sb_equals_chars(Dn2CppStringBuilder* sb, const char16_t* data, int32_t length)
{
    return sb->length == length && (length == 0 || std::memcmp(sb->buf, data,
        static_cast<size_t>(length) * sizeof(char16_t)) == 0);
}

bool dn2cpp_sb_equals(Dn2CppStringBuilder* sb, Dn2CppStringBuilder* other)
{
    return other != nullptr && dn2cpp_sb_equals_chars(sb, other->buf, other->length);
}

void dn2cpp_sb_copy_to(Dn2CppStringBuilder* sb, int32_t sourceIndex, Dn2CppArrayN* dest,
                       int32_t destinationIndex, int32_t count)
{
    if (dest == nullptr)
        dn2cpp_throw_argument_null_param("destination");
    // Destination bounds precede the count's sign and the source window. The
    // subtraction wraps like .NET's unchecked room calculation.
    if (destinationIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "destinationIndex",
            destinationIndex);
    int32_t room = static_cast<int32_t>(static_cast<uint32_t>(dest->length) - static_cast<uint32_t>(count));
    if (destinationIndex > room)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_OFFSET_OUT);
    if (destinationIndex > dest->length)
        dn2cpp_throw_argument_out_of_range();
    dn2cpp_sb_copy_to_span(sb, sourceIndex, reinterpret_cast<char16_t*>(dest->data) + destinationIndex,
        dest->length - destinationIndex, count);
}

void dn2cpp_sb_copy_to_span(Dn2CppStringBuilder* sb, int32_t sourceIndex, char16_t* dest,
                            int32_t destLength, int32_t count)
{
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "count", count);
    if (static_cast<uint32_t>(sourceIndex) > static_cast<uint32_t>(sb->length))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "sourceIndex");
    if (sourceIndex > sb->length - count)
        dn2cpp_throw_sr0(&dn2cpp_argument_exception_type, DN2CPP_SR_LONGER_THAN_SRC_STRING);
    if (count > destLength)
        dn2cpp_throw_argument_param(DN2CPP_SR_DESTINATION_TOO_SHORT, "destination");
    if (count != 0)
        std::memmove(dest, sb->buf + sourceIndex, static_cast<size_t>(count) * sizeof(char16_t));
}

// CoreLib retains up to 120% of the old length on truncation, bounded by
// Capacity and with the last chunk's array size as a floor.
static int32_t dn2cpp_sb_preserved_capacity(const Dn2CppStringBuilder* sb)
{
    int32_t tailCapacity = sb->capacity - dn2cpp_sb_chunk_start(sb, sb->previousCount);
    int32_t scaled = static_cast<int32_t>(static_cast<uint32_t>(sb->length) * 6u) / 5;
    return std::min(sb->capacity, std::max(scaled, tailCapacity));
}

Dn2CppStringBuilder* dn2cpp_sb_clear(Dn2CppStringBuilder* sb)
{
    if (sb->previousCount != 0)
    {
        sb->capacity = std::max(dn2cpp_sb_preserved_capacity(sb), sb->previousChunks[0].capacity);
        sb->previousCount = 0;
    }
    sb->length = 0;
    return sb;
}

// Insert checks the requested length against MaxCapacity even when the current
// chunk has spare room from an earlier expansion.
static void dn2cpp_sb_make_room(Dn2CppStringBuilder* sb, int32_t index, int32_t count)
{
    if (count > sb->maxCapacity - sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_SMALL_CAPACITY, "requiredLength");
    int32_t chunk = dn2cpp_sb_find_chunk(sb, index);
    int32_t start = dn2cpp_sb_chunk_start(sb, chunk);
    bool tail = chunk == sb->previousCount;
    int32_t used = (tail ? sb->length : sb->previousChunks[chunk].end) - start;
    int32_t capacity = tail ? sb->capacity - start : sb->previousChunks[chunk].capacity;
    bool split = used > 32 || count > capacity - used;
    if (split || !tail)
    {
        if (count > INT32_MAX - sb->capacity)
            dn2cpp_throw_out_of_memory();
        if (split)
            dn2cpp_sb_reserve_chunks(sb);
        int32_t newChunkCapacity = split ? std::max(count, 16) : 0;
        dn2cpp_sb_grow(sb, sb->capacity + count, newChunkCapacity);
        if (split)
        {
            auto* chunks = sb->previousChunks;
            std::memmove(chunks + chunk + 1, chunks + chunk,
                         static_cast<size_t>(sb->previousCount - chunk) * sizeof(*chunks));
            chunks[chunk++] = {start + count, newChunkCapacity};
            ++sb->previousCount;
        }
        for (int32_t i = chunk; i < sb->previousCount; ++i)
            sb->previousChunks[i].end += count;
    }
    std::memmove(sb->buf + index + count, sb->buf + index,
                 static_cast<size_t>(sb->length - index) * sizeof(char16_t));
    sb->length += count;
}

Dn2CppStringBuilder* dn2cpp_sb_insert_chars(Dn2CppStringBuilder* sb, int32_t index, const char16_t* chars, int32_t length)
{
    if (index < 0 || index > sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "index");
    if (length != 0)
    {
        dn2cpp_sb_make_room(sb, index, length);
        std::memcpy(sb->buf + index, chars, static_cast<size_t>(length) * sizeof(char16_t));
    }
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_insert_str(Dn2CppStringBuilder* sb, int32_t index, Dn2CppString* value)
{
    return dn2cpp_sb_insert_chars(sb, index, value == nullptr ? nullptr : value->chars,
        value == nullptr ? 0 : value->length);
}

Dn2CppStringBuilder* dn2cpp_sb_insert_char(Dn2CppStringBuilder* sb, int32_t index, char16_t c)
{
    return dn2cpp_sb_insert_chars(sb, index, &c, 1);
}

// The length's sign precedes the start's; a source overrun names length.
Dn2CppStringBuilder* dn2cpp_sb_remove(Dn2CppStringBuilder* sb, int32_t start, int32_t count)
{
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length", count);
    if (start < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", start);
    if (count > sb->length - start)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "length");
    if (count == sb->length)
        return dn2cpp_sb_clear(sb);
    if (count == 0)
        return sb;
    int32_t first = dn2cpp_sb_find_chunk(sb, start);
    if (first < sb->previousCount)
    {
        int32_t oldTail = dn2cpp_sb_chunk_start(sb, sb->previousCount);
        int32_t last = dn2cpp_sb_find_chunk(sb, start + count);
        int32_t remaining = first;
        if (first != last)
        {
            if (dn2cpp_sb_chunk_start(sb, first) < start)
                sb->previousChunks[remaining++].end = start;
            std::memmove(sb->previousChunks + remaining, sb->previousChunks + last,
                         static_cast<size_t>(sb->previousCount - last) * sizeof(Dn2CppSbChunk));
            sb->previousCount -= last - remaining;
        }
        for (int32_t i = remaining; i < sb->previousCount; ++i)
            sb->previousChunks[i].end -= count;
        sb->capacity -= oldTail - dn2cpp_sb_chunk_start(sb, sb->previousCount);
    }
    std::memmove(sb->buf + start, sb->buf + start + count,
                 static_cast<size_t>(sb->length - start - count) * sizeof(char16_t));
    sb->length -= count;
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_replace_char(Dn2CppStringBuilder* sb, char16_t oldc, char16_t newc)
{
    for (int32_t i = 0; i < sb->length; i++)
        if (sb->buf[i] == oldc)
            sb->buf[i] = newc;
    return sb;
}

// Replace every (non-overlapping, left-to-right) occurrence of `oldValue` with
// `newValue` whose match lies fully inside [startIndex, startIndex + count)
// (probe-confirmed: a match crossing the range end is left alone). Rebuilds into
// a fresh buffer since the two lengths can differ. null/empty oldValue throws
// like the BCL (ArgumentNull/ArgumentException, checked before the range).
Dn2CppStringBuilder* dn2cpp_sb_replace_str_range(Dn2CppStringBuilder* sb, Dn2CppString* oldValue,
                                                 Dn2CppString* newValue, int32_t startIndex, int32_t count)
{
    if (oldValue == nullptr)
        dn2cpp_throw_argument_null_param("oldValue");
    if (oldValue->length == 0)
        dn2cpp_throw_argument_text(&dn2cpp_argument_exception_type,
            dn2cpp_sr_text(DN2CPP_SR_EMPTY_STRING), "oldValue");
    return dn2cpp_sb_replace_chars(sb, oldValue->chars, oldValue->length,
        newValue == nullptr ? nullptr : newValue->chars, newValue == nullptr ? 0 : newValue->length, startIndex, count);
}

struct Dn2CppSbReplacementGroup
{
    int32_t matches;
    int32_t lastEnd;
};

// CoreLib applies the matches starting in each chunk together. Expansion inserts
// one chunk before it; compaction removes one interval ending at its last match.
static int32_t dn2cpp_sb_replace_chunk_layout(Dn2CppStringBuilder* sb, const Dn2CppSbReplacementGroup* groups,
                                             int32_t difference, int32_t delta)
{
    int32_t count = sb->previousCount;
    if (delta > 0)
    {
        int32_t inserts = 0;
        for (int32_t i = 0; i <= count; ++i)
            if (groups[i].matches != 0)
                ++inserts;
        dn2cpp_sb_reserve_chunks(sb, inserts);
        int32_t output = count + inserts;
        int32_t shift = delta;
        for (int32_t i = count; i >= 0; --i)
        {
            if (i < count)
            {
                auto chunk = sb->previousChunks[i];
                sb->previousChunks[--output] = {chunk.end + shift, chunk.capacity};
            }
            int32_t added = groups[i].matches * difference;
            if (added != 0)
            {
                sb->previousChunks[--output] = {dn2cpp_sb_chunk_start(sb, i) + shift, std::max(16, added)};
                shift -= added;
            }
        }
        sb->previousCount += inserts;
        return sb->capacity + delta;
    }

    int32_t tailCapacity = sb->capacity - dn2cpp_sb_chunk_start(sb, count);
    int32_t kept = 0, group = 0, removed = 0;
    for (int32_t i = 0; i < count; ++i)
    {
        auto chunk = sb->previousChunks[i];
        while (group <= count && (groups[group].matches == 0 || groups[group].lastEnd <= chunk.end))
        {
            removed -= groups[group].matches * difference;
            ++group;
        }
        int32_t end = chunk.end - removed;
        if (group <= count)
        {
            int32_t removalStart = groups[group].lastEnd + groups[group].matches * difference;
            if (removalStart < chunk.end)
                end -= chunk.end - removalStart;
        }
        if (end > dn2cpp_sb_chunk_start(sb, kept))
            sb->previousChunks[kept++] = {end, chunk.capacity};
    }
    sb->previousCount = kept;
    return dn2cpp_sb_chunk_start(sb, kept) + tailCapacity;
}

Dn2CppStringBuilder* dn2cpp_sb_replace_chars(Dn2CppStringBuilder* sb, const char16_t* oldValue, int32_t oldLength,
    const char16_t* newValue, int32_t newLength, int32_t startIndex, int32_t count)
{
    if (static_cast<uint32_t>(startIndex) > static_cast<uint32_t>(sb->length))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "startIndex");
    if (count < 0 || count > sb->length - startIndex)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "count");
    if (oldLength == 0)
        dn2cpp_throw_argument_param(DN2CPP_SR_EMPTY_SPAN, "oldValue");
    int32_t lastMatch = startIndex + count - oldLength;
    size_t obytes = static_cast<size_t>(oldLength) * sizeof(char16_t);
    int32_t occ = 0;
    for (int32_t i = startIndex; i <= lastMatch; )
    {
        if (std::memcmp(sb->buf + i, oldValue, obytes) == 0)
        {
            occ++;
            i += oldLength;
        }
        else
        {
            i++;
        }
    }
    if (occ == 0)
        return sb;
    int64_t delta = static_cast<int64_t>(occ) * (newLength - oldLength);
    if (delta > INT32_MAX)
        dn2cpp_throw_out_of_memory();
    if (delta > 0 && delta > sb->maxCapacity - sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_SMALL_CAPACITY, "requiredLength");
    if (delta > INT32_MAX - sb->capacity)
        dn2cpp_throw_out_of_memory();
    int32_t capacity = sb->capacity + (delta > 0 ? static_cast<int32_t>(delta) : 0);
    int32_t bufferSize = dn2cpp_sb_required_buffer_size(sb, delta > 0 ? std::max(capacity, 16) : capacity);
    auto* dst = dn2cpp_sb_buffer(bufferSize, sb->length + static_cast<int32_t>(delta));
    Dn2CppSbReplacementGroup single{};
    auto* groups = &single;
    if (delta != 0 && sb->previousCount != 0)
    {
        if (sb->previousCount == INT32_MAX)
            dn2cpp_throw_out_of_memory();
        groups = dn2cpp_sb_allocate_records<Dn2CppSbReplacementGroup>(sb->previousCount + 1);
        std::fill_n(groups, sb->previousCount + 1, Dn2CppSbReplacementGroup{});
    }
    int32_t chunk = 0;
    int32_t w = 0;
    for (int32_t i = 0; i < sb->length; )
    {
        if (i >= startIndex && i <= lastMatch && std::memcmp(sb->buf + i, oldValue, obytes) == 0)
        {
            if (delta != 0)
            {
                while (chunk < sb->previousCount && i >= sb->previousChunks[chunk].end)
                    ++chunk;
                ++groups[chunk].matches;
                groups[chunk].lastEnd = i + oldLength;
            }
            if (newLength > 0)
            {
                std::memcpy(dst + w, newValue, static_cast<size_t>(newLength) * sizeof(char16_t));
                w += newLength;
            }
            i += oldLength;
        }
        else
        {
            dst[w++] = sb->buf[i++];
        }
    }
    int32_t reported = delta == 0 ? sb->capacity :
        dn2cpp_sb_replace_chunk_layout(sb, groups, newLength - oldLength, static_cast<int32_t>(delta));
    dn2cpp_gc_store_ref(&sb->buf, dst);
    sb->length = w;
    sb->capacity = reported;
    sb->bufferSize = bufferSize;
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_replace_str(Dn2CppStringBuilder* sb, Dn2CppString* oldValue, Dn2CppString* newValue)
{
    return dn2cpp_sb_replace_str_range(sb, oldValue, newValue, 0, sb->length);
}

// Replace(char, char, startIndex, count): substitute within the range only.
Dn2CppStringBuilder* dn2cpp_sb_replace_char_range(Dn2CppStringBuilder* sb, char16_t oldc, char16_t newc,
                                                  int32_t startIndex, int32_t count)
{
    if (static_cast<uint32_t>(startIndex) > static_cast<uint32_t>(sb->length))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "startIndex");
    if (count < 0 || count > sb->length - startIndex)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "count");
    for (int32_t i = startIndex; i < startIndex + count; i++)
        if (sb->buf[i] == oldc)
            sb->buf[i] = newc;
    return sb;
}

Dn2CppStringBuilder* dn2cpp_sb_append_chars(Dn2CppStringBuilder* sb, const char16_t* chars, int32_t count)
{
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "valueCount", count);
    if (count == 0)
        return sb;
    if (chars == nullptr)
    {
        // The CLR fills spare space before expanding. With no spare space it
        // expands first, so Capacity changes even though the null read fails.
        if (sb->length == sb->capacity)
            dn2cpp_sb_ensure(sb, count);
        else if (count > std::max(sb->capacity, sb->maxCapacity) - sb->length)
            dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_LENGTH_GREATER_THAN_CAPACITY, "valueCount");
        dn2cpp_throw_null_reference();
    }
    if (count > sb->capacity - sb->length)
        dn2cpp_sb_ensure(sb, count, "valueCount", DN2CPP_SR_LENGTH_GREATER_THAN_CAPACITY, chars);
    dn2cpp_copy_chars(sb->buf + sb->length, chars, count);
    sb->length += count;
    return sb;
}

// Append validates slice signs before a null array.
Dn2CppStringBuilder* dn2cpp_sb_append_char_arr(Dn2CppStringBuilder* sb, Dn2CppArrayN* arr,
                                               int32_t startIndex, int32_t charCount)
{
    if (startIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", startIndex);
    if (charCount < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "charCount", charCount);
    if (arr == nullptr)
    {
        if (startIndex == 0 && charCount == 0)
            return sb;
        dn2cpp_throw_argument_null_param("value");
    }
    if (charCount > arr->length - startIndex)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "charCount");
    return dn2cpp_sb_append_chars(sb, reinterpret_cast<const char16_t*>(arr->data) + startIndex, charCount);
}

// Insert validates the index and a null array before slice signs.
Dn2CppStringBuilder* dn2cpp_sb_insert_char_arr(Dn2CppStringBuilder* sb, int32_t index, Dn2CppArrayN* arr,
                                               int32_t startIndex, int32_t charCount)
{
    if (index < 0 || index > sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "index");
    if (arr == nullptr)
    {
        if (startIndex == 0 && charCount == 0)
            return sb;
        dn2cpp_throw_argument_null_param("value");
    }
    if (startIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", startIndex);
    if (charCount < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "charCount", charCount);
    if (startIndex > arr->length - charCount)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "startIndex");
    return dn2cpp_sb_insert_chars(sb, index, reinterpret_cast<const char16_t*>(arr->data) + startIndex, charCount);
}

Dn2CppStringBuilder* dn2cpp_sb_append_sb(Dn2CppStringBuilder* sb, Dn2CppStringBuilder* value)
{
    return value == nullptr ? sb : dn2cpp_sb_append_sb_range(sb, value, 0, value->length);
}

// Append(StringBuilder, startIndex, count). .NET validates the signs before the
// null value (null is then valid only as the (null, 0, 0) no-op).
Dn2CppStringBuilder* dn2cpp_sb_append_sb_range(Dn2CppStringBuilder* sb, Dn2CppStringBuilder* value,
                                               int32_t startIndex, int32_t count)
{
    if (startIndex < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", startIndex);
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "count", count);
    if (value == nullptr)
    {
        if (startIndex == 0 && count == 0)
            return sb;
        dn2cpp_throw_argument_null_param("value");
    }
    if (count == 0)
        return sb;
    if (count > value->length - startIndex)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "startIndex");
    // Self-append follows the string overload. An independent builder checks
    // MaxCapacity before copying even when the last chunk still has space.
    if (sb != value && count > sb->maxCapacity - sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_CAPACITY, "Capacity");
    return dn2cpp_sb_append_chars(sb, value->buf + startIndex, count);
}

// Insert(index, value, count): `count` repetitions of `value` at `index`.
// count is validated before the index; a null/empty value or count 0 is a
// no-op (after both validations, probe-confirmed).
Dn2CppStringBuilder* dn2cpp_sb_insert_str_count(Dn2CppStringBuilder* sb, int32_t index,
                                                Dn2CppString* value, int32_t count)
{
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "count", count);
    if (index < 0 || index > sb->length)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS_OR_EQUAL, "index");
    if (value == nullptr || value->length == 0 || count == 0)
        return sb;
    // Real .NET raises a CATCHABLE OutOfMemoryException here, not the
    // ArgumentOutOfRangeException of the two guards above: StringBuilder.Insert
    // computes value.Length * count and calls the OOM throw helper on overflow.
    // It is an overflow, not an allocation failure — nothing has been asked of
    // the allocator yet — which is why this one can be a managed throw while
    // dn2cpp_gc.cpp's allocation failures cannot (minting the exception object
    // needs the allocator that just refused).
    int64_t total64 = static_cast<int64_t>(value->length) * count;
    if (total64 > sb->maxCapacity - sb->length)
        dn2cpp_throw_out_of_memory();
    int32_t total = static_cast<int32_t>(total64);
    dn2cpp_sb_make_room(sb, index, total);
    for (int32_t k = 0; k < count; k++)
        std::memcpy(sb->buf + index + k * value->length, value->chars,
                    static_cast<size_t>(value->length) * sizeof(char16_t));
    return sb;
}

// Length setter: truncate, or grow zero-('\0')-padded. A shrink-then-regrow
// yields zeros too (probe-confirmed), which the grow-path memset provides
// since the shrink leaves the old content in place.
void dn2cpp_sb_set_length(Dn2CppStringBuilder* sb, int32_t value)
{
    if (value < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "value", value);
    if (value > sb->maxCapacity)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_SMALL_CAPACITY, "value");
    if (value == 0)
    {
        dn2cpp_sb_clear(sb);
        return;
    }
    if (value > sb->length)
    {
        dn2cpp_sb_ensure(sb, value - sb->length);
        std::memset(sb->buf + sb->length, 0,
                    static_cast<size_t>(value - sb->length) * sizeof(char16_t));
    }
    else if (value < dn2cpp_sb_chunk_start(sb, sb->previousCount))
    {
        int32_t chunk = dn2cpp_sb_find_chunk(sb, value);
        int32_t start = dn2cpp_sb_chunk_start(sb, chunk);
        if (sb->previousChunks[chunk].capacity > INT32_MAX - start)
            dn2cpp_throw_out_of_memory();
        int32_t capacity = std::max(dn2cpp_sb_preserved_capacity(sb), start + sb->previousChunks[chunk].capacity);
        dn2cpp_sb_grow(sb, capacity);
        sb->previousCount = chunk;
    }
    sb->length = value;
}

// The indexer: the getter throws IndexOutOfRangeException, the setter
// ArgumentOutOfRangeException (asymmetric in .NET, probe-confirmed).
char16_t dn2cpp_sb_get_char(Dn2CppStringBuilder* sb, int32_t index)
{
    if (static_cast<uint32_t>(index) >= static_cast<uint32_t>(sb->length))
        dn2cpp_throw_index_out_of_range();
    return sb->buf[index];
}

void dn2cpp_sb_set_char(Dn2CppStringBuilder* sb, int32_t index, char16_t value)
{
    if (static_cast<uint32_t>(index) >= static_cast<uint32_t>(sb->length))
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_INDEX_MUST_BE_LESS, "index");
    sb->buf[index] = value;
}

// EnsureCapacity: grow-only, to EXACTLY the requested capacity (probe: 16 ->
// EnsureCapacity(17) reports 17, not a doubling), returning the new capacity.
int32_t dn2cpp_sb_ensure_capacity(Dn2CppStringBuilder* sb, int32_t capacity)
{
    if (capacity < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "capacity", capacity);
    if (capacity > sb->capacity)
        dn2cpp_sb_set_capacity(sb, capacity);
    return sb->capacity;
}
