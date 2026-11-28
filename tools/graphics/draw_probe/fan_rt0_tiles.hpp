#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>
#include <string_view>
#include <vector>

namespace fan_rt0_tiles {

constexpr char magic[] = "FANRT001";
constexpr uint32_t tile_edge = 32;
constexpr uint32_t pixel_bytes = 8;

struct plane {
    uint32_t sequence, side, width, height;
    std::string_view bytes;
};

inline void store_u32(char *output, uint32_t value) {
    for (unsigned i = 0; i < 4; ++i) output[i] = static_cast<char>((value >> (8 * i)) & 0xff);
}

inline bool valid_plane(const plane &current) {
    constexpr uint32_t limit = std::numeric_limits<uint32_t>::max();
    return current.sequence && current.side <= 1 && current.width && current.height &&
        current.height <= limit / pixel_bytes / current.width &&
        current.bytes.size() == size_t(current.width) * current.height * pixel_bytes;
}

struct changed_tile {
    uint32_t index;
    size_t offset, row_bytes;
    uint32_t rows;
};

// Return false when a dense record is as small or smaller. The previous plane
// always belongs to this frame and both planes contain all four half channels.
inline bool encode_delta(const plane &previous, const plane &current,
                         std::vector<changed_tile> &tiles, std::string &payload) {
    const size_t size = current.bytes.size();
    size_t payload_size = 4;
    tiles.clear();
    if (current.bytes != previous.bytes) {
        const size_t stride = size_t(current.width) * pixel_bytes;
        uint32_t index = 0;
        for (uint32_t y = 0; y < current.height; y += tile_edge) {
            const uint32_t rows = std::min(tile_edge, current.height - y);
            for (uint32_t x = 0; x < current.width; x += tile_edge, ++index) {
                const size_t row_bytes = size_t(std::min(tile_edge, current.width - x)) * pixel_bytes;
                const size_t offset = size_t(y) * stride + size_t(x) * pixel_bytes;
                uint32_t row = 0;
                for (; row < rows; ++row) {
                    const size_t start = offset + row * stride;
                    if (std::memcmp(current.bytes.data() + start, previous.bytes.data() + start, row_bytes)) break;
                }
                if (row == rows) continue;
                const size_t tile_bytes = 4 + rows * row_bytes;
                if (tile_bytes >= size - payload_size) return false;
                payload_size += tile_bytes;
                tiles.push_back({index, offset, row_bytes, rows});
            }
        }
    }

    payload.resize(payload_size);
    auto *output = payload.data();
    store_u32(output, static_cast<uint32_t>(tiles.size()));
    output += 4;
    const size_t stride = size_t(current.width) * pixel_bytes;
    for (const auto &tile : tiles) {
        store_u32(output, tile.index);
        output += 4;
        for (uint32_t row = 0; row < tile.rows; ++row) {
            std::memcpy(output, current.bytes.data() + tile.offset + row * stride, tile.row_bytes);
            output += tile.row_bytes;
        }
    }
    return true;
}

// Format: magic, record count, then little-endian sequence, side, width,
// height, mode (dense=0 or delta=1), payload length, and the record bytes.
template <class Sink>
bool write_bundle(const plane *planes, size_t count, Sink write) {
    if (!count || count % 2 || count > std::numeric_limits<uint32_t>::max()) return false;
    for (size_t i = 0; i < count; i += 2) {
        const auto &before = planes[i];
        const auto &after = planes[i + 1];
        if (!valid_plane(before) || !valid_plane(after) || before.side != 0 || after.side != 1 ||
            before.sequence != after.sequence || before.width != after.width || before.height != after.height ||
            (i && planes[i - 1].sequence >= before.sequence)) return false;
    }
    std::array<char, 12> header{};
    std::memcpy(header.data(), magic, sizeof(magic) - 1);
    store_u32(header.data() + 8, static_cast<uint32_t>(count));
    if (!write({header.data(), header.size()})) return false;

    std::vector<changed_tile> tiles;
    std::string delta;
    for (size_t i = 0; i < count; ++i) {
        const auto &current = planes[i];
        const bool tiled = i && planes[i - 1].width == current.width && planes[i - 1].height == current.height &&
            encode_delta(planes[i - 1], current, tiles, delta);
        const auto payload = tiled ? std::string_view(delta) : current.bytes;
        const uint32_t fields[] = {current.sequence, current.side, current.width, current.height,
                                   tiled ? 1u : 0u, static_cast<uint32_t>(payload.size())};
        std::array<char, sizeof(fields)> record{};
        for (size_t field = 0; field < std::size(fields); ++field)
            store_u32(record.data() + field * 4, fields[field]);
        if (!write({record.data(), record.size()}) || !write(payload)) return false;
    }
    return true;
}

} // namespace fan_rt0_tiles
