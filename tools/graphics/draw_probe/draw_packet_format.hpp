#pragma once
#include <d3d11_4.h>
#include <wrl/client.h>
#include <emmintrin.h>
#include <cstdint>
#include <cstring>
#include <stdexcept>
#include <string>
#include <type_traits>
#include <vector>

// Little-endian Win64 D3D11 descriptors, never COM pointers. Versioned diagnostic interchange.
namespace dp {
using Microsoft::WRL::ComPtr;
constexpr size_t limit = 160u * 1024 * 1024;
constexpr uint32_t magic = 0x31504454;
constexpr UINT full_target_max_edge = 2560;
constexpr uint64_t full_target_max_pixels = uint64_t{2560} * 1440;
inline bool valid_full_target(UINT width, UINT height) {
    return width && height && width <= full_target_max_edge && height <= full_target_max_edge &&
           uint64_t(width) * height <= full_target_max_pixels;
}
inline void need(bool valid, const char *reason) { if (!valid) throw std::runtime_error(reason); }
inline void hr(HRESULT value, const char *reason) { need(SUCCEEDED(value), reason); }

struct writer {
    std::string data;
    size_t budget = limit;
    void raw(const void *p, size_t n) {
        need(data.size() <= budget && n <= budget - data.size(), "packet_byte_budget");
        if (n) data.append(static_cast<const char *>(p), n);
    }
    template<class T> void put(const T &v) {
        static_assert(std::is_trivially_copyable_v<T>);
        raw(&v, sizeof(v));
    }
    void blob(const void *p, size_t n) { need(n <= limit,"blob_budget"); put(uint32_t(n)); raw(p,n); }
};
struct reader {
    const char *p; size_t left;
    const char *take(size_t n) {
        need(n <= left, "truncated_packet"); auto *start = p; p += n; left -= n; return start;
    }
    template<class T> T get() {
        static_assert(std::is_trivially_copyable_v<T>); T v; std::memcpy(&v,take(sizeof(v)),sizeof(v)); return v;
    }
    std::string blob() { auto n=get<uint32_t>(); return std::string(take(n),n); }
};
struct header {
    uint32_t signature = magic, version = 1;
    LUID adapter{};
    D3D_FEATURE_LEVEL level{};
    UINT sequence{}, width{}, height{}, x{}, y{}, w{}, h{};
    UINT indexed{}, count{}, instances{}, first{}; INT base{}; UINT firstInstance{};
    D3D11_PRIMITIVE_TOPOLOGY topology{};
    D3D11_RASTERIZER_DESC2 raster{};
    D3D11_BLEND_DESC1 blend{};
    FLOAT factors[4]{}; UINT mask{};
    D3D11_DEPTH_STENCIL_DESC depth{};
    UINT stencilRef{}, viewportCount{}, scissorCount{};
    D3D11_VIEWPORT viewports[16]{};
    D3D11_RECT scissors[16]{};
};
struct element { char name[96]{}; UINT index{}, fmt{}, slot{}, offset{}, step{}; };
inline UINT unit_bytes(DXGI_FORMAT f, bool &bc) {
    bc=false;
    switch (f) {
    case DXGI_FORMAT_BC1_TYPELESS: case DXGI_FORMAT_BC1_UNORM: case DXGI_FORMAT_BC1_UNORM_SRGB:
    case DXGI_FORMAT_BC4_TYPELESS: case DXGI_FORMAT_BC4_UNORM: case DXGI_FORMAT_BC4_SNORM: bc=true; return 8;
    case DXGI_FORMAT_BC2_TYPELESS: case DXGI_FORMAT_BC2_UNORM: case DXGI_FORMAT_BC2_UNORM_SRGB:
    case DXGI_FORMAT_BC3_TYPELESS: case DXGI_FORMAT_BC3_UNORM: case DXGI_FORMAT_BC3_UNORM_SRGB:
    case DXGI_FORMAT_BC5_TYPELESS: case DXGI_FORMAT_BC5_UNORM: case DXGI_FORMAT_BC5_SNORM:
    case DXGI_FORMAT_BC7_TYPELESS: case DXGI_FORMAT_BC7_UNORM: case DXGI_FORMAT_BC7_UNORM_SRGB: bc=true; return 16;
    default:
        if (f >= DXGI_FORMAT_R32G32B32A32_TYPELESS && f <= DXGI_FORMAT_R32G32B32A32_SINT) return 16;
        if (f >= DXGI_FORMAT_R32G32B32_TYPELESS && f <= DXGI_FORMAT_R32G32B32_SINT) return 12;
        if (f >= DXGI_FORMAT_R16G16B16A16_TYPELESS && f <= DXGI_FORMAT_R32G32_SINT) return 8;
        if (f >= DXGI_FORMAT_R10G10B10A2_TYPELESS && f <= DXGI_FORMAT_X24_TYPELESS_G8_UINT) return 4;
        if (f >= DXGI_FORMAT_R8G8_TYPELESS && f <= DXGI_FORMAT_R16_SINT) return 2;
        if (f >= DXGI_FORMAT_R8_TYPELESS && f <= DXGI_FORMAT_A8_UNORM) return 1;
        if (f == DXGI_FORMAT_B8G8R8A8_UNORM || f == DXGI_FORMAT_B8G8R8A8_TYPELESS || f == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) return 4;
        throw std::runtime_error("texture_format_unsupported");
    }
}
inline void shape(const D3D11_TEXTURE2D_DESC &d, UINT mip, UINT &pitch, UINT &rows) {
    need(d.Width && d.Height && d.Width<=8192 && d.Height<=8192 && d.ArraySize==1 && d.MipLevels &&
         d.MipLevels <= 15 && mip<d.MipLevels && d.SampleDesc.Count==1 && d.SampleDesc.Quality==0,"unsupported_texture_shape");
    bool bc=false; auto unit=unit_bytes(d.Format,bc);
    UINT w=d.Width >> mip, h=d.Height >> mip;
    if (!w) w=1;
    if (!h) h=1;
    pitch=(bc ? (w+3)/4 : w)*unit; rows=bc ? (h+3)/4 : h;
}
constexpr UINT end=UINT_MAX;

// V2 only changes large R24G8 mip planes. Each has a stored-size field;
// equality with the native size means literal bytes. Compact planes reset at
// each row; a final group of fewer than 32 pixels is always literal.
inline bool packable_depth(DXGI_FORMAT format, UINT pitch) {
    return format == DXGI_FORMAT_R24G8_TYPELESS && pitch >= 128;
}
inline size_t pack_depth_group(const char *src, char *dst) {
    const auto load = [](const char *p) { return _mm_loadu_si128(reinterpret_cast<const __m128i *>(p)); };
    const __m128i base = _mm_shuffle_epi32(load(src), 0);
    __m128i differences = _mm_setzero_si128();
    __m128i pixels[8];
    for (UINT i = 0; i < 8; ++i) {
        pixels[i] = load(src + 16 * i);
        differences = _mm_or_si128(differences, _mm_xor_si128(base, pixels[i]));
    }
    differences = _mm_or_si128(differences, _mm_srli_si128(differences, 8));
    differences = _mm_or_si128(differences, _mm_srli_si128(differences, 4));
    const uint32_t changed = static_cast<uint32_t>(_mm_cvtsi128_si32(differences));
    if (changed > 0xffff) {
        dst[0] = 4;
        std::memcpy(dst + 1, src, 128);
        return 129;
    }
    std::memcpy(dst + 1, src, 4);
    if (!changed) { dst[0] = 0; return 5; }
    if (changed <= 0xff) {
        dst[0] = 1;
        const auto mask = _mm_set1_epi32(255);
        for (UINT i = 0; i < 8; i += 4) {
            auto a = _mm_packs_epi32(_mm_and_si128(pixels[i], mask), _mm_and_si128(pixels[i + 1], mask));
            auto b = _mm_packs_epi32(_mm_and_si128(pixels[i + 2], mask), _mm_and_si128(pixels[i + 3], mask));
            _mm_storeu_si128(reinterpret_cast<__m128i *>(dst + 5 + i * 4), _mm_packus_epi16(a, b));
        }
        return 37;
    }
    dst[0] = 2;
    for (UINT i = 0; i < 8; i += 2) {
        auto a = _mm_srai_epi32(_mm_slli_epi32(pixels[i], 16), 16);
        auto b = _mm_srai_epi32(_mm_slli_epi32(pixels[i + 1], 16), 16);
        _mm_storeu_si128(reinterpret_cast<__m128i *>(dst + 5 + i * 8), _mm_packs_epi32(a, b));
    }
    return 69;
}
inline void append_plane(std::string &out, const char *src, UINT stride, UINT pitch, UINT rows) {
    if (stride == pitch || rows == 1) {
        out.append(src, size_t(pitch) * rows);
        return;
    }
    for (UINT y = 0; y < rows; ++y) out.append(src + size_t(y) * stride, pitch);
}
inline void append_packed_depth(std::string &out, const char *src, UINT stride, UINT pitch, UINT rows) {
    const auto native_size = size_t(pitch) * rows;
    const auto field = out.size();
    out.append(4, '\0');
    const auto start = out.size();
    // Batch the variable-sized groups into one append per 4 KiB of input.
    char batch[32 * 129];
    for (UINT y = 0; y < rows; ++y) {
        const char *row = src + size_t(y) * stride;
        UINT x = 0;
        while (pitch - x >= 128) {
            size_t n = 0;
            for (UINT group = 0; group < 32 && pitch - x >= 128; ++group, x += 128)
                n += pack_depth_group(row + x, batch + n);
            out.append(batch, n);
        }
        out.append(row + x, pitch - x);
        if (out.size() - start >= native_size) {
            out.resize(start);
            append_plane(out, src, stride, pitch, rows);
            break;
        }
    }
    const auto stored = static_cast<uint32_t>(out.size() - start);
    std::memcpy(out.data() + field, &stored, sizeof(stored));
}
inline void unpack_depth(reader in, char *dst, UINT pitch, UINT rows) {
    for (UINT y = 0; y < rows; ++y) {
        UINT x = 0;
        for (; pitch - x >= 128; x += 128, dst += 128) {
            const auto mode = in.get<uint8_t>();
            if (mode == 4) { std::memcpy(dst, in.take(128), 128); continue; }
            need(mode <= 2, "invalid_depth_group");
            const auto base = in.get<uint32_t>();
            const auto *values = in.take(32 * mode);
            for (UINT i = 0; i < 32; ++i) {
                uint32_t value = base;
                if (mode == 1) std::memcpy(&value, values + i, 1);
                else if (mode == 2) std::memcpy(&value, values + i * 2, 2);
                std::memcpy(dst + 4 * i, &value, 4);
            }
        }
        std::memcpy(dst, in.take(pitch - x), pitch - x);
        dst += pitch - x;
    }
    need(in.left == 0, "trailing_depth_group");
}
}
