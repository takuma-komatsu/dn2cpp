// dn2cpp_string_core.cpp — System.String storage and content primitives:
// Dn2CppString allocation and construction (interned ldstr literals, the
// extern `new string(...)` ctors, string.Create), the raw UTF-8 <-> UTF-16
// transcode cores shared with the POSIX ANSI PAL seam, the ANSI code-page
// codec entry points, the span-concat lowerings Roslyn emits for
// char-in-concat, and the ordinal content equality/hash.
#include "dn2cpp_core.h"
#include "dn2cpp_utf8_internal.h"
#include "platform/dn2cpp_pal.h" // ANSI code-page codec (P/Invoke Ansi marshalling)

#include <cstdint>
#include <cstring>
#include <limits>

void dn2cpp_validate_string_shape(Dn2CppString* s)
{
    if (s == nullptr)
        return;
    if (s->type != &dn2cpp_string_type)
        dn2cpp_fail("managed string has a non-string type");
    if (s->length < 0)
        dn2cpp_fail("managed string has a negative length");
    if (s->length != 0 && s->chars == nullptr)
        dn2cpp_fail("managed string has no character buffer");
}

int32_t dn2cpp_string_checked_length(int64_t length)
{
    if (length < 0)
        dn2cpp_fail("managed string result has a negative length");
    if (length > std::numeric_limits<int32_t>::max())
        dn2cpp_throw_out_of_memory();
    return static_cast<int32_t>(length);
}

Dn2CppString* dn2cpp_string_literal(const char16_t* chars, int32_t length)
{
    // Every ldstr literal is interned, matching .NET. The empty literal is also
    // emitted inline at call sites (Join/Concat lowerings), so it gets a cached
    // instance instead of a pool probe per call.
    if (length == 0)
    {
        static Dn2CppString* const empty = [] {
            auto* s = static_cast<Dn2CppString*>(dn2cpp_alloc(sizeof(Dn2CppString)));
            s->type = &dn2cpp_string_type;
            s->length = static_cast<Dn2CppLength>(0);
            s->chars = u"";
            return dn2cpp_string_intern(s);
        }();
        return empty;
    }
    auto* s = static_cast<Dn2CppString*>(dn2cpp_alloc(sizeof(Dn2CppString)));
    s->type = &dn2cpp_string_type;
    s->length = static_cast<Dn2CppLength>(length);
    s->chars = chars; // literals point at .rodata; no copy
    return dn2cpp_string_intern(s);
}

// Allocates a UTF-16 string of `length` code units (NUL-terminated) as one block, the
// code units right behind the header. `chars` addresses the block itself, so the block
// is allocated atomically (unscanned); a `chars` repointed at other GC memory would not
// keep that memory alive. Atomic blocks are not zero-filled, so every caller must fill
// [0, length) itself; the under-filling callers below memset to match .NET's zeroed GC
// memory.
Dn2CppString* dn2cpp_string_alloc(char16_t** outBuf, int32_t length)
{
    if (length < 0)
        dn2cpp_fail("managed string allocator received a negative length");
    constexpr size_t kTerminator = 1;
    if (static_cast<size_t>(length) >
        (std::numeric_limits<size_t>::max() - sizeof(Dn2CppString)) / sizeof(char16_t) - kTerminator)
        dn2cpp_throw_out_of_memory();
    auto* s = static_cast<Dn2CppString*>(dn2cpp_alloc_atomic(
        sizeof(Dn2CppString) + (static_cast<size_t>(length) + kTerminator) * sizeof(char16_t)));
    char16_t* buf = reinterpret_cast<char16_t*>(s + 1);
    buf[length] = u'\0';
    s->type = &dn2cpp_string_type;
    s->length = static_cast<Dn2CppLength>(length);
    s->chars = buf;
    *outBuf = buf;
    return s;
}

// String.FastAllocateString(length): for callers that fill the buffer afterwards
// through GetRawStringData (Guid.ToString and friends), which may under-fill.
Dn2CppString* dn2cpp_string_fast_allocate(int32_t length)
{
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, length);
    memset(buf, 0, static_cast<size_t>(length) * sizeof(char16_t));
    return s;
}

