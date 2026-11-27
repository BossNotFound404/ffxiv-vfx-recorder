// Included inside the probe's private namespace. The queue only contains staging
// resources, never live swapchain buffers, RTs, views or a game command list.
constexpr unsigned sequence_queue_limit = 5;
constexpr uint64_t sequence_pixel_limit = 8ull << 30;
constexpr uint64_t sequence_witness_limit = 4ull << 30;
constexpr uint64_t queued_witness_limit = 320ull << 20;
constexpr uint64_t sequence_free_reserve = 512ull << 20;
constexpr uint64_t sequence_writer_byte_limit = 512ull << 20;
constexpr size_t sequence_writer_frame_limit = 16;
constexpr unsigned full_sequence_queue_limit = 2;
constexpr uint64_t full_sequence_pixel_limit = 64ull << 30;
constexpr uint64_t full_sequence_frame_pixel_limit = 704ull << 20;
constexpr uint64_t full_sequence_writer_byte_limit = 1024ull << 20;
constexpr size_t full_sequence_writer_frame_limit = 2;
static_assert(dp::full_target_max_pixels * 8 * (2 * (pixel_captures.size() - 1) + 1) <= full_sequence_frame_pixel_limit);
static_assert(full_sequence_frame_pixel_limit + queued_witness_limit <= full_sequence_writer_byte_limit);
constexpr std::chrono::milliseconds sequence_pressure_limit{2000};
constexpr std::chrono::milliseconds sequence_writer_wait_slice{50};

struct sequence_description {
    unsigned index = 0, present = 0;
    int64_t qpc = 0;
    std::chrono::steady_clock::duration readback_elapsed{};
    // The serialized witness bound becomes the actual payload after readback.
    uint64_t bytes = 0, witness_bytes = 0, witness_staging_bytes = 0;
    std::wstring path;
    std::string header;
    std::vector<draw> events;
    std::array<pixel_planes, pixel_captures.size()> planes{};
};
struct sequence_frame : sequence_description {
    decltype(pixel_captures) captures{};
    bool cpu_ready = false;
};
struct sequence_file_frame : sequence_description {
    // This type cannot carry a native resource, view, command list or device.
    std::array<pixel_report, pixel_captures.size()> captures{};
    uint64_t reserved = 0;
};

struct sequence_entry {
    unsigned present;
    int64_t qpc;
    std::string file;
    uint64_t readback_us = 0, writer_service_us = 0;
};

uint64_t sequence_microseconds(std::chrono::steady_clock::duration elapsed) {
    const auto microseconds = std::chrono::duration_cast<std::chrono::microseconds>(elapsed).count();
    return microseconds > 0 ? static_cast<uint64_t>(microseconds) : 0;
}

#if defined(_M_X64) || defined(__x86_64__)
unsigned count_sequence_half_rgb_changes(const pixel_planes &planes) {
    const char *before = planes.before.data();
    const char *after = planes.after.data();
    const size_t size = planes.before.size();
    size_t offset = 0;
    unsigned changed = 0;
    // SSE2 is available on x64. Each vector compares two RGBA16F pixels.
    // The masks exclude the two alpha bytes of each pixel and retain all RGB bits.
    for (; size - offset >= 16; offset += 16) {
        const auto lhs = _mm_loadu_si128(reinterpret_cast<const __m128i *>(before + offset));
        const auto rhs = _mm_loadu_si128(reinterpret_cast<const __m128i *>(after + offset));
        const unsigned equal = _mm_movemask_epi8(_mm_cmpeq_epi8(lhs, rhs));
        changed += ((equal & 0x003f) != 0x003f) + ((equal & 0x3f00) != 0x3f00);
    }
    if (offset < size) changed += std::memcmp(before + offset, after + offset, 6) != 0;
    return changed;
}
#endif

std::string sequence_frame_report(const sequence_file_frame &frame, const std::string &bundle = {}) {
    std::ostringstream out;
    const auto &terminal = frame.captures[terminal_index];
    out << std::boolalpha << frame.header << ",\"width\":" << terminal.target_width << ",\"height\":" << terminal.target_height;
    if (!bundle.empty()) out << ",\"rt0TileBundle\":" << std::quoted(bundle);
    write_terminal(out, terminal);
    write_events(out, frame.events, frame.captures, true);
    return out.str();
}

constexpr size_t sequence_draw_slot_count = pixel_captures.size() - 1;
using sequence_draw_slots = std::array<size_t, sequence_draw_slot_count>;

