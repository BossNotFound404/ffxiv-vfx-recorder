#pragma once

#include "fan_operation_gpu.hpp"
#include "fan_operation_reference.hpp"

constexpr uint64_t operation_gib = 1024ull * 1024 * 1024;
constexpr uint64_t operation_spool_ceiling = 6 * operation_gib;

struct fan_operation_memory {
    uint64_t physical = 0, commit = 0;
    uint64_t physical_reserve = 0, commit_reserve = 0;
};

constexpr uint64_t operation_spool_headroom(const fan_operation_memory &memory) {
    const auto physical = memory.physical > memory.physical_reserve ? memory.physical - memory.physical_reserve : 0;
    const auto commit = memory.commit > memory.commit_reserve ? memory.commit - memory.commit_reserve : 0;
    return std::min(physical, commit);
}

MEMORYSTATUSEX operation_memory_status() {
    MEMORYSTATUSEX memory{};
    memory.dwLength = sizeof(memory);
    if (!GlobalMemoryStatusEx(&memory)) return {};
    return memory;
}

struct fan_operation_observation {
    unsigned present;
    int64_t qpc, slot;
};

struct fan_operation_pacing {
    static constexpr int64_t rate = 60;
    int64_t origin = 0, phase_qpc = 0, phase_slot = 0, frequency = 0, tolerance = 0, max_elapsed = 0;
    int64_t last_slot = -1, next_slot = 0, selection_qpc = 0;
    unsigned max_presents = 0, missed_slots = 0;
    std::vector<fan_operation_observation> observations;

    bool start(int64_t qpc, int64_t ticks, unsigned samples) {
        // The largest subsequent product is (elapsed + tolerance) * rate.
        if (qpc <= 0 || ticks <= 0 || ticks > INT64_MAX / (rate * 32)) return false;
        origin = phase_qpc = selection_qpc = qpc;
        frequency = ticks;
        tolerance = ticks / 1000;
        max_elapsed = ticks * (15 + (samples + rate - 1) / rate);
        max_presents = 16 * samples + 128;
        observations.reserve(max_presents);
        return true;
    }

    const char *observe(unsigned arm_present, unsigned present, int64_t qpc, bool final_sample) {
        if (observations.size() >= max_presents) return "operation_paced_present_budget_exhausted";
        const auto expected = uint64_t(arm_present) + observations.size() + 1;
        const auto previous = observations.empty() ? origin : observations.back().qpc;
        observations.push_back({present, qpc, next_slot});
        if (next_slot >= 0) {
            missed_slots += static_cast<unsigned>(next_slot - last_slot - 1);
            last_slot = next_slot;
        }
        if (present != expected || qpc <= previous) return "operation_paced_present_discontinuity";
        if (qpc - origin > max_elapsed) return "operation_paced_duration_limit";
        if (observations.size() == max_presents && !final_sample) return "operation_paced_present_budget_exhausted";
        return nullptr;
    }

    bool choose_next(int64_t qpc) {
        // Called before the next game interval. Any grid slots older than
        // the newest eligible one stay missed, including after a long frame.
        const auto newest = phase_slot + ((qpc - phase_qpc + tolerance) * rate) / frequency;
        next_slot = newest > last_slot ? newest : -1;
        selection_qpc = qpc;
        return next_slot >= 0;
    }
};

struct fan_operation_frame {
    unsigned index = 0, present = 0, tiles = 0, slot = fan_operation_ring_size;
    unsigned tower_mask = 0;
    int64_t qpc = 0;
    int64_t schedule_slot = -1, selection_qpc = 0;
    uint64_t readback_us = 0;
    std::array<unsigned, 3> roles{};
    bool payload_staged = false;
    bool affine_mismatch = false;
    std::array<unsigned, 4> generic_counts{};
    size_t byte_count = 0;
    std::unique_ptr<char[]> bytes;
    // 0.8.0-dev same-frame reference (only when the take requested it):
    // the selected-draw interval and the experimental stage window.
    fan_reference_payload ref, stage;
};

// Disk accounting per file: what the file system allocates (4 KiB clusters),
// and room kept for the take's index (S6d).
constexpr uint64_t fan_disk_cluster = 4096, fan_index_disk_reserve = 4ull << 20;
inline uint64_t fan_disk_size(uint64_t bytes) { return (bytes + fan_disk_cluster - 1) / fan_disk_cluster * fan_disk_cluster; }

// A main frame already on disk whose references wait until every main frame of
// the take is written (S6d): references can never use disk space a main frame needs.
struct fan_deferred_references {
    unsigned index = 0;
    std::string entry;   // the frame's index entry up to its reference fields
    fan_reference_payload ref, stage;
};

struct fan_operation_writer {
    const std::wstring path;
    const std::string host, token;
    const unsigned shot, target, width, height;
    unsigned arm_present, request_present = 0, trigger_present = 0;
    int64_t arm_qpc;
    const int64_t frequency;
    const idle_present_qpc_window idle;
    std::mutex mutex;
    bool running = false, sealed = false;
    std::atomic<bool> finished = false;
    std::atomic<const char *> fault = nullptr;
    unsigned fault_present = 0, observed = 0, peak_queue = 0;
    int64_t first_capture_qpc = 0;
    std::vector<fan_operation_frame> pending;
    std::vector<std::string> published;
    std::vector<fan_deferred_references> deferred;
    size_t writer_bytes = 0, peak_writer_bytes = 0;
    size_t writer_frames = 0, peak_writer_frames = 0, write_cursor = 0;
    const size_t max_writer_bytes;
    const fan_operation_memory startup_memory;
    const bool paced, tower, manual_stop;
    const bool reference;
    const uint64_t reference_queue_limit;
    size_t reference_bytes = 0, peak_reference_bytes = 0;
    std::array<unsigned, 6> reference_counts{};   // indexed by fan_reference_state
    const char *reference_disabled = nullptr;
    const bool stage;
    std::array<unsigned, 6> stage_counts{};
    const char *stage_disabled = nullptr;
    // Stage window bytes, charged as used against its own cap (a share of the
    // reference budget); reference_bytes counts both windows.
    uint64_t stage_queue_limit = 0;
    size_t stage_bytes = 0, peak_stage_bytes = 0;
    // Reference sampling, mirrored from the session for the index.
    bool continuous = false;
    unsigned head_frames = 0, stride = 1, stage_stride = 1, thinned = 0, interval_head = 0, stage_head = 0;
    std::string test_faults;          // fixture-only fault injection used by this take
    uint64_t test_disk_written = 0;   // TestDiskHeadroomMiB: bytes this take has written
    // Set once before the first frame by generic sessions only: a JSON array
    // of the selected session-scoped generic draw keys.
    std::string generic_keys;
    std::string generic_diagnostics = "{}";
    bool matched_target = false;
    const char *stop_reason = nullptr;
    fan_operation_pacing pacing;
    unsigned tower_group_frames = 0, tower_partial_frames = 0, tower_fault_mask = 0;
    size_t tower_fault_draw = 0;
    unsigned writer_pressure_presents = 0, writer_contention_presents = 0, spill_present = 0;
    const char *spill_reason = nullptr;
    int64_t first_file_write_qpc = 0, last_capture_qpc = 0;

    fan_operation_writer(std::wstring file, std::string executable, std::string request, unsigned session,
                         unsigned frame_count, unsigned arm, int64_t qpc, int64_t ticks, unsigned w, unsigned h,
                         size_t byte_limit, const fan_operation_memory &memory, const idle_present_qpc_window &baseline,
                         bool paced_capture = false, bool tower_capture = false, bool manual_stop_capture = false,
                         bool reference_capture = false, uint64_t reference_limit = 0, bool stage_capture = false)
        : path(std::move(file)), host(std::move(executable)), token(std::move(request)), shot(session),
          target(frame_count), width(w), height(h), arm_present(arm), arm_qpc(qpc), frequency(ticks),
          idle(baseline), max_writer_bytes(byte_limit), startup_memory(memory), paced(paced_capture), tower(tower_capture),
          manual_stop(manual_stop_capture), reference(reference_capture), reference_queue_limit(reference_limit),
          stage(stage_capture) {
        pending.reserve(target);
        published.reserve(target);
        if (reference_capture) deferred.reserve(target);
    }

    struct work {
        std::shared_ptr<fan_operation_writer> writer;
        HMODULE module = nullptr;
    };

    // The Present producer has exclusive access under mutex and has already
    // checked the byte budget before allocating this frame.
    void enqueue(fan_operation_frame &frame) {
        writer_bytes += frame.byte_count;
        reference_bytes += frame.ref.byte_count + frame.stage.byte_count;
        peak_reference_bytes = std::max(peak_reference_bytes, reference_bytes);
        stage_bytes += frame.stage.byte_count;
        peak_stage_bytes = std::max(peak_stage_bytes, stage_bytes);
        peak_writer_bytes = std::max(peak_writer_bytes, writer_bytes);
        peak_writer_frames = std::max(peak_writer_frames, ++writer_frames);
        pending.emplace_back(std::move(frame));
    }