// string.Create<TState>(length, state, action): hands back the buffer so the
// transpiled call can build the SpanAction's Span<char> over it. The action may
// leave slots untouched and must see '\0' there, as in .NET.
Dn2CppString* dn2cpp_string_create_buffer(int32_t length, char16_t** outBuf)
{
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_param(DN2CPP_SR_ARGUMENT_OUT_OF_RANGE, "length");
    Dn2CppString* s = dn2cpp_string_alloc(outBuf, length);
    std::memset(*outBuf, 0, static_cast<size_t>(length) * sizeof(char16_t));
    return s;
}

// Always copy, including empty sources: MemberwiseClone needs a distinct string.
Dn2CppString* dn2cpp_string_from_chars(const char16_t* chars, int32_t length)
{
    if (length < 0)
        dn2cpp_throw_argument_out_of_range();
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, length);
    dn2cpp_copy_chars(buf, chars, length);
    return s;
}

Dn2CppString* dn2cpp_string_from_charspan(const char16_t* chars, int32_t length)
{
    if (length == 0)
        return dn2cpp_string_literal(u"", 0);
    return dn2cpp_string_from_chars(chars, length);
}

Dn2CppString* dn2cpp_string_from_chararray(Dn2CppArrayN* value)
{
    if (value == nullptr || value->length == 0)
        return dn2cpp_string_literal(u"", 0);
    return dn2cpp_string_from_chars(reinterpret_cast<const char16_t*>(value->data), value->length);
}

// The array window is validated before forming an element pointer. Empty windows
// include the array's end and share String.Empty, without an element bounds check.
Dn2CppString* dn2cpp_string_from_chararray_slice(Dn2CppArrayN* value, int32_t start, int32_t length)
{
    if (value == nullptr)
        dn2cpp_throw_argument_null_param("value");
    if (start < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", start);
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length", length);
    int32_t room = value->length - length;
    if (start > room)
        dn2cpp_throw_argument_out_of_range_bound(DN2CPP_SR_MUST_BE_LESS_OR_EQUAL, "startIndex", start, room);
    if (length == 0)
        return dn2cpp_string_literal(u"", 0);
    return dn2cpp_string_from_chars(reinterpret_cast<const char16_t*>(value->data) + start, length);
}

// `new string(char* value)` — extern/VM-implemented in the real BCL, so there is
// no managed body to transpile. A null pointer yields Empty, not an exception.
Dn2CppString* dn2cpp_string_from_wcs(const char16_t* value)
{
    if (value == nullptr)
        return dn2cpp_string_from_chars(nullptr, 0);
    int32_t length = 0;
    while (value[length] != 0)
        length++;
    return dn2cpp_string_from_chars(value, length);
}

Dn2CppString* dn2cpp_string_from_mbs(const char* value)
{
    return dn2cpp_string_from_mbs_bytes(value, value == nullptr ? 0 : static_cast<int32_t>(std::strlen(value)));
}

Dn2CppString* dn2cpp_string_from_mbs_bytes(const char* bytes, int32_t length)
{
    if (length == 0)
        return dn2cpp_string_literal(u"", 0);
#ifdef _WIN32
    return dn2cpp_string_from_ansi(bytes, length);
#else
    return dn2cpp_string_decode_utf8(bytes, length);
#endif
}

const char* dn2cpp_string_mbs_slice(const char* value, int32_t start, int32_t length, bool explicitEncoding)
{
    // The encoding overload checks length first and delegates when its Encoding is null.
    if (explicitEncoding && length < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length", length);
    if (start < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "startIndex", start);
    if (length < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "length", length);
    if (value == nullptr)
    {
        if (length == 0)
            return nullptr;
        dn2cpp_throw_argument_null_param("value");
    }
    uintptr_t addr = reinterpret_cast<uintptr_t>(value);
    uintptr_t offset = addr + static_cast<uint32_t>(start);
    if (offset < addr)
        dn2cpp_throw_argument_out_of_range_param("ArgumentOutOfRange_PartialWCHAR",
                                                explicitEncoding ? "startIndex" : "value");
    return reinterpret_cast<const char*>(offset);
}

// `new string(char c, int count)` — a string of `count` copies of `c`.
Dn2CppString* dn2cpp_string_repeat_char(char16_t c, int32_t count)
{
    if (count < 0)
        dn2cpp_throw_argument_out_of_range_value(DN2CPP_SR_MUST_BE_NON_NEGATIVE, "count", count);
    if (count == 0)
        return dn2cpp_string_literal(u"", 0);
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, count);
    for (int32_t i = 0; i < count; i++)
        buf[i] = c;
    return s;
}

// Nonempty ToCharArray results are fresh; empty results share Array.Empty<char>().
// `ti` keeps both shapes tagged as the precise char[] type.
Dn2CppArrayN* dn2cpp_string_to_chararray(Dn2CppString* s, const Dn2CppTypeInfo* ti)
{
    if (s == nullptr)
        dn2cpp_throw_null_reference();
    if (s->length == 0)
        return dn2cpp_array_empty_n_atomic(ti, static_cast<int32_t>(sizeof(char16_t)));
    Dn2CppArrayN* arr = dn2cpp_newarr_n_uninit_t(s->length, static_cast<int32_t>(sizeof(char16_t)), ti);
    std::memcpy(arr->data, s->chars, static_cast<size_t>(s->length) * sizeof(char16_t));
    return arr;
}

// Concatenate N ReadOnlySpan<char> operands into a fresh string. Backs the span
// String.Concat overloads; a null/empty operand contributes nothing.
static Dn2CppString* dn2cpp_concat_spanchars(const char16_t* const* ptrs, const int32_t* lens, int count)
{
    int64_t total = 0;
    for (int i = 0; i < count; i++)
        if (lens[i] > 0) total += lens[i];
    int32_t resultLength = dn2cpp_string_checked_length(total);
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, resultLength);
    int32_t pos = 0;
    for (int i = 0; i < count; i++)
        if (lens[i] > 0 && ptrs[i] != nullptr)
        {
            dn2cpp_copy_chars(buf + pos, ptrs[i], lens[i]);
            pos += lens[i];
        }
    return s;
}