size_t compact_sequence_draws(const sequence_file_frame &frame, sequence_draw_slots &draw_slots) {
    size_t count = 0;
    for (size_t i = 0; i < frame.captures.size(); ++i) {
        const auto &capture = frame.captures[i];
        if (capture.terminal || !capture.sequence) continue;
        if (i == terminal_index || capture.sequence > UINT32_MAX ||
            capture.view_format != DXGI_FORMAT_R16G16B16A16_FLOAT || !capture.layout ||
            std::strcmp(capture.layout, "rgba16f") ||
            capture.row_bytes != uint64_t(capture.width) * fan_rt0_tiles::pixel_bytes) return 0;
        const auto &planes = frame.planes[i];
        if (!fan_rt0_tiles::valid_plane({static_cast<uint32_t>(capture.sequence), 0, capture.width, capture.height, planes.before}) ||
            planes.after.size() != planes.before.size()) return 0;
        draw_slots[count++] = i;
    }
    if (count != frame.events.size()) return 0;
    std::sort(draw_slots.begin(), draw_slots.begin() + count, [&](size_t a, size_t b) {
        return frame.captures[a].sequence < frame.captures[b].sequence;
    });
    size_t previous = 0;
    for (size_t i = 0; i < count; ++i) {
        const auto sequence = frame.captures[draw_slots[i]].sequence;
        if (sequence <= previous || sequence != frame.events[i].draw_ordinal) return 0;
        previous = sequence;
    }
    return count;
}

// Until the report commits, retain handles so rollback can only delete the
// exact files created for this frame, even if a pathname has since changed.
struct sequence_publication {
    std::array<HANDLE, pixel_captures.size() + 1> files{}; // bundle, terminal, one witness per draw
    size_t count = 0;

    template<class Write>
    file_publication publish(const std::wstring &path, Write write) {
        const auto result = publish_generated(path, write, &files[count]);
        if (result == file_publication::complete) ++count;
        return result;
    }

    file_publication publish_bytes(const std::wstring &path, const std::string &bytes) {
        return publish(path, [&](HANDLE file) { return write_file_bytes(file, bytes); });
    }

    bool finish(bool rollback) noexcept {
        bool cleaned = true;
        while (count) {
            const HANDLE file = files[--count];
            if (rollback && !remove_open_file(file)) cleaned = false;
            CloseHandle(file);
        }
        return cleaned;
    }
    ~sequence_publication() { finish(true); }
};

const char *sequence_capture_publication_error(file_publication status, const char *write_error) {
    if (status == file_publication::complete) return nullptr;
    return status == file_publication::cleanup_failed ? "capture_cleanup_failed" : write_error;
}

const char *write_compact_sequence_files(sequence_file_frame &frame, const sequence_draw_slots &draw_slots, size_t count,
                                         sequence_publication &publication) {
    const auto bundle_path = std::filesystem::path(frame.path).replace_extension(L".rt0tiles");
    auto &terminal = frame.captures[terminal_index];
    const auto terminal_path = terminal_capture_path(terminal, frame.path);
    if (GetFileAttributesW(frame.path.c_str()) != INVALID_FILE_ATTRIBUTES ||
        GetFileAttributesW(bundle_path.c_str()) != INVALID_FILE_ATTRIBUTES ||
        GetFileAttributesW(terminal_path.c_str()) != INVALID_FILE_ATTRIBUTES) return "capture_files_exist";

    std::array<fan_rt0_tiles::plane, 2 * sequence_draw_slot_count> records{};
    std::array<std::wstring, sequence_draw_slot_count> bases;
    for (size_t record = 0; record < count; ++record) {
        const size_t i = draw_slots[record];
        auto &capture = frame.captures[i];
        const auto [base, before_path, after_path] = draw_capture_paths(capture, frame.path);
        if (GetFileAttributesW(before_path.c_str()) != INVALID_FILE_ATTRIBUTES ||
            GetFileAttributesW(after_path.c_str()) != INVALID_FILE_ATTRIBUTES) return "capture_files_exist";
        const auto &planes = frame.planes[i];
        const auto sequence = static_cast<uint32_t>(capture.sequence);
        records[2 * record] = {sequence, 0, capture.width, capture.height, planes.before};
        records[2 * record + 1] = {sequence, 1, capture.width, capture.height, planes.after};
        bases[record] = base;
        capture.before_file = std::filesystem::path(before_path).filename().u8string();
        capture.after_file = std::filesystem::path(after_path).filename().u8string();
#if defined(_M_X64) || defined(__x86_64__)
        capture.rgb_changed_pixels = count_sequence_half_rgb_changes(planes);
#else
        capture.rgb_changed_pixels = count_rgb_changes(capture, planes);
#endif
        capture.status = "captured";
    }

    const auto bundle_status = publication.publish(bundle_path.wstring(), [&](HANDLE file) {
        return fan_rt0_tiles::write_bundle(records.data(), 2 * count,
            [&](std::string_view bytes) { return write_file_bytes(file, bytes); });
    });
    if (auto error = sequence_capture_publication_error(bundle_status, "capture_publish_failed")) return error;

    const auto terminal_status = publication.publish_bytes(terminal_path, frame.planes[terminal_index].before);
    if (auto error = sequence_capture_publication_error(terminal_status, "capture_publish_failed")) return error;
    terminal.before_file = std::filesystem::path(terminal_path).filename().u8string();
    terminal.status = "captured";
    for (size_t record = 0; record < count; ++record) {
        bool cleanup_failed = false;
        publish_capture_packet(frame.captures[draw_slots[record]], bases[record], [&](const auto &path, const auto &data) {
            const auto status = publication.publish_bytes(path, data);
            cleanup_failed = status == file_publication::cleanup_failed;
            return status == file_publication::complete;
        });
        if (cleanup_failed) return "capture_cleanup_failed";
    }

    const auto report = sequence_frame_report(frame, bundle_path.filename().u8string());
    const auto report_status = publish_generated(frame.path, [&](HANDLE file) { return write_file_bytes(file, report); });
    return sequence_capture_publication_error(report_status, "frame_report_publish_failed");
}

