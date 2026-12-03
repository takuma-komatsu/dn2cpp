#pragma once

#include "dn2cpp_core.h"

#if UINTPTR_MAX == UINT32_MAX
#include <algorithm>

// CoreLib's Number scratch integers are unsigned, little-endian and bounded.
// The block count excludes leading zeroes. Capacity overflow produces zero.
template<size_t N>
struct Dn2CppNumberWords32
{
    intptr_t& length;
    using Word = std::make_unsigned_t<intptr_t>;
    Word* words;

    Dn2CppNumberWords32(intptr_t& count, intptr_t (&storage)[N])
        : length(count), words(reinterpret_cast<Word*>(storage)) {}

    uint32_t word(unsigned index) const
    {
        return index < unsigned(length) ? words[index] : 0;
    }

    uint32_t block(unsigned index) const
    {
        if (index >= N) dn2cpp_throw_index_out_of_range();
        return words[index];
    }

    uint64_t pair(unsigned index) const
    {
        return word(index) | (uint64_t(word(index + 1)) << 32);
    }

    void set(uint64_t value)
    {
        words[0] = uint32_t(value);
        words[1] = uint32_t(value >> 32);
        length = words[1] ? 2 : (words[0] != 0);
    }

    void copy(Dn2CppNumberWords32 value)
    {
        std::memmove(words, value.words, value.length * sizeof(*words));
        length = value.length;
    }

    void trim()
    {
        while (length && !words[length - 1]) --length;
    }

    int bits() const
    {
        return length ? 32 * length - __builtin_clz(words[length - 1]) : 0;
    }

    int compare(Dn2CppNumberWords32 other) const
    {
        if (length != other.length) return length < other.length ? -1 : 1;
        for (int i = length - 1; i >= 0; --i)
            if (words[i] != other.words[i]) return words[i] < other.words[i] ? -1 : 1;
        return 0;
    }

    void appendCarry(uint32_t carry)
    {
        if (!carry) return;
        if (length == N) length = 0;
        else words[length++] = carry;
    }

    void add(Dn2CppNumberWords32 left, Dn2CppNumberWords32 right)
    {
        int count = std::max(left.length, right.length);
        uint64_t carry = 0;
        for (int i = 0; i < count; ++i)
        {
            uint64_t sum = uint64_t(left.word(i)) + right.word(i) + carry;
            words[i] = uint32_t(sum);
            carry = sum >> 32;
        }
        length = count;
        appendCarry(uint32_t(carry));
    }

    void multiplyAdd(uint32_t factor, uint32_t addend)
    {
        if (!factor) { set(addend); return; }
        uint64_t carry = addend;
        for (int i = 0; i < length; ++i)
        {
            uint64_t product = uint64_t(words[i]) * factor + carry;
            words[i] = uint32_t(product);
            carry = product >> 32;
        }
        appendCarry(uint32_t(carry));
    }

    void multiply(Dn2CppNumberWords32 left, Dn2CppNumberWords32 right)
    {
        if (left.length <= 1 || right.length <= 1)
        {
            uint32_t factor = left.length <= 1 ? left.word(0) : right.word(0);
            copy(left.length <= 1 ? right : left);
            multiplyAdd(factor, 0);
            return;
        }
        if (left.length + right.length > int(N))
        {
            length = 0;
            return;
        }
        uint32_t product[N] = {};
        for (int i = 0; i < right.length; ++i)
        {
            uint64_t carry = 0;
            for (int j = 0; j < left.length; ++j)
            {
                uint64_t sum = uint64_t(left.words[j]) * right.words[i] + product[i + j] + carry;
                product[i + j] = uint32_t(sum);
                carry = sum >> 32;
            }
            product[i + left.length] = uint32_t(carry);
        }
        length = left.length + right.length;
        std::memcpy(words, product, length * sizeof(*words));
        trim();
    }

