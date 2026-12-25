// cl /std:c++17 /EHsc /W4 reference_sampling_test.cpp && reference_sampling_test.exe
#include "../reference_sampling.hpp"
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <random>
#include <utility>

#define REQUIRE(x) do { if (!(x)) { std::printf("line %d: %s\n", __LINE__, #x); std::exit(1); } } while (0)

constexpr uint64_t tiles(uint64_t n) { return 32 + n * 3076; }

// A take's references, applied the way the recorder does.
struct take {
    reference_grid grid;
    reference_budget budget;
    std::map<unsigned, std::pair<uint64_t, uint64_t>> kept;   // can be freed
    uint64_t flying = 0, flying_stage = 0;                    // in the writer's hands

    reference_decision add(unsigned index, uint64_t interval, uint64_t stage = 0) {
        if (!grid.on(index, false)) interval = 0;
        if (!grid.on(index, true)) stage = 0;
        budget.total_held = flying;
        budget.stage_held = flying_stage;
        for (const auto &item : kept) {
            budget.total_held += item.second.first + item.second.second;
            budget.stage_held += item.second.second;
        }
        const auto d = decide_reference(grid, budget, index, interval, stage, [&](const auto &f) {
            for (const auto &item : kept) f(item.first, item.second.first, item.second.second);
        });
        const bool grew = d.stride != grid.stride || d.stage_stride != grid.stage_stride;
        grid.stride = d.stride;
        grid.stage_stride = d.stage_stride;
        for (auto &item : kept) {
            if (!grid.on(item.first, false)) item.second.first = 0;
            if (!grid.on(item.first, true)) item.second.second = 0;
        }
        kept[index] = {d.interval ? interval : 0, d.stage ? stage : 0};
        // What every decision must hold.
        uint64_t total = flying, stages = flying_stage;
        for (const auto &item : kept) { total += item.second.first + item.second.second; stages += item.second.second; }
        REQUIRE(total <= budget.total_limit && stages <= budget.stage_limit);
        REQUIRE(grid.stage_stride >= grid.stride);
        REQUIRE(!grew || (d.interval && interval) || (d.stage && stage));   // never grown for a dropped frame
        return d;
    }
    bool has(unsigned i) const { return kept.count(i) && kept.at(i).first; }
    bool has_stage(unsigned i) const { return kept.count(i) && kept.at(i).second; }
};

take make(uint64_t total, uint64_t stage, unsigned head = 0) {
    take t;
    t.grid.head = t.grid.interval_head = t.grid.stage_head = head;
    t.budget.total_limit = total;
    t.budget.stage_limit = stage;
    return t;
}

