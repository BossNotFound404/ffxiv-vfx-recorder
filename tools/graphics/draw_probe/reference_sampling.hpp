#pragma once

// Which references a take keeps within its budget (0.8.0-dev, S6f). Pure
// arithmetic without D3D11 or locks: tests/reference_sampling_test.cpp.
#include <algorithm>
#include <cstdint>

// Every frame of the opening is kept, then frames on a stride that doubles
// when the budget fills. Grid origin is frame 0 (S6c). Strides are powers of
// two and the stage stride is never below the interval stride.
struct reference_grid {
    bool continuous = false;
    unsigned head = 30, interval_head = 30, stage_head = 30, stride = 1, stage_stride = 1;
    uint64_t interval_head_bytes = 0, stage_head_bytes = 0;
    static constexpr unsigned max_stride = 1u << 12;
    bool on(unsigned index, bool stage_window, unsigned with_stride) const {
        return continuous || index < (stage_window ? stage_head : interval_head) || index % with_stride == 0;
    }
    bool on(unsigned index, bool stage_window) const { return on(index, stage_window, stage_window ? stage_stride : stride); }
};

// Bytes; the totals count both windows and everything the writer holds.
struct reference_budget {
    uint64_t total_limit = 0, stage_limit = 0, total_held = 0, stage_held = 0;
};

struct reference_decision {
    unsigned stride = 1, stage_stride = 1;
    bool interval = false, stage = false;     // keep this window of the current frame
    const char *stage_reason = nullptr;       // why the stage window is not kept
};

// Decides one frame whose windows need `interval` and `stage` bytes (0: that
// window is not up for a decision). `each(f)` calls f(index, interval bytes,
// stage bytes) for every reference that can still be freed; whatever is held
// but not listed is in the writer's hands and cannot.
//
// Both windows and both grids are simulated together and nothing changes until
// the result is applied. The interval grid grows only if the current frame is on
// the grown grid and then fits; the stage grid also grows, before the interval
// grid, when that keeps both windows of the current frame (S8). Otherwise only this frame is dropped: growing would throw
// away kept references, and thin out the rest of the take, for nothing.
template<class Each>
reference_decision decide_reference(const reference_grid &grid, const reference_budget &budget, unsigned index,
                                    uint64_t interval, uint64_t stage, const Each &each) {
    const auto kept = [&](bool stage_window, unsigned stride) {
        uint64_t listed = 0, stays = 0;
        each([&](unsigned i, uint64_t interval_bytes, uint64_t stage_bytes) {
            const auto bytes = stage_window ? stage_bytes : interval_bytes;
            listed += bytes;
            if (grid.on(i, stage_window, stride)) stays += bytes;
        });
        const auto held = stage_window ? budget.stage_held : budget.total_held - std::min(budget.total_held, budget.stage_held);
        return stays + (held - std::min(held, listed));
    };
    const auto fits = [&](unsigned stride, unsigned stage_stride, uint64_t interval_need, uint64_t stage_need) {
        const auto stages = kept(true, stage_stride) + stage_need;
        return (!stage_need || stages <= budget.stage_limit) &&
            kept(false, stride) + stages + interval_need <= budget.total_limit;
    };
    reference_decision out{grid.stride, grid.stage_stride, interval != 0, stage != 0, nullptr};
    if (!interval && !stage) return out;
    if (fits(grid.stride, grid.stage_stride, interval, stage)) return out;
    const unsigned last = grid.continuous ? 0 : grid.max_stride;
    if (stage) {
        const bool own_cap = kept(true, grid.stage_stride) + stage > budget.stage_limit;
        // Over its own cap a coarser stage grid may help. Over the total only,
        // the stage window yields before the interval grid is touched (S6c). A frame
        // without an interval has nothing to yield to: waiting would leave the rest of
        // such a stretch without any stage window (S9b).
        if (own_cap || !interval)
            for (unsigned s = grid.stage_stride * 2; s <= last && grid.on(index, true, s); s *= 2)
                if (fits(grid.stride, s, interval, stage)) {
                    out.stage_stride = s;
                    return out;
                }
        out.stage = false;
        out.stage_reason = own_cap || grid.continuous ? "stage_queue_limit" : "stage_yields_to_interval";
        if (!interval || fits(grid.stride, grid.stage_stride, interval, 0)) return out;
    }
    // Before the interval grid is touched, a coarser stage grid may hold both of
    // the current frame's windows: the interval keeps its stride (S8). Thinning old
    // stage windows only to drop the current one too would starve the stage grid.
    for (unsigned s = grid.stage_stride * 2; interval && stage && s <= last && grid.on(index, true, s); s *= 2)
        if (fits(grid.stride, s, interval, stage)) {
            out.stage_stride = s;
            out.stage = true;
            out.stage_reason = nullptr;
            return out;
        }
    for (unsigned s = grid.stride * 2; s <= last && grid.on(index, false, s); s *= 2) {
        const unsigned stage_stride = std::max(grid.stage_stride, s);
        if (!fits(s, stage_stride, interval, 0)) continue;
        out.stride = s;
        out.stage_stride = stage_stride;
        if (stage && grid.on(index, true, stage_stride) && fits(s, stage_stride, interval, stage)) {
            out.stage = true;   // the room made for the interval holds it too
            out.stage_reason = nullptr;
        }
        return out;
    }
    out.interval = false;
    return out;
}
