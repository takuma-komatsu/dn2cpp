#pragma once

#include "dn2cpp_core.h"

// Dispatch overlays and relation-only rows have separate image-lifetime indexes.
// The init prologue finishes both before any managed code can read them.
class Dn2CppInterfaceIndex
{
    const Dn2CppRelationRows* const* slots_ = nullptr;
    uint32_t mask_ = 0;

    // At most half the slots are occupied, so even a miss reaches an empty slot.
    static uint32_t probe(const Dn2CppRelationRows* const* slots, uint32_t mask, const Dn2CppTypeInfo* type)
    {
        uint64_t h = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(type)) * UINT64_C(0x9E3779B97F4A7C15);
        uint32_t i = static_cast<uint32_t>(h >> 32) & mask;
        while (slots[i] != nullptr && slots[i]->type != type)
            i = (i + 1) & mask;
        return i;
    }

public:
    void install(const Dn2CppRelationRows* sets, int32_t count, const char* duplicate)
    {
        if (count <= 0)
            return;
        uint32_t size = 2;
        while (size < 2u * static_cast<uint32_t>(count))
            size <<= 1;
        auto** slots = new const Dn2CppRelationRows*[size]();
        const uint32_t mask = size - 1;
        for (int32_t k = 0; k < count; k++)
        {
            const uint32_t i = probe(slots, mask, sets[k].type);
            if (slots[i] != nullptr)
                dn2cpp_fail(duplicate);
            slots[i] = &sets[k];
        }
        mask_ = mask;
        slots_ = slots;
    }

    const Dn2CppRelationRows* find(const Dn2CppTypeInfo* type) const
    {
        if (slots_ == nullptr)
            return nullptr;
        return slots_[probe(slots_, mask_, type)];
    }
};