    static bool wake(const std::shared_ptr<fan_operation_writer> &writer) {
        if (writer->running) return true;
        std::unique_ptr<work> task(new (std::nothrow) work);
        if (!task) return false;
        task->writer = writer;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                                reinterpret_cast<LPCWSTR>(&run), &task->module)) return false;
        // Transfer the context before scheduling. A callback may start immediately.
        auto *context = task.release();
        writer->running = true;
        if (TrySubmitThreadpoolCallback(&run, context, nullptr)) return true;
        writer->running = false;
        FreeLibrary(context->module);
        delete context;
        return false;
    }

    static void CALLBACK run(PTP_CALLBACK_INSTANCE instance, void *parameter) {
        const std::unique_ptr<work> task(static_cast<work *>(parameter));
        auto &self = *task->writer;
        FreeLibraryWhenCallbackReturns(instance, task->module);
        std::unique_lock lock(self.mutex);
        while (self.write_cursor < self.pending.size()) {
            auto frame = std::move(self.pending[self.write_cursor++]);
            const size_t reserved = frame.byte_count, reference_reserved = frame.ref.byte_count + frame.stage.byte_count,
                         stage_reserved = frame.stage.byte_count;
            const bool can_write = !self.fault || frame.present < self.fault_present;
            lock.unlock();
            const char *error = nullptr;
            std::string entry;
            if (can_write) {
                try {
                    const auto frame_path = self.path + L".frame-" + std::to_wstring(frame.index) + L".fanop";
                    const auto filename = std::filesystem::path(frame_path).filename().u8string();
                    uint64_t available = 0;
                    const bool queried = self.disk_available(available);
                    if (!queried)
                        error = "operation_disk_query_failed";
                    else if (available < sequence_free_reserve + fan_disk_size(frame.byte_count) + fan_index_disk_reserve)
                        error = "operation_disk_reserve_reached";
                    if (!error) {
                        if (!self.first_file_write_qpc) {
                            LARGE_INTEGER write_qpc{};
                            QueryPerformanceCounter(&write_qpc);
                            self.first_file_write_qpc = write_qpc.QuadPart;
                        }
                        if (publish_generated(frame_path, [&](HANDLE file) {
                            return write_file_bytes(file, {frame.bytes.get(), frame.byte_count});
                        }) != file_publication::complete) {
                            error = "operation_frame_publish_failed";
                        } else {
                            self.test_disk_written += fan_disk_size(frame.byte_count);
                            std::ostringstream out;
                            out << "{\"index\":" << frame.index << ",\"present\":" << frame.present << ",\"qpc\":" << frame.qpc
                                << ",\"file\":" << std::quoted(filename) << ",\"bytes\":" << frame.byte_count
                                << ",\"tileCount\":" << frame.tiles << ",\"coverageDraws\":" << frame.roles[0]
                                << ",\"screenDraws\":" << frame.roles[1] << ",\"addDraws\":" << frame.roles[2]
                                << ",\"readbackUs\":" << frame.readback_us;
                            if (!self.generic_keys.empty())
                                out << ",\"genericDraws\":" << frame.roles[2]
                                    << ",\"genericCalls\":" << frame.generic_counts[0] << ",\"genericKeyed\":" << frame.generic_counts[1]
                                    << ",\"genericIncomplete\":" << frame.generic_counts[2] << ",\"genericMatched\":" << frame.generic_counts[3]
                                    << ",\"affineMismatch\":" << (frame.affine_mismatch ? "true" : "false");
                            if (self.paced)
                                out << ",\"scheduleSlot\":" << frame.schedule_slot << ",\"selectionQpc\":" << frame.selection_qpc;
                            if (self.tower)
                                out << ",\"towerDrawMask\":" << frame.tower_mask
                                    << ",\"towerMissingMask\":" << (frame.tower_mask ? tower_ground::complete_mask ^ frame.tower_mask : 0);
                            // References are published after the last main frame (publish_deferred).
                            if (!self.reference) out << '}';
                            entry = out.str();
                        }
                    }
                } catch (const std::exception &) { error = "operation_frame_write_failed"; }
            }
            frame.bytes.reset();
            const bool defer = self.reference && !entry.empty();
            if (!defer) {
                frame.ref.bytes.reset();
                frame.stage.bytes.reset();
            }
            lock.lock();
            self.writer_bytes -= reserved;
            if (!defer) {
                self.reference_bytes -= reference_reserved;
                self.stage_bytes -= stage_reserved;
            }
            --self.writer_frames;
            if (error && (!self.fault || frame.present < self.fault_present)) {
                self.fault_present = frame.present;
                self.fault = error;
            }
            if (!entry.empty()) {
                self.matched_target |= frame.roles[0] || frame.roles[1] || frame.roles[2];
                if (defer) {
                    // The grid may have grown while this frame was being written, out of
                    // reach of thin_references (S6e): check it again before keeping it.
                    for (auto *window : {&frame.ref, &frame.stage}) {
                        const bool stage_window = window == &frame.stage;
                        if (!window->bytes || self.continuous) continue;
                        const unsigned opening = stage_window ? self.stage_head : self.interval_head;
                        const unsigned stride = stage_window ? self.stage_stride : self.stride;
                        if (frame.index < opening || frame.index % stride == 0) continue;
                        self.reference_bytes -= window->byte_count;
                        if (stage_window) self.stage_bytes -= window->byte_count;
                        window->bytes.reset();
                        window->byte_count = 0;
                        window->state = fan_reference_state::skipped;
                        window->reason = stage_window ? "stage_sampled_out" : "reference_sampled_out";
                        ++self.thinned;
                    }
                    fan_deferred_references item{frame.index, std::move(entry), std::move(frame.ref), std::move(frame.stage)};
                    try {
                        self.deferred.push_back(std::move(item));
                    } catch (...) {
                        // No room to keep the references: the main frame's entry stands alone.
                        self.reference_bytes -= item.ref.byte_count + item.stage.byte_count;
                        self.stage_bytes -= item.stage.byte_count;
                        item.ref.bytes.reset();
                        item.stage.bytes.reset();
                        self.published.emplace_back(item.entry + "}");
                    }
                }
                else
                    self.published.emplace_back(std::move(entry));
            }
        }
        if (self.sealed) {
            lock.unlock();
            if (self.reference) {
                try {
                    self.publish_deferred();
                } catch (...) {
                    // Never leaves the take without its index: what could not be completed
                    // is published as the main frame's entry alone.
                    log::message(log::level::error, "Draw probe could not publish the reference files.");
                    std::lock_guard guard(self.mutex);
                    for (auto &d : self.deferred) self.published.emplace_back(d.entry + "}");
                    self.deferred.clear();
                }
            }
            try {
                if (!self.publish_index()) log::message(log::level::error, "Draw probe could not publish the operation sequence index.");
            } catch (const std::exception &) {
                log::message(log::level::error, "Draw probe could not serialize the operation sequence index.");
            }
            lock.lock();
            self.finished = true;
        }
        self.running = false;
    }

    // Free bytes on the take's disk; the fixture's simulated headroom can only
    // make it smaller, never larger than the real disk (S6d).
    bool disk_available(uint64_t &available) {
        ULARGE_INTEGER free{};
        if (!GetDiskFreeSpaceExW(std::filesystem::path(path).parent_path().c_str(), &free, nullptr, nullptr)) return false;
        available = free.QuadPart;
        if (reference_test.disk_headroom)
            available = std::min<uint64_t>(available, sequence_free_reserve + reference_test.disk_headroom -
                                                          std::min(reference_test.disk_headroom, test_disk_written));
        return true;
    }

    // After the last main frame of the take is on disk: write the references,
    // every interval reference before any stage window, each only if the disk
    // keeps its reserve and the index's room; then complete the index entries.
    // A reference failure only ever marks that window.
    void publish_deferred() {
        std::vector<fan_deferred_references> work;
        {
            std::lock_guard lock(mutex);
            work.swap(deferred);
        }
        for (const bool stage_pass : {false, true}) {
            for (auto &d : work) {
                auto &p = stage_pass ? d.stage : d.ref;
                if (!p.bytes) continue;
                try {
                    uint64_t available = 0;
                    if (!disk_available(available) ||
                        available < sequence_free_reserve + fan_disk_size(p.byte_count) + fan_index_disk_reserve +
                                    reference_disk_extra_reserve) {
                        p.bytes.reset();
                        p.state = fan_reference_state::skipped;
                        p.reason = stage_pass ? "stage_disk_reserve" : "reference_disk_reserve";
                        continue;
                    }
                    const auto file = path + L".frame-" + std::to_wstring(d.index) + (stage_pass ? L".fanstage" : L".fanref");
                    if (publish_generated(file, [&](HANDLE handle) {
                        return write_file_bytes(handle, {p.bytes.get(), p.byte_count});
                    }) == file_publication::complete) {
                        test_disk_written += fan_disk_size(p.byte_count);
                        p.reason = nullptr;
                        p.published = true;
                    } else {
                        p.state = fan_reference_state::write_failed;
                        p.reason = stage_pass ? "stage_publish_failed" : "reference_publish_failed";
                    }
                } catch (const std::exception &) {
                    p.state = fan_reference_state::write_failed;
                    p.reason = stage_pass ? "stage_write_exception" : "reference_write_exception";
                }
                p.bytes.reset();
            }
        }
        for (auto &d : work) {
            std::string entry;
            try {
                std::ostringstream out;
                out << d.entry;
                const auto window_entry = [&](const fan_reference_payload &p, const wchar_t *extension, const char *key,
                                              bool stage_window) {
                    const char *state = stage_window && p.state == fan_reference_state::no_selection ?
                        "no_stage_draw" : fan_reference_state_name(p.state);
                    out << ",\"" << key << "Status\":" << std::quoted(state)
                        << ",\"" << key << "Reason\":" << std::quoted(p.reason ? p.reason : "");
                    if (p.published)
                        out << ",\"" << key << "File\":"
                            << std::quoted(std::filesystem::path(path + L".frame-" + std::to_wstring(d.index) + extension)
                                               .filename().u8string())
                            << ",\"" << key << "Bytes\":" << p.byte_count << ",\"" << key << "Tiles\":" << p.tiles
                            << ",\"" << key << "NonFinite\":" << (p.nonfinite ? "true" : "false");
                };
                window_entry(d.ref, L".fanref", "reference", false);
                if (stage) window_entry(d.stage, L".fanstage", "stage", true);
                out << '}';
                entry = out.str();
            } catch (const std::exception &) {
                entry = d.entry + "}";   // the main frame's entry stands without its reference fields
            }
            std::lock_guard lock(mutex);
            reference_bytes -= d.ref.byte_count + d.stage.byte_count;
            stage_bytes -= d.stage.byte_count;
            ++reference_counts[static_cast<size_t>(d.ref.state)];
            if (stage) ++stage_counts[static_cast<size_t>(d.stage.state)];
            published.emplace_back(std::move(entry));
        }
    }

    bool publish_index() const {
        const auto *status = fault.load();
        const unsigned expected = manual_stop && stop_reason ? observed : target;
        if (!status && (published.empty() || published.size() != expected || (manual_stop && !stop_reason)))
            status = "operation_incomplete";
        std::ostringstream out;
        const bool generic = !generic_keys.empty();
        out << "{\"schema\":" << std::quoted(generic ? "generic-native-operation-sequence-v1" :
                                             tower ? "tower-native-operation-sequence-v1" : "fan-native-operation-sequence-v2")
            << ",\"captureExtent\":\"full_target\",\"status\":"
            << std::quoted(status ? status : "complete") << ",\"requestToken\":" << std::quoted(token)
            << ",\"hostExecutable\":" << std::quoted(host) << ",\"processId\":" << GetCurrentProcessId()
            << ",\"sessionShot\":" << shot
            << ",\"asset\":" << std::quoted(generic ? "" : tower ? tower_ground::asset : "vfx/monster/gimmick3/eff/n4gb_b_g02c0a1.avfx")
            << ",\"assetSha256\":" << std::quoted(generic ? "" : tower ? tower_ground::asset_sha256 : fan_inventory::avfx_sha256)
            << ",\"fullTargetWidth\":" << width << ",\"fullTargetHeight\":" << height
            << ",\"armPresent\":" << arm_present << ",\"armQpc\":" << arm_qpc << ",\"qpcFrequency\":" << frequency
            << ",\"armToFirstCaptureQpcTicks\":" << (first_capture_qpc ? first_capture_qpc - arm_qpc : 0)
            << ",\"requestedFrames\":" << target << ",\"observedFrames\":" << observed
            << ",\"samplingMode\":" << std::quoted(paced ? "paced_qpc" : "native_every_present")
            << ",\"tileLimit\":" << ((uint64_t(width) + 15) / 16) * ((uint64_t(height) + 15) / 16)
            << ",\"maxWriterPayloadBytes\":" << max_writer_bytes << ",\"peakWriterPayloadBytes\":" << peak_writer_bytes
            << ",\"maxWriterFrames\":" << target << ",\"peakWriterFrames\":" << peak_writer_frames
            << ",\"writerMode\":" << std::quoted(spill_present ? "burst_with_memory_pressure_spill" : "deferred_burst")
            << (test_faults.empty() ? "" : ",\"testFaults\":") << (test_faults.empty() ? std::string() : '"' + test_faults + '"')
            << ",\"spillStartedPresent\":" << spill_present << ",\"spillReason\":" << std::quoted(spill_reason ? spill_reason : "")
            << ",\"writerPressurePresents\":" << writer_pressure_presents
            << ",\"writerLockContentionPresents\":" << writer_contention_presents
            << ",\"lastCapturedQpc\":" << last_capture_qpc << ",\"firstFileWriteQpc\":" << first_file_write_qpc
            << ",\"initialAvailablePhysicalBytes\":" << startup_memory.physical
            << ",\"initialAvailableCommitBytes\":" << startup_memory.commit
            << ",\"physicalMemoryReserveBytes\":" << startup_memory.physical_reserve
            << ",\"commitMemoryReserveBytes\":" << startup_memory.commit_reserve
            << ",\"missingRequestedFrames\":" << expected - published.size()
            << ",\"unpublishedAcceptedFrames\":" << observed - published.size()
            << ",\"maxQueuedFrames\":" << fan_operation_ring_size
            << ",\"peakQueuedFrames\":" << peak_queue << ",\"pressureWaitMs\":0,\"faultPresent\":" << fault_present
            << ",\"idleBaseline\":{\"presentCount\":" << idle.count
            << ",\"firstPresent\":" << (idle.count ? idle.last_present - idle.count + 1 : 0)
            << ",\"lastPresent\":" << (idle.count ? idle.last_present : 0) << ",\"qpc\":[";
        for (unsigned i = 0; i < idle.count; ++i) {
            if (i) out << ',';
            out << idle.ticks[(idle.next + idle.ticks.size() - idle.count + i) % idle.ticks.size()];
        }
        out << "]}";
        if (generic)
            out << ",\"genericKeys\":" << generic_keys << ",\"genericDiagnostics\":" << generic_diagnostics
                << ",\"layerModel\":\"affine_rgb_black_white_plates_gray_check\""
                << ",\"assetIdentification\":\"session_generic_draw_keys_from_preset_comparison\"";
        if (manual_stop) {
            out << ",\"manualStopMode\":true,\"requestedFrameCount\":" << target
                << ",\"frameCount\":" << published.size() << ",\"matchedTarget\":" << (matched_target ? "true" : "false");
            if (stop_reason) out << ",\"stopReason\":" << std::quoted(stop_reason);
        }
        if (reference) {
            // 0.8.0-dev: present only when the take asked for a reference.
            out << ",\"referenceMode\":\"selected_interval\",\"referenceTileBytes\":" << fan_reference_tile_bytes
                << ",\"referenceQueueBytes\":" << reference_queue_limit
                << ",\"referencePeakQueueBytes\":" << peak_reference_bytes
                << ",\"referenceSampling\":" << (continuous ? "\"continuous\"" : "\"head_then_doubling\"")
                << ",\"referenceHeadFrames\":" << head_frames << ",\"referenceIntervalHead\":" << interval_head
                << ",\"referenceFinalStride\":" << stride
                << ",\"referenceThinned\":" << thinned
                << ",\"referenceDisabled\":" << std::quoted(reference_disabled ? reference_disabled : "")
                << ",\"referenceCounts\":{";
            for (size_t i = 1; i < reference_counts.size(); ++i) {
                if (i > 1) out << ',';
                out << std::quoted(fan_reference_state_name(static_cast<fan_reference_state>(i))) << ':' << reference_counts[i];
            }
            out << '}';
        }
        if (stage) {
            // Experimental, diagnostic only: rule C, not proof that an effect is complete.
            out << ",\"stageMode\":\"rule_c_blended_full_target_rgba16f\""
                << ",\"stageQueueBytes\":" << stage_queue_limit << ",\"stagePeakQueueBytes\":" << peak_stage_bytes
                << ",\"stageFinalStride\":" << stage_stride << ",\"stageHead\":" << stage_head
                << ",\"stageDisabled\":" << std::quoted(stage_disabled ? stage_disabled : "") << ",\"stageCounts\":{";
            for (size_t i = 1; i < stage_counts.size(); ++i) {
                if (i > 1) out << ',';
                const auto state = static_cast<fan_reference_state>(i);
                out << std::quoted(state == fan_reference_state::no_selection ? "no_stage_draw" : fan_reference_state_name(state))
                    << ':' << stage_counts[i];
            }
            out << '}';
        }
        if (request_present)
            out << ",\"autoStart\":true,\"requestPresent\":" << request_present
                << ",\"triggerPresent\":" << trigger_present;
        if (tower) {
            const auto *qualification = tower_group_frames
                ? (tower_partial_frames ? "complete_and_provisional_partial_groups" : "complete_groups_only")
                : (tower_partial_frames ? "provisional_partial_groups_only" : "no_matched_groups");
            out << ",\"assetIdentification\":\"isolated_selected_preview_with_ordered_draw_signatures\""
                << ",\"towerGroupFrames\":" << tower_group_frames << ",\"towerPartialGroupFrames\":" << tower_partial_frames
                << ",\"towerGroupQualification\":" << std::quoted(qualification)
                << ",\"towerFaultMatchedMask\":" << tower_fault_mask
                << ",\"towerFaultMissingMask\":" << (status ? tower_ground::complete_mask ^ tower_fault_mask : 0)
                << ",\"towerFaultDrawOrdinal\":" << tower_fault_draw;
        }
        if (paced) {
            out << ",\"sampleGrid\":{\"originQpc\":" << pacing.origin << ",\"rate\":" << pacing.rate
                // Slot k is planned at phaseQpc + (k - phaseSlot) * qpcFrequency / rate (S6e).
                << ",\"phaseQpc\":" << pacing.phase_qpc << ",\"phaseSlot\":" << pacing.phase_slot
                << ",\"earlyToleranceQpcTicks\":" << pacing.tolerance << ",\"missedSlots\":" << pacing.missed_slots
                << ",\"maxObservedPresents\":" << pacing.max_presents << ",\"maxElapsedQpcTicks\":" << pacing.max_elapsed
                << "},\"observedGamePresents\":" << pacing.observations.size() << ",\"observedPresents\":[";
            bool first = true;
            for (const auto &entry : pacing.observations) {
                if (!first) out << ',';
                first = false;
                out << "{\"present\":" << entry.present << ",\"qpc\":" << entry.qpc << ",\"scheduleSlot\":";
                if (entry.slot < 0) out << "null";
                else out << entry.slot;
                out << '}';
            }
            out << ']';
        }
        out << ",\"frames\":[";
        for (size_t i = 0; i < published.size(); ++i) {
            if (i) out << ',';
            out << published[i];
        }
        out << "]}\n";
        return publish_new(path, out.str());
    }
};

