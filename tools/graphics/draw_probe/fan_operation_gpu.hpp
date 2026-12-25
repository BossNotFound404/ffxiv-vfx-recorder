#pragma once

// Native full-target selected draw transfer. The private emission target also
// carries the transmission of coverage alone. The gain target starts white
// and receives only the multiplicative term of coverage and Screen.
enum class fan_operation_role { coverage, screen, add };
constexpr unsigned fan_operation_tile_edge = 16;
constexpr unsigned fan_operation_tile_bytes = 4 + 16 * 16 * 8 * sizeof(uint16_t);
constexpr unsigned fan_operation_status_bytes = 8;
constexpr unsigned fan_operation_ring_size = 8;

constexpr char fan_operation_compact_shader[] = R"(
Texture2D<float4> emission : register(t0);
Texture2D<float4> gain : register(t1);
#ifdef GENERIC_AFFINE
Texture2D<float4> middle : register(t2);
#endif
RWByteAddressBuffer output : register(u0);
groupshared uint active;
groupshared uint tile_slot;
[numthreads(16, 16, 1)]
void main(uint3 pixel : SV_DispatchThreadID, uint3 group : SV_GroupID, uint lane : SV_GroupIndex) {
    if (lane == 0) { active = 0; tile_slot = 0; }
    GroupMemoryBarrierWithGroupSync();
    uint width, height;
    emission.GetDimensions(width, height);
    float4 e = float4(0, 0, 0, 1), g = float4(1, 1, 1, 1);
    if (pixel.x < width && pixel.y < height) {
        e = emission.Load(int3(pixel.xy, 0));
        g = gain.Load(int3(pixel.xy, 0));
#ifdef GENERIC_AFFINE
        // Plate 0 started black, plate 1 white, plate 2 mid gray. The same
        // original blend equation ran on all three. An affine destination
        // response satisfies p2 = 0.5 * (p0 + p1).
        const float3 m = g.rgb - e.rgb;
        const float3 check = middle.Load(int3(pixel.xy, 0)).rgb;
        const float3 residual = abs(check - 0.5 * (e.rgb + g.rgb));
        if (any(residual > 0.001 + 0.001 * abs(g.rgb)))
            output.InterlockedOr(4, 2);
        e = float4(e.rgb, saturate(dot(m, float3(1.0 / 3.0, 1.0 / 3.0, 1.0 / 3.0))));
        g = float4(m, 1);
#endif
    }
    if (any(e != float4(0, 0, 0, 1)) || any(g != float4(1, 1, 1, 1)))
        InterlockedOr(active, 1);
    GroupMemoryBarrierWithGroupSync();
    if (!active) return;
    if (lane == 0) output.InterlockedAdd(0, 1, tile_slot);
    GroupMemoryBarrierWithGroupSync();
    const uint start = 8 + tile_slot * 4100;
    if (lane == 0) output.Store(start, group.y * ((width + 15) / 16) + group.x);
    const float4 control = float4(e.a, g.rgb);
    const bool4 flip = control > 0.5;
    const float4 code = flip ? 1.0 - control : control;
    const float flags = (flip.x ? 1 : 0) + (flip.y ? 2 : 0) + (flip.z ? 4 : 0) + (flip.w ? 8 : 0);
    if (any(!isfinite(e)) || any(!isfinite(g)) || any(abs(e.rgb) > 65504) || any(abs(code) > 65504))
        output.InterlockedOr(4, 1);
    uint4 low = f32tof16(float4(e.rgb, code.x));
    uint4 high = f32tof16(float4(code.yzw, flags));
    output.Store4(start + 4 + lane * 16, uint4(low.x | (low.y << 16), low.z | (low.w << 16),
                                                high.x | (high.y << 16), high.z | (high.w << 16)));
}
)";

struct fan_operation_readback_slot {
    ComPtr<ID3D11Buffer> packed, status, staging;
    ComPtr<ID3D11CommandList> compact;
    bool busy = false;
};

