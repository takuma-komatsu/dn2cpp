#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>

// Callers handle ASCII directly. Only the second byte needs tighter bounds
// to exclude overlong sequences, surrogates and code points above U+10FFFF.
static inline bool dn2cpp_utf8_classify_lead(unsigned char lead, int32_t& width,
                                            unsigned char& lo2, unsigned char& hi2)
{
    if (lead < 0xC2u) return false;
    lo2 = 0x80u;
    hi2 = 0xBFu;
    if (lead < 0xE0u) width = 2;
    else if (lead == 0xE0u) { width = 3; lo2 = 0xA0u; }
    else if (lead < 0xEDu) width = 3;
    else if (lead == 0xEDu) { width = 3; hi2 = 0x9Fu; }
    else if (lead < 0xF0u) width = 3;
    else if (lead == 0xF0u) { width = 4; lo2 = 0x90u; }
    else if (lead < 0xF4u) width = 4;
    else if (lead == 0xF4u) { width = 4; hi2 = 0x8Fu; }
    else return false;
    return true;
}

// Copies the leading ASCII elements of src in whole blocks and returns how many it
// copied: none unless the first sixteen are ASCII. The caller's per-element code takes
// over where it stops. Working on a local block keeps the loops free of aliasing checks,
// so the compiler vectorizes them.
template <typename TIn, typename TOut>
static inline size_t dn2cpp_ascii_copy_blocks(const TIn* src, TOut* dst, size_t count)
{
    size_t i = 0;
    for (; count - i >= 16; i += 16)
    {
        TIn block[16];
        std::memcpy(block, src + i, sizeof(block));
        TIn seen = 0;
        for (TIn unit : block)
            seen |= unit;
        if (seen > 0x7F)
            break;
        for (int k = 0; k < 16; k++)
            dst[i + k] = static_cast<TOut>(block[k]);
    }
    return i;
}
