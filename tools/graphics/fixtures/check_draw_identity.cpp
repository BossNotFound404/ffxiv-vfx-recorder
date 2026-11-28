// Synthetic D3D11 WARP check for the draw identity collector. No game assets required.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <bcrypt.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <array>
#include <cstring>
#include <iomanip>
#include <iostream>
#include <mutex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <vector>

using Microsoft::WRL::ComPtr;
#include "../draw_probe/draw_identity.hpp"

namespace {
void require(bool condition, const char *description) {
    if (!condition) throw std::runtime_error(description);
}

draw_identity::row observe(ID3D11DeviceContext *context, draw_identity::frame_cache &cache) {
    ID3D11ShaderResourceView *raw[D3D11_COMMONSHADER_INPUT_RESOURCE_SLOT_COUNT]{};
    std::array<ComPtr<ID3D11ShaderResourceView>, std::size(raw)> owners;
    context->PSGetShaderResources(0, static_cast<UINT>(std::size(raw)), raw);
    for (size_t slot = 0; slot < owners.size(); ++slot) owners[slot].Attach(raw[slot]);
    ComPtr<ID3D11PixelShader> shader;
    context->PSGetShader(&shader, nullptr, nullptr);
    draw_identity::row result;
    draw_identity::capture(context, shader.Get(), raw, cache, result);
    return result;
}

ComPtr<ID3DBlob> compile(const char *source, const char *profile) {
    ComPtr<ID3DBlob> code;
    require(SUCCEEDED(D3DCompile(source, std::strlen(source), nullptr, nullptr, nullptr, "main",
                                 profile, 0, 0, &code, nullptr)), "compile fixture shader");
    return code;
}
} // namespace