struct fan_operation_gpu {
    ComPtr<ID3D11Device> device;
    std::array<ComPtr<ID3D11RenderTargetView>, 2> controls;
    // Generic affine sessions add a mid-gray plate that checks the measured
    // destination response. Fan and tower sessions never create it.
    ComPtr<ID3D11RenderTargetView> middle_control;
    bool generic = false;
    std::array<ComPtr<ID3D11BlendState>, 4> emission_blends;
    std::array<ComPtr<ID3D11BlendState>, 2> gain_blends;
    ComPtr<ID3D11Texture2D> depth;
    ComPtr<ID3D11DepthStencilView> depth_view;
    D3D11_TEXTURE2D_DESC depth_desc{};
    D3D11_DEPTH_STENCIL_VIEW_DESC depth_view_desc{};
    std::array<fan_operation_readback_slot, fan_operation_ring_size> ring;
    // 0.8.0-dev: the plates are also read by the optional same-frame reference.
    std::array<ComPtr<ID3D11ShaderResourceView>, 3> plate_views;
    unsigned width = 0, height = 0, tile_capacity = 0;
    uintptr_t source_id = 0;

    bool create_blend(ComPtr<ID3D11BlendState> &state, D3D11_BLEND source, D3D11_BLEND destination,
                      bool coverage_alpha) const {
        D3D11_BLEND_DESC desc{};
        auto &blend = desc.RenderTarget[0];
        blend = {TRUE, source, destination, D3D11_BLEND_OP_ADD, D3D11_BLEND_ZERO,
                 coverage_alpha ? D3D11_BLEND_INV_SRC_ALPHA : D3D11_BLEND_ONE,
                 D3D11_BLEND_OP_ADD, static_cast<UINT8>(coverage_alpha ? D3D11_COLOR_WRITE_ENABLE_ALL : rgb_write_mask)};
        return SUCCEEDED(device->CreateBlendState(&desc, &state));
    }