const char *write_sequence_files(sequence_file_frame &frame) {
    sequence_draw_slots draw_slots;
    const auto count = compact_sequence_draws(frame, draw_slots);
    if (count) {
        sequence_publication publication;
        const char *error = nullptr;
        try {
            error = write_compact_sequence_files(frame, draw_slots, count, publication);
        } catch (const std::exception &) { error = "sequence_writer_failed"; }
        return publication.finish(error != nullptr) ? error : "capture_cleanup_failed";
    }

    for (size_t i = 0; i < frame.captures.size(); ++i) {
        auto &capture = frame.captures[i];
        if (!capture.terminal && !capture.sequence) continue;
        const auto &planes = frame.planes[i];
        bool count_fan_changes = true;
#if defined(_M_X64) || defined(__x86_64__)
        if (!capture.terminal && capture.row_bytes == size_t(capture.width) * 8) {
            capture.rgb_changed_pixels = count_sequence_half_rgb_changes(planes);
            count_fan_changes = false;
        }
#endif
        const char *status = publish_planes(capture, planes, frame.path, count_fan_changes);
        if (std::strcmp(status, "captured") != 0) return status;
        capture.status = status;
    }
    return publish_new(frame.path, sequence_frame_report(frame)) ? nullptr : "frame_report_publish_failed";
}

struct sequence_writer {
    std::mutex mutex;
    std::condition_variable capacity_changed;
    PTP_WORK work = nullptr;
    HMODULE callback_module = nullptr;
    bool running = false;
    size_t count = 0, peak_count = 0;
    uint64_t pending_bytes = 0, pending_payload = 0, published_witness = 0;
    uint64_t peak_bytes = 0;
    uint64_t byte_limit = sequence_writer_byte_limit;
    size_t frame_limit = sequence_writer_frame_limit;
    unsigned fault_present = 0;
    const char *fault = nullptr;
    std::deque<std::unique_ptr<sequence_file_frame>> pending;
    std::vector<sequence_entry> published;

    bool start() {
        work = CreateThreadpoolWork(&run, this, nullptr);
        return work != nullptr;
    }
    ~sequence_writer() { if (work) CloseThreadpoolWork(work); }

    static uint64_t payload_capacity(const sequence_frame &staged) {
        uint64_t required = 0;
        for (size_t i = 0; i < staged.planes.size(); ++i)
            required += staged.planes[i].before.capacity() + staged.planes[i].after.capacity() +
                        staged.captures[i].packet_bytes.capacity();
        return required;
    }

    bool has_room(uint64_t required) const {
        return count < frame_limit && required <= byte_limit - pending_bytes;
    }

    void wait_for_room(const sequence_frame &staged, std::chrono::steady_clock::time_point deadline) {
        const uint64_t required = payload_capacity(staged);
        std::unique_lock lock(mutex);
        capacity_changed.wait_until(lock, deadline, [&] { return fault || has_room(required); });
    }