Dn2CppString* dn2cpp_string_concat_spanchars2(const char16_t* p0, int32_t n0, const char16_t* p1, int32_t n1)
{
    const char16_t* ptrs[2] = { p0, p1 };
    int32_t lens[2] = { n0, n1 };
    return dn2cpp_concat_spanchars(ptrs, lens, 2);
}

Dn2CppString* dn2cpp_string_concat_spanchars3(const char16_t* p0, int32_t n0, const char16_t* p1, int32_t n1, const char16_t* p2, int32_t n2)
{
    const char16_t* ptrs[3] = { p0, p1, p2 };
    int32_t lens[3] = { n0, n1, n2 };
    return dn2cpp_concat_spanchars(ptrs, lens, 3);
}

Dn2CppString* dn2cpp_string_concat_spanchars4(const char16_t* p0, int32_t n0, const char16_t* p1, int32_t n1, const char16_t* p2, int32_t n2, const char16_t* p3, int32_t n3)
{
    const char16_t* ptrs[4] = { p0, p1, p2, p3 };
    int32_t lens[4] = { n0, n1, n2, n3 };
    return dn2cpp_concat_spanchars(ptrs, lens, 4);
}

// CoreLib's internal five-span String.Concat overload: Path.JoinInternal's
// three-part join (first + "/" + second + "/" + third) binds to it.
Dn2CppString* dn2cpp_string_concat_spanchars5(const char16_t* p0, int32_t n0, const char16_t* p1, int32_t n1, const char16_t* p2, int32_t n2, const char16_t* p3, int32_t n3, const char16_t* p4, int32_t n4)
{
    const char16_t* ptrs[5] = { p0, p1, p2, p3, p4 };
    int32_t lens[5] = { n0, n1, n2, n3, n4 };
    return dn2cpp_concat_spanchars(ptrs, lens, 5);
}

// Widens an ASCII byte run to UTF-16. Used for numeric ToString output, which
// is always ASCII (digits, sign, exponent).
Dn2CppString* dn2cpp_string_from_ascii(const char* buf, int32_t len)
{
    char16_t* dst;
    Dn2CppString* s = dn2cpp_string_alloc(&dst, len);
    for (int32_t i = 0; i < len; i++)
        dst[i] = static_cast<char16_t>(static_cast<unsigned char>(buf[i]));
    return s;
}

