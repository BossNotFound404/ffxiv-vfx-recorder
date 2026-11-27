#include "../operation_trigger.hpp"
#include <cassert>
#include <cstring>
#include <initializer_list>

int main() {
    operation_trigger trigger;
    trigger.arm(10, 1000, 500);
    // The warm-up and the long idle period consume no output frames.
    for (unsigned present = 11; present <= 200; ++present) {
        assert(trigger.waiting());
        assert(!trigger.observe(present, present * 100, present + 500, false, false));
    }
    assert(!trigger.observe(201, 20100, 710, true, false));
    assert(!trigger.waiting() && trigger.first_draw_present == 201);
    assert(trigger.neutral_start_qpc == 19900 && trigger.previous_qpc == 20000);

    for (bool tower : {false, true}) {
        operation_trigger mid_effect;
        mid_effect.arm(20, 3000, 0);
        const char *reason = mid_effect.observe(21, 3100, 5, true, tower);
        assert(reason && !std::strcmp(reason, tower ? "operation_tower_no_neutral_preroll" : "operation_fan_no_neutral_preroll"));

        operation_trigger lost;
        lost.arm(20, 3000, 0);
        assert(!lost.observe(21, 3100, 5, false, tower));
        lost.unobserved = true;
        assert(!lost.observe(22, 3200, 10, false, tower));
        assert(lost.neutral_start_qpc == 0);
        assert(lost.observe(23, 3300, 15, true, tower));

        operation_trigger recovering;
        recovering.arm(20, 3000, 0);
        recovering.unobserved = true;
        assert(!recovering.observe(21, 3100, 5, false, tower));
        assert(!recovering.observe(22, 3200, 10, false, tower));
        assert(!recovering.observe(23, 3300, 15, true, tower));
        assert(recovering.neutral_start_qpc == 3100 && recovering.first_draw_present == 23);
    }
    operation_trigger timeout;
    timeout.arm(1, 2, 50);
    assert(!std::strcmp(timeout.observe(2, 3, 50 + operation_trigger::timeout_ms, false, false), "operation_trigger_timeout"));
    assert(!std::strcmp(timeout.observe(3, 4, 51, false, false), "operation_trigger_present_discontinuity"));
    assert(!std::strcmp(timeout.observe(2, 2, 52, false, false), "operation_trigger_present_discontinuity"));
    timeout.unobserved = true;
    assert(!std::strcmp(timeout.observe(2, 3, 52, true, true), "operation_trigger_interval_unobserved"));
}