    // Reserve the actual payload capacities, including the frame currently writing.
    bool submit(sequence_frame &staged) {
        uint64_t required = payload_capacity(staged);
        if (required > byte_limit) {
            // The packet builder can reserve substantially more than it used.
            for (auto &capture : staged.captures) capture.packet_bytes.shrink_to_fit();
            required = payload_capacity(staged);
        }
        std::lock_guard lock(mutex);
        if (required > byte_limit) {
            fault = "sequence_writer_frame_too_large";
            fault_present = staged.present;
            return false;
        }
        if (fault || !has_room(required)) return false;
        pending.emplace_back(std::make_unique<sequence_file_frame>());
        auto &frame = *pending.back();
        static_cast<sequence_description &>(frame) = std::move(static_cast<sequence_description &>(staged));
        for (size_t i = 0; i < frame.captures.size(); ++i)
            frame.captures[i] = std::move(static_cast<pixel_report &>(staged.captures[i]));
        frame.reserved = required;
        pending_bytes += required;
        pending_payload += frame.bytes + frame.witness_bytes;
        peak_bytes = std::max(peak_bytes, pending_bytes);
        peak_count = std::max(peak_count, ++count);
        if (!running) {
            // Hold this DLL across the pending callback, even if the host
            // unloads the add-on. Windows drops the reference after return.
            if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
                                    reinterpret_cast<LPCWSTR>(&run), &callback_module)) {
                fault = "sequence_writer_unavailable";
                fault_present = frame.present;
                return false;
            }
            running = true;
            SubmitThreadpoolWork(work);
        }
        return true;
    }

    static void CALLBACK run(PTP_CALLBACK_INSTANCE instance, void *parameter, PTP_WORK) {
        auto &self = *static_cast<sequence_writer *>(parameter);
        std::unique_lock lock(self.mutex);
        FreeLibraryWhenCallbackReturns(instance, self.callback_module);
        while (!self.pending.empty() && !self.fault) {
            auto frame = std::move(self.pending.front());
            self.pending.pop_front();
            const auto reserved = frame->reserved;
            const auto payload = frame->bytes + frame->witness_bytes;
            const auto present = frame->present;
            lock.unlock();
            const auto writer_start = std::chrono::steady_clock::now();
            sequence_entry entry{present, frame->qpc, {}};
            entry.readback_us = sequence_microseconds(frame->readback_elapsed);
            const char *error = nullptr;
            uint64_t witness = 0;
            try {
                entry.file = std::filesystem::path(frame->path).filename().u8string();
                error = write_sequence_files(*frame);
                for (const auto &capture : frame->captures) witness += capture.witness_file_bytes;
            } catch (const std::exception &) { error = "sequence_writer_failed"; }
            frame.reset();
            entry.writer_service_us = sequence_microseconds(std::chrono::steady_clock::now() - writer_start);
            lock.lock();
            self.pending_bytes -= reserved;
            self.pending_payload -= payload;
            --self.count;
            if (error) {
                self.fault = error;
                self.fault_present = present;
            } else {
                self.published.push_back(std::move(entry));
                self.published_witness += witness;
            }
            self.capacity_changed.notify_one();
        }
        self.running = false;
    }
};

struct sequence_session {
    bool active = false, busy = false, finishing = false;
    bool swapchain_retired = false;
    bool full_target = false;
    std::string arm_token;
    unsigned target = 0, arm_present = 0, observed = 0, fault_present = 0;
    unsigned fault_rejected = 0, fault_dropped = 0;
    int64_t arm_qpc = 0, last_qpc = 0, frequency = 0;
    uint64_t bytes = 0, drain_started = 0, witness_reserved = 0, witness_published = 0;
    size_t peak_queued = 0;
    unsigned gpu_pressure_presents = 0, writer_pressure_presents = 0;
    uint64_t pressure_ms = 0, peak_pressure_ms = 0;
    const char *fault = nullptr;
    const char *pressure_fault = nullptr;
    std::deque<sequence_frame> queued;
    std::vector<sequence_entry> published;
    std::unique_ptr<sequence_writer> writer;

    unsigned queue_limit() const { return full_target ? full_sequence_queue_limit : sequence_queue_limit; }
    uint64_t pixel_limit() const { return full_target ? full_sequence_pixel_limit : sequence_pixel_limit; }
    const char *extent() const { return full_target ? "full_target" : "center_crop"; }
};
sequence_session sequence_capture;

void begin_sequence(int64_t qpc, bool full_target, api::swapchain *swapchain) {
    auto &s = sequence_capture;
    s = {};
    LARGE_INTEGER frequency{};
    QueryPerformanceFrequency(&frequency);
    s.frequency = frequency.QuadPart;
    s.active = true;
    s.full_target = full_target;
    s.arm_token = request_token;
    sequence_witness_armed = fan_packet_enabled;
    s.target = requested_sequence_frames;
    s.arm_present = presents;
    s.arm_qpc = s.last_qpc = qpc;
    if (qpc <= 0 || s.frequency <= 0) s.fault = "performance_counter_unavailable";
    s.writer = std::make_unique<sequence_writer>();
    if (full_target) {
        const auto desc = swapchain->get_device()->get_resource_desc(swapchain->get_current_back_buffer());
        if (desc.type != api::resource_type::texture_2d || !dp::valid_full_target(desc.texture.width, desc.texture.height)) {
            if (!s.fault) s.fault = "unsupported_full_extent_swapchain_size";
            recording = false;
        } else full_sequence_size = {desc.texture.width, desc.texture.height};
        s.writer->byte_limit = full_sequence_writer_byte_limit;
        s.writer->frame_limit = full_sequence_writer_frame_limit;
    }
    s.writer->published.reserve(s.target);
    if (!s.writer->start()) s.fault = "sequence_writer_unavailable";
}