// Raw UTF-8 -> UTF-16 decode core. Writes the decoded code units into `out` (when
// non-null; `out` must hold at least byteLength+1 units — a UTF-8 run of N bytes
// decodes to at most N UTF-16 units) and returns the unit count (excluding any NUL).
// Pass a null `out` to query the count only. Shared by every UTF-8 decode of the runtime
// and the POSIX ANSI PAL seam, so the Unix Ansi path is byte-identical to UTF-8.
//
// The replacement is .NET's Unicode "maximal subpart" rule: each maximal well-formed
// prefix of an ill-formed sequence yields ONE U+FFFD, and the byte that broke the
// sequence (unless it is a continuation byte, which is itself an error) is reconsidered
// as a fresh start. E.g. `C0 80` -> FFFD FFFD, `ED A0 80` -> FFFD FFFD FFFD,
// `F4 90 80 80` -> 4x FFFD, `E2 41` -> FFFD 0041.
int32_t dn2cpp_utf8_to_utf16(const char* utf8, int32_t byteLength, char16_t* out)
{
    const unsigned char* bytes = reinterpret_cast<const unsigned char*>(utf8);
    int32_t o = 0;
    auto put = [&](char32_t unit) {
        if (out != nullptr)
            out[o] = static_cast<char16_t>(unit);
        o++;
    };
    // Mixed text looks for an ASCII run once per block, not once per ASCII byte.
    int32_t nextRun = out != nullptr ? 0 : byteLength;
    for (int32_t i = 0; i < byteLength;)
    {
        unsigned char c = bytes[i];
        if (c < 0x80u)
        {
            if (i >= nextRun)
            {
                int32_t run = static_cast<int32_t>(dn2cpp_ascii_copy_blocks(bytes + i, out + o,
                    static_cast<size_t>(byteLength - i)));
                i += run;
                o += run;
                nextRun = i + 16;
                if (run != 0)
                    continue;
            }
            put(c);
            i++;
            continue;
        }
        int32_t seqLen;
        unsigned char lo2, hi2;
        if (!dn2cpp_utf8_classify_lead(c, seqLen, lo2, hi2))
        {
            put(0xFFFDu);
            i++;
            continue;
        }
        // Validate the continuation bytes; the second byte uses the type-specific
        // [lo2, hi2] range, the rest use 0x80..0xBF. The maximal subpart is every
        // byte that DID continue: on a break, only those bytes collapse to one
        // U+FFFD and the offending byte is left for the next iteration.
        char32_t cp = c & (seqLen == 2 ? 0x1Fu : seqLen == 3 ? 0x0Fu : 0x07u);
        int32_t k = 1;
        for (; k < seqLen && i + k < byteLength; k++)
        {
            unsigned char cc = bytes[i + k];
            if (cc < (k == 1 ? lo2 : 0x80u) || cc > (k == 1 ? hi2 : 0xBFu))
                break;
            cp = (cp << 6) | (cc & 0x3Fu);
        }
        i += k;
        if (k < seqLen)
            put(0xFFFDu);
        else if (cp <= 0xFFFFu)
            put(cp);
        else
        {
            cp -= 0x10000u;
            put(0xD800u + (cp >> 10));
            put(0xDC00u + (cp & 0x3FFu));
        }
    }
    return o;
}

Dn2CppString* dn2cpp_string_from_utf8(const char* utf8, int32_t byteLength)
{
    // A UTF-8 run of N bytes decodes to at most N UTF-16 code units.
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, byteLength);
    s->length = static_cast<Dn2CppLength>(dn2cpp_utf8_to_utf16(utf8, byteLength, buf));
    buf[s->length] = u'\0';
    return s;
}