int main() {
    try {
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        require(SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, 0, nullptr, 0,
                                            D3D11_SDK_VERSION, &device, nullptr, &context)), "create WARP device");
        const auto vs_code = compile("float4 main(float4 p : POSITION) : SV_Position { return p; }", "vs_4_0");
        const auto ps_code = compile("float4 main() : SV_Target { return float4(1, 0, 1, 1); }", "ps_4_0");
        ComPtr<ID3D11VertexShader> vs;
        ComPtr<ID3D11PixelShader> ps;
        require(SUCCEEDED(device->CreateVertexShader(vs_code->GetBufferPointer(), vs_code->GetBufferSize(),
                                                     nullptr, &vs)), "create vertex shader");
        require(SUCCEEDED(device->CreatePixelShader(ps_code->GetBufferPointer(), ps_code->GetBufferSize(),
                                                    nullptr, &ps)), "create pixel shader");
        context->VSSetShader(vs.Get(), nullptr, 0);

        D3D11_TEXTURE2D_DESC texture{};
        texture.Width = 64;
        texture.Height = 32;
        texture.MipLevels = 2;
        texture.ArraySize = 3;
        texture.Format = DXGI_FORMAT_R24G8_TYPELESS;
        texture.SampleDesc = {1, 0};
        texture.BindFlags = D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_SHADER_RESOURCE;
        ComPtr<ID3D11Texture2D> depth;
        require(SUCCEEDED(device->CreateTexture2D(&texture, nullptr, &depth)), "create typeless depth texture");
        D3D11_DEPTH_STENCIL_VIEW_DESC depth_view{};
        depth_view.Format = DXGI_FORMAT_D24_UNORM_S8_UINT;
        depth_view.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2DARRAY;
        depth_view.Texture2DArray = {1, 2, 1};
        ComPtr<ID3D11DepthStencilView> writable, read_depth;
        require(SUCCEEDED(device->CreateDepthStencilView(depth.Get(), &depth_view, &writable)), "create DSV");
        depth_view.Flags = D3D11_DSV_READ_ONLY_DEPTH;
        require(SUCCEEDED(device->CreateDepthStencilView(depth.Get(), &depth_view, &read_depth)), "create read-depth DSV");
        context->OMSetRenderTargets(0, nullptr, writable.Get());

        draw_identity::frame_cache first_frame;
        const auto depth_only = observe(context.Get(), first_frame);
        const auto &dsv = depth_only.depth.target;
        require(!depth_only.incomplete_reason && depth_only.vs_id && !depth_only.ps_id &&
                depth_only.render_targets.empty() && depth_only.depth.depth_may_write &&
                !depth_only.depth.stencil_may_write && depth_only.depth.default_state, "observe depth-only pipeline");
        require(dsv.view_id && dsv.resource_id && dsv.view_id != dsv.resource_id && dsv.width == 64 && dsv.height == 32 &&
                dsv.resource_format == DXGI_FORMAT_R24G8_TYPELESS && dsv.view_format == DXGI_FORMAT_D24_UNORM_S8_UINT &&
                dsv.sample_count == 1 && dsv.first_mip == 1 && dsv.mip_count == 1 &&
                dsv.first_slice == 2 && dsv.slice_count == 1, "observe DSV shape and subresources");

        auto depth_state = CD3D11_DEPTH_STENCIL_DESC(D3D11_DEFAULT);
        depth_state.StencilEnable = TRUE;
        depth_state.StencilWriteMask = 0x17;
        depth_state.FrontFace.StencilPassOp = D3D11_STENCIL_OP_REPLACE;
        ComPtr<ID3D11DepthStencilState> stencil;
        require(SUCCEEDED(device->CreateDepthStencilState(&depth_state, &stencil)), "create stencil-write state");
        context->OMSetDepthStencilState(stencil.Get(), 1);
        context->OMSetRenderTargets(0, nullptr, read_depth.Get());
        const auto stencil_only = observe(context.Get(), first_frame);
        require(!stencil_only.incomplete_reason && !stencil_only.depth.depth_may_write &&
                stencil_only.depth.stencil_may_write && stencil_only.depth.stencil_write_mask == 0x17 &&
                stencil_only.depth.target.view_flags == D3D11_DSV_READ_ONLY_DEPTH &&
                stencil_only.depth.target.resource_id == dsv.resource_id &&
                stencil_only.depth.target.view_id != dsv.view_id, "disambiguate views of one depth resource");

        D3D11_SHADER_RESOURCE_VIEW_DESC sampler_view{};
        sampler_view.Format = DXGI_FORMAT_R24_UNORM_X8_TYPELESS;
        sampler_view.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        sampler_view.Texture2DArray = {0, 2, 1, 2};
        ComPtr<ID3D11ShaderResourceView> srv;
        require(SUCCEEDED(device->CreateShaderResourceView(depth.Get(), &sampler_view, &srv)), "create depth SRV");

        texture.ArraySize = texture.MipLevels = 1;
        texture.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        texture.BindFlags = D3D11_BIND_RENDER_TARGET;
        ComPtr<ID3D11Texture2D> color;
        ComPtr<ID3D11RenderTargetView> rtv;
        const auto make_target = [&] {
            require(SUCCEEDED(device->CreateTexture2D(&texture, nullptr, &color)), "create color texture");
            require(SUCCEEDED(device->CreateRenderTargetView(color.Get(), nullptr, &rtv)), "create RTV");
            ID3D11RenderTargetView *targets[] = {nullptr, nullptr, rtv.Get()};
            context->OMSetRenderTargets(static_cast<UINT>(std::size(targets)), targets, nullptr);
        };
        make_target();
        auto *shader_resource = srv.Get();
        context->PSSetShaderResources(127, 1, &shader_resource);
        context->PSSetShader(ps.Get(), nullptr, 0);
        draw_identity::frame_cache next_frame;
        const auto sampled_depth = observe(context.Get(), next_frame);
        require(!sampled_depth.incomplete_reason && sampled_depth.vs_id == depth_only.vs_id && sampled_depth.ps_id &&
                sampled_depth.ps_srvs.size() == 1 && sampled_depth.ps_srvs[0].slot == 127 &&
                sampled_depth.ps_srvs[0].resource_id == dsv.resource_id && sampled_depth.ps_srvs[0].view_id != dsv.view_id &&
                sampled_depth.ps_srvs[0].mip_count == 2 && sampled_depth.ps_srvs[0].first_slice == 1 &&
                sampled_depth.render_targets.size() == 1 && sampled_depth.render_targets[0].slot == 2 &&
                !sampled_depth.depth.bound, "observe sparse bindings and shared resource across sampled frames");

        const auto previous_target = sampled_depth.render_targets[0];
        context->OMSetRenderTargets(0, nullptr, nullptr);
        rtv.Reset();
        color.Reset();
        make_target();
        const auto replacement = observe(context.Get(), next_frame);
        require(!replacement.incomplete_reason && replacement.render_targets.size() == 1 &&
                replacement.render_targets[0].view_id != previous_target.view_id &&
                replacement.render_targets[0].resource_id != previous_target.resource_id, "replace resource and view IDs");

        draw_identity::frame_cache exhausted_frame;
        exhausted_frame.used_bindings = draw_identity::binding_budget - 1;
        const auto partial = observe(context.Get(), exhausted_frame);
        require(partial.incomplete_reason && std::string(partial.incomplete_reason) == "binding_budget_exhausted" &&
                partial.render_targets.size() == 1 && partial.ps_srvs.empty(), "preserve partial capture after binding cap");
        std::cout << "D3D11 draw identity WARP checks passed.\n";
        return 0;
    } catch (const std::exception &error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