void finish_sequence(std::unique_lock<std::mutex> &lock) {
    auto &s = sequence_capture;
    recording = false;
    s.busy = s.finishing = true;
    // On cancellation or destruction, finish the accepted CPU prefix. The
    // worker uses its own mutex; DllMain never waits for a worker callback.
    lock.unlock();
    if (s.writer->work) WaitForThreadpoolWorkCallbacks(s.writer->work, FALSE);
    lock.lock();
    if (s.writer->fault) {
        s.fault = s.writer->fault;
        s.fault_present = s.writer->fault_present;
    }
    if (!s.fault) s.fault = s.pressure_fault;
    s.published = std::move(s.writer->published);
    s.witness_published = s.writer->published_witness;
    std::ostringstream index;
    index << "{\"schema\":\"fan-native-sequence-v1\",\"status\":"
          << std::quoted(s.fault ? s.fault : "complete")
          << ",\"captureExtent\":" << std::quoted(s.extent())
          << ",\"requestToken\":" << std::quoted(s.arm_token)
          << ",\"hostExecutable\":" << std::quoted(host_name()) << ",\"processId\":" << GetCurrentProcessId()
          << ",\"sessionShot\":" << session_shot << ",\"asset\":\"vfx/monster/gimmick3/eff/n4gb_b_g02c0a1.avfx\""
          << ",\"assetSha256\":" << std::quoted(fan_inventory::avfx_sha256)
          << ",\"armPresent\":" << s.arm_present << ",\"armQpc\":" << s.arm_qpc
          << ",\"qpcFrequency\":" << s.frequency << ",\"requestedFrames\":" << s.target
          << ",\"observedFrames\":" << s.observed << ",\"stagedPixelBytes\":" << s.bytes
          << ",\"stagedWitnessPacketBytes\":" << s.witness_published << ",\"witnessPacketByteBudget\":" << sequence_witness_limit
          << ",\"pixelByteBudget\":" << s.pixel_limit() << ",\"maxQueuedFrames\":" << s.queue_limit()
          << ",\"peakQueuedFrames\":" << s.peak_queued
          << ",\"maxWriterPayloadCapacityBytes\":" << s.writer->byte_limit
          << ",\"peakWriterPayloadCapacityBytes\":" << s.writer->peak_bytes
          << ",\"maxWriterFrames\":" << s.writer->frame_limit << ",\"peakWriterFrames\":" << s.writer->peak_count
          << ",\"pressureWaitBudgetMs\":" << sequence_pressure_limit.count()
          << ",\"gpuPressurePresents\":" << s.gpu_pressure_presents << ",\"writerPressurePresents\":" << s.writer_pressure_presents
          << ",\"pressureWaitMs\":" << s.pressure_ms << ",\"peakPressureWaitMs\":" << s.peak_pressure_ms
          << ",\"faultPresent\":" << (s.fault ? (s.fault_present ? s.fault_present : presents) : 0)
          << ",\"faultRejectedAnchorDraws\":" << s.fault_rejected << ",\"faultDroppedDraws\":" << s.fault_dropped;
    if (s.full_target)
        index << ",\"fullTargetWidth\":" << full_sequence_size[0] << ",\"fullTargetHeight\":" << full_sequence_size[1]
              << ",\"framePixelByteBudget\":" << full_sequence_frame_pixel_limit;
    index << ",\"frames\":[";
    for (size_t i = 0; i < s.published.size(); ++i) {
        const auto &frame = s.published[i];
        if (i) index << ',';
        index << "{\"index\":" << i << ",\"present\":" << frame.present << ",\"qpc\":" << frame.qpc
              << ",\"report\":" << std::quoted(frame.file)
              << ",\"readbackUs\":" << frame.readback_us << ",\"writerServiceUs\":" << frame.writer_service_us << '}';
    }
    index << "]}\n";
    const auto index_path = report_path;
    const auto index_data = index.str();
    lock.unlock();
    if (!publish_new(index_path, index_data))
        log::message(log::level::error, "Draw probe could not publish the sequence index.");
    lock.lock();
    // Releasing native objects may re-enter resource destruction callbacks.
    std::deque<sequence_frame> retired;
    retired.swap(s.queued);
    auto retired_writer = std::move(s.writer);
    decltype(pixel_captures) abandoned;
    discard_fan_frame(abandoned);
    s.active = s.busy = sequence_witness_armed = false;
    full_sequence_size = {};
    fan_active = false;
    immediate = nullptr;
    stop_request_watch();
    if (rearm_sidecar) advance_profile_shot();
    else done = true;
    lock.unlock();
}