    const char *prepare(ID3D11DeviceContext *context, unsigned w, unsigned h, bool generic_affine = false) {
        static_assert(fan_operation_tile_bytes == 4100 && fan_operation_tile_edge == 16 &&
                      fan_operation_status_bytes == 8);
        width = w;
        height = h;
        const UINT tiles_x = (width + 15) / 16, tiles_y = (height + 15) / 16;
        tile_capacity = tiles_x * tiles_y;
        context->GetDevice(&device);
        const auto format = DXGI_FORMAT_R32G32B32A32_FLOAT;
        const UINT required = D3D11_FORMAT_SUPPORT_RENDER_TARGET | D3D11_FORMAT_SUPPORT_BLENDABLE |
                              D3D11_FORMAT_SUPPORT_SHADER_LOAD;
        UINT support = 0;
        if (device->GetFeatureLevel() < D3D_FEATURE_LEVEL_11_0 ||
            FAILED(device->CheckFormatSupport(format, &support)) || (support & required) != required)
            return "operation_float32_blend_unavailable";
        D3D11_TEXTURE2D_DESC texture{};
        texture.Width = width;
        texture.Height = height;
        texture.MipLevels = texture.ArraySize = 1;
        texture.Format = format;
        texture.SampleDesc.Count = 1;
        texture.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        generic = generic_affine;
        auto &inputs = plate_views;
        for (size_t i = 0; i < (generic ? 3u : 2u); ++i) {
            ComPtr<ID3D11Texture2D> control;
            auto &view = i < controls.size() ? controls[i] : middle_control;
            if (FAILED(device->CreateTexture2D(&texture, nullptr, &control)) ||
                FAILED(device->CreateRenderTargetView(control.Get(), nullptr, &view)) ||
                FAILED(device->CreateShaderResourceView(control.Get(), nullptr, &inputs[i])))
                return "operation_control_texture_failed";
        }
        if (!create_blend(emission_blends[0], D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_INV_SRC_ALPHA, true) ||
            !create_blend(emission_blends[1], D3D11_BLEND_ONE, D3D11_BLEND_INV_SRC_COLOR, false) ||
            !create_blend(emission_blends[2], D3D11_BLEND_ONE, D3D11_BLEND_ONE, false) ||
            !create_blend(emission_blends[3], D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_ONE, false) ||
            !create_blend(gain_blends[0], D3D11_BLEND_ZERO, D3D11_BLEND_INV_SRC_ALPHA, false) ||
            !create_blend(gain_blends[1], D3D11_BLEND_ZERO, D3D11_BLEND_INV_SRC_COLOR, false))
            return "operation_blend_state_failed";

        ComPtr<ID3DBlob> bytecode;
        ComPtr<ID3D11ComputeShader> shader;
        const D3D_SHADER_MACRO generic_macros[] = {{"GENERIC_AFFINE", "1"}, {nullptr, nullptr}};
        if (FAILED(D3DCompile(fan_operation_compact_shader, sizeof(fan_operation_compact_shader) - 1,
                              "fan_operation_compact", generic ? generic_macros : nullptr, nullptr, "main", "cs_5_0",
                              D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &bytecode, nullptr)) ||
            FAILED(device->CreateComputeShader(bytecode->GetBufferPointer(), bytecode->GetBufferSize(), nullptr, &shader)))
            return "operation_compact_shader_failed";
        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = fan_operation_status_bytes + tile_capacity * fan_operation_tile_bytes;
        buffer.BindFlags = D3D11_BIND_UNORDERED_ACCESS;
        buffer.MiscFlags = D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS;
        D3D11_UNORDERED_ACCESS_VIEW_DESC uav_desc{};
        uav_desc.Format = DXGI_FORMAT_R32_TYPELESS;
        uav_desc.ViewDimension = D3D11_UAV_DIMENSION_BUFFER;
        uav_desc.Buffer.Flags = D3D11_BUFFER_UAV_FLAG_RAW;
        ComPtr<ID3D11DeviceContext> deferred_context;
        if (FAILED(device->CreateDeferredContext(0, &deferred_context)))
            return "operation_deferred_context_failed";
        auto staging = buffer;
        staging.Usage = D3D11_USAGE_STAGING;
        staging.BindFlags = staging.MiscFlags = 0;
        staging.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        auto status = staging;
        status.ByteWidth = fan_operation_status_bytes;
        ID3D11ShaderResourceView *views[] = {inputs[0].Get(), inputs[1].Get(), inputs[2].Get()};
        for (auto &slot : ring) {
            if (FAILED(device->CreateBuffer(&buffer, nullptr, &slot.packed)) ||
                FAILED(device->CreateBuffer(&status, nullptr, &slot.status)) ||
                FAILED(device->CreateBuffer(&staging, nullptr, &slot.staging)))
                return "operation_staging_create_failed";
            ComPtr<ID3D11UnorderedAccessView> counter, output;
            uav_desc.Buffer.NumElements = fan_operation_status_bytes / 4;
            if (FAILED(device->CreateUnorderedAccessView(slot.packed.Get(), &uav_desc, &counter)))
                return "operation_counter_create_failed";
            uav_desc.Buffer.NumElements = buffer.ByteWidth / 4;
            if (FAILED(device->CreateUnorderedAccessView(slot.packed.Get(), &uav_desc, &output)))
                return "operation_output_create_failed";
            const UINT zeros[4]{};
            deferred_context->ClearUnorderedAccessViewUint(counter.Get(), zeros);
            deferred_context->CSSetShader(shader.Get(), nullptr, 0);
            deferred_context->CSSetShaderResources(0, generic ? 3 : 2, views);
            deferred_context->CSSetUnorderedAccessViews(0, 1, output.GetAddressOf(), nullptr);
            deferred_context->Dispatch(tiles_x, tiles_y, 1);
            ID3D11UnorderedAccessView *none = nullptr;
            deferred_context->CSSetUnorderedAccessViews(0, 1, &none, nullptr);
            const D3D11_BOX first_bytes{0, 0, 0, fan_operation_status_bytes, 1, 1};
            deferred_context->CopySubresourceRegion(slot.status.Get(), 0, 0, 0, 0, slot.packed.Get(), 0, &first_bytes);
            if (FAILED(deferred_context->FinishCommandList(FALSE, &slot.compact)))
                return "operation_command_list_failed";
        }
        return nullptr;
    }