// Raw UTF-16 -> UTF-8 encode core. Returns the byte count (excluding any NUL). When
// `buf` is non-null, writes up to `bufSize` bytes (no NUL terminator); pass a null
// `buf` to query the required size. Shared by dn2cpp_string_to_utf8 and the POSIX
// ANSI PAL seam.
int32_t dn2cpp_utf16_to_utf8(const char16_t* src, int32_t len, char* buf, int32_t bufSize)
{
    int64_t bytes = 0;
    for (int32_t i = 0; i < len; i++)
    {
        char32_t cp = src[i];
        if (cp >= 0xD800u && cp <= 0xDBFFu)
        {
            // High surrogate: pair it with a following low surrogate, otherwise
            // it is unpaired and encodes as U+FFFD (matching Encoding.UTF8).
            char16_t lo = i + 1 < len ? src[i + 1] : 0;
            if (lo >= 0xDC00u && lo <= 0xDFFFu)
            {
                cp = 0x10000u + ((cp - 0xD800u) << 10) + (lo - 0xDC00u);
                i++;
            }
            else
            {
                cp = 0xFFFDu;
            }
        }
        else if (cp >= 0xDC00u && cp <= 0xDFFFu)
        {
            // Lone low surrogate.
            cp = 0xFFFDu;
        }
        unsigned char enc[4];
        int n;
        if (cp < 0x80u)
        {
            enc[0] = static_cast<unsigned char>(cp);
            n = 1;
        }
        else if (cp < 0x800u)
        {
            enc[0] = static_cast<unsigned char>(0xC0u | (cp >> 6));
            enc[1] = static_cast<unsigned char>(0x80u | (cp & 0x3Fu));
            n = 2;
        }
        else if (cp < 0x10000u)
        {
            enc[0] = static_cast<unsigned char>(0xE0u | (cp >> 12));
            enc[1] = static_cast<unsigned char>(0x80u | ((cp >> 6) & 0x3Fu));
            enc[2] = static_cast<unsigned char>(0x80u | (cp & 0x3Fu));
            n = 3;
        }
        else
        {
            enc[0] = static_cast<unsigned char>(0xF0u | (cp >> 18));
            enc[1] = static_cast<unsigned char>(0x80u | ((cp >> 12) & 0x3Fu));
            enc[2] = static_cast<unsigned char>(0x80u | ((cp >> 6) & 0x3Fu));
            enc[3] = static_cast<unsigned char>(0x80u | (cp & 0x3Fu));
            n = 4;
        }
        for (int k = 0; k < n; k++)
        {
            if (buf != nullptr && bytes < static_cast<int64_t>(bufSize))
                buf[static_cast<size_t>(bytes)] = static_cast<char>(enc[k]);
            bytes++;
        }
    }
    return dn2cpp_string_checked_length(bytes);
}

int32_t dn2cpp_string_to_utf8(Dn2CppString* s, char* buf, int32_t bufSize)
{
    dn2cpp_validate_string_shape(s);
    return dn2cpp_utf16_to_utf8(s != nullptr ? s->chars : nullptr,
                                s != nullptr ? s->length : 0, buf, bufSize);
}

// System-ANSI-code-page string codec — real .NET's default Ansi P/Invoke marshalling.
// On Windows the PAL routes to WideCharToMultiByte/MultiByteToWideChar (CP_ACP, with
// best-fit substitution — the .NET default); on POSIX the PAL delegates to the UTF-8
// cores above, so on Unix this is byte-identical to the UTF-8 path (Ansi == UTF-8 there).
int32_t dn2cpp_string_to_ansi(Dn2CppString* s, char* buf, int32_t bufSize, int32_t bestFit)
{
    dn2cpp_validate_string_shape(s);
    return dn2cpp_pal_ansi_encode(s != nullptr ? s->chars : nullptr,
                                  s != nullptr ? s->length : 0, buf, bufSize, bestFit);
}

Dn2CppString* dn2cpp_string_from_ansi(const char* bytes, int32_t byteLength)
{
    // Query the exact decoded length, then allocate and decode once.
    int32_t n = dn2cpp_pal_ansi_decode(bytes, byteLength, nullptr, 0);
    char16_t* buf;
    Dn2CppString* s = dn2cpp_string_alloc(&buf, n);
    dn2cpp_pal_ansi_decode(bytes, byteLength, buf, n);
    return s;
}

int32_t dn2cpp_string_equals(Dn2CppString* a, Dn2CppString* b)
{
    if (a == b)
        return 1;
    if (a == nullptr || b == nullptr)
        return 0;
    if (a->length != b->length)
        return 0;
    return std::memcmp(a->chars, b->chars,
        static_cast<size_t>(a->length) * sizeof(char16_t)) == 0 ? 1 : 0;
}

// Deterministic FNV-1a over `length` raw UTF-16 code units. Stable within a run
// and well distributed; we don't reproduce the BCL's randomized Marvin hash. A
// ReadOnlySpan<char> hashed here matches the string carrying the same code units
// (string.GetHashCode delegates to it), which an ordinal alternate-key lookup
// — Dictionary<string,…>.GetAlternateLookup<ReadOnlySpan<char>>() — requires.
int32_t dn2cpp_chars_hashcode(const char16_t* p, int32_t length)
{
    uint32_t hash = 2166136261u;
    for (int32_t i = 0; i < length; i++)
    {
        hash = (hash ^ static_cast<uint16_t>(p[i])) * 16777619u;
    }
    return static_cast<int32_t>(hash);
}

int32_t dn2cpp_string_hashcode(Dn2CppString* s)
{
    return s == nullptr ? 0 : dn2cpp_chars_hashcode(s->chars, s->length);
}