// Called under gate while the observations still belong to this exact interval.
void snapshot_sequence_frame(sequence_frame &frame) {
    auto &s = sequence_capture;
    frame.path = report_path + L".frame-" + std::to_wstring(frame.index) + L".json";
    const auto anchors = select_fan_anchors();
    std::ostringstream header;
    header << std::boolalpha << "{\"api\":\"D3D11\",\"sdkApi\":" << RESHADE_API_VERSION
           << ",\"captureMode\":\"manual\",\"pixelCaptureMode\":\"before_after_rt0\",\"configurationSource\":"
           << std::quoted(configuration_source) << ",\"hostExecutable\":" << std::quoted(host_name())
           << ",\"captureExtent\":" << std::quoted(s.extent())
           << ",\"processId\":" << GetCurrentProcessId() << ",\"sessionShot\":" << session_shot
           << ",\"present\":" << frame.present << ",\"armPresentThreadId\":" << arm_present_thread
           << ",\"sampledPresentThreadId\":" << GetCurrentThreadId()
           << ",\"drawCount\":" << draw_count << ",\"drawIndexedCount\":" << indexed_count
           << ",\"deferredDrawsObserved\":" << deferred
           << ",\"sequenceFrame\":{\"index\":" << frame.index << ",\"qpc\":" << frame.qpc
           << ",\"qpcFrequency\":" << s.frequency << "},\"fanCast\":{\"status\":\"captured\",\"qualification\":\"captured\""
           << ",\"asset\":\"vfx/monster/gimmick3/eff/n4gb_b_g02c0a1.avfx\""
           << ",\"assetSha256\":" << std::quoted(fan_inventory::avfx_sha256)
           << ",\"unreflectedDrawsWithFanTexturesLive\":" << fan_unreflected_draws
           << ",\"textureMatchedDraws\":" << fan_identified_draws << ",\"recognizedLiveTextures\":" << fan_textures.size()
           << ",\"rejectedAnchorDraws\":" << fan_rejected_draws << ",\"budgetDroppedDraws\":" << fan_budget_dropped
           << ",\"stagedCoverageDraws\":" << fan_staged_draws[0] << ",\"stagedLightningDraws\":" << fan_staged_draws[1]
           << ",\"stagedDecalAddDraws\":" << fan_staged_draws[2]
           << ",\"observationEntriesDropped\":" << fan_observations_dropped
           << ",\"anchors\":{\"coverageSequence\":" << (anchors.coverage ? anchors.coverage->sequence : 0)
           << ",\"lightningSequence\":" << (anchors.lightning ? anchors.lightning->sequence : 0)
           << ",\"shareTarget\":" << (anchors.coverage && anchors.lightning &&
                                    anchors.coverage->identity.texture.Get() == anchors.lightning->identity.texture.Get())
           << '}';
    write_fan_observations(header);
    header << '}';
    frame.header = header.str();
    frame.events.swap(rows);
    std::sort(frame.events.begin(), frame.events.end(), [](const auto &a, const auto &b) {
        return a.draw_ordinal < b.draw_ordinal;
    });
    pixel_captures.swap(frame.captures);
    draw_count = indexed_count = deferred = 0;
    fan_identified_draws = fan_rejected_draws = fan_budget_dropped = fan_observations_dropped = 0;
    fan_observations.clear();
    fan_unreflected_draws = 0;
    first_fan_stage_failure = nullptr;
    fan_staged_draws = {};
}

// Keep ready CPU planes across busy Map calls. Release all native references
// on the protected immediate context before handing off the file payload.
const char *collect_sequence_frame(api::command_list *list, sequence_frame &frame) {
    if (!list) return "missing_present_context";
    auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
    if (!context) return "unsupported_present_context";
    {
        native_draw_scope scope(context, true);
        if (!scope.protected_context() || context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE)
            return "unsupported_present_context_threading";
        for (size_t i = 0; i < frame.captures.size(); ++i) {
            auto &capture = frame.captures[i];
            if (!capture.before) continue;
            capture.readback_thread = GetCurrentThreadId();
            if (capture.packet_staging) {
                try {
                    if (!capture.packet_staging->collect(context, capture.packet_bytes)) return nullptr;
                } catch (const std::exception &error) {
                    capture.packet_status = error.what();
                    std::string{}.swap(capture.packet_bytes);
                }
                capture.packet_staging.reset();
            }
            const auto status = collect_planes(context, capture, D3D11_MAP_FLAG_DO_NOT_WAIT, frame.planes[i]);
            if (!status) return nullptr;
            if (std::strcmp(status, "captured")) return status;
            capture.status = status;
            capture.before.Reset();
            capture.after.Reset();
        }
    }
    return "captured";
}

enum class sequence_retirement { retired, gpu_busy, writer_busy, failed };

sequence_retirement retire_sequence_head(std::unique_lock<std::mutex> &lock, api::command_list *list) {
    auto &s = sequence_capture;
    auto &frame = s.queued.front();
    if (!frame.cpu_ready) {
        lock.unlock();
        const auto readback_start = std::chrono::steady_clock::now();
        const char *result = collect_sequence_frame(list, frame);
        const auto readback_elapsed = std::chrono::steady_clock::now() - readback_start;
        lock.lock();
        frame.readback_elapsed += readback_elapsed;
        if (s.fault) return sequence_retirement::failed;
        if (!result) return sequence_retirement::gpu_busy;
        if (std::strcmp(result, "captured") != 0) {
            s.fault = result;
            s.fault_present = frame.present;
            return sequence_retirement::failed;
        }
        uint64_t witness_bytes = 0;
        for (const auto &capture : frame.captures)
            if (capture.alpha_witness) witness_bytes += capture.packet_bytes.size();
        if (witness_bytes > frame.witness_bytes) {
            s.fault = "sequence_witness_reservation_exceeded";
            s.fault_present = frame.present;
            return sequence_retirement::failed;
        }
        s.witness_reserved -= frame.witness_bytes - witness_bytes;
        frame.witness_bytes = witness_bytes;
        frame.witness_staging_bytes = 0;
        frame.cpu_ready = true;
    }
    if (s.writer->submit(frame)) {
        s.queued.pop_front();
        return sequence_retirement::retired;
    }
    std::lock_guard writer_lock(s.writer->mutex);
    if (!s.writer->fault) return sequence_retirement::writer_busy;
    s.fault = s.writer->fault;
    s.fault_present = s.writer->fault_present;
    return sequence_retirement::failed;
}