    const char *prepare_depth(ID3D11DepthStencilView *original, ComPtr<ID3D11Texture2D> &source) {
        ComPtr<ID3D11Resource> resource;
        original->GetResource(&resource);
        if (FAILED(resource.As(&source))) return "operation_unsupported_depth_resource";
        D3D11_DEPTH_STENCIL_VIEW_DESC view{};
        D3D11_TEXTURE2D_DESC texture{};
        original->GetDesc(&view);
        source->GetDesc(&texture);
        if (view.ViewDimension != D3D11_DSV_DIMENSION_TEXTURE2D || view.Texture2D.MipSlice != 0 ||
            !plain_surface(texture) || texture.SampleDesc.Count != 1 || texture.SampleDesc.Quality != 0)
            return "operation_unsupported_depth_subresource";
        texture.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        if (!depth_view || std::memcmp(&depth_view_desc, &view, sizeof(view)) ||
            std::memcmp(&depth_desc, &texture, sizeof(texture))) {
            depth_view.Reset();
            depth.Reset();
            if (FAILED(device->CreateTexture2D(&texture, nullptr, &depth)) ||
                FAILED(device->CreateDepthStencilView(depth.Get(), &view, &depth_view)))
                return "operation_private_depth_create_failed";
            depth_desc = texture;
            depth_view_desc = view;
        }
        return nullptr;
    }