struct fan_operation_session {
    bool active = false, busy = false, retired = false, sealed = false, accepting = false, paced = false, tower = false;
    bool generic = false;
    bool stop_requested = false;
    const char *stop_reason = nullptr;
    unsigned observed = 0, peak_queue = 0, fault_present = 0;
    uint64_t drain_started = 0;
    uint64_t next_cancel_poll = 0, next_memory_poll = 0, remaining_memory = 0;
    unsigned writer_pressure_presents = 0, writer_contention_presents = 0;
    int64_t last_qpc = 0;
    int64_t first_capture_qpc = 0;
    const char *fault = nullptr;
    tower_ground::group tower_group;
    unsigned tower_group_frames = 0, tower_partial_frames = 0, tower_fault_mask = 0;
    size_t tower_fault_draw = 0;
    fan_operation_gpu gpu;
    bool reference = false;
    fan_reference_gpu ref;
    bool stage_enabled = false;   // experimental rule C window (diagnostic)
    fan_reference_gpu stage;
    // Codex 2026-12-12: references are spread over the whole take instead of
    // first come, first served. Every frame of the opening is kept; after it,
    // frames on a stride that doubles whenever the budget fills, freeing the
    // queued references that fall off the new grid. Strides are powers of two
    // and the stage stride is never below the interval stride, so every planned
    // stage sample is also a planned interval sample (actual files may still
    // differ: a window can be incomparable, give up or fail on its own).
    // The opening of each window may use at most half of that window's budget,
    // charged once per accepted reference; past that it ends early for the
    // window (stage_head <= interval_head <= head). Planned stage samples lie
    // on the interval grid; actual pairs are checked per Present.
    struct sampling_grid {
        bool continuous = false;
        unsigned head = 30, interval_head = 30, stage_head = 30, stride = 1, stage_stride = 1;
        uint64_t interval_head_bytes = 0, stage_head_bytes = 0;
        static constexpr unsigned max_stride = 1u << 12;
        // Grid origin is frame 0 (S6c): a window whose opening ended early goes on
        // straight onto the grid, without a gap up to `head`.
        bool on(unsigned index, bool stage_window) const {
            if (continuous || index < (stage_window ? stage_head : interval_head)) return true;
            return index % (stage_window ? stage_stride : stride) == 0;
        }
    } sampling;
    // Per sampled frame (stage window containment, S6d): whether a selected draw
    // was replayed, its RT0 resource (compared by identity only, never
    // dereferenced), and the draw order of the first and last selected and
    // rule C draws.
    bool selection_seen = false;
    const void *selection_target = nullptr;
    unsigned draw_ordinal = 0, selection_first = UINT_MAX, selection_last = 0, stage_first = UINT_MAX, stage_last = 0;
    operation_trigger trigger;
    fan_operation_pacing pacing;
    std::array<unsigned, 3> roles{};
    std::deque<fan_operation_frame> queued;
    std::shared_ptr<fan_operation_writer> writer;
};
fan_operation_session operation_capture;

// Called with the gate held, right after a selected draw's private replay.
void reference_selected(std::unique_lock<std::mutex> &lock, ID3D11DeviceContext *context, ID3D11RenderTargetView *target) {
    auto &s = operation_capture;
    reference_selected_in_callback = true;
    s.selection_seen = true;
    if (target) {
        ComPtr<ID3D11Resource> resource;
        target->GetResource(&resource);
        if (!s.selection_target) s.selection_target = resource.Get();
        else if (s.selection_target != resource.Get()) s.selection_target = reinterpret_cast<const void *>(uintptr_t(1));
    }
    if (!s.reference || s.fault || s.ref.disabled) return;
    lock.unlock();
    s.ref.selected(context, target, s.gpu.plate_views[0].Get(), s.gpu.plate_views[1].Get(), s.generic);
    lock.lock();
}

