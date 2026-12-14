#pragma once

// 0.8.0-dev, stage 2 (opt-in, off by default): a same-frame reference of the
// game's own RT0 around the selected draws of an operation take.
//
//   before  RT0 just before the first selected draw of the interval
//   after   RT0 after the last run of selected draws, copied before the next
//           event that could write it (any other draw, dispatch, copy, clear,
//           resolve, update) or at Present
//
// Every selected draw re-checks the target's resource, subresource, size,
// format and sample count. A second target makes the frame not comparable
// for this interval reference ("multiple_targets"); the main take continues.
// At Present a compute shader keeps only the 16x16 tiles where before and
// after differ or the private plates hold a recorded contribution, storing
// RGB of both as half floats. Comparison is per pixel and done offline.
//
// The reference always yields to the main take: a missing ring slot, the
// reference queue limit, system memory or the disk reserve only drop the
// reference of that frame and record why.

constexpr unsigned fan_reference_tile_edge = 16;
constexpr unsigned fan_reference_tile_bytes = 4 + 16 * 16 * 12;
constexpr unsigned fan_reference_status_bytes = 8;
constexpr unsigned fan_reference_ring_size = 4;
// fan_reference_default_queue_bytes is defined in draw_probe.cpp (also used by the ready marker).

enum class fan_reference_state : uint8_t {
    off,              // reference mode not requested for this take
    no_selection,     // this sample had no selected draw: nothing to compare
    incomparable,     // the interval did not stay on one valid target
    skipped,          // dropped so the main take keeps its resources
    captured,         // tiles (possibly zero) are in the frame's .fanref
    write_failed,     // captured but the file could not be published
};

// One captured window (interval or stage) of one frame, from GPU to file.
struct fan_reference_payload {
    fan_reference_state state = fan_reference_state::off;
    const char *reason = nullptr;
    unsigned slot = fan_reference_ring_size, tiles = 0;   // ring size: no slot
    bool staged = false, nonfinite = false, accounted = false;
    // Retire attempts that found this window's readback still busy, and the
    // fixture's injected busy tries (TestReferenceBusy).
    unsigned waits = 0, test_busy_tries = 0, test_busy_pixel_tries = 0;
    bool published = false;   // its file is on disk (written after the take's last main frame)
    size_t byte_count = 0;
    std::unique_ptr<char[]> bytes;
};

inline const char *fan_reference_state_name(fan_reference_state state) {
    switch (state) {
    case fan_reference_state::off: return "off";
    case fan_reference_state::no_selection: return "no_selection";
    case fan_reference_state::incomparable: return "incomparable";
    case fan_reference_state::skipped: return "skipped";
    case fan_reference_state::captured: return "captured";
    case fan_reference_state::write_failed: return "write_failed";
    }
    return "unknown";
}