    // A decimal chunk fits one 32-bit block. This avoids reinterpreting the
    // input CoreLib's packed 64-bit power table as a native-word structure.
    void multiplyPow10(uint32_t exponent)
    {
        while (exponent >= 9 && length)
        {
            multiplyAdd(1000000000, 0);
            exponent -= 9;
        }
        if (!length) return;
        uint32_t factor = 1;
        while (exponent--) factor *= 10;
        multiplyAdd(factor, 0);
    }

    uint32_t shiftedWord(int index, unsigned offset, unsigned shift) const
    {
        if (unsigned(index) < offset) return 0;
        unsigned i = unsigned(index) - offset;
        uint32_t result = word(i) << shift;
        if (shift && i) result |= word(i - 1) >> (32 - shift);
        return result;
    }

    void shiftLeft(unsigned amount)
    {
        if (!length || !amount) return;
        unsigned width = bits();
        if (amount > 32 * N - width) { length = 0; return; }
        int count = (width + amount + 31) / 32;
        for (int i = count - 1; i >= 0; --i)
            words[i] = shiftedWord(i, amount / 32, amount % 32);
        length = count;
    }

    // Subtract only when the shifted divisor fits; quotient bits are set high
    // to low, so the dividend here is already the remaining partial dividend.
    bool trySubtract(Dn2CppNumberWords32 divisor, unsigned shift)
    {
        unsigned offset = shift / 32, part = shift % 32;
        for (int i = std::max<int>(length, divisor.length + offset + (part != 0)) - 1; i >= 0; --i)
        {
            uint32_t lhs = word(i), rhs = divisor.shiftedWord(i, offset, part);
            if (lhs < rhs) return false;
            if (lhs > rhs) break;
        }
        uint64_t borrow = 0;
        for (int i = int(offset); i < length; ++i)
        {
            uint64_t sub = divisor.shiftedWord(i, offset, part) + borrow;
            uint32_t lhs = words[i];
            words[i] = uint32_t(lhs - sub);
            borrow = lhs < sub;
        }
        trim();
        return true;
    }

    void divide(Dn2CppNumberWords32 divisor, Dn2CppNumberWords32 quotient, Dn2CppNumberWords32 remainder) const
    {
        if (!length) { quotient.length = remainder.length = 0; return; }
        if (!divisor.length) dn2cpp_throw_divide_by_zero();
        if (divisor.length == 1)
        {
            uint64_t rem = 0;
            quotient.length = length;
            for (int i = length - 1; i >= 0; --i)
            {
                uint64_t value = (rem << 32) | words[i];
                quotient.words[i] = uint32_t(value / divisor.words[0]);
                rem = value % divisor.words[0];
            }
            quotient.trim();
            remainder.set(rem);
            return;
        }
        remainder.copy(*this);
        int shift = bits() - divisor.bits();
        quotient.length = shift < 0 ? 0 : shift / 32 + 1;
        std::fill_n(quotient.words, quotient.length, 0u);
        for (; shift >= 0; --shift)
            if (remainder.trySubtract(divisor, shift)) quotient.words[shift / 32] |= 1u << (shift % 32);
        quotient.trim();
    }

    uint32_t divideDigit(Dn2CppNumberWords32 divisor)
    {
        // Dragon4 has already scaled the dividend to a single decimal digit.
        if (!divisor.length) dn2cpp_throw_divide_by_zero();
        uint32_t digit = 0;
        while (trySubtract(divisor, 0)) ++digit;
        return digit;
    }

    uint64_t bits64(unsigned start) const
    {
        unsigned index = start / 32, shift = start % 32;
        uint64_t low = pair(index);
        return shift ? (low >> shift) | (uint64_t(word(index + 2)) << (64 - shift)) : low;
    }

    bool zeroTail(unsigned count) const
    {
        for (unsigned i = 0; i < count / 32; ++i)
            if (word(i)) return false;
        return (word(count / 32) & ((1u << (count % 32)) - 1)) == 0;
    }
};
#endif