// Any event on the immediate context that is not a selected draw: if a run of
// selected draws just ended, copy `after` before this event can write it.
void reference_event(api::command_list *list) {
    if (!list || !reference_armed.load(std::memory_order_relaxed)) return;
    // The whole callback holds the gate (S6e): Present, its window resets, the
    // take's seal and teardown all need the gate, so none of them can run while
    // a reference window is being settled; while Present itself has released
    // the gate around GPU work it keeps s.busy set, and this callback returns.
    counted_reference_callback callback;
    std::unique_lock lock(gate);
    auto &s = operation_capture;
    if (!s.active || !s.reference || !recording || immediate != list || s.busy ||
        !(s.ref.after_due || s.stage.after_due)) return;
    auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
    if (!context || context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return;
    ++active_reference_callbacks;
    callback.active = true;
    s.ref.settle(context);
    s.stage.settle(context);
}

// Rule C (experimental stage window): a draw with blending enabled whose RT0
// is a single-subresource texture of the full target size viewed as RGBA16F.
bool stage_rule_draw(ID3D11DeviceContext *context, ID3D11RenderTargetView *rtv, unsigned width, unsigned height) {
    if (!rtv) return false;
    ComPtr<ID3D11BlendState> blend;
    FLOAT factor[4]{};
    UINT mask = 0;
    context->OMGetBlendState(&blend, factor, &mask);
    if (!blend) return false;
    D3D11_BLEND_DESC desc{};
    blend->GetDesc(&desc);
    if (!desc.RenderTarget[0].BlendEnable) return false;
    D3D11_RENDER_TARGET_VIEW_DESC view{};
    rtv->GetDesc(&view);
    if (view.Format != DXGI_FORMAT_R16G16B16A16_FLOAT || view.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D) return false;
    ComPtr<ID3D11Resource> resource;
    rtv->GetResource(&resource);
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(resource.As(&texture))) return false;
    D3D11_TEXTURE2D_DESC t{};
    texture->GetDesc(&t);
    return t.Width == width && t.Height == height;
}