int main() {
    // The review's counterexample: 200, 50, 150 tiles in 1 MiB. Strides 1 and 2
    // do not hold frame 2 and stride 4 leaves it out, so only frame 2 goes.
    auto t = make(1 << 20, 1 << 18);
    t.add(0, tiles(200));
    t.add(1, tiles(50));
    const auto d = t.add(2, tiles(150));
    REQUIRE(!d.interval && t.grid.stride == 1 && t.has(0) && t.has(1) && !t.has(2));
    t.add(3, tiles(50));   // small again: still sampled
    REQUIRE(t.has(3) && t.grid.stride == 1);

    // Large frames on every power of two, small ones between: the grid must not
    // run away from the take.
    t = make(1 << 20, 1 << 18);
    t.add(0, tiles(200));
    for (unsigned i = 1; i < 300; ++i) t.add(i, (i & (i - 1)) ? tiles(5) : tiles(200));
    REQUIRE(t.grid.stride <= 16);
    unsigned late = 0;
    for (unsigned i = 200; i < 300; ++i) late += t.has(i);
    REQUIRE(late >= 5);

    // Equal frames: the grid doubles and the kept references reach the end.
    t = make(10 * tiles(100), 5 * tiles(100), 2);
    for (unsigned i = 0; i < 64; ++i) t.add(i, tiles(100));
    REQUIRE(t.grid.stride == 8 && t.has(0) && t.has(1) && t.has(56) && !t.has(3));

    // Over its own cap the stage grid grows alone.
    t = make(1 << 30, 4 * tiles(100));
    for (unsigned i = 0; i < 5; ++i) t.add(i, tiles(10), tiles(100));
    REQUIRE(t.grid.stride == 1 && t.grid.stage_stride == 2 && t.has_stage(4) && t.has_stage(2) && !t.has_stage(3));

    // A coarser stage grid would fit the stage cap but not the total: it stays as
    // it was, with the stage windows already kept (it used to be thinned first).
    t = make(tiles(750), tiles(300));
    t.add(0, tiles(400), tiles(100));
    t.add(1, 0, tiles(50));
    t.add(2, 0, tiles(50));
    const auto e = t.add(4, tiles(100), tiles(160));
    REQUIRE(e.interval && !e.stage && !std::strcmp(e.stage_reason, "stage_queue_limit"));
    REQUIRE(t.grid.stage_stride == 1 && t.has_stage(1) && t.has_stage(2));

    // Over the total only: the stage window yields, the interval grid stays.
    t = make(4 * tiles(100), 4 * tiles(100));
    t.add(0, tiles(100), tiles(100));
    t.add(1, tiles(100));
    const auto y = t.add(2, tiles(100), tiles(100));
    REQUIRE(y.interval && !y.stage && t.grid.stride == 1 && !std::strcmp(y.stage_reason, "stage_yields_to_interval"));

    // The S6f review's counterexample: 200, 60/60, 21/21 tiles. Dropping frame 2's
    // stage window is 468 bytes short; thinning the stage grid alone keeps every
    // interval reference and frame 2's stage window (S8).
    t = make(1 << 20, 1 << 18);
    t.add(0, tiles(200));
    t.add(1, tiles(60), tiles(60));
    const auto g = t.add(2, tiles(21), tiles(21));
    REQUIRE(g.interval && g.stage && t.grid.stride == 1 && t.grid.stage_stride == 2);
    REQUIRE(t.has(0) && t.has(1) && t.has(2) && !t.has_stage(1) && t.has_stage(2));

    // Full, then only stage windows (S8-S9 review): the stage grid grows and they go on to
    // the end; the interval references stay. It used to refuse every one of them.
    t = make(1 << 20, 1 << 18);
    t.add(0, tiles(250));
    t.add(1, tiles(30), tiles(50));
    for (unsigned i = 2; i < 302; ++i) t.add(i, 0, tiles(20));
    unsigned stages = 0, stages_late = 0;
    for (unsigned i = 2; i < 302; ++i) { stages += t.has_stage(i); stages_late += i >= 200 && t.has_stage(i); }
    REQUIRE(t.has(0) && t.has(1) && t.grid.stride == 1 && stages >= 2 && stages_late >= 1);

    // Bytes in the writer's hands are no room.
    t = make(4 * tiles(100), tiles(100));
    t.flying = 3 * tiles(100);
    t.add(1, tiles(100));
    REQUIRE(t.has(1));
    const auto f = t.add(2, tiles(150));
    REQUIRE(!f.interval && t.has(1) && t.grid.stride == 1);

    // Continuous: first come, first served.
    t = make(3 * tiles(100), tiles(100));
    t.grid.continuous = true;
    for (unsigned i = 0; i < 6; ++i) t.add(i, tiles(100));
    REQUIRE(t.has(2) && !t.has(3) && !t.has(4) && t.grid.stride == 1);

    // Random takes: the checks inside take::add.
    std::mt19937 random(6);
    for (unsigned round = 0; round < 3000; ++round) {
        const uint64_t total = 200 + random() % 2000, stage = 100 + random() % (total - 100);
        t = make(tiles(total), tiles(stage), random() % 8);
        t.flying_stage = tiles(random() % 40);
        t.flying = t.flying_stage + tiles(random() % 60);
        for (unsigned i = 0; i < 120; ++i)
            t.add(i, random() % 5 ? tiles(random() % 300) : 0, random() % 3 ? tiles(random() % 200) : 0);
    }
    std::puts("reference sampling checks passed");
}
