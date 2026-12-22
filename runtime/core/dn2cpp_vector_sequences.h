#pragma once

template <class T, int N>
static inline Dn2CppVec<N> dn2cpp_vec_create_sequence(T start, T step) {
    const auto indices = dn2cpp_vec_create_indices<T, N>();
    const auto steps = dn2cpp_vec_create_broadcast<T, N>(step);
    const auto starts = dn2cpp_vec_create_broadcast<T, N>(start);
    if constexpr (std::is_floating_point_v<T>) {
        // CoreLib rounds the product before adding start, including at index zero.
        return dn2cpp_vec_multiply_add_estimate<T, N>(indices, steps, starts);
    } else {
        return dn2cpp_vec_add<T, N>(dn2cpp_vec_multiply<T, N>(indices, steps), starts);
    }
}

template <class T, int N>
static inline Dn2CppVec<N> dn2cpp_vec_create_harmonic_sequence(T start, T step) {
    if constexpr (!DN2CPP_SIMD_HW_ACCEL && std::is_floating_point_v<T> && N > sizeof(Dn2CppVector128)) {
        // CoreLib rounds each upper-half start before applying local lane indices.
        constexpr int halfBytes = N / 2;
        volatile T offset = static_cast<T>(halfBytes / sizeof(T)) * step;
        const T upperStart = start + offset;
        const auto lower = dn2cpp_vec_create_harmonic_sequence<T, halfBytes>(start, step);
        const auto upper = dn2cpp_vec_create_harmonic_sequence<T, halfBytes>(upperStart, step);
        return dn2cpp_vec_with_upper<T, N>(dn2cpp_vec_widen_bytes(lower), upper);
    }
    return dn2cpp_vec_divide<T, N>(dn2cpp_vec_create_broadcast<T, N>(1),
                                   dn2cpp_vec_create_sequence<T, N>(start, step));
}

template <class T, int N>
static inline Dn2CppVec<N> dn2cpp_vec_create_alternating_sequence(T even, T odd) {
    Dn2CppVec<N> result;
    for (int i = 0; i < N / (int)sizeof(T); ++i)
        dn2cpp_vec_set<T>(result, i, i % 2 == 0 ? even : odd);
    return result;
}

template <class T, int N>
static inline Dn2CppVec<N> dn2cpp_vec_create_geometric_sequence(T initial, T multiplier) {
    Dn2CppVec<N> result;
    constexpr int count = N / sizeof(T);
    if constexpr (std::is_floating_point_v<T>) {
        // Each power rounds independently. Repeated multiplication also changes
        // which lanes overflow when initial is small.
        for (int i = 0; i < count; ++i)
            dn2cpp_vec_set<T>(result, i, initial * std::pow(multiplier, static_cast<T>(i)));
    } else {
        // Widen narrow lanes to avoid promotion of uint16_t * uint16_t to signed int.
        using Bits = std::make_unsigned_t<T>;
        using Product = std::conditional_t<(sizeof(T) < sizeof(uint32_t)), uint32_t, Bits>;
        Product value = static_cast<Product>(initial);
        for (int i = 0; i < count; ++i) {
            dn2cpp_vec_set<Bits>(result, i, static_cast<Bits>(value));
            value *= static_cast<Product>(multiplier);
        }
    }
    return result;
}

// Concat always selects halves of the storage, even for a single 64-bit lane.
template <bool LeftUpper, bool RightUpper, int N>
static inline Dn2CppVec<N> dn2cpp_vec_concat(const Dn2CppVec<N>& left, const Dn2CppVec<N>& right) {
    Dn2CppVec<N> result;
    std::memcpy(result.b, left.b + (LeftUpper ? N / 2 : 0), N / 2);
    std::memcpy(result.b + N / 2, right.b + (RightUpper ? N / 2 : 0), N / 2);
    return result;
}

template <class T, int N, bool Upper>
static inline Dn2CppVec<N> dn2cpp_vec_zip(const Dn2CppVec<N>& left, const Dn2CppVec<N>& right) {
    constexpr int half = N / sizeof(T) / 2;
    if constexpr (half == 0) {
        return left;
    } else {
#if defined(DN2CPP_USE_HIGHWAY)
        namespace hn = dn2cpp_hwy::hn;
        using Lane = dn2cpp_hwy::lane_t<T>;
        const hn::CappedTag<Lane, half> d;
        const auto* a = reinterpret_cast<const Lane*>(left.b) + (Upper ? half : 0);
        const auto* b = reinterpret_cast<const Lane*>(right.b) + (Upper ? half : 0);
        Dn2CppVec<N> result;
        for (size_t i = 0; i < half; i += hn::Lanes(d))
            hn::StoreInterleaved2(hn::LoadU(d, a + i), hn::LoadU(d, b + i), d,
                                  reinterpret_cast<Lane*>(result.b) + 2 * i);
        return result;
#else
        return Upper ? dn2cpp_vec_unpack_high<T, N>(left, right) : dn2cpp_vec_unpack_low<T, N>(left, right);
#endif
    }
}

template <class T, int N, bool Odd>
static inline Dn2CppVec<N> dn2cpp_vec_unzip(const Dn2CppVec<N>& left, const Dn2CppVec<N>& right) {
    constexpr int half = N / sizeof(T) / 2;
    if constexpr (half == 0) {
        return Odd ? Dn2CppVec<N>{} : left;
    } else {
        Dn2CppVec<N> result;
#if defined(DN2CPP_USE_HIGHWAY)
        namespace hn = dn2cpp_hwy::hn;
        using Lane = dn2cpp_hwy::lane_t<T>;
        const hn::CappedTag<Lane, half> d;
        for (size_t i = 0; i < 2 * half; i += hn::Lanes(d)) {
            const auto& source = i < half ? left : right;
            auto even = hn::Zero(d), odd = hn::Zero(d);
            hn::LoadInterleaved2(d, reinterpret_cast<const Lane*>(source.b) + 2 * (i % half), even, odd);
            hn::StoreU(Odd ? odd : even, d, reinterpret_cast<Lane*>(result.b) + i);
        }
#else
        for (int i = 0; i < half; ++i) {
            dn2cpp_vec_set<T>(result, i, dn2cpp_vec_get<T>(left, 2 * i + Odd));
            dn2cpp_vec_set<T>(result, half + i, dn2cpp_vec_get<T>(right, 2 * i + Odd));
        }
#endif
        return result;
    }
}

template <class T, int N>
static inline Dn2CppVec<N> dn2cpp_vec_reverse(const Dn2CppVec<N>& value) {
    Dn2CppVec<N> result;
    constexpr int count = N / sizeof(T);
#if defined(DN2CPP_USE_HIGHWAY)
    namespace hn = dn2cpp_hwy::hn;
    using Lane = dn2cpp_hwy::lane_t<T>;
    const hn::CappedTag<Lane, count> d;
    const size_t step = hn::Lanes(d);
    for (size_t i = 0; i < count; i += step) {
        const auto block = hn::LoadU(d, reinterpret_cast<const Lane*>(value.b) + i);
        hn::StoreU(hn::Reverse(d, block), d, reinterpret_cast<Lane*>(result.b) + count - i - step);
    }
#else
    for (int i = 0; i < count; ++i)
        dn2cpp_vec_set<T>(result, i, dn2cpp_vec_get<T>(value, count - i - 1));
#endif
    return result;
}
