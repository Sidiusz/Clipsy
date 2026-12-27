#pragma once
#include <cstdint>
#include <cstring>
#if defined(_M_X64)
#include <emmintrin.h>
#elif defined(_M_ARM64)
#include <arm64_neon.h>
#endif

namespace clipsy {
inline void copyOpaque(uint32_t* dst, const uint32_t* src, UINT width) noexcept {
    UINT x = 0;
    // Совмещаем копирование с установкой альфы, чтобы не читать весь кадр ещё раз.
#if defined(_M_X64)
    const auto opaque = _mm_set1_epi32(static_cast<int>(0xff000000));
    for (; x + 4 <= width; x += 4) {
        auto v = _mm_loadu_si128(reinterpret_cast<const __m128i*>(src + x));
        _mm_storeu_si128(reinterpret_cast<__m128i*>(dst + x), _mm_or_si128(v, opaque));
    }
#elif defined(_M_ARM64)
    const auto opaque = vdupq_n_u32(0xff000000);
    for (; x + 4 <= width; x += 4)
        vst1q_u32(dst + x, vorrq_u32(vld1q_u32(src + x), opaque));
#endif
    for (; x < width; ++x) dst[x] = src[x] | 0xff000000;
}

inline bool validShape(const DXGI_OUTDUPL_POINTER_SHAPE_INFO& shape, UINT bytes) noexcept {
    if (!shape.Width || !shape.Height || shape.Width > 8192 || shape.Height > 16384 ||
        uint64_t(shape.Pitch) * shape.Height > bytes) return false;
    if (shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME)
        return !(shape.Height & 1) && shape.Pitch >= (shape.Width + 7) / 8;
    return (shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR ||
            shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) && shape.Pitch >= 4 * shape.Width;
}

inline void drawCursor(uint32_t* dst, int width, int height, int left, int top,
    const DXGI_OUTDUPL_POINTER_SHAPE_INFO& s, const BYTE* shape) noexcept {
    const bool mono = s.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
    const int rows = static_cast<int>(s.Height) / (mono ? 2 : 1);
    for (int y = 0; y < rows; ++y) {
        if (top + y < 0 || top + y >= height) continue;
        auto row = shape + y * s.Pitch;
        auto line = dst + size_t(top + y) * width;
        for (int x = 0; x < static_cast<int>(s.Width); ++x) {
            if (left + x < 0 || left + x >= width) continue;
            auto& p = line[left + x];
            if (mono) {
                const auto bit = 0x80 >> (x % 8);
                if (!(row[x / 8] & bit)) p = 0xff000000;
                if (row[rows * s.Pitch + x / 8] & bit) p ^= 0x00ffffff;
            } else {
                uint32_t q;
                std::memcpy(&q, row + x * 4, 4);
                const auto alpha = q >> 24;
                if (s.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR)
                    p = 0xff000000 | (alpha ? (q ^ p) : q);
                else if (alpha == 255) p = q;
                else if (alpha) {
                    unsigned result = 0xff000000;
                    for (int shift = 0; shift < 24; shift += 8) {
                        const auto v = ((p >> shift) & 255) * (255 - alpha) + ((q >> shift) & 255) * alpha;
                        result |= ((v + 127) / 255) << shift;
                    }
                    p = result;
                }
            }
        }
    }
}
}
