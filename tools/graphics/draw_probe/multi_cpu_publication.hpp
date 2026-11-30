#ifdef VFX_WRITE_POC_TEST_HOOKS
bool fixture_publication_fault(const char *expected) noexcept {
    char name[32]{};
    const DWORD length=GetEnvironmentVariableA("VFX_FIXTURE_WRITE_FAULT",name,sizeof(name));
    return length && length<sizeof(name) && !std::strcmp(name,expected) &&
        GetFileAttributesW(L"fixture.hlsl")!=INVALID_FILE_ATTRIBUTES &&
        GetFileAttributesW(L"mode.txt")!=INVALID_FILE_ATTRIBUTES;
}
#endif

std::string burst_sha256(const std::string &bytes) {
    dp::shader_digest digest{};
    if (bytes.size()>UINT_MAX || !dp::hash_shader(bytes.data(),static_cast<UINT>(bytes.size()),digest))
        throw std::runtime_error("burst_digest_unavailable");
    std::string hex;
    constexpr char digits[]="0123456789abcdef";
    for (auto byte:digest) { hex.push_back(digits[byte>>4]); hex.push_back(digits[byte&15]); }
    return hex;
}

// One completed multi-key take. The callback owns plain row metadata and copied bytes.
// Staging textures, the immediate context, shader caches and swapchains never enter this type.
struct multi_publication {
    struct capture_text { std::string status, rule, layout; };
    std::wstring destination;
    std::string header;
    std::string conditional_selection, conditional_publish_failure;
    bool conditional_expected_planes = false;
    multi_selection selection{};
    bool tower_inventory = false;
    DWORD producer = 0;
    HMODULE pin = nullptr;
    size_t payload = 0;
    std::vector<draw> events;
    std::vector<draw_identity::row> identities;
    std::map<std::string, unsigned, std::less<>> reasons;
    std::array<pixel_report, terminal_index+1> captures;
    std::array<capture_text, terminal_index+1> labels;
    std::array<pixel_planes, terminal_index+1> planes;

    const char *publish(std::string *digest = nullptr) {
        for (size_t i=0; i<captures.size(); ++i) {
            auto &cap=captures[i];
            if (cap.status && !std::strcmp(cap.status,"captured"))
                cap.status=publish_planes(cap,planes[i],destination,true);
            planes[i]={};
            std::string{}.swap(cap.packet_bytes);
        }
        std::ostringstream out;
        out.exceptions(std::ios::badbit | std::ios::failbit);
        out << std::boolalpha << header << ",\"cpuPublication\":{\"mode\":\"bounded_worker\""
            << ",\"producerThreadId\":" << producer << ",\"writerThreadId\":" << GetCurrentThreadId()
            << ",\"retainedPayloadBytes\":" << payload << '}';
        write_terminal(out,captures[terminal_index]);
        const char *status=nullptr;
        if (conditional_selection.empty()) status=write_multi_report(out,selection,events,identities,captures);
        else {
            const auto &cap=captures[requested_pair_index];
            const bool lost=conditional_expected_planes && (!cap.status || std::strcmp(cap.status,"captured"));
            out<<(lost ? conditional_publish_failure : conditional_selection);
            status=lost ? "conditional_publication_failed" : "conditional_diagnostic";
        }
        write_events(out,events,captures,false,&identities,true,tower_inventory);
#ifdef VFX_WRITE_POC_TEST_HOOKS
        if (fixture_publication_fault("json")) out.setstate(std::ios::badbit);
#endif
        // Native consumers use the report as the sole completion marker.
        // Each preceding member and this final file retain CREATE_NEW and atomic rename.
        const auto bytes=out.str();
        if (digest) *digest=burst_sha256(bytes);
        if (!publish_new(destination,bytes)) throw std::runtime_error("multi_report_publish_failed");
        return status;
    }
};