    const char *replay(ID3D11DeviceContext *context, ID3D11RenderTargetView *original, const draw_arguments &args,
                       fan_operation_role role, bool alpha_add, bool clear) {
        if (!args.count || !args.instances) return "operation_unsupported_draw_arguments";
        if (context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return "operation_unsupported_draw_context";
        const auto pipeline = inspect_pipeline(context, has_predication(context));
        if (pipeline.predication || pipeline.render_targets.to_ulong() != 1 ||
            pipeline.stream_output.any() || pipeline.output_uavs.any())
            return "operation_unsafe_draw_outputs";
        D3D11_RENDER_TARGET_VIEW_DESC view{};
        original->GetDesc(&view);
        ComPtr<ID3D11Resource> resource;
        original->GetResource(&resource);
        ComPtr<ID3D11Texture2D> color;
        if (FAILED(resource.As(&color))) return "operation_unsupported_target_resource";
        D3D11_TEXTURE2D_DESC texture{};
        color->GetDesc(&texture);
        if (view.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D || view.Texture2D.MipSlice != 0 ||
            !plain_surface(texture) || texture.SampleDesc.Count != 1 || texture.SampleDesc.Quality != 0 ||
            texture.Width != width || texture.Height != height)
            return "operation_target_geometry_mismatch";
        const auto identity = reinterpret_cast<uintptr_t>(resource.Get());
        if (source_id && source_id != identity) return "operation_multiple_render_targets";
        ComPtr<ID3D11DepthStencilView> original_depth;
        context->OMGetRenderTargets(0, nullptr, &original_depth);
        ComPtr<ID3D11Texture2D> depth_source;
        if (pipeline.depth_may_write || pipeline.stencil_may_write)
            if (const auto *fault = prepare_depth(original_depth.Get(), depth_source)) return fault;
        ComPtr<ID3D11BlendState> original_blend;
        FLOAT blend_factor[4]{};
        UINT sample_mask = 0;
        context->OMGetBlendState(&original_blend, blend_factor, &sample_mask);
        if (original_blend) {
            D3D11_BLEND_DESC desc{};
            original_blend->GetDesc(&desc);
            if (desc.AlphaToCoverageEnable) return "operation_unsupported_alpha_to_coverage";
            ComPtr<ID3D11BlendState1> blend1;
            if (SUCCEEDED(original_blend.As(&blend1))) {
                D3D11_BLEND_DESC1 desc1{};
                blend1->GetDesc1(&desc1);
                if (desc1.RenderTarget[0].LogicOpEnable) return "operation_unsupported_logic_operation";
            }
        }
        if (clear) {
            const FLOAT black[4]{0, 0, 0, 1}, white[4]{1, 1, 1, 1};
            context->ClearRenderTargetView(controls[0].Get(), black);
            context->ClearRenderTargetView(controls[1].Get(), white);
        }
        const auto operation = static_cast<unsigned>(role);
        const auto draw_control = [&](unsigned i, ID3D11BlendState *blend) {
            auto *dsv = original_depth.Get();
            if (depth_source) {
                // Copy the live pre-original state for every private pass.
                context->CopyResource(depth.Get(), depth_source.Get());
                dsv = depth_view.Get();
            }
            context->OMSetRenderTargets(1, controls[i].GetAddressOf(), dsv);
            context->OMSetBlendState(blend, blend_factor, sample_mask);
            if (args.indexed) {
                context->DrawIndexedInstanced(args.count, args.instances, args.first_element, args.base_vertex, args.first_instance);
            } else {
                context->DrawInstanced(args.count, args.instances, args.first_element, args.first_instance);
            }
        };
        draw_control(0, emission_blends[operation + unsigned(alpha_add)].Get());
        if (role != fan_operation_role::add) draw_control(1, gain_blends[operation].Get());
        context->OMSetRenderTargets(1, &original, original_depth.Get());
        context->OMSetBlendState(original_blend.Get(), blend_factor, sample_mask);
        source_id = identity;
        // Leave the original draw to the wrapper. The original query values,
        // depth and stencil get exactly one application of the game's state.
        return nullptr;
    }

    // RGB destination response must be affine for black/white plates to
    // determine it, and must not read destination alpha because the plates
    // do not carry the game's alpha channel.
    static const char *affine_rgb_fault(const D3D11_BLEND_DESC &desc) {
        if (desc.AlphaToCoverageEnable) return "generic_unsupported_alpha_to_coverage";
        const auto &b = desc.RenderTarget[0];
        if (!b.BlendEnable) return nullptr;
        const auto dest_free = [](D3D11_BLEND f) {
            switch (f) {
            case D3D11_BLEND_ZERO: case D3D11_BLEND_ONE: case D3D11_BLEND_SRC_COLOR: case D3D11_BLEND_INV_SRC_COLOR:
            case D3D11_BLEND_SRC_ALPHA: case D3D11_BLEND_INV_SRC_ALPHA: case D3D11_BLEND_BLEND_FACTOR:
            case D3D11_BLEND_INV_BLEND_FACTOR: case D3D11_BLEND_SRC1_COLOR: case D3D11_BLEND_INV_SRC1_COLOR:
            case D3D11_BLEND_SRC1_ALPHA: case D3D11_BLEND_INV_SRC1_ALPHA: return true;
            default: return false;
            }
        };
        if (b.BlendOp != D3D11_BLEND_OP_ADD && b.BlendOp != D3D11_BLEND_OP_SUBTRACT &&
            b.BlendOp != D3D11_BLEND_OP_REV_SUBTRACT) return "generic_unsupported_min_max_blend";
        // A destination color factor on the source term stays linear in the
        // destination; on the destination term it would square it.
        const bool source_ok = dest_free(b.SrcBlend) || b.SrcBlend == D3D11_BLEND_DEST_COLOR ||
                               b.SrcBlend == D3D11_BLEND_INV_DEST_COLOR;
        if (!source_ok || !dest_free(b.DestBlend)) return "generic_unsupported_destination_alpha_blend";
        return nullptr;
    }

    const char *replay_generic(ID3D11DeviceContext *context, ID3D11RenderTargetView *original, const draw_arguments &args,
                               bool clear) {
        if (!generic || !middle_control) return "generic_plates_unavailable";
        if (!args.count || !args.instances) return "operation_unsupported_draw_arguments";
        if (context->GetType() != D3D11_DEVICE_CONTEXT_IMMEDIATE) return "operation_unsupported_draw_context";
        const auto pipeline = inspect_pipeline(context, has_predication(context));
        if (pipeline.predication || pipeline.render_targets.to_ulong() != 1 ||
            pipeline.stream_output.any() || pipeline.output_uavs.any())
            return "operation_unsafe_draw_outputs";
        D3D11_RENDER_TARGET_VIEW_DESC view{};
        original->GetDesc(&view);
        ComPtr<ID3D11Resource> resource;
        original->GetResource(&resource);
        ComPtr<ID3D11Texture2D> color;
        if (FAILED(resource.As(&color))) return "operation_unsupported_target_resource";
        D3D11_TEXTURE2D_DESC texture{};
        color->GetDesc(&texture);
        if (view.ViewDimension != D3D11_RTV_DIMENSION_TEXTURE2D || view.Texture2D.MipSlice != 0 ||
            !plain_surface(texture) || texture.SampleDesc.Count != 1 || texture.SampleDesc.Quality != 0 ||
            texture.Width != width || texture.Height != height)
            return "operation_target_geometry_mismatch";
        // Unclamped float targets only: a UNORM game target would clamp
        // values the fp32 plates keep.
        if (view.Format != DXGI_FORMAT_R16G16B16A16_FLOAT && view.Format != DXGI_FORMAT_R32G32B32A32_FLOAT &&
            view.Format != DXGI_FORMAT_R11G11B10_FLOAT)
            return "generic_unsupported_target_format";
        const auto identity = reinterpret_cast<uintptr_t>(resource.Get());
        if (source_id && source_id != identity) return "operation_multiple_render_targets";
        ComPtr<ID3D11DepthStencilView> original_depth;
        context->OMGetRenderTargets(0, nullptr, &original_depth);
        ComPtr<ID3D11Texture2D> depth_source;
        if (pipeline.depth_may_write || pipeline.stencil_may_write)
            if (const auto *fault = prepare_depth(original_depth.Get(), depth_source)) return fault;
        ComPtr<ID3D11BlendState> original_blend;
        FLOAT blend_factor[4]{};
        UINT sample_mask = 0;
        context->OMGetBlendState(&original_blend, blend_factor, &sample_mask);
        D3D11_BLEND_DESC desc{};
        if (original_blend) {
            original_blend->GetDesc(&desc);
            ComPtr<ID3D11BlendState1> blend1;
            if (SUCCEEDED(original_blend.As(&blend1))) {
                D3D11_BLEND_DESC1 desc1{};
                blend1->GetDesc1(&desc1);
                if (desc1.RenderTarget[0].LogicOpEnable) return "operation_unsupported_logic_operation";
            }
        } else {
            desc.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
        }
        if (const auto *fault = affine_rgb_fault(desc)) return fault;
        if (clear) {
            const FLOAT black[4]{0, 0, 0, 0}, white[4]{1, 1, 1, 1}, gray[4]{.5f, .5f, .5f, .5f};
            context->ClearRenderTargetView(controls[0].Get(), black);
            context->ClearRenderTargetView(controls[1].Get(), white);
            context->ClearRenderTargetView(middle_control.Get(), gray);
        }
        ID3D11RenderTargetView *plates[] = {controls[0].Get(), controls[1].Get(), middle_control.Get()};
        for (auto *plate : plates) {
            auto *dsv = original_depth.Get();
            if (depth_source) {
                // Every private pass starts from the live pre-draw depth and
                // stencil; the game's own draw applies its writes once.
                context->CopyResource(depth.Get(), depth_source.Get());
                dsv = depth_view.Get();
            }
            context->OMSetRenderTargets(1, &plate, dsv);
            context->OMSetBlendState(original_blend.Get(), blend_factor, sample_mask);
            if (args.indexed) {
                context->DrawIndexedInstanced(args.count, args.instances, args.first_element, args.base_vertex, args.first_instance);
            } else {
                context->DrawInstanced(args.count, args.instances, args.first_element, args.first_instance);
            }
        }
        context->OMSetRenderTargets(1, &original, original_depth.Get());
        context->OMSetBlendState(original_blend.Get(), blend_factor, sample_mask);
        source_id = identity;
        return nullptr;
    }
};