// The current Present has already been sampled. Delay returning from it only
// when the next interval would have no staging slot. Keep using the original
// timestamps and never unblock the next interval by dropping the queue head.
void relieve_sequence_pressure(std::unique_lock<std::mutex> &lock, api::command_list *list,
                               sequence_retirement blocked) {
    using clock = std::chrono::steady_clock;
    auto &s = sequence_capture;
    const auto start = clock::now();
    const auto deadline = start + sequence_pressure_limit;
    bool gpu_waited = false, writer_waited = false;
    while (!s.fault && clock::now() < deadline &&
           (blocked == sequence_retirement::gpu_busy || blocked == sequence_retirement::writer_busy)) {
        if (blocked == sequence_retirement::gpu_busy) {
            lock.unlock();
            if (!gpu_waited) {
                // Submit buffered copies once. Further probes keep using a
                // nonblocking Map and never sleep holding our context scope.
                auto *context = reinterpret_cast<ID3D11DeviceContext *>(list->get_native());
                native_draw_scope scope(context, true);
                if (scope.protected_context()) context->Flush();
            }
            Sleep(1);
            lock.lock();
            gpu_waited = true;
        } else {
            const auto wake_at = std::min(deadline, clock::now() + sequence_writer_wait_slice);
            lock.unlock();
            s.writer->wait_for_room(s.queued.front(), wake_at);
            lock.lock();
            writer_waited = true;
        }
        if (!s.fault && clock::now() < deadline) blocked = retire_sequence_head(lock, list);
    }
    s.gpu_pressure_presents += gpu_waited;
    s.writer_pressure_presents += writer_waited;
    const auto elapsed = static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(clock::now() - start).count());
    s.pressure_ms += elapsed;
    s.peak_pressure_ms = std::max(s.peak_pressure_ms, elapsed);
    if (!s.fault && blocked != sequence_retirement::retired) {
        // Stop sampling if no space has become available despite the wait.
        // The real frames already staged may still finish through normal drain.
        s.pressure_fault = blocked == sequence_retirement::gpu_busy ? "sequence_gpu_backpressure_timed_out" :
                                                                    "sequence_writer_backpressure_timed_out";
        s.fault_present = presents;
        s.drain_started = GetTickCount64();
        recording = false;
    }
}