constexpr char fan_reference_pack_shader[] = R"(
Texture2D<float4> before : register(t0);
Texture2D<float4> after : register(t1);
Texture2D<float4> emission : register(t2);
Texture2D<float4> gain : register(t3);
RWByteAddressBuffer output : register(u0);
groupshared uint active;
groupshared uint tile_slot;
[numthreads(16, 16, 1)]
void main(uint3 pixel : SV_DispatchThreadID, uint3 group : SV_GroupID, uint lane : SV_GroupIndex) {
    if (lane == 0) { active = 0; tile_slot = 0; }
    GroupMemoryBarrierWithGroupSync();
    uint width, height;
    before.GetDimensions(width, height);
    float3 b = float3(0, 0, 0), a = float3(0, 0, 0);
    if (pixel.x < width && pixel.y < height) {
        b = before.Load(int3(pixel.xy, 0)).rgb;
        a = after.Load(int3(pixel.xy, 0)).rgb;
        const float4 e = emission.Load(int3(pixel.xy, 0));
        const float4 g = gain.Load(int3(pixel.xy, 0));
#if defined(NO_PLATES)
        // A window without a selected draw this frame: the private plates hold
        // nothing of this frame, so only real changes keep a tile.
        const bool recorded = false;
#elif defined(GENERIC_AFFINE)
        const bool recorded = any(e.rgb != 0) || any(g.rgb - e.rgb != 1);
#else
        const bool recorded = any(e != float4(0, 0, 0, 1)) || any(g != float4(1, 1, 1, 1));
#endif
        if (recorded || any(b != a)) InterlockedOr(active, 1);
    }
    GroupMemoryBarrierWithGroupSync();
    if (!active) return;
    if (lane == 0) output.InterlockedAdd(0, 1, tile_slot);
    GroupMemoryBarrierWithGroupSync();
    const uint start = 8 + tile_slot * 3076;
    if (lane == 0) output.Store(start, group.y * ((width + 15) / 16) + group.x);
    if (any(!isfinite(b)) || any(!isfinite(a)) || any(abs(b) > 65504) || any(abs(a) > 65504))
        output.InterlockedOr(4, 1);
    const uint3 lb = f32tof16(b), la = f32tof16(a);
    output.Store3(start + 4 + lane * 12, uint3(lb.x | (lb.y << 16), lb.z | (la.x << 16), la.y | (la.z << 16)));
}
)";

struct fan_reference_slot {
    ComPtr<ID3D11Buffer> packed, status, staging;
    ComPtr<ID3D11CommandList> pack, pack_plain;   // with / without the private plates
    bool busy = false;
};

struct fan_reference_gpu {
    // false: the selected-draw interval. true: the experimental stage window
    // (rule C: blended draws into a full-target RGBA16F RT0), whose reasons
    // are prefixed "stage_".
    bool stage_window = false;
    const char *why(const char *interval_reason, const char *stage_reason) const {
        return stage_window ? stage_reason : interval_reason;
    }
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11Texture2D> before, after;
    D3D11_TEXTURE2D_DESC desc{};
    std::array<fan_reference_slot, fan_reference_ring_size> ring;
    unsigned tile_capacity = 0;
    bool ready = false;
    const char *disabled = nullptr;   // the reference is off for the rest of the take

    // Per sampled interval.
    ComPtr<ID3D11Resource> target;
    D3D11_RENDER_TARGET_VIEW_DESC view{};
    bool started = false, after_due = false;
    const char *incomparable = nullptr;
    // The thread of the last selected draw, and whether another thread's event
    // closed that run (S6f).
    DWORD run_thread = 0;
    bool foreign_end = false;

    // The members above are read and written only with the gate held; the ring
    // and the GPU objects only while holding the context (see reference_selected).
    //
    // Returns the target: this can be its last reference (the application may
    // release it before Present), and ReShade reports a destroyed resource to
    // this add-on, which takes the gate. Drop it after the gate is released.
    ComPtr<ID3D11Resource> reset_interval() {
        auto released = std::move(target);
        target.Reset();
        view = {};
        started = after_due = foreign_end = false;
        incomparable = nullptr;
        return released;
    }

