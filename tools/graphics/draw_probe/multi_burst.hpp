// Four consecutive frames are frozen before draining any GPU staging. A single CPU
// writer owns the entire batch. Its only shared state is the existing admission gate.
struct burst_output {
    struct frame {
        std::unique_ptr<multi_publication> job;
        unsigned present = 0;
        long long tick = 0;
        std::string report, digest;
    };
    std::wstring base;
    std::string id;
    multi_request keys;
    DWORD process = GetCurrentProcessId();
    unsigned first = 0, count = 0, end_present = 0;
    long long frequency = 0, end = 0;
    HMODULE pin = nullptr;
    const char *failure = nullptr;
    std::array<frame,burst_length> frames;

    void reject(const char *reason) noexcept { if (!failure) failure=reason; }

    void publish() {
        std::array<uint64_t,max_multi_pairs> first_order{};
        unsigned first_matches=0;
        for (unsigned i=0; i<count; ++i) {
            auto &frame=frames[i];
            if (!frame.job) { reject("frame_not_retained"); continue; }
            try {
                auto status=frame.job->publish(&frame.digest);
                if (std::strcmp(status,"contiguous_evidence")) reject(status);
                const auto &terminal=frame.job->captures[terminal_index];
                if (!terminal.status || std::strcmp(terminal.status,"captured") || terminal.before_file.empty())
                    reject("terminal_not_captured");
                const auto matches=std::min(frame.job->selection.matches,max_multi_pairs);
                std::array<uint64_t,max_multi_pairs> order{};
                for (unsigned n=0;n<matches;++n) {
                    const auto ordinal=frame.job->captures[n].sequence;
                    if (ordinal && ordinal<=frame.job->events.size()) order[n]=frame.job->events[ordinal-1].multi_key;
                }
                if (!i) { first_matches=matches; first_order=order; }
                else if (matches!=first_matches || order!=first_order) reject("ordered_draw_families_changed");
            } catch (...) { reject("frame_publication_failed"); }
            frame.job.reset();
        }
        if (count!=burst_length || end_present!=first+count || !end) reject("end_present_unobserved");
        if (!failure) {
            std::ostringstream out;
            out.exceptions(std::ios::badbit|std::ios::failbit);
            out << "{\"schema\":\"same-present-clip-capture-v1\",\"status\":\"complete\",\"timingMode\":\"present_qpc\",\"clipId\":"
                << std::quoted(id) << ",\"processId\":" << process << ",\"firstPresent\":" << first
                << ",\"endPresentExclusive\":" << end_present << ",\"qpcFrequency\":" << frequency << ",\"endQpc\":" << end << ",\"frames\":[";
            for (unsigned i=0;i<count;++i) {
                const auto &frame=frames[i];
                if (i) out << ',';
                out << "{\"index\":" << i << ",\"present\":" << frame.present << ",\"qpc\":" << frame.tick
                    << ",\"report\":" << std::quoted(frame.report) << ",\"sha256\":" << std::quoted(frame.digest) << '}';
            }
            out << "]}\n";
            const auto bytes=out.str();
            std::ostringstream closed;
            closed.exceptions(std::ios::badbit|std::ios::failbit);
            closed << "{\"schema\":\"same-present-clip-close-v1\",\"clipId\":" << std::quoted(id) << ",\"processId\":" << process
                   << ",\"endPresentExclusive\":" << end_present << ",\"qpcFrequency\":" << frequency << ",\"endQpc\":" << end
                   << ",\"indexSha256\":" << std::quoted(burst_sha256(bytes)) << "}\n";
            if (publish_new(base+L".json",bytes) && publish_new(base+L".json.closed",closed.str())) return;
            reject("clip_publication_failed");
        }
        std::ostringstream error;
        error.exceptions(std::ios::badbit|std::ios::failbit);
        error << "{\"schema\":\"same-present-clip-failure-v1\",\"status\":\"incomplete\",\"clipId\":" << std::quoted(id)
              << ",\"processId\":" << process << ",\"firstPresent\":" << first << ",\"capturedFrames\":" << count
              << ",\"reason\":" << std::quoted(failure) << "}\n";
        publish_new(base+L".failed.json",error.str());
    }
};

struct burst_runtime {
    std::unique_ptr<burst_output> output;
    std::array<decltype(pixel_captures),burst_length> gpu;
    unsigned drain_frame=0, drain_slot=0;
    uint64_t drain_deadline=0;
    bool busy=false, retired=false;
} burst;

void CALLBACK burst_writer(PTP_CALLBACK_INSTANCE instance,void *context) noexcept {
    std::unique_ptr<burst_output> output(static_cast<burst_output*>(context));
    FreeLibraryWhenCallbackReturns(instance,output->pin);
    try {
#ifdef VFX_WRITE_POC_TEST_HOOKS
        if (fixture_publication_fault("burst_delay")) {
            publish_new(output->base+L".writer-test-started","ready");
            Sleep(1100);
        }
#endif
        output->publish();
    } catch (...) { OutputDebugStringA("Burst publication failed.\n"); }
    output.reset();
    multi_publication_active.store(false,std::memory_order_release);
}