std::unique_ptr<multi_publication> detach_multi_publication() {
#ifdef VFX_WRITE_POC_TEST_HOOKS
    if (fixture_publication_fault("snapshot")) throw std::bad_alloc();
#endif
    auto job=std::make_unique<multi_publication>();
    job->destination=report_path;
    std::ostringstream header;
    header.exceptions(std::ios::badbit | std::ios::failbit);
#ifdef VFX_WRITE_POC_TEST_HOOKS
    if (fixture_publication_fault("header")) header.setstate(std::ios::badbit);
#endif
    write_report_header(header,sampled_back_buffer);
    job->header=header.str();
    if (requested_conditional) {
        std::ostringstream original, failure;
        original.exceptions(std::ios::badbit | std::ios::failbit);
        failure.exceptions(std::ios::badbit | std::ios::failbit);
        original<<std::boolalpha; failure<<std::boolalpha;
        const auto &pair=pixel_captures[requested_pair_index];
        job->conditional_expected_planes=pair.status && !std::strcmp(pair.status,"captured");
        write_draw_pair(original,pair,pixel_captures[terminal_index]);
        pixel_report lost;
        lost.status="conditional_publication_failed";
        write_draw_pair(failure,lost,pixel_captures[terminal_index]);
        job->conditional_selection=original.str();
        job->conditional_publish_failure=failure.str();
    }
    job->selection=snapshot_multi_selection();
    job->tower_inventory=whole_tower;
    job->producer=GetCurrentThreadId();
    for (const auto &row:identity_rows)
        if (row.incomplete_reason) job->reasons.try_emplace(row.incomplete_reason,0);
    for (size_t i=0;i<pixel_captures.size();++i) {
        const auto &cap=pixel_captures[i];
        auto &text=job->labels[i];
        if (cap.status) text.status=cap.status;
        if (cap.rule) text.rule=cap.rule;
        if (cap.layout) text.layout=cap.layout;
        job->payload+=cap.packet_bytes.size()+cap.stencil_post_bytes.size()+multi_cpu_planes[i].before.size()+multi_cpu_planes[i].after.size();
    }
    constexpr size_t plane_limit=8u*pixel_edge_limit*pixel_edge_limit;
    constexpr size_t payload_limit=max_multi_pairs*(8u*1024*1024+2*plane_limit)+plane_limit;
    // reserve work only inside the native row, binding and payload limits
    const auto limit=requested_conditional ? conditional_input::byte_limit+3*plane_limit : payload_limit;
    bool within_budget=job->payload<=limit && rows.size()<=max_rows && rows.size()==identity_rows.size();
#ifdef VFX_WRITE_POC_TEST_HOOKS
    if (fixture_publication_fault("budget")) within_budget=false;
#endif
    // No throwing allocations after this point; ownership never reverts to a partially consumed frame.
    job->events=std::move(rows);
    job->identities=std::move(identity_rows);
    for (auto &row:job->identities)
        if (row.incomplete_reason) row.incomplete_reason=job->reasons.find(row.incomplete_reason)->first.c_str();
    job->planes=std::move(multi_cpu_planes);
    multi_cpu_planes={};
    for (size_t i=0;i<pixel_captures.size();++i) {
        auto &cap=job->captures[i];
        auto &text=job->labels[i];
        cap=std::move(static_cast<pixel_report &>(pixel_captures[i]));
        if (cap.status) cap.status=text.status.c_str();
        if (cap.rule) cap.rule=text.rule.c_str();
        if (cap.layout) cap.layout=text.layout.c_str();
        if (!within_budget && cap.status) {
            cap.status="cpu_publication_budget";
            cap.packet_status.clear();
            std::string{}.swap(cap.packet_bytes);
            job->planes[i]={};
        }
    }
    if (!within_budget) {
        job->selection.complete=false;
        job->payload=0;
        if (job->events.size()>max_rows || job->events.size()!=job->identities.size()) {
            std::vector<draw>{}.swap(job->events);
            std::vector<draw_identity::row>{}.swap(job->identities);
        }
    }
    return job;
}

void finish_multi_publication(std::unique_ptr<multi_publication> job) noexcept {
    try {
#ifdef VFX_WRITE_POC_TEST_HOOKS
        char delay_text[16]{};
        const auto n=GetEnvironmentVariableA("VFX_FIXTURE_WORKER_DELAY_MS",delay_text,sizeof(delay_text));
        if (n>0 && n<sizeof(delay_text) &&
            GetFileAttributesW(L"fixture.hlsl")!=INVALID_FILE_ATTRIBUTES &&
            GetFileAttributesW(L"mode.txt")!=INVALID_FILE_ATTRIBUTES) {
            unsigned requested=0;
            auto parsed=std::from_chars(delay_text,delay_text+n,requested);
            if (parsed.ec==std::errc{} && parsed.ptr==delay_text+n && requested<=1500) {
                publish_new(job->destination+L".writer-test-started","ready");
                Sleep(requested);
            }
        }
#endif
        job->publish();
    } catch (...) {
        // There is no success marker for a partially published take.
        OutputDebugStringA("Multi-key CPU publication failed.\n");
    }
    job.reset();
    multi_publication_active.store(false,std::memory_order_release);
}

void CALLBACK multi_worker(PTP_CALLBACK_INSTANCE instance, void *context) noexcept {
    std::unique_ptr<multi_publication> job(static_cast<multi_publication *>(context));
    FreeLibraryWhenCallbackReturns(instance,job->pin);
    finish_multi_publication(std::move(job));
}

void submit_multi_publication(std::unique_ptr<multi_publication> job) noexcept {
    HMODULE pin=nullptr;
    if (
#ifdef VFX_WRITE_POC_TEST_HOOKS
        !fixture_publication_fault("submit") &&
#endif
        GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,reinterpret_cast<LPCWSTR>(&multi_worker),&pin)) {
        job->pin=pin;
        auto *raw=job.release();
        if (TrySubmitThreadpoolCallback(multi_worker,raw,nullptr)) return;
        job.reset(raw);
        FreeLibrary(pin);
    }
    // The pool never took ownership. A missing final marker is a failed take.
    // Returning immediately also covers a retiring swapchain and host shutdown.
    OutputDebugStringA("Multi-key CPU writer could not be scheduled.\n");
    job.reset();
    multi_publication_active.store(false,std::memory_order_release);
}
