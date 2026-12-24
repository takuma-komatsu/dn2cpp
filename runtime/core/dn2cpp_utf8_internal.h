#pragma once

#include <cstdint>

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