void submit_burst(std::unique_ptr<burst_output> output) noexcept {
    HMODULE pin=nullptr;
    if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,reinterpret_cast<LPCWSTR>(&burst_writer),&pin)) {
        output->pin=pin;
        auto *raw=output.release();
        if (TrySubmitThreadpoolCallback(burst_writer,raw,nullptr)) return;
        output.reset(raw);
        FreeLibrary(pin);
    }
    output.reset();
    multi_publication_active.store(false,std::memory_order_release);
}

void clear_burst_frame() {
    rows.clear(); identity_rows.clear(); identity_cache.reset(); pixel_captures={};
    draw_count=indexed_count=deferred=identity_indirect_draws=identity_deferred_submissions=0;
    requested_pair_ordinal=matched_key_ordinal=0; requested_draw_key=0; key_order_uncertain=false;
    multi_matches=0; multi_commands={}; multi_watching=false; burst_collecting=false;
}

void arm_burst_frame() {
    requested_multi=burst.output->keys;
    requested_pair_packet=true;
    identity_cache=std::make_shared<draw_identity::frame_cache>();
    rows.reserve(max_rows); identity_rows.reserve(max_rows);
    burst_packet_left=burst_frame_packet_limit;
    constexpr size_t max_terminal_bytes=8u*pixel_edge_limit*pixel_edge_limit;
    burst_terminal_reserved=burst_queue_left>=max_terminal_bytes;
    if (burst_terminal_reserved) burst_queue_left-=max_terminal_bytes;
    else burst_queue_full=true;
    multi_watching=true; burst_collecting=true; recording=true; done=false;
}

void start_burst(api::command_list *list,const multi_request &keys) {
    auto output=std::make_unique<burst_output>();
    output->id=request_token; output->keys=keys; output->first=presents+1;
    output->base=(std::filesystem::path(report_path).parent_path()/("clip-"+output->id)).wstring();
    LARGE_INTEGER freq{};
    if (QueryPerformanceFrequency(&freq)) output->frequency=freq.QuadPart;
    burst.output=std::move(output);
    burst_queue_left=burst_payload_limit; burst_queue_full=false;
    rearm_sidecar=true; immediate=list; arm_present_thread=GetCurrentThreadId();
    stop_request_watch();
    arm_burst_frame();
}

// No callback waits on an outstanding writer. Deleting staging is confined to
// live capture callbacks, before the snapshot crosses to the Windows thread pool.
void finish_burst(std::unique_lock<std::mutex> &lock,const char *reason=nullptr) {
    if (reason) burst.output->reject(reason);
    recording=false;
    auto abandoned=std::move(pixel_captures);
    clear_burst_frame(); requested_multi={}; requested_pair_packet=false;
    if (!request_token.empty()) advance_profile_shot();
    for (unsigned f=burst.drain_frame;f<burst.output->count;++f) {
        auto &job=burst.output->frames[f].job;
        if (!job) continue;
        for (unsigned s=0;s<burst.gpu[f].size();++s) if (burst.gpu[f][s].before) {
            job->captures[s].status="burst_readback_abandoned";
            std::string{}.swap(job->captures[s].packet_bytes);
            job->planes[s]={};
        }
    }
    auto output=std::move(burst.output);
    burst_runtime retired;
    std::swap(retired.gpu,burst.gpu);
    burst.drain_frame=burst.drain_slot=0; burst.drain_deadline=0; burst.busy=burst.retired=false;
    immediate=nullptr; done=false; readback_cancelled=false;
    multi_publication_active.store(true,std::memory_order_release);
    lock.unlock();
    abandoned={};
    retired.gpu={};
    submit_burst(std::move(output));
}

