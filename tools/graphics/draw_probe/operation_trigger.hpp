#pragma once
#include <cstdint>

// An interval is observable only after both delimiting Presents have been
// seen and all supported direct draws within it have been classified.
struct operation_trigger {
    static constexpr uint64_t timeout_ms = 120000;
    unsigned request_present = 0, previous_present = 0, first_draw_present = 0;
    int64_t previous_qpc = 0, neutral_start_qpc = 0;
    uint64_t deadline = 0;
    bool waiting_announced = false, unobserved = false;

    void arm(unsigned present, int64_t qpc, uint64_t now) {
        request_present = previous_present = present;
        previous_qpc = qpc;
        deadline = now + timeout_ms;
    }

    bool waiting() const { return deadline && !first_draw_present; }

    const char *observe(unsigned present, int64_t qpc, uint64_t now, bool matched, bool tower) {
        if (present <= previous_present || present - previous_present != 1 || qpc <= previous_qpc)
            return "operation_trigger_present_discontinuity";
        if (now >= deadline) return "operation_trigger_timeout";
        if (matched) {
            if (unobserved) return "operation_trigger_interval_unobserved";
            if (!neutral_start_qpc)
                return tower ? "operation_tower_no_neutral_preroll" : "operation_fan_no_neutral_preroll";
            first_draw_present = present;
            return nullptr; // Keep both timestamps of the preceding measured neutral interval.
        }
        neutral_start_qpc = unobserved ? 0 : previous_qpc;
        previous_present = present;
        previous_qpc = qpc;
        unobserved = false;
        return nullptr;
    }
};