    // Allocated when the take starts for the expected RT0 (the swapchain size,
    // RGBA16F): allocating at the first selected draw stalled that frame for
    // ~0.7 s at 2560x1440 (S5). A different target is re-prepared there.
    const char *prepare(ID3D11DeviceContext *context, const D3D11_TEXTURE2D_DESC &texture,
                        const D3D11_RENDER_TARGET_VIEW_DESC &rtv, ID3D11ShaderResourceView *emission,
                        ID3D11ShaderResourceView *gain, bool generic) {
        context->GetDevice(&device);
        if (!emission || !gain) return "reference_plates_unavailable";
        desc = texture;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.CPUAccessFlags = 0;
        desc.MiscFlags = 0;
        D3D11_SHADER_RESOURCE_VIEW_DESC srv{};
        srv.Format = rtv.Format;
        srv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2D;
        srv.Texture2D.MipLevels = 1;
        ComPtr<ID3D11ShaderResourceView> before_view, after_view;
        if (FAILED(device->CreateTexture2D(&desc, nullptr, &before)) ||
            FAILED(device->CreateTexture2D(&desc, nullptr, &after)) ||
            FAILED(device->CreateShaderResourceView(before.Get(), &srv, &before_view)) ||
            FAILED(device->CreateShaderResourceView(after.Get(), &srv, &after_view)))
            return "reference_copy_texture_failed";
        ComPtr<ID3DBlob> bytecode, plain_bytecode;
        ComPtr<ID3D11ComputeShader> shader, plain_shader;
        const D3D_SHADER_MACRO generic_macros[] = {{"GENERIC_AFFINE", "1"}, {nullptr, nullptr}};
        const D3D_SHADER_MACRO plain_macros[] = {{"NO_PLATES", "1"}, {nullptr, nullptr}};
        if (FAILED(D3DCompile(fan_reference_pack_shader, sizeof(fan_reference_pack_shader) - 1, "fan_reference_pack",
                              generic ? generic_macros : nullptr, nullptr, "main", "cs_5_0",
                              D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &bytecode, nullptr)) ||
            FAILED(device->CreateComputeShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, &shader)) ||
            FAILED(D3DCompile(fan_reference_pack_shader, sizeof(fan_reference_pack_shader) - 1, "fan_reference_pack_plain",
                              plain_macros, nullptr, "main", "cs_5_0", D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &plain_bytecode,
                              nullptr)) ||
            FAILED(device->CreateComputeShader(plain_bytecode->GetBufferPointer(), plain_bytecode->GetBufferSize(), nullptr,
                                               &plain_shader)))
            return "reference_pack_shader_failed";
        const UINT tiles_x = (desc.Width + 15) / 16, tiles_y = (desc.Height + 15) / 16;
        tile_capacity = tiles_x * tiles_y;
        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = fan_reference_status_bytes + tile_capacity * fan_reference_tile_bytes;
        buffer.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        buffer.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
        auto staging = buffer;
        staging.Usage = D3D11_USAGE_STAGING;
        staging.BindFlags = staging.MiscFlags = 0;
        staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        auto status = staging;
        status.ByteWidth = fan_reference_status_bytes;
        D3D11_UNORDERED_ACCESS_VIEW_DESC uav{};
        uav.Format = DXGI_FORMAT_R32_TYPELESS;
        uav.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        uav.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW;
        ComPtr<ID3D11DeviceContext> deferred_context;
        if (FAILED(device->CreateDeferredContext(0, &deferred_context))) return "reference_deferred_context_failed";
        ID3D11ShaderResourceView *views[] = {before_view.Get(), after_view.Get(), emission, gain};
        for (auto &slot : ring) {
            if (FAILED(device->CreateBuffer(&buffer, nullptr, &slot.packed)) ||
                FAILED(device->CreateBuffer(&status, nullptr, &slot.status)) ||
                FAILED(device->CreateBuffer(&staging, nullptr, &slot.staging)))
                return "reference_staging_create_failed";
            ComPtr<ID3D11UnorderedAccessView> counter, output;
            uav.Buffer.NumElements = fan_reference_status_bytes / 4;
            if (FAILED(device->CreateUnorderedAccessView(slot.packed.Get(), &uav, &counter))) return "reference_counter_failed";
            uav.Buffer.NumElements = buffer.ByteWidth / 4;
            if (FAILED(device->CreateUnorderedAccessView(slot.packed.Get(), &uav, &output))) return "reference_output_failed";
            for (const bool plates : {true, false}) {
                auto &list = plates ? slot.pack : slot.pack_plain;
                const UINT zeros[4]{};
                deferred_context->ClearUnorderedAccessViewUint(counter.Get(), zeros);
                deferred_context->CSSetShader(plates ? shader.Get() : plain_shader.Get(), nullptr, 0);
                deferred_context->CSSetShaderResources(0, 4, views);
                deferred_context->CSSetUnorderedAccessViews(0, 1, output.GetAddressOf(), nullptr);
                deferred_context->Dispatch(tiles_x, tiles_y, 1);
                ID3D11UnorderedAccessView *none = nullptr;
                ID3D11ShaderResourceView *no_views[4]{};
                deferred_context->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
                deferred_context->CSSetShaderResources(0, 4, no_views);
                const D3D11_BOX first_bytes{0, 0, 0, fan_reference_status_bytes, 1, 1};
                deferred_context->CopySubresourceRegion(slot.status.Get(), 0, 0, 0, 0, slot.packed.Get(), 0, &first_bytes);
                if (FAILED(deferred_context->FinishCommandList(FALSE, &list))) return "reference_command_list_failed";
            }
        }
        ready = true;
        return nullptr;
    }

    // Before a selected draw executes (its private replay is already done).
    void selected(ID3D11DeviceContext *context, ID3D11RenderTargetView *rtv, ID3D11ShaderResourceView *emission,
                  ID3D11ShaderResourceView *gain, bool generic) {
        if (disabled || incomparable || !rtv) {
            if (!rtv && !incomparable) incomparable = why("reference_missing_target", "stage_missing_target");
            return;
        }
        ComPtr<ID3D11Resource> resource;
        rtv->GetResource(&resource);
        D3D11_RENDER_TARGET_VIEW_DESC current{};
        rtv->GetDesc(&current);
        ComPtr<ID3D11Texture2D> texture;
        D3D11_TEXTURE2D_DESC texture_desc{};
        if (FAILED(resource.As(&texture))) {
            incomparable = why("reference_unsupported_target_resource", "stage_unsupported_target_resource");
            return;
        }
        texture->GetDesc(&texture_desc);
        if (current.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D || current.Texture2D.MipSlice != 0 ||
            texture_desc.MipLevels != 1 || texture_desc.ArraySize != 1 || texture_desc.SampleDesc.Count != 1) {
            incomparable = why("reference_unsupported_target_subresource", "stage_unsupported_target_subresource");
            return;
        }
        if (started) {
            if (resource.Get() != target.Get() || current.Format != view.Format)
                incomparable = why("reference_multiple_targets", "stage_multiple_targets");
            else run_started();
            return;
        }
        const bool matches = ready && texture_desc.Width == desc.Width && texture_desc.Height == desc.Height &&
            texture_desc.Format == desc.Format && texture_desc.SampleDesc.Count == desc.SampleDesc.Count;
        if (!matches) {
            // Not the expected target: allocate for this one (stalls once).
            for (const auto &slot : ring)
                if (slot.busy) {
                    incomparable = why("reference_target_changed", "stage_target_changed");
                    return;
                }
            ring = {};
            before.Reset();
            after.Reset();
            ready = false;
            if (const auto *fault = prepare(context, texture_desc, current, emission, gain, generic)) {
                disabled = fault;
                return;
            }
        }
        target = resource;
        view = current;
        started = true;
        context->CopyResource(before.Get(), target.Get());
        run_started();
    }

    void run_started() {
        after_due = true;
        foreign_end = false;
        run_thread = GetCurrentThreadId();
    }

    // Before any other event that could write the target, and at Present.
    void settle(ID3D11DeviceContext *context, bool event = true) {
        if (!started || !after_due || incomparable) return;
        context->CopyResource(after.Get(), target.Get());
        after_due = false;
        // Callbacks come before the call itself. From the drawing thread the
        // selected draw has executed by now; from another thread it may not have.
        foreign_end = event && GetCurrentThreadId() != run_thread;
    }

    // An event while Present is between its two locks: `after` can no longer be
    // placed for certain.
    void interrupted() {
        if (started && after_due && !incomparable)
            incomparable = why("reference_mutation_during_present", "stage_mutation_during_present");
    }
};