void capture_burst_frame(std::unique_lock<std::mutex> &lock,api::command_queue *queue,api::swapchain *swapchain,long long tick) {
    auto &output=*burst.output;
    const auto i=output.count;
    if (presents!=output.first+i || !output.frequency || (i && tick<=output.frames[i-1].tick) ||
        GetCurrentThreadId()!=arm_present_thread || queue->get_immediate_command_list()!=immediate) {
        finish_burst(lock,"present_interval_changed"); return;
    }
    recording=false; burst_collecting=false; multi_watching=false;
    auto *list=immediate;
    for (auto &cap:pixel_captures) if (cap.sequence && !cap.status) cap.status="capture_crossed_present";
    pixel_capture terminal;
    terminal.terminal=true; terminal.producer_cookie=thread_cookie();
    burst.busy=true;
    lock.unlock();
    const auto desc=swapchain->get_device()->get_resource_desc(swapchain->get_current_back_buffer());
    terminal.status=burst_terminal_reserved ? stage_terminal(list,swapchain,terminal,{},true) : "burst_queue_full";
    lock.lock(); burst.busy=false;
    if (burst.retired) { finish_burst(lock,"swapchain_retired"); return; }
    if (burst_queue_full) output.reject("burst_queue_full");
    for (const auto &cap:pixel_captures) {
        if (cap.burst_packet && cap.packet_status.find("budget")!=std::string::npos) output.reject("burst_frame_packet_budget");
        if (cap.status && !std::strcmp(cap.status,"burst_producer_thread_mismatch")) output.reject("producer_thread_changed");
    }
    pixel_captures[terminal_index]=std::move(terminal);
    std::array<surface_identity,pixel_captures.size()> ids;
    detach_sampled_identities(ids,pixel_captures);
    // A last COM reference may reenter ReShade's resource-destruction callbacks.
    burst.busy=true;
    lock.unlock(); ids={}; lock.lock();
    burst.busy=false;
    if (burst.retired) { finish_burst(lock,"swapchain_retired"); return; }
    sampled_back_buffer=desc; sampled_present=presents; sampled_present_thread=GetCurrentThreadId();
    auto &frame=output.frames[i];
    frame.report=std::filesystem::path(report_path).filename().u8string();
    frame.present=presents; frame.tick=tick;
    frame.job=detach_multi_publication();
    std::ostringstream timing;
    timing.exceptions(std::ios::badbit|std::ios::failbit);
    timing << ",\"sequenceTiming\":{\"clipId\":" << std::quoted(output.id) << ",\"index\":" << i
           << ",\"count\":" << burst_length << ",\"qpc\":" << tick << ",\"qpcFrequency\":" << output.frequency
           << ",\"active\":" << (multi_matches>=2 ? "true" : "false") << '}';
    frame.job->header+=timing.str();
    std::swap(burst.gpu[i],pixel_captures); ++output.count;
#ifdef VFX_WRITE_POC_TEST_HOOKS
    if (!i && fixture_publication_fault("burst_retire")) publish_new(output.base+L".fixture-first-frozen","1");
#endif
    clear_burst_frame();
    advance_profile_shot();
    if (output.count<burst_length) arm_burst_frame();
}

// At most one selected draw bundle or terminal is copied to CPU per later
// Present. Every Map is DO_NOT_WAIT and takes place on its producing thread.
void drain_burst(std::unique_lock<std::mutex> &lock,api::command_queue *queue,long long tick) {
    auto &output=*burst.output;
    if (!output.end) {
        output.end=tick; output.end_present=presents;
        if (presents!=output.first+burst_length || tick<=output.frames.back().tick) {
            finish_burst(lock,"end_present_unobserved"); return;
        }
        burst.drain_deadline=GetTickCount64()+4000;
    }
    if (GetTickCount64()>=burst.drain_deadline) { finish_burst(lock,"readback_deadline"); return; }
    if (GetCurrentThreadId()!=arm_present_thread || queue->get_immediate_command_list()!=immediate) {
        finish_burst(lock,"readback_thread_changed"); return;
    }
    while (burst.drain_frame<output.count) {
        auto &frame=output.frames[burst.drain_frame];
        auto &staging=burst.gpu[burst.drain_frame];
        while (burst.drain_slot<staging.size() && !staging[burst.drain_slot].before) ++burst.drain_slot;
        if (burst.drain_slot==staging.size()) {
            frame.job->payload=0;
            for (unsigned n=0;n<staging.size();++n)
                frame.job->payload+=frame.job->captures[n].packet_bytes.size()+frame.job->planes[n].before.size()+frame.job->planes[n].after.size();
            ++burst.drain_frame; burst.drain_slot=0; continue;
        }
        const auto s=burst.drain_slot;
        auto &cap=staging[s]; auto &frozen=frame.job->captures[s];
        if (cap.producer_cookie!=thread_cookie()) { finish_burst(lock,"producer_thread_changed"); return; }
        auto *context=reinterpret_cast<ID3D11DeviceContext*>(immediate->get_native());
        const char *status=nullptr;
        burst.busy=true;
        lock.unlock();
        {
            native_draw_scope scope(context,true);
            if (!scope.protected_context()) status="unsupported_present_context_threading";
            else {
                if (cap.packet_staging) {
                    try {
                        if (cap.packet_staging->collect(context,frozen.packet_bytes)) cap.packet_staging.reset();
                    } catch (const std::exception &error) {
                        frozen.packet_status=error.what();
                        frozen.packet_bytes.clear(); cap.packet_staging.reset();
                    }
                }
                if (!cap.packet_staging) status=collect_planes(context,cap,D3D11_MAP_FLAG_DO_NOT_WAIT,frame.job->planes[s]);
            }
            if (status) {
                cap.before.Reset(); cap.after.Reset(); cap.packet_staging.reset();
            }
        }
        lock.lock(); burst.busy=false;
        if (burst.retired) { finish_burst(lock,"swapchain_retired"); return; }
        if (status) {
            frozen.status=status; frozen.readback_thread=GetCurrentThreadId();
            ++burst.drain_slot;
        }
        return;
    }
    finish_burst(lock);
}