void sequence_present(std::unique_lock<std::mutex> &lock, api::command_queue *queue,
                      api::swapchain *swapchain, int64_t qpc) {
    auto &s = sequence_capture;
    if (s.busy) {
        if (s.finishing) return;
        if (!s.fault) {
            s.fault = "overlapping_present_callbacks";
            s.fault_present = presents;
        }
        recording = false;
        return;
    }
    s.busy = true;
    {
        std::lock_guard writer_lock(s.writer->mutex);
        if (s.writer->fault) {
            s.fault = s.writer->fault;
            s.fault_present = s.writer->fault_present;
        }
    }
    if (!s.fault && read_request() == arm_request::cancel_fan) {
        s.fault = "cancelled";
        s.fault_present = presents;
    }
    // A slow writer may have freed room since the last Present. A fully
    // detached head can leave the staging queue without touching the GPU.
    if (!s.fault && !s.queued.empty() && s.queued.front().cpu_ready &&
        s.writer->submit(s.queued.front()))
        s.queued.pop_front();
    if (!s.fault && recording) {
        if (s.arm_present > UINT_MAX - s.target || presents != s.arm_present + s.observed + 1)
            s.fault = "present_discontinuity";
        else if (qpc <= s.last_qpc) s.fault = "nonmonotonic_performance_counter";
        else if (active_fan_callbacks.load()) s.fault = "draw_callback_crossed_present";
        else if (s.full_target && deferred) s.fault = "full_extent_deferred_draws_observed";
        else if (fan_budget_dropped) s.fault = "fan_draw_budget_exhausted";
        else if (fan_rejected_draws) s.fault = first_fan_stage_failure ? first_fan_stage_failure : "fan_draw_rejected";
        else if (fan_observations_dropped) s.fault = "observation_budget_exhausted";
        else if (s.queued.size() >= s.queue_limit()) s.fault = "staging_queue_exhausted";
        if (s.fault) {
            s.fault_present = presents;
            s.fault_rejected = fan_rejected_draws;
            s.fault_dropped = fan_budget_dropped;
        }
    }
    auto *list = immediate;
    if (!s.fault && recording) {
        sequence_frame frame;
        frame.index = s.observed++;
        frame.present = presents;
        frame.qpc = s.last_qpc = qpc;
        snapshot_sequence_frame(frame);
        if (s.observed == s.target) {
            recording = false;
            s.drain_started = GetTickCount64();
        }
        const auto full_size = full_sequence_size;
        lock.unlock();
        auto &terminal = frame.captures[terminal_index];
        terminal.terminal = true;
        terminal.status = stage_terminal(list == queue->get_immediate_command_list() ? list : nullptr, swapchain, terminal, full_size);
        std::array<surface_identity, pixel_captures.size()> identities;
        detach_sampled_identities(identities, frame.captures);
        identities = {};
        const char *failure = nullptr;
        for (const auto &capture : frame.captures) {
            if (!capture.sequence && !capture.terminal) continue;
            if (!capture.status || std::strcmp(capture.status, "staged") || !capture.before) {
                failure = capture.status ? capture.status : "capture_crossed_present";
                break;
            }
            frame.bytes += uint64_t(capture.height) * capture.row_bytes * (capture.terminal ? 1 : 2);
        }
        ULARGE_INTEGER available{};
        const auto parent = std::filesystem::path(frame.path).parent_path();
        if (!failure && !GetDiskFreeSpaceExW(parent.c_str(), &available, nullptr, nullptr))
            failure = "disk_space_query_failed";
        lock.lock();
        if (!s.fault) s.fault = failure;
        if (!s.fault && s.full_target && frame.bytes > full_sequence_frame_pixel_limit)
            s.fault = "full_extent_frame_pixel_budget_exhausted";
        if (!s.fault && frame.bytes > s.pixel_limit() - s.bytes) s.fault = "sequence_pixel_budget_exhausted";
        uint64_t pending_bytes = frame.bytes;
        uint64_t pending_witness = 0, pending_witness_staging = 0;
        for (const auto &f : s.queued) {
            pending_bytes += f.bytes;
            pending_witness += f.witness_bytes;
            pending_witness_staging += f.witness_staging_bytes;
        }
        std::array<std::optional<dp::packet_readbacks>, pixel_captures.size()> rejected_staging;
        bool release_rejected = false;
        for (auto &cap : frame.captures) {
            if (!cap.alpha_witness || (cap.packet_bytes.empty() && !cap.packet_staging)) continue;
            const size_t size = cap.packet_staging ? cap.packet_staging->packet_byte_bound(cap.packet_bytes.size()) :
                                                     cap.packet_bytes.size();
            const size_t staging = cap.packet_staging ? cap.packet_staging->staging_bytes : 0;
            if (size > sequence_witness_limit - s.witness_reserved ||
                size > queued_witness_limit - pending_witness ||
                staging > queued_witness_limit - pending_witness_staging) {
                cap.packet_status = "witness_packet_budget_exhausted";
                std::string{}.swap(cap.packet_bytes);
                if (cap.packet_staging) {
                    rejected_staging[&cap - frame.captures.data()].swap(cap.packet_staging);
                    release_rejected = true;
                }
                continue;
            }
            frame.witness_bytes += size;
            frame.witness_staging_bytes += staging;
            pending_witness += size;
            pending_witness_staging += staging;
            s.witness_reserved += size;
        }
        pending_bytes += pending_witness;
        {
            std::lock_guard writer_lock(s.writer->mutex);
            pending_bytes += s.writer->pending_payload;
        }
        if (!s.fault && available.QuadPart < pending_bytes + sequence_free_reserve) s.fault = "disk_space_reserve_reached";
        s.bytes += frame.bytes;
        s.queued.emplace_back(std::move(frame));
        s.peak_queued = std::max(s.peak_queued, s.queued.size());
        if (release_rejected) {
            lock.unlock();
            rejected_staging = {};
            lock.lock();
        }
    }

    // Keep two completed intervals of slack in crop mode. Full-target staging
    // uses only one interval of slack to bound the larger native surfaces.
    const size_t retire_threshold = s.full_target ? 2 : 3;
    const unsigned retire_limit = s.queued.size() >= 4 ? 2 : 1;
    auto blocked = sequence_retirement::retired;
    for (unsigned n = 0; n < retire_limit && !s.fault && !s.queued.empty() &&
         (!recording || s.queued.size() >= retire_threshold); ++n) {
        blocked = retire_sequence_head(lock, list);
        if (blocked != sequence_retirement::retired) break;
    }
    if (!s.fault && recording && s.queued.size() >= s.queue_limit())
        relieve_sequence_pressure(lock, list, blocked);
    if (!s.fault && !recording && !s.queued.empty() && GetTickCount64() - s.drain_started >= 10000) {
        s.fault = "sequence_readback_timed_out";
        s.fault_present = s.queued.front().present;
    }
    bool writing;
    {
        std::lock_guard writer_lock(s.writer->mutex);
        writing = s.writer->running;
    }
    if (s.fault) recording = false;
    // A destroyed swapchain may never issue another Present to finish the
    // accepted writer prefix, even if destruction overlapped this callback.
    if (s.swapchain_retired || (!writing && (s.fault || (!recording && s.queued.empty())))) {
        finish_sequence(lock);
        return;
    }
    s.busy = false;
}