// End of every draw callback of an operation take with a reference (before
// the original draw executes): a non-selected draw ends a run of selected
// draws; a rule C draw opens or extends the stage window, any other draw
// closes a run of rule C draws.
void reference_draw(api::command_list *list, bool selected) {
    if (!list || !reference_armed.load(std::memory_order_relaxed)) return;
    counted_reference_callback callback;   // released after the gate (declared first)
    std::unique_lock lock(gate);           // held for the whole callback, see reference_event
    auto &s = operation_capture;
    if (!s.active || !s.reference || !recording || immediate != list || s.busy) return;
    auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
    if (!context || context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return;
    ++active_reference_callbacks;
    callback.active = true;
    const bool stage = s.stage_enabled && !s.stage.disabled && !s.fault;
    const unsigned ordinal = ++s.draw_ordinal;
    if (selected) {
        s.selection_first = std::min(s.selection_first, ordinal);
        s.selection_last = ordinal;
    }
    if (!selected) s.ref.settle(context);
    if (!stage) return;
    ComPtr<ID3D11RenderTargetView> rtv;
    context->OMGetRenderTargets(1, &rtv, nullptr);
    if (stage_rule_draw(context, rtv.Get(), s.gpu.width, s.gpu.height)) {
        s.stage.selected(context, rtv.Get(), s.gpu.plate_views[0].Get(), s.gpu.plate_views[1].Get(), s.generic);
        s.stage_first = std::min(s.stage_first, ordinal);
        s.stage_last = ordinal;
    } else {
        s.stage.settle(context);
    }
}


bool waiting_for_operation_trigger() { return operation_capture.trigger.waiting(); }

void stop_operation(const char *fault, unsigned present, unsigned tower_mask = 0, size_t tower_draw = 0) {
    auto &s = operation_capture;
    if (!s.fault || present < s.fault_present) {
        s.fault = fault;
        s.fault_present = present;
        s.tower_fault_mask = tower_mask;
        s.tower_fault_draw = tower_draw;
    }
    s.accepting = false;
    recording = false;
    if (!s.drain_started) s.drain_started = GetTickCount64();
}

void seal_operation(bool swapchain_destroyed);
void finish_operation(std::unique_lock<std::mutex> &lock);

void begin_operation(std::unique_lock<std::mutex> &lock, api::swapchain *swapchain, int64_t qpc, bool paced, bool tower,
                     bool auto_start, bool manual_stop, const std::string *generic_keys = nullptr, bool reference = false,
                     bool stage = false, bool continuous = false) {
    auto &s = operation_capture;
    s = {};
    s.reference = reference;
    s.stage_enabled = reference && stage;
    s.sampling.continuous = continuous;
    s.sampling.head = s.sampling.interval_head = s.sampling.stage_head = reference_head_frames;
    s.stage.stage_window = true;
    s.active = s.busy = true;
    s.paced = paced;
    s.tower = tower;
    s.generic = generic_keys != nullptr;
    const auto desc = swapchain->get_device()->get_resource_desc(swapchain->get_current_back_buffer());
    const bool valid_geometry = desc.type == api::resource_type::texture_2d &&
        (tower ? tower_ground::valid_target(desc.texture.width, desc.texture.height) :
                 dp::valid_full_target(desc.texture.width, desc.texture.height));
    const auto width = valid_geometry ? desc.texture.width : 0;
    const auto height = valid_geometry ? desc.texture.height : 0;
    LARGE_INTEGER frequency{};
    QueryPerformanceFrequency(&frequency);
    s.last_qpc = qpc;
    const auto memory = operation_memory_status();
    const uint64_t max_frame_bytes = 32 + ((uint64_t(width) + 15) / 16) *
        ((uint64_t(height) + 15) / 16) * fan_operation_tile_bytes;
    // Account for the staging buffers plus the driver's private GPU
    // allocations before those resources have been created.
    const auto gpu_allowance = 2 * fan_operation_ring_size * max_frame_bytes;
    const fan_operation_memory budget{memory.ullAvailPhys, memory.ullAvailPageFile,
        std::max(2 * operation_gib, memory.ullTotalPhys / 8) + gpu_allowance,
        std::max(2 * operation_gib, memory.ullTotalPhys / 16) + gpu_allowance};
    s.remaining_memory = operation_spool_headroom(budget);
    const auto byte_limit = static_cast<size_t>(std::min(operation_spool_ceiling, s.remaining_memory));
    const auto baseline = idle_present_qpc.last_present + 1 == presents ? idle_present_qpc : idle_present_qpc_window{};
    idle_present_qpc = {};
    s.writer = std::make_shared<fan_operation_writer>(report_path, host_name(), request_token, session_shot,
        requested_sequence_frames, presents, qpc, frequency.QuadPart, width, height, byte_limit, budget, baseline,
        paced, tower, manual_stop, reference, reference_queue_bytes, s.stage_enabled);
    // At most a quarter of the reference budget, whatever the lab profile says.
    s.writer->stage_queue_limit = std::min(stage_queue_bytes, reference_queue_bytes / 4);
    if (reference_test.any() || reference_disk_extra_reserve) {
        std::ostringstream faults;
        // Not a fault injection, but a lab limit that changes where references go (S6e).
        if (reference_disk_extra_reserve) faults << "lab_reference_disk_reserve_gib:" << (reference_disk_extra_reserve >> 30) << ';';
        if (reference_test.busy_mask)
            faults << "busy:" << reference_test.busy_mask << ',' << reference_test.busy_first << ','
                   << reference_test.busy_count << ',' << reference_test.busy_attempts << ',' << reference_test.busy_phase << ';';
        if (reference_test.stale_memory) faults << "stale_memory;";
        if (reference_test.memory_ceiling) faults << "memory_ceiling_mib:" << (reference_test.memory_ceiling >> 20) << ';';
        if (reference_test.disk_headroom) faults << "disk_headroom_mib:" << (reference_test.disk_headroom >> 20) << ';';
        s.writer->test_faults = faults.str();
    }
    s.writer->continuous = continuous;
    s.writer->head_frames = s.writer->interval_head = s.writer->stage_head = s.sampling.head;
    if (generic_keys) s.writer->generic_keys = *generic_keys;
    if (auto_start) {
        s.trigger.arm(presents, qpc, GetTickCount64());
        s.writer->request_present = presents;
    }
    auto *context = immediate ? reinterpret_cast<ID3D11DeviceContext *>(immediate->get_native()) : nullptr;
    lock.unlock();
    const char *fault = nullptr;
    if (!valid_geometry)
        fault = "operation_unsupported_swapchain_size";
    else if (!context || qpc <= 0 || frequency.QuadPart <= 0)
        fault = "operation_context_or_clock_unavailable";
    else if (paced && !s.pacing.start(qpc, frequency.QuadPart, requested_sequence_frames))
        fault = "operation_paced_clock_unsupported";
    else if (!memory.dwLength)
        fault = "operation_system_memory_query_failed";
    else if (byte_limit < 2 * max_frame_bytes)
        fault = "operation_insufficient_memory_reserve";
    else
        fault = s.gpu.prepare(context, width, height, s.generic);
    if (!fault && s.reference) {
        // Reference resources up front for the expected RT0 (see fan_reference_gpu::prepare).
        D3D11_TEXTURE2D_DESC expected{};
        expected.Width = width;
        expected.Height = height;
        expected.MipLevels = expected.ArraySize = expected.SampleDesc.Count = 1;
        expected.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
        D3D11_RENDER_TARGET_VIEW_DESC view{};
        view.Format = expected.Format;
        view.ViewDimension = D3D11_RTV_DIMENSION_TEXTURE2D;
        if (const auto *reference_fault = s.ref.prepare(context, expected, view, s.gpu.plate_views[0].Get(),
                                                        s.gpu.plate_views[1].Get(), s.generic))
            s.ref.disabled = reference_fault;
        if (s.stage_enabled)
            if (const auto *stage_fault = s.stage.prepare(context, expected, view, s.gpu.plate_views[0].Get(),
                                                          s.gpu.plate_views[1].Get(), s.generic))
                s.stage.disabled = stage_fault;
    }
    lock.lock();
    if (fault) stop_operation(fault, presents);
    if (manual_stop && !s.fault && !publish_new(s.writer->path + L".recording.json", "{\"requestToken\":\"" +
            s.writer->token + "\",\"manualStopMode\":true,\"armPresent\":" + std::to_string(s.writer->arm_present) + "}\n"))
        stop_operation("operation_recording_marker_failed", presents);
    s.accepting = recording = !s.fault;
    reference_armed = s.reference && s.accepting;
    s.busy = false;
    if (s.retired) {
        seal_operation(true);
        finish_operation(lock);
    }
}

// Invoked while the original draw is still pending and under the same native
// context scope used by the existing pixel probe. Return lets ReShade execute
// the original draw once after the private state is restored.
void record_operation(std::unique_lock<std::mutex> &lock, api::command_list *list, ID3D11DeviceContext *context,
                      ID3D11RenderTargetView *target, const native_draw_scope &scope, const draw_arguments &args,
                      const draw &row, DXGI_FORMAT format, bool coverage, bool lightning, bool add,
                      bool expected_blend, unsigned interval) {
    auto &s = operation_capture;
    if (!s.active || s.fault || !recording) return;
    if (s.busy) {
        stop_operation("operation_draw_during_present", interval + 1);
        return;
    }
    const auto &blend = row.blend;
    if (!row.reflected || !target || !expected_blend || format != DXGI_FORMAT_R16G16B16A16_FLOAT) {
        stop_operation("operation_unsupported_fan_draw", interval + 1);
        return;
    }
    if (!scope.known_threading() || active_graphics_queries(list)) {
        stop_operation("operation_unsafe_graphics_query_or_context", interval + 1);
        return;
    }
    if (coverage && (blend.SrcBlend != D3D11_BLEND_SRC_ALPHA || blend.SrcBlendAlpha != D3D11_BLEND_ZERO ||
        blend.DestBlendAlpha != D3D11_BLEND_INV_SRC_ALPHA || blend.BlendOpAlpha != D3D11_BLEND_OP_ADD ||
        blend.RenderTargetWriteMask != D3D11_COLOR_WRITE_ENABLE_ALL)) {
        stop_operation("operation_unsupported_coverage_alpha_equation", interval + 1);
        return;
    }
    const auto role = coverage ? fan_operation_role::coverage : (lightning ? fan_operation_role::screen : fan_operation_role::add);
    const auto index = static_cast<unsigned>(role);
    const bool clear = !s.gpu.source_id;
    lock.unlock();
    const auto *fault = s.gpu.replay(context, target, args, role, add && blend.SrcBlend == D3D11_BLEND_SRC_ALPHA, clear);
    lock.lock();
    if (fault) stop_operation(fault, interval + 1);
    else {
        ++s.roles[index];
        reference_selected(lock, context, target);
    }
}

void record_tower_operation(std::unique_lock<std::mutex> &lock, api::command_list *list, ID3D11DeviceContext *context,
                            ID3D11RenderTargetView *target, const native_draw_scope &scope, const draw &row,
                            DXGI_FORMAT format, unsigned interval) {
    auto &s = operation_capture;
    if (!s.active || !s.tower || s.fault || !recording) return;
    const int member = tower_ground::classify(row);
    // Other effects can use individual textures from the tower inventory.
    // Only a classified combination may start an isolated preview take.
    if (s.trigger.waiting() && member < 0 && !s.tower_group.mask) {
        if (!row.reflected) s.trigger.unobserved = true;
        return;
    }
    const auto *fault = s.tower_group.error_for(member);
    if (!fault && (s.busy || !scope.known_threading() || active_graphics_queries(list)))
        fault = "operation_tower_unsafe_graphics_query_or_context";
    if (!fault && (!target || format != DXGI_FORMAT_R16G16B16A16_FLOAT))
        fault = "operation_tower_unsupported_color_target";
    if (!fault) {
        // Tower Alpha Over stores the source alpha in the game target. The
        // private control instead measures only its destination factor.
        const auto role = static_cast<fan_operation_role>(tower_ground::draws[member].blend);
        const bool clear = !s.gpu.source_id;
        lock.unlock();
        fault = s.gpu.replay(context, target, row.args, role, role == fan_operation_role::add, clear);
        lock.lock();
        if (!fault) {
            s.tower_group.accept(member);
            ++s.roles[static_cast<unsigned>(role)];
            reference_selected(lock, context, target);
        }
    }
    if (fault) stop_operation(fault, interval + 1, s.tower_group.mask, row.draw_ordinal);
}

// Generic sessions: one selected draw whose session-scoped generic key the
// plugin requested. Invoked before the original draw, like record_operation.
void record_generic_operation(std::unique_lock<std::mutex> &lock, api::command_list *list, ID3D11DeviceContext *context,
                              ID3D11RenderTargetView *target, const native_draw_scope &scope, const draw_arguments &args,
                              unsigned interval) {
    auto &s = operation_capture;
    if (!s.active || !s.generic || s.fault || !recording) return;
    const char *fault = nullptr;
    if (s.busy || !scope.known_threading() || active_graphics_queries(list))
        fault = "operation_unsafe_graphics_query_or_context";
    else if (!target)
        fault = "generic_missing_color_target";
    if (!fault) {
        const bool clear = !s.gpu.source_id;
        lock.unlock();
        fault = s.gpu.replay_generic(context, target, args, clear);
        lock.lock();
    }
    if (fault) stop_operation(fault, interval + 1);
    else {
        ++s.roles[2];
        reference_selected(lock, context, target);
    }
}

// Only the 8-byte counter crosses from GPU to CPU first. A later Present
// schedules one exactly sized staging copy from the still-owned GPU slot.
const char *stage_operation_payload(ID3D11DeviceContext *context, fan_operation_frame &frame, fan_operation_gpu &gpu) {
    if (frame.slot >= gpu.ring.size() || frame.payload_staged) return nullptr;
    auto &slot = gpu.ring[frame.slot];
    D3D11_MAPPED_SUBRESOURCE map{};
    const auto result = context->Map(slot.status.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING) return "busy";
    if (FAILED(result)) return "operation_count_read_failed";
    std::array<uint32_t, 2> status;
    std::memcpy(status.data(), map.pData, sizeof(status));
    context->Unmap(slot.status.Get(), 0);
    // Bit 1: non-finite or out-of-range value. Bit 2 (generic only): the gray
    // plate disagreed with the black/white affine model somewhere.
    if (status[0] > gpu.tile_capacity || (status[1] & ~2u)) return "operation_unrepresentable_native_value";
    frame.affine_mismatch = (status[1] & 2u) != 0;
    frame.tiles = status[0];
    if (frame.tiles) {
        const D3D11_BOX payload{fan_operation_status_bytes, 0, 0,
            fan_operation_status_bytes + frame.tiles * fan_operation_tile_bytes, 1, 1};
        context->CopySubresourceRegion(slot.staging.Get(), 0, 0, 0, 0, slot.packed.Get(), 0, &payload);
    } else {
        slot.busy = false;
        frame.slot = fan_operation_ring_size;
    }
    frame.payload_staged = true;
    return nullptr;
}

const char *collect_operation(ID3D11DeviceContext *context, fan_operation_frame &frame, fan_operation_gpu &gpu) {
    const auto started = std::chrono::steady_clock::now();
    const auto payload_size = size_t(frame.tiles) * fan_operation_tile_bytes;
    ID3D11Buffer *staging = nullptr;
    D3D11_MAPPED_SUBRESOURCE map{};
    if (frame.slot < gpu.ring.size()) {
        if (!frame.payload_staged) return "busy";
        staging = gpu.ring[frame.slot].staging.Get();
        const auto result = context->Map(staging, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
        if (result == DXGI_ERROR_WAS_STILL_DRAWING) return "busy";
        if (FAILED(result)) return "operation_staging_read_failed";
    }
    frame.byte_count = 32 + payload_size;
    frame.bytes.reset(new (std::nothrow) char[frame.byte_count]);
    if (!frame.bytes) {
        if (staging) context->Unmap(staging, 0);
        return "operation_cpu_copy_failed";
    }
    if (staging) {
        std::memcpy(frame.bytes.get() + 32, map.pData, payload_size);
        context->Unmap(staging, 0);
        gpu.ring[frame.slot].busy = false;
        frame.slot = fan_operation_ring_size;
    }
    const uint32_t fields[] = {gpu.width, gpu.height, fan_operation_tile_edge, frame.tiles, frame.index, frame.present};
    std::memcpy(frame.bytes.get(), "FANOP002", 8);
    for (size_t i = 0; i < std::size(fields); ++i)
        fan_rt0_tiles::store_u32(frame.bytes.get() + 8 + 4 * i, fields[i]);
    frame.readback_us = sequence_microseconds(std::chrono::steady_clock::now() - started);
    return nullptr;
}

void drop_reference(fan_reference_payload &p, fan_reference_gpu &gpu, const char *reason) {
    if (p.slot < gpu.ring.size()) gpu.ring[p.slot].busy = false;
    p.slot = fan_reference_ring_size;
    p.bytes.reset();
    p.byte_count = 0;
    p.state = fan_reference_state::skipped;
    p.reason = reason;
}

// Retire attempts a ready main frame waits for a busy reference readback.
constexpr unsigned fan_reference_max_waits = 6;

// Fixture only (TestReferenceBusy): report this window's readback as busy.
// `pixels`: false for the count readback (staging), true for the pixel readback (collect).
inline bool reference_test_busy(fan_reference_payload &p, bool stage_window, unsigned index, bool pixels) {
    const auto &t = reference_test;
    if (!(t.busy_mask & (stage_window ? 2u : 1u)) || !(t.busy_phase & (pixels ? 2u : 1u)) ||
        index < t.busy_first || index - t.busy_first >= t.busy_count)
        return false;
    auto &tries = pixels ? p.test_busy_pixel_tries : p.test_busy_tries;
    if (t.busy_attempts && tries >= t.busy_attempts) return false;
    ++tries;
    return true;
}

// Never faults the take: a reference problem only drops this frame's window.
const char *stage_reference_payload(ID3D11DeviceContext *context, fan_reference_payload &p, fan_reference_gpu &gpu,
                                    unsigned index) {
    if (p.slot >= gpu.ring.size() || p.staged) return nullptr;
    if (reference_test_busy(p, gpu.stage_window, index, false)) return "busy";
    auto &slot = gpu.ring[p.slot];
    D3D11_MAPPED_SUBRESOURCE map{};
    const auto result = context->Map(slot.status.Get(), 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
    if (result == DXGI_ERROR_WAS_STILL_DRAWING) return "busy";
    if (FAILED(result)) {
        drop_reference(p, gpu, gpu.why("reference_count_read_failed", "stage_count_read_failed"));
        return nullptr;
    }
    std::array<uint32_t, 2> status;
    std::memcpy(status.data(), map.pData, sizeof(status));
    context->Unmap(slot.status.Get(), 0);
    if (status[0] > gpu.tile_capacity || (status[1] & ~1u)) {
        drop_reference(p, gpu, gpu.why("reference_unrepresentable_count", "stage_unrepresentable_count"));
        return nullptr;
    }
    p.nonfinite = (status[1] & 1u) != 0;
    p.tiles = status[0];
    if (p.tiles) {
        const D3D11_BOX payload{fan_reference_status_bytes, 0, 0,
            fan_reference_status_bytes + p.tiles * fan_reference_tile_bytes, 1, 1};
        context->CopySubresourceRegion(slot.staging.Get(), 0, 0, 0, 0, slot.packed.Get(), 0, &payload);
    } else {
        slot.busy = false;
        p.slot = fan_reference_ring_size;
    }
    p.staged = true;
    return nullptr;
}

const char *collect_reference(ID3D11DeviceContext *context, fan_reference_payload &p, fan_reference_gpu &gpu,
                              unsigned index, unsigned present) {
    if (p.state != fan_reference_state::captured || p.bytes) return nullptr;
    const auto payload_size = size_t(p.tiles) * fan_reference_tile_bytes;
    ID3D11Buffer *staging = nullptr;
    D3D11_MAPPED_SUBRESOURCE map{};
    if (p.slot < gpu.ring.size()) {
        if (!p.staged) return "busy";
        if (reference_test_busy(p, gpu.stage_window, index, true)) return "busy";
        staging = gpu.ring[p.slot].staging.Get();
        const auto result = context->Map(staging, 0, D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
        if (result == DXGI_ERROR_WAS_STILL_DRAWING) return "busy";
        if (FAILED(result)) {
            drop_reference(p, gpu, gpu.why("reference_staging_read_failed", "stage_staging_read_failed"));
            return nullptr;
        }
    }
    p.byte_count = 32 + payload_size;
    p.bytes.reset(new (std::nothrow) char[p.byte_count]);
    if (!p.bytes) {
        if (staging) context->Unmap(staging, 0);
        drop_reference(p, gpu, gpu.why("reference_cpu_copy_failed", "stage_cpu_copy_failed"));
        return nullptr;
    }
    if (staging) {
        std::memcpy(p.bytes.get() + 32, map.pData, payload_size);
        context->Unmap(staging, 0);
        gpu.ring[p.slot].busy = false;
        p.slot = fan_reference_ring_size;
    }
    const uint32_t fields[] = {gpu.desc.Width, gpu.desc.Height, fan_reference_tile_edge, p.tiles, index, present};
    std::memcpy(p.bytes.get(), gpu.stage_window ? "FANSTG01" : "FANREF01", 8);
    for (size_t i = 0; i < std::size(fields); ++i)
        fan_rt0_tiles::store_u32(p.bytes.get() + 8 + 4 * i, fields[i]);
    return nullptr;
}

// Called with the writer mutex held and after the grid grew: frees the queued,
// not yet written references that fall off the new grid. The writer thread
// moves a frame out of pending under the same mutex before writing it.
template<class Grid> void thin_references(fan_operation_writer &writer, const Grid &grid) {
    const auto thin = [&](unsigned index, fan_reference_payload &ref, fan_reference_payload &stage) {
        for (auto *window : {&ref, &stage}) {
            const bool stage_window = window == &stage;
            if (!window->bytes || grid.on(index, stage_window)) continue;
            writer.reference_bytes -= window->byte_count;
            if (stage_window) writer.stage_bytes -= window->byte_count;
            window->bytes.reset();
            window->byte_count = 0;
            window->state = fan_reference_state::skipped;
            window->reason = stage_window ? "stage_sampled_out" : "reference_sampled_out";
            ++writer.thinned;
        }
    };
    for (size_t i = writer.write_cursor; i < writer.pending.size(); ++i)
        thin(writer.pending[i].index, writer.pending[i].ref, writer.pending[i].stage);
    // References whose main frame is already on disk wait in `deferred` (S6d).
    for (auto &d : writer.deferred) thin(d.index, d.ref, d.stage);
    writer.stride = grid.stride;
    writer.stage_stride = grid.stage_stride;
}

// At Present: settle a window and, if its interval/stage stayed comparable,
// dispatch its pack into a free slot. Called with the gate held.
void dispatch_reference(std::unique_lock<std::mutex> &lock, ID3D11DeviceContext *context, fan_reference_gpu &gpu,
                        fan_reference_payload &p, bool on_grid, bool plates = true, const char *conflict = nullptr) {
    lock.unlock();
    gpu.settle(context);
    lock.lock();
    if (gpu.disabled) {
        p.state = fan_reference_state::skipped;
        p.reason = gpu.disabled;
    } else if (gpu.incomparable) {
        p.state = fan_reference_state::incomparable;
        p.reason = gpu.incomparable;
    } else if (!gpu.started) {
        p.state = fan_reference_state::no_selection;
    } else if (conflict) {
        p.state = fan_reference_state::incomparable;
        p.reason = conflict;
    } else if (!on_grid) {
        p.state = fan_reference_state::skipped;
        p.reason = gpu.why("reference_sampled_out", "stage_sampled_out");
    } else {
        const auto open_slot = std::find_if(gpu.ring.begin(), gpu.ring.end(), [](const auto &c) { return !c.busy; });
        if (open_slot == gpu.ring.end()) {
            p.state = fan_reference_state::skipped;
            p.reason = gpu.why("reference_ring_full", "stage_ring_full");
        } else {
            p.slot = static_cast<unsigned>(open_slot - gpu.ring.begin());
            open_slot->busy = true;
            p.state = fan_reference_state::captured;
            lock.unlock();
            context->ExecuteCommandList(plates ? open_slot->pack.Get() : open_slot->pack_plain.Get(), TRUE);
            lock.lock();
        }
    }
}

void seal_operation(bool swapchain_destroyed) {
    auto &s = operation_capture;
    if (s.sealed) return;
    // Present never waits on the writer. Destruction may have no future
    // Present from which to retry taking this short, in-memory lock.
    std::unique_lock lock(s.writer->mutex, std::defer_lock);
    if (swapchain_destroyed) lock.lock();
    else if (!lock.try_lock()) return;
    if (s.fault && (!s.writer->fault || s.fault_present < s.writer->fault_present)) {
        s.writer->fault = s.fault;
        s.writer->fault_present = s.fault_present;
    }
    s.writer->observed = s.observed;
    s.writer->stop_reason = s.stop_reason;
    s.writer->peak_queue = s.peak_queue;
    s.writer->first_capture_qpc = s.first_capture_qpc;
    s.writer->last_capture_qpc = s.observed ? s.last_qpc : 0;
    s.writer->writer_pressure_presents = s.writer_pressure_presents;
    s.writer->writer_contention_presents = s.writer_contention_presents;
    s.writer->pacing = std::move(s.pacing);
    s.writer->tower_group_frames = s.tower_group_frames;
    s.writer->tower_partial_frames = s.tower_partial_frames;
    s.writer->tower_fault_mask = s.tower_fault_mask;
    s.writer->tower_fault_draw = s.tower_fault_draw;
    s.writer->reference_disabled = s.ref.disabled;
    s.writer->stage_disabled = s.stage.disabled;
    s.writer->sealed = true;
    s.sealed = fan_operation_writer::wake(s.writer);
    if (!s.sealed) {
        log::message(log::level::error, "Draw probe could not start the operation writer.");
        s.writer->finished = true;
    }
}

void finish_operation(std::unique_lock<std::mutex> &lock) {
    auto &s = operation_capture;
    auto retired_gpu = std::move(s.gpu);
    auto retired_reference = std::move(s.ref);
    auto retired_stage = std::move(s.stage);
    reference_armed = false;
    s.writer.reset();
    s.active = s.busy = false;
    retire_operation_after_draw = false;
    operation_mode = false;
    tower_operation_mode = false;
    generic_operation_mode = false;
    generic_identity_cache.reset();
    fan_active = false;
    immediate = nullptr;
    stop_request_watch();
    if (rearm_sidecar) advance_profile_shot();
    else done = true;
    lock.unlock();
}

void finish_retired_operation_after_draw() {
    // Swapchain destruction can happen while a direct draw is unwinding.
    // There might never be another Present to retire the GPU state.
    std::unique_lock lock(gate);
    auto &s = operation_capture;
    if (!s.active || !s.retired || s.busy || active_fan_callbacks.load() || active_reference_callbacks.load()) return;
    s.queued.clear();
    seal_operation(true);
    finish_operation(lock);
}

void observe_operation_trigger(api::command_queue *queue, unsigned present, int64_t qpc, uint64_t now) {
    auto &s = operation_capture;
    auto &trigger = s.trigger;
    trigger.unobserved |= deferred != 0 || active_graphics_queries(immediate);
    if (queue->get_immediate_command_list() != immediate) {
        stop_operation("operation_present_context_changed", present);
        return;
    }
    const bool matched = s.gpu.source_id != 0;
    if (const auto *fault = trigger.observe(present, qpc, now, matched, s.tower)) {
        stop_operation(fault, present);
        return;
    }
    if (!matched) {
        if (!trigger.waiting_announced && trigger.neutral_start_qpc) {
            if (!publish_new(s.writer->path + L".waiting.json", "{\"requestToken\":\"" + s.writer->token + "\"}\n"))
                stop_operation("operation_waiting_marker_failed", present);
            else trigger.waiting_announced = true;
        }
        return;
    }

    // No payload or writer work has been scheduled before this point. The
    // supported draws have already been replayed during their original interval.
    auto &writer = *s.writer;
    writer.trigger_present = present;
    writer.arm_present = trigger.previous_present;
    writer.arm_qpc = trigger.previous_qpc;
    if (!s.tower) {
        // One *observed* draw-free interval precedes the first effect draw.
        // Its zero-tile payload represents the neutral private transfer exactly.
        --writer.arm_present;
        writer.arm_qpc = trigger.neutral_start_qpc;
    }
    auto &pace = s.pacing;
    pace.origin = pace.phase_qpc = pace.selection_qpc = writer.arm_qpc;
    if (!s.tower) {
        fan_operation_frame neutral;
        neutral.present = trigger.previous_present;
        neutral.qpc = trigger.previous_qpc;
        neutral.schedule_slot = 0;
        neutral.selection_qpc = writer.arm_qpc;
        if (const auto *fault = pace.observe(writer.arm_present, neutral.present, neutral.qpc, false)) {
            stop_operation(fault, present);
            return;
        }
        s.queued.emplace_back(std::move(neutral));
        s.observed = s.peak_queue = 1;
        s.first_capture_qpc = trigger.previous_qpc;
        // Always select the trigger interval, including at 120/144 Hz. From
        // this real selection timestamp the usual 60 Hz scheduling resumes.
        pace.phase_qpc = pace.selection_qpc = trigger.previous_qpc;
        pace.phase_slot = pace.next_slot = 1;
    }
    if (!publish_new(writer.path + L".trigger.json", "{\"requestToken\":\"" + writer.token +
                     "\",\"triggerPresent\":" + std::to_string(present) + "}\n"))
        stop_operation("operation_trigger_marker_failed", present);
}

void operation_present(std::unique_lock<std::mutex> &lock, api::command_queue *queue, api::swapchain *swapchain, int64_t qpc) {
    auto &s = operation_capture;
    if (s.busy || active_fan_callbacks.load()) {
        if (!s.sealed) stop_operation("operation_overlapping_draw_or_present", presents);
        return;
    }
    if (s.writer->finished.load()) {
        if (!active_reference_callbacks.load()) finish_operation(lock);
        return;
    }
    if (s.sealed) return;
    s.busy = true;
    const unsigned current_present = presents;
    const bool selected = s.accepting && recording.load();
    if (!s.fault && s.writer->fault) stop_operation(s.writer->fault, current_present);
    const auto now = GetTickCount64();
    if (!s.fault && (s.writer->manual_stop ? s.accepting : now >= s.next_cancel_poll)) {
        s.next_cancel_poll = now + 100;
        const auto request = read_request();
        if (request == arm_request::cancel_fan) stop_operation("cancelled", current_present);
        else if (s.writer->manual_stop && request == arm_request::stop_save) s.stop_requested = true;
    }
    if (s.accepting && s.trigger.waiting()) {
        observe_operation_trigger(queue, current_present, qpc, now);
        if (s.accepting && s.trigger.waiting()) {
            // No capture, readback, or frame files while observing an idle scene.
            draw_count = indexed_count = deferred = 0;
            s.busy = false;
            return;
        }
    }
    if (!s.trigger.waiting() && s.paced && (s.accepting || (s.fault && current_present == s.fault_present))) {
        const auto *fault = s.pacing.observe(s.writer->arm_present, current_present, qpc,
                                            selected && (s.stop_requested || s.observed + 1 == s.writer->target));
        if (fault && s.accepting) stop_operation(fault, current_present);
    }
    if (s.paced && s.accepting && !selected) {
        // No selected draws in this interval. Leave GPU work and bulk CPU
        // readback to selected Presents, and decide before the next draws.
        recording = s.pacing.choose_next(qpc);
        s.busy = false;
        return;
    }
    if (!s.paced && recording && (presents != uint64_t(s.writer->arm_present) + s.observed + 1 || qpc <= s.last_qpc))
        stop_operation("operation_present_discontinuity", current_present);
    if (recording && deferred) stop_operation("operation_deferred_draws_observed", current_present);
    if (recording && active_graphics_queries(immediate)) stop_operation("operation_graphics_query_active", current_present);
    if (recording && s.tower && s.writer->trigger_present && !s.tower_group_frames && !s.tower_group.mask)
        stop_operation("operation_tower_unconfirmed_group", current_present);
    if (recording) {
        const auto desc = swapchain->get_device()->get_resource_desc(swapchain->get_current_back_buffer());
        if (desc.type != api::resource_type::texture_2d || desc.texture.width != s.gpu.width ||
            desc.texture.height != s.gpu.height)
            stop_operation("operation_swapchain_geometry_changed", current_present);
    }
    auto *list = queue->get_immediate_command_list();
    auto *context = list ? reinterpret_cast<ID3D11DeviceContext *>(list->get_native()) : nullptr;
    const bool need_gpu = recording || !s.queued.empty();
    if (need_gpu && (!context || list != immediate)) stop_operation("operation_present_context_changed", current_present);
    bool writer_full = false, memory_reserve_reached = false, writer_busy = false;
    lock.unlock();
    if (need_gpu && context && list == immediate) {
        native_draw_scope scope(context, true);
        if (scope.protected_context()) {
            const auto poll_memory = [&] {
                const auto memory = operation_memory_status();
                s.remaining_memory = operation_spool_headroom({memory.ullAvailPhys, memory.ullAvailPageFile,
                    s.writer->startup_memory.physical_reserve, s.writer->startup_memory.commit_reserve});
                if (const auto ceiling = reference_test.memory_ceiling) {
                    // Fixture: a machine with only `ceiling` bytes for this take; what the take
                    // holds (main frames and references) counts against it.
                    const uint64_t held = s.writer->writer_bytes + s.writer->reference_bytes;
                    s.remaining_memory = std::min<uint64_t>(s.remaining_memory, ceiling - std::min(ceiling, held));
                }
            };
            if (now >= s.next_memory_poll) {
                s.next_memory_poll = now + 250;
                poll_memory();
                if (reference_test.stale_memory) s.remaining_memory = 0;   // fixture: a stale, too low estimate
            }
            // The cached estimate is refreshed at most once per Present, when it
            // alone would hold a main frame or drop a reference (S6c, B03).
            bool memory_refreshed = false;
            const auto fits_memory = [&](uint64_t need) {
                if (need <= s.remaining_memory) return true;
                if (!memory_refreshed) {
                    memory_refreshed = true;
                    poll_memory();
                }
                return need <= s.remaining_memory;
            };
            for (auto next = s.queued.begin(); next != s.queued.end(); ++next) {
                auto *fault = stage_operation_payload(context, *next, s.gpu);
                if (!fault) {
                    // A busy reference never holds back the staging of later main frames.
                    stage_reference_payload(context, next->ref, s.ref, next->index);
                    stage_reference_payload(context, next->stage, s.stage, next->index);
                    continue;
                }
                if (std::strcmp(fault, "busy") == 0) break;
                lock.lock();
                stop_operation(fault, next->present, next->tower_mask);
                lock.unlock();
                s.queued.erase(next, s.queued.end());
                break;
            }
            // One frame per Present while recording; two when a backlog holds ring slots
            // (e.g. after references gave up on slow readbacks), so it drains.
            const unsigned retire_limit = recording && s.queued.size() <= 2 ? 1 : 2;
            for (unsigned n = 0; n < retire_limit && !s.queued.empty(); ++n) {
                auto &head = s.queued.front();
                if (head.slot < s.gpu.ring.size() && !head.payload_staged) break;
                // A reference still being read back holds a ready main frame only
                // briefly: under queue pressure, or after a few tries, the stage
                // window and then the interval give up this frame (S6c, B01).
                // The slot is reusable at once: D3D11 orders the next use of its
                // buffers after the work already queued on them, and no CPU map of
                // them is outstanding.
                const auto readback_gives_up = [&](fan_reference_payload &p, fan_reference_gpu &gpu) {
                    const unsigned pressure = gpu.stage_window ? fan_operation_ring_size / 2 : fan_operation_ring_size - 2;
                    if (s.queued.size() < pressure && ++p.waits <= fan_reference_max_waits) return false;
                    drop_reference(p, gpu, gpu.why("reference_readback_busy", "stage_readback_busy"));
                    return true;
                };
                const bool stage_waiting = head.stage.slot < s.stage.ring.size() && !head.stage.staged &&
                    !readback_gives_up(head.stage, s.stage);
                const bool interval_waiting = head.ref.slot < s.ref.ring.size() && !head.ref.staged &&
                    !readback_gives_up(head.ref, s.ref);
                if (stage_waiting || interval_waiting) break;
                const auto bytes = 32 + size_t(head.tiles) * fan_operation_tile_bytes;
                std::unique_lock writer_lock(s.writer->mutex, std::try_to_lock);
                if (!writer_lock.owns_lock()) {
                    writer_busy = true;
                    break;
                }
                if (s.writer->fault) {
                    s.queued.clear();
                    break;
                }
                const auto free_spool = s.writer->max_writer_bytes - s.writer->writer_bytes;
                const auto refill_threshold = bytes + 2ull * (32 + size_t(s.gpu.tile_capacity) * fan_operation_tile_bytes);
                if (recording && s.writer->writer_frames && !s.writer->spill_present &&
                    (free_spool < refill_threshold || !fits_memory(refill_threshold))) {
                    // Normally hold the burst until the final captured Present.
                    // Start disk work early only to protect an actual memory bound.
                    if (fan_operation_writer::wake(s.writer)) {
                        s.writer->spill_present = current_present;
                        s.writer->spill_reason = free_spool < refill_threshold ?
                            "spool_byte_limit" : "system_memory_reserve";
                    }
                }
                {
                    // The references yield to the main take before they are read back;
                    // the experimental stage window yields first.
                    const auto main_need = head.bytes ? 0 : bytes;
                    const auto need = [](const fan_reference_payload &p) {
                        return p.state == fan_reference_state::captured && !p.bytes ?
                            32 + size_t(p.tiles) * fan_reference_tile_bytes : size_t(0);
                    };
                    const auto sample = [&] {
                        // A grid may have grown since this frame was dispatched.
                        if (need(head.stage) && !s.sampling.on(head.index, true))
                            drop_reference(head.stage, s.stage, "stage_sampled_out");
                        if (need(head.ref) && !s.sampling.on(head.index, false))
                            drop_reference(head.ref, s.ref, "reference_sampled_out");
                    };
                    sample();
                    if (!s.sampling.continuous && head.index < s.sampling.head) {
                        // Opening: each window at most half of its own budget, counting only
                        // references already accepted (charged once, below; S6c, I01).
                        if (need(head.stage) && head.index < s.sampling.stage_head &&
                            s.sampling.stage_head_bytes + need(head.stage) > s.writer->stage_queue_limit / 2)
                            s.sampling.stage_head = head.index;
                        if (need(head.ref) && head.index < s.sampling.interval_head &&
                            s.sampling.interval_head_bytes + need(head.ref) > s.writer->reference_queue_limit / 2)
                            s.sampling.interval_head = head.index;
                        s.sampling.stage_head = std::min(s.sampling.stage_head, s.sampling.interval_head);
                        s.writer->interval_head = s.sampling.interval_head;
                        s.writer->stage_head = s.sampling.stage_head;
                        sample();
                    }
                    if (!s.sampling.continuous) {
                        // A grid grows only if the grown grid demonstrably makes room for this
                        // frame (S6e): the bytes that would remain are computed first, counting
                        // the opening, frame 0 and every reference that stays on the grid, plus
                        // what the writer holds out of reach (in flight). Otherwise only this
                        // frame's window is dropped and the grid and the kept references stay.
                        const auto kept_after = [&](bool stage_window, unsigned stride) {
                            const unsigned opening = stage_window ? s.sampling.stage_head : s.sampling.interval_head;
                            uint64_t listed = 0, kept = 0;
                            const auto add = [&](unsigned index, const fan_reference_payload &p) {
                                if (!p.bytes) return;
                                listed += p.byte_count;
                                if (index < opening || index % stride == 0) kept += p.byte_count;
                            };
                            for (size_t i = s.writer->write_cursor; i < s.writer->pending.size(); ++i)
                                add(s.writer->pending[i].index, stage_window ? s.writer->pending[i].stage : s.writer->pending[i].ref);
                            for (const auto &d : s.writer->deferred) add(d.index, stage_window ? d.stage : d.ref);
                            const uint64_t held = stage_window ? s.writer->stage_bytes :
                                s.writer->reference_bytes - std::min<uint64_t>(s.writer->reference_bytes, s.writer->stage_bytes);
                            return kept + (held - std::min(held, listed));   // in flight: not freeable
                        };
                        const auto on = [&](bool stage_window, unsigned stride) {
                            return head.index < (stage_window ? s.sampling.stage_head : s.sampling.interval_head) ||
                                   head.index % stride == 0;
                        };
                        // Smallest power-of-two growth of the stage grid that fits, or 0.
                        const auto stage_fit = [&](uint64_t limit, uint64_t others) -> unsigned {
                            for (unsigned stride = s.sampling.stage_stride * 2; stride <= s.sampling.max_stride; stride *= 2)
                                if (kept_after(true, stride) + others + (on(true, stride) ? need(head.stage) : 0) <= limit)
                                    return stride;
                            return 0;
                        };
                        for (unsigned round = 0; round < 4; ++round) {
                            const auto stage_need = need(head.stage), interval_need = need(head.ref);
                            const bool stage_over = stage_need &&
                                s.writer->stage_bytes + stage_need > s.writer->stage_queue_limit;
                            const bool total_over = (stage_need || interval_need) &&
                                s.writer->reference_bytes + stage_need + interval_need > s.writer->reference_queue_limit;
                            if (!stage_over && !total_over) break;
                            if (stage_over) {
                                // Over its own cap: a coarser stage grid only if it makes room.
                                if (const unsigned stride = stage_fit(s.writer->stage_queue_limit, 0)) {
                                    s.sampling.stage_stride = stride;
                                    thin_references(*s.writer, s.sampling);
                                    sample();
                                } else {
                                    drop_reference(head.stage, s.stage, "stage_queue_limit");
                                }
                                continue;
                            }
                            if (stage_need) {
                                // Over the total: this frame's stage window yields first, before the
                                // interval grid is touched (S6c). Stage windows already kept stay.
                                drop_reference(head.stage, s.stage, "stage_yields_to_interval");
                                continue;
                            }
                            // Only the interval is over: the smallest interval growth (the stage grid
                            // following it) after which this frame fits; none, and only it is dropped.
                            unsigned chosen = 0;
                            for (unsigned stride = s.sampling.stride * 2; stride <= s.sampling.max_stride; stride *= 2) {
                                const unsigned stage_stride = std::max(s.sampling.stage_stride, stride);
                                if (kept_after(false, stride) + kept_after(true, stage_stride) +
                                    (on(false, stride) ? interval_need : 0) <= s.writer->reference_queue_limit) {
                                    chosen = stride;
                                    break;
                                }
                            }
                            if (!chosen) break;   // dropped below with reference_queue_limit, grid unchanged
                            s.sampling.stride = chosen;
                            s.sampling.stage_stride = std::max(s.sampling.stage_stride, chosen);
                            thin_references(*s.writer, s.sampling);
                            sample();
                        }
                    }
                    for (auto *window : {&head.stage, &head.ref}) {
                        auto &gpu = window == &head.stage ? s.stage : s.ref;
                        const auto own = need(*window);
                        if (!own) continue;
                        const auto other = need(window == &head.stage ? head.ref : head.stage);
                        if (window == &head.stage && s.writer->stage_bytes + own > s.writer->stage_queue_limit)
                            drop_reference(*window, gpu, "stage_queue_limit");
                        else if (s.writer->reference_bytes + own + other > s.writer->reference_queue_limit)
                            drop_reference(*window, gpu, gpu.why("reference_queue_limit", "stage_queue_limit"));
                        else if (bytes + own + other > free_spool)
                            drop_reference(*window, gpu, gpu.why("reference_spool_limit", "stage_spool_limit"));
                        else if (!fits_memory(main_need + own + other))
                            drop_reference(*window, gpu, gpu.why("reference_memory_reserve", "stage_memory_reserve"));
                    }
                }
                if (!head.bytes && bytes <= free_spool && !fits_memory(bytes)) {
                    // Real memory pressure (the refreshed estimate still does not fit the
                    // main frame): kept references give their memory back first (S6e),
                    // stage windows before interval references, past the opening before
                    // the opening, newest first; then the estimate is read again.
                    const auto reclaim = [&](bool stage_window, bool opening_too) {
                        const unsigned opening = stage_window ? s.sampling.stage_head : s.sampling.interval_head;
                        const auto take = [&](unsigned index, fan_reference_payload &p) {
                            if (!p.bytes || (!opening_too && index < opening)) return;
                            s.writer->reference_bytes -= p.byte_count;
                            if (stage_window) s.writer->stage_bytes -= p.byte_count;
                            p.bytes.reset();
                            p.byte_count = 0;
                            p.state = fan_reference_state::skipped;
                            p.reason = stage_window ? "stage_memory_reclaimed" : "reference_memory_reclaimed";
                        };
                        for (auto it = s.writer->deferred.rbegin(); it != s.writer->deferred.rend(); ++it)
                            take(it->index, stage_window ? it->stage : it->ref);
                        for (size_t i = s.writer->pending.size(); i-- > s.writer->write_cursor;)
                            take(s.writer->pending[i].index, stage_window ? s.writer->pending[i].stage : s.writer->pending[i].ref);
                    };
                    for (const auto [stage_window, opening_too] : {std::pair{true, false}, std::pair{false, false},
                                                                    std::pair{true, true}, std::pair{false, true}}) {
                        if (!s.writer->reference_bytes) break;
                        reclaim(stage_window, opening_too);
                        poll_memory();
                        if (bytes <= s.remaining_memory) break;
                    }
                }
                if (bytes > free_spool || (!head.bytes && !fits_memory(bytes))) {
                    writer_full = true;
                    memory_reserve_reached = !head.bytes && bytes > s.remaining_memory;
                    if (!recording && s.writer->writer_frames) fan_operation_writer::wake(s.writer);
                    break;
                }
                writer_lock.unlock();
                if (!head.bytes) {
                    const auto *fault = collect_operation(context, head, s.gpu);
                    if (fault && std::strcmp(fault, "busy") == 0) break;
                    if (fault) {
                        lock.lock();
                        stop_operation(fault, head.present, head.tower_mask);
                        lock.unlock();
                        s.queued.clear();
                        break;
                    }
                    s.remaining_memory -= bytes;
                }
                bool collect_waiting = false;
                for (auto *window : {&head.stage, &head.ref}) {
                    auto &gpu = window == &head.stage ? s.stage : s.ref;
                    if (collect_reference(context, *window, gpu, head.index, head.present) &&   // only "busy"
                        !readback_gives_up(*window, gpu))
                        collect_waiting = true;
                }
                if (collect_waiting) break;
                for (auto *window : {&head.ref, &head.stage})
                    if (window->bytes && !window->accounted) {
                        s.remaining_memory -= std::min<uint64_t>(s.remaining_memory, window->byte_count);
                        window->accounted = true;
                        // The opening is charged here, once per accepted reference.
                        if (window == &head.stage ? head.index < s.sampling.stage_head : head.index < s.sampling.interval_head)
                            (window == &head.stage ? s.sampling.stage_head_bytes : s.sampling.interval_head_bytes) +=
                                window->byte_count;
                    }
                if (!writer_lock.try_lock()) {
                    writer_busy = true;
                    break;
                }
                if (s.writer->fault) {
                    s.queued.clear();
                    break;
                }
                s.writer->enqueue(head);
                s.queued.pop_front();
                if (!recording || s.writer->spill_present) fan_operation_writer::wake(s.writer);
            }
        } else {
            lock.lock();
            stop_operation("operation_unprotected_present_context", current_present);
            lock.unlock();
        }
        lock.lock();
        if (recording && writer_full) ++s.writer_pressure_presents;
        if (recording && writer_busy) ++s.writer_contention_presents;
        if (recording && s.queued.size() >= fan_operation_ring_size) {
            const char *exhausted = writer_busy ? "operation_writer_queue_contended" : "operation_staging_queue_exhausted";
            if (writer_full) exhausted = memory_reserve_reached ? "operation_system_memory_reserve_reached" :
                                                                  "operation_writer_byte_capacity_exhausted";
            stop_operation(exhausted, current_present);
        }
        if (recording) {
            fan_operation_frame frame;
            frame.index = s.observed;
            frame.present = current_present;
            frame.qpc = qpc;
            frame.roles = s.roles;
            frame.tower_mask = s.tower_group.mask;
            if (s.generic) {
                const auto &c = generic_frame_counters;
                frame.generic_counts = {c.calls, c.keyed, c.incomplete, c.matched};
                if (!generic_first_sampled && c.calls) {
                    generic_first_sampled = true;
                    std::string json = "{\"firstFrameIndex\":" + std::to_string(s.observed) + ",\"firstFrameBlendKeys\":[";
                    for (size_t i = 0; i < generic_first_blend_keys.size(); ++i)
                        json += (i ? ",\"" : "\"") + generic_first_blend_keys[i] + "\"";
                    json += "],\"incompleteReasons\":{";
                    bool first = true;
                    for (const auto &[reason, count] : generic_incomplete_reasons) {
                        json += (first ? "\"" : ",\"") + reason + "\":" + std::to_string(count);
                        first = false;
                    }
                    json += "}}";
                    s.writer->generic_diagnostics = std::move(json);
                }
            }
            if (s.paced) {
                frame.schedule_slot = s.pacing.next_slot;
                frame.selection_qpc = s.pacing.selection_qpc;
            }
            if (s.gpu.source_id) {
                const auto slot = std::find_if(s.gpu.ring.begin(), s.gpu.ring.end(), [](const auto &candidate) { return !candidate.busy; });
                if (slot == s.gpu.ring.end()) {
                    stop_operation("operation_staging_slot_exhausted", current_present);
                } else {
                    frame.slot = static_cast<unsigned>(slot - s.gpu.ring.begin());
                    slot->busy = true;
                    lock.unlock();
                    context->ExecuteCommandList(slot->compact.Get(), TRUE);
                    lock.lock();
                }
            }
            // A reference callback still running here (another thread) would race the
            // windows' GPU objects: this frame's windows are skipped, the main take goes on.
            const bool reference_overlap = active_reference_callbacks.load() != 0;
            if (reference_overlap) {
                if (s.reference) { frame.ref.state = fan_reference_state::skipped; frame.ref.reason = "reference_callback_overlap"; }
                if (s.stage_enabled) { frame.stage.state = fan_reference_state::skipped; frame.stage.reason = "stage_callback_overlap"; }
            }
            if (s.reference && !reference_overlap)
                dispatch_reference(lock, context, s.ref, frame.ref, s.sampling.on(frame.index, false));
            if (s.stage_enabled && !reference_overlap) {
                // A stage window must hold the selected draws' target (S6c, I07);
                // without a selected draw the plates are stale, so only real
                // changes keep a tile (M01).
                // Containment needs the same target AND every selected draw between the
                // window's first and last rule C draw: a selected draw that is not
                // blended can come before the window opens (S6d).
                const bool selection = s.selection_seen;
                const bool contained = !selection || !s.stage.started ||
                    (s.selection_target == static_cast<const void *>(s.stage.target.Get()) &&
                     s.stage_first <= s.selection_first && s.selection_last <= s.stage_last);
                const char *conflict = contained ? nullptr : "stage_does_not_contain_selection";
                dispatch_reference(lock, context, s.stage, frame.stage, s.sampling.on(frame.index, true), selection, conflict);
            }
            if (!s.fault) {
                if (frame.tower_mask == tower_ground::complete_mask) ++s.tower_group_frames;
                else if (frame.tower_mask) ++s.tower_partial_frames;
                s.queued.emplace_back(std::move(frame));
                if (!s.observed) s.first_capture_qpc = qpc;
                ++s.observed;
                s.last_qpc = qpc;
                s.peak_queue = std::max(s.peak_queue, static_cast<unsigned>(s.queued.size()));
                if (s.stop_requested || s.observed == s.writer->target) {
                    if (s.tower && s.writer->trigger_present && !s.tower_group_frames)
                        stop_operation("operation_tower_unconfirmed_group", current_present + 1);
                    else if (s.tower && !s.writer->manual_stop && !s.tower_group_frames && !s.tower_partial_frames)
                        stop_operation("operation_tower_no_matched_draws", current_present + 1);
                    if (s.writer->manual_stop) s.stop_reason = s.stop_requested ? "user" : "limit";
                    s.accepting = false;
                    recording = false;
                    s.drain_started = GetTickCount64();
                }
            }
        }
    } else {
        lock.lock();
    }
    s.roles = {};
    s.tower_group = {};
    s.gpu.source_id = 0;
    s.ref.reset_interval();
    s.stage.reset_interval();
    s.selection_target = nullptr;
    s.selection_seen = false;
    s.selection_first = s.stage_first = UINT_MAX;
    s.selection_last = s.stage_last = 0;
    // Identity bindings and diagnostics are per interval only.
    if (s.generic) {
        generic_identity_cache = std::make_shared<draw_identity::frame_cache>();
        generic_frame_counters = {};
    }
    draw_count = indexed_count = deferred = 0;
    if (!s.accepting && !s.queued.empty() && (s.retired || GetTickCount64() - s.drain_started >= 10000)) {
        const char *exhausted = "operation_readback_timed_out";
        if (writer_full) exhausted = memory_reserve_reached ? "operation_system_memory_reserve_reached" :
                                                              "operation_writer_byte_capacity_exhausted";
        stop_operation(exhausted, s.queued.front().present, s.queued.front().tower_mask);
        s.queued.clear();
    }
    if (!s.accepting && s.queued.empty()) seal_operation(s.retired);
    if (s.paced && s.accepting) recording = s.pacing.choose_next(qpc);
    s.busy = false;
    if (s.retired && s.sealed && !active_reference_callbacks.load()) finish_operation(lock);
}
