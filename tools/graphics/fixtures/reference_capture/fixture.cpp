// Same-frame reference hardware fixture (0.8.0-dev, stage 2, S3).
// Derived from the generic operation fixture. Every Present renders into an
// FP16 target: 1 ground A (opaque)  2 crack (alpha over, selected)  3 spark
// (additive, NOT selected, between the selected draws)  4 smoke (alpha over,
// selected, 3 or 6 vertices by frame parity). Then, by mode:
//   0  back buffer cleared, Present
//   2  switch to a scratch target and draw there, switch back and overwrite
//      the target with ground B (late, unselected), then Present
//   3  clear the target to magenta right after the last selected draw
//   4  Present directly (no back-buffer clear)
//   5  A -> B -> A: the smoke draws into a second FP16 target B
//   6  after the full pass, an additive spark into target B (same size and
//      format as A), then another one into A: the stage window must not call
//      A -> B -> A one consistent target
//   7  12 Presents out of every 48 render ground A + the unselected spark only
//   8  ground A + the unselected spark only, every Present (empty control)
//   9  as 4, while a second thread clears the target during Present (S6f);
//      clears.txt gets the milliseconds each of those clears waited
//  10  as 0, while a second thread clears and copies its own small textures
//      on the same immediate context without a pause
//  11  as 10; when resize.flag appears the swapchain is resized once (to the same
//      size) between the last draw and Present, and the flag is removed
//  12  a new target every Present, released by the application before Present
// At startup it saves the truth planes: the target after ground A only
// (truth-before), after the full pass for 3 and 6 smoke vertices, and after
// ground A + spark only (truth-spark).
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <array>
#include <atomic>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <thread>
using Microsoft::WRL::ComPtr;
// The cost measurement builds a full-target variant: /DFIXTURE_SCALE=8 gives
// 2560x1440 with every shape scaled up by the same factor.
#ifndef FIXTURE_SCALE
#define FIXTURE_SCALE 1
#endif
#define FIXTURE_TEXT2(x) #x
#define FIXTURE_TEXT(x) FIXTURE_TEXT2(x)
constexpr UINT width = 320 * FIXTURE_SCALE, height = 180 * FIXTURE_SCALE;
constexpr auto fp16 = DXGI_FORMAT_R16G16B16A16_FLOAT;

void check(HRESULT hr, const char *operation) {
    if (FAILED(hr)) {
        std::cerr << operation << " HRESULT " << std::hex << static_cast<unsigned>(hr) << '\n';
        throw std::runtime_error(operation);
    }
}

ComPtr<ID3DBlob> compile(const char *entry, const char *profile) {
    ComPtr<ID3DBlob> code, errors;
    const D3D_SHADER_MACRO defines[] = {{"FIXTURE_SCALE", FIXTURE_TEXT(FIXTURE_SCALE)}, {nullptr, nullptr}};
    HRESULT hr = D3DCompileFromFile(L"fixture.hlsl", defines, nullptr, entry, profile,
                                    D3DCOMPILE_ENABLE_STRICTNESS, 0, &code, &errors);
    if (FAILED(hr) && errors) std::cerr << static_cast<const char *>(errors->GetBufferPointer()) << '\n';
    check(hr, entry);
    return code;
}

ComPtr<ID3D11Texture2D> plane(ID3D11Device *device, UINT bind, bool staging = false) {
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width; desc.Height = height; desc.Format = fp16;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.BindFlags = bind;
    desc.Usage = staging ? D3D11_USAGE_STAGING : D3D11_USAGE_DEFAULT;
    desc.CPUAccessFlags = staging ? D3D11_CPU_ACCESS_READ : 0;
    ComPtr<ID3D11Texture2D> result;
    check(device->CreateTexture2D(&desc, nullptr, &result), "create FP16 plane");
    return result;
}

void readback(ID3D11DeviceContext *context, ID3D11Texture2D *src, ID3D11Texture2D *stage, const std::string &file) {
    context->CopyResource(stage, src);
    D3D11_MAPPED_SUBRESOURCE map{};
    check(context->Map(stage, 0, D3D11_MAP_READ, 0, &map), "map FP16 plane");
    std::ofstream out(file, std::ios::binary);
    const auto *base = static_cast<const char *>(map.pData);
    for (UINT y = 0; y < height; ++y) out.write(base + y * map.RowPitch, width * 8);
    context->Unmap(stage, 0);
    if (!out) throw std::runtime_error("save FP16 plane");
}

ComPtr<ID3D11BlendState> blend(ID3D11Device *device, bool enable, D3D11_BLEND src, D3D11_BLEND dst,
                               D3D11_BLEND_OP op = D3D11_BLEND_OP_ADD) {
    D3D11_BLEND_DESC desc{};
    auto &rt = desc.RenderTarget[0];
    rt.BlendEnable = enable;
    rt.SrcBlend = src; rt.DestBlend = dst; rt.BlendOp = op;
    rt.SrcBlendAlpha = D3D11_BLEND_ONE; rt.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA; rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    ComPtr<ID3D11BlendState> state;
    check(device->CreateBlendState(&desc, &state), "create blend state");
    return state;
}

ComPtr<ID3D11DepthStencilState> stencil(ID3D11Device *device, D3D11_COMPARISON_FUNC func, D3D11_STENCIL_OP pass,
                                        UINT8 write) {
    D3D11_DEPTH_STENCIL_DESC desc{};
    desc.DepthEnable = FALSE;
    desc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
    desc.DepthFunc = D3D11_COMPARISON_ALWAYS;
    desc.StencilEnable = func != D3D11_COMPARISON_NEVER;
    desc.StencilReadMask = 0xff;
    desc.StencilWriteMask = write;
    desc.FrontFace = {D3D11_STENCIL_OP_KEEP, D3D11_STENCIL_OP_KEEP, pass, func == D3D11_COMPARISON_NEVER ? D3D11_COMPARISON_ALWAYS : func};
    desc.BackFace = desc.FrontFace;
    ComPtr<ID3D11DepthStencilState> state;
    check(device->CreateDepthStencilState(&desc, &state), "create depth stencil state");
    return state;
}

int main() {
    try {
        WNDCLASSW wc{};
        wc.hInstance = GetModuleHandleW(nullptr); wc.lpfnWndProc = DefWindowProcW;
        wc.lpszClassName = L"ReferenceCaptureFixture";
        if (!RegisterClassW(&wc)) throw std::runtime_error("register fixture window");
        HWND window = CreateWindowW(wc.lpszClassName, L"Generic operation fixture", WS_OVERLAPPEDWINDOW,
                                    0, 0, width, height, nullptr, nullptr, wc.hInstance, nullptr);
        if (!window) throw std::runtime_error("create fixture window");
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        constexpr D3D_FEATURE_LEVEL requested[] = {D3D_FEATURE_LEVEL_11_1};
        D3D_FEATURE_LEVEL feature{};
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0, requested, 1,
                                D3D11_SDK_VERSION, &device, &feature, &context), "hardware D3D11");
        ComPtr<IDXGIDevice> dxgiDevice;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory> factory;
        check(device.As(&dxgiDevice), "get DXGI device");
        check(dxgiDevice->GetAdapter(&adapter), "get hardware adapter");
        DXGI_ADAPTER_DESC info{};
        check(adapter->GetDesc(&info), "get adapter description");
        std::wcout << L"Hardware fixture adapter: " << info.Description << std::endl;
        check(adapter->GetParent(IID_PPV_ARGS(&factory)), "get factory");
        DXGI_SWAP_CHAIN_DESC chain{};
        chain.BufferDesc.Width = width; chain.BufferDesc.Height = height;
        chain.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM; chain.SampleDesc.Count = 1;
        chain.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT; chain.BufferCount = 1;
        chain.OutputWindow = window; chain.Windowed = TRUE; chain.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;
        ComPtr<IDXGISwapChain> swapchain;
        check(factory->CreateSwapChain(device.Get(), &chain, &swapchain), "create swapchain");
        ComPtr<ID3D11Texture2D> back;
        ComPtr<ID3D11RenderTargetView> backRtv;
        check(swapchain->GetBuffer(0, IID_PPV_ARGS(&back)), "get swapchain buffer");
        check(device->CreateRenderTargetView(back.Get(), nullptr, &backRtv), "create swapchain view");

        auto target = plane(device.Get(), D3D11_BIND_RENDER_TARGET);
        auto other = plane(device.Get(), D3D11_BIND_RENDER_TARGET);
        auto scratch = plane(device.Get(), D3D11_BIND_RENDER_TARGET);
        auto stage = plane(device.Get(), 0, true);
        ComPtr<ID3D11RenderTargetView> targetRtv;
        check(device->CreateRenderTargetView(target.Get(), nullptr, &targetRtv), "create FP16 target view");
        ComPtr<ID3D11RenderTargetView> otherRtv, scratchRtv;
        check(device->CreateRenderTargetView(other.Get(), nullptr, &otherRtv), "create FP16 target B view");
        check(device->CreateRenderTargetView(scratch.Get(), nullptr, &scratchRtv), "create scratch view");

        D3D11_TEXTURE2D_DESC ds{};
        ds.Width = width; ds.Height = height; ds.MipLevels = ds.ArraySize = ds.SampleDesc.Count = 1;
        ds.Format = DXGI_FORMAT_R24G8_TYPELESS; ds.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        ComPtr<ID3D11Texture2D> depth;
        check(device->CreateTexture2D(&ds, nullptr, &depth), "create depth stencil");
        D3D11_DEPTH_STENCIL_VIEW_DESC dsvDesc{};
        dsvDesc.Format = DXGI_FORMAT_D24_UNORM_S8_UINT; dsvDesc.ViewDimension = D3D11_DSV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11DepthStencilView> dsv;
        check(device->CreateDepthStencilView(depth.Get(), &dsvDesc, &dsv), "create DSV");

        D3D11_TEXTURE2D_DESC ink{};
        ink.Width = ink.Height = ink.MipLevels = ink.ArraySize = ink.SampleDesc.Count = 1;
        ink.Format = DXGI_FORMAT_R8G8B8A8_UNORM; ink.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        ink.Usage = D3D11_USAGE_IMMUTABLE;
        const unsigned char tint[] = {225, 134, 67, 255};
        D3D11_SUBRESOURCE_DATA initialInk{tint, 4, 0};
        ComPtr<ID3D11Texture2D> inkTexture;
        ComPtr<ID3D11ShaderResourceView> inkView;
        check(device->CreateTexture2D(&ink, &initialInk, &inkTexture), "create immutable ink");
        check(device->CreateShaderResourceView(inkTexture.Get(), nullptr, &inkView), "create ink SRV");

        // Two single-level 1x1 float parameters bound alternately every
        // Present, like a game's ping-ponged per-frame exposure value.
        D3D11_TEXTURE2D_DESC param{};
        param.Width = param.Height = param.MipLevels = param.ArraySize = param.SampleDesc.Count = 1;
        param.Format = DXGI_FORMAT_R32_FLOAT; param.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        const float one = 1.0f;
        D3D11_SUBRESOURCE_DATA paramData{&one, 4, 0};
        std::array<ComPtr<ID3D11Texture2D>, 2> paramTextures;
        std::array<ComPtr<ID3D11ShaderResourceView>, 2> paramViews;
        for (int i = 0; i < 2; ++i) {
            check(device->CreateTexture2D(&param, &paramData, &paramTextures[i]), "create frame parameter");
            check(device->CreateShaderResourceView(paramTextures[i].Get(), nullptr, &paramViews[i]), "create parameter SRV");
        }

        const auto vertexShader = [&](const char *entry) {
            auto code = compile(entry, "vs_5_0");
            ComPtr<ID3D11VertexShader> vs;
            check(device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &vs), "create VS");
            return vs;
        };
        const auto pixel = [&](const char *entry) {
            auto code = compile(entry, "ps_5_0");
            ComPtr<ID3D11PixelShader> ps;
            check(device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &ps), "create PS");
            return ps;
        };
        auto fullVs = vertexShader("vertex"), smokeVs = vertexShader("smokeVertex");
        auto groundA = pixel("groundReference"), groundB = pixel("groundHoldout");
        auto crackPs = pixel("crackForeground"), sparkPs = pixel("sparkForeground"), smokePs = pixel("smokeForeground");
        auto opaque = blend(device.Get(), FALSE, D3D11_BLEND_ONE, D3D11_BLEND_ZERO);
        auto over = blend(device.Get(), TRUE, D3D11_BLEND_SRC_ALPHA, D3D11_BLEND_INV_SRC_ALPHA);
        auto additive = blend(device.Get(), TRUE, D3D11_BLEND_ONE, D3D11_BLEND_ONE);
        auto noStencil = stencil(device.Get(), D3D11_COMPARISON_NEVER, D3D11_STENCIL_OP_KEEP, 0);
        auto markCrack = stencil(device.Get(), D3D11_COMPARISON_ALWAYS, D3D11_STENCIL_OP_REPLACE, 0xff);
        auto outsideCrack = stencil(device.Get(), D3D11_COMPARISON_NOT_EQUAL, D3D11_STENCIL_OP_KEEP, 0);

        const D3D11_VIEWPORT viewport{0, 0, width, height, 0, 1};
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetViewports(1, &viewport);
        auto *ink0 = inkView.Get();
        context->PSSetShaderResources(3, 1, &ink0);

        const auto frame = [&](ID3D11PixelShader *ground, int mode, UINT smokeVertices, bool spark, bool effect = true) {
            context->ClearDepthStencilView(dsv.Get(), D3D11_CLEAR_DEPTH | D3D11_CLEAR_STENCIL, 1, 0);
            auto *rtv = targetRtv.Get();
            context->OMSetRenderTargets(1, &rtv, dsv.Get());
            context->VSSetShader(fullVs.Get(), nullptr, 0);
            context->OMSetDepthStencilState(noStencil.Get(), 0);
            context->OMSetBlendState(opaque.Get(), nullptr, UINT_MAX);
            context->PSSetShader(ground, nullptr, 0);
            context->Draw(3, 0);                                  // ordinal 1
            if (effect) {
                context->OMSetDepthStencilState(markCrack.Get(), 1);
                context->OMSetBlendState(over.Get(), nullptr, UINT_MAX);
                context->PSSetShader(crackPs.Get(), nullptr, 0);
                context->Draw(3, 0);                              // ordinal 2
            }
            if (spark) {
                context->OMSetDepthStencilState(noStencil.Get(), 0);
                context->OMSetBlendState(additive.Get(), nullptr, UINT_MAX);
                context->PSSetShader(sparkPs.Get(), nullptr, 0);
                context->Draw(3, 0);                              // ordinal 3
            }
            if (!effect) return;
            context->VSSetShader(smokeVs.Get(), nullptr, 0);
            if (mode == 5) {
                auto *b = otherRtv.Get();
                context->OMSetRenderTargets(1, &b, dsv.Get());
            }
            context->OMSetDepthStencilState(outsideCrack.Get(), 1);
            context->OMSetBlendState(over.Get(), nullptr, UINT_MAX);
            context->PSSetShader(smokePs.Get(), nullptr, 0);
            context->Draw(smokeVertices, 0);                      // ordinal 4
        };

        // Truth planes for ground A: before = ground only; after = full pass.
        constexpr float clearBlack[] = {0, 0, 0, 1};
        constexpr float magenta[] = {1, 0, 1, 1};
        auto *rtv0 = targetRtv.Get();
        context->OMSetRenderTargets(1, &rtv0, nullptr);
        context->VSSetShader(fullVs.Get(), nullptr, 0);
        context->OMSetBlendState(opaque.Get(), nullptr, UINT_MAX);
        context->OMSetDepthStencilState(noStencil.Get(), 0);
        context->PSSetShader(groundA.Get(), nullptr, 0);
        context->Draw(3, 0);
        readback(context.Get(), target.Get(), stage.Get(), "truth-before.rgba16f");
        for (UINT vertices : {3u, 6u}) {
            auto parameter = paramViews[0].Get();
            context->PSSetShaderResources(4, 1, &parameter);
            frame(groundA.Get(), 0, vertices, true);
            readback(context.Get(), target.Get(), stage.Get(), "truth-after-" + std::to_string(vertices) + ".rgba16f");
        }
        frame(groundA.Get(), 0, 3, true, false);
        readback(context.Get(), target.Get(), stage.Get(), "truth-spark.rgba16f");

        // Second thread on the same immediate context (modes 9-11).
        ComPtr<ID3D11Multithread> threading;
        check(context.As(&threading), "get multithread interface");
        D3D11_TEXTURE2D_DESC smallDesc{};
        smallDesc.Width = smallDesc.Height = 64; smallDesc.Format = fp16;
        smallDesc.MipLevels = smallDesc.ArraySize = smallDesc.SampleDesc.Count = 1;
        smallDesc.BindFlags = D3D11_BIND_RENDER_TARGET;
        ComPtr<ID3D11Texture2D> workA, workB;
        ComPtr<ID3D11RenderTargetView> workRtv;
        check(device->CreateTexture2D(&smallDesc, nullptr, &workA), "create worker texture A");
        check(device->CreateTexture2D(&smallDesc, nullptr, &workB), "create worker texture B");
        check(device->CreateRenderTargetView(workA.Get(), nullptr, &workRtv), "create worker view");
        struct worker_thread {
            std::atomic<int> mode = 0;
            std::atomic<bool> stop = false;
            HANDLE go = CreateEventW(nullptr, FALSE, FALSE, nullptr), finished = CreateEventW(nullptr, FALSE, FALSE, nullptr);
            std::thread thread;
            ~worker_thread() {
                stop = true;
                SetEvent(go);
                if (thread.joinable()) thread.join();
                CloseHandle(go);
                CloseHandle(finished);
            }
        } worker;
        worker.thread = std::thread([&] {
            while (!worker.stop) {
                const int mode = worker.mode;
                if (mode == 10 || mode == 11) {
                    context->ClearRenderTargetView(workRtv.Get(), magenta);
                    context->CopyResource(workB.Get(), workA.Get());
                    SwitchToThread();
                } else if (WaitForSingleObject(worker.go, 20) == WAIT_OBJECT_0 && !worker.stop) {
                    Sleep(5);   // the main thread is inside Present by now
                    const auto asked = GetTickCount64();
                    context->ClearRenderTargetView(targetRtv.Get(), magenta);
                    std::ofstream("clears.txt", std::ios::app) << GetTickCount64() - asked << '\n';   // how long it waited
                    SetEvent(worker.finished);
                }
            }
        });
        int last = -1;
        unsigned long long counter = 0;
        const auto deadline = GetTickCount64() + (FIXTURE_SCALE > 1 ? 1200000 : 180000);   // the cost run is long
        while (GetFileAttributesW(L"stop.flag") == INVALID_FILE_ATTRIBUTES && GetTickCount64() < deadline) {
            int mode = 0;
            std::ifstream("mode.txt") >> mode;
            if (mode < 0 || mode == 1 || mode > 12) throw std::runtime_error("unknown mode");
            ++counter;
            if (mode >= 9 && mode <= 11) threading->SetMultithreadProtected(TRUE);
            worker.mode = mode;
            if (mode == 12) {
                target = plane(device.Get(), D3D11_BIND_RENDER_TARGET);
                check(device->CreateRenderTargetView(target.Get(), nullptr, &targetRtv), "create fresh target view");
            }
            auto *parameter = paramViews[counter & 1].Get();
            context->PSSetShaderResources(4, 1, &parameter);
            // Mode 7: blocks of 12 Presents out of 48, so the 60 Hz sampler lands in them.
            const bool effect = !(mode == 8 || (mode == 7 && (counter / 12) % 4 == 0));
            frame(groundA.Get(), mode, (counter & 1) ? 3u : 6u, true, effect);
            if (mode == 6) {
                context->OMSetDepthStencilState(noStencil.Get(), 0);
                context->OMSetBlendState(additive.Get(), nullptr, UINT_MAX);
                context->VSSetShader(fullVs.Get(), nullptr, 0);
                context->PSSetShader(sparkPs.Get(), nullptr, 0);
                auto *b = otherRtv.Get();
                context->OMSetRenderTargets(1, &b, nullptr);
                context->Draw(3, 0);
                auto *a = targetRtv.Get();
                context->OMSetRenderTargets(1, &a, nullptr);
                context->Draw(3, 0);
            } else if (mode == 2) {
                auto *s0 = scratchRtv.Get();
                context->OMSetRenderTargets(1, &s0, nullptr);
                context->OMSetDepthStencilState(noStencil.Get(), 0);
                context->OMSetBlendState(additive.Get(), nullptr, UINT_MAX);
                context->VSSetShader(fullVs.Get(), nullptr, 0);
                context->PSSetShader(sparkPs.Get(), nullptr, 0);
                context->Draw(3, 0);
                auto *t0 = targetRtv.Get();
                context->OMSetRenderTargets(1, &t0, nullptr);
                context->OMSetBlendState(opaque.Get(), nullptr, UINT_MAX);
                context->PSSetShader(groundB.Get(), nullptr, 0);
                context->Draw(3, 0);
            } else if (mode == 3) {
                context->ClearRenderTargetView(targetRtv.Get(), magenta);
            }
            if (mode == 11 && DeleteFileW(L"resize.flag")) {
                context->OMSetRenderTargets(0, nullptr, nullptr);
                backRtv.Reset();
                back.Reset();
                check(swapchain->ResizeBuffers(0, width, height, DXGI_FORMAT_UNKNOWN, 0), "resize swapchain");
                check(swapchain->GetBuffer(0, IID_PPV_ARGS(&back)), "get resized buffer");
                check(device->CreateRenderTargetView(back.Get(), nullptr, &backRtv), "create resized view");
            }
            if (mode == 12) {
                auto *back0 = backRtv.Get();
                context->OMSetRenderTargets(1, &back0, nullptr);
                targetRtv.Reset();
                target.Reset();
            } else if (mode != 4 && mode != 9) {
                auto *back0 = backRtv.Get();
                context->OMSetRenderTargets(1, &back0, nullptr);
                context->ClearRenderTargetView(backRtv.Get(), clearBlack);
            }
            if (mode == 9) SetEvent(worker.go);
            check(swapchain->Present(1, 0), "present");
            if (mode == 9) WaitForSingleObject(worker.finished, INFINITE);
            if (mode == 12 && !target) {
                target = plane(device.Get(), D3D11_BIND_RENDER_TARGET);
                check(device->CreateRenderTargetView(target.Get(), nullptr, &targetRtv), "create next target view");
            }
            if (last != mode) {
                std::ofstream("mode.ack.tmp") << mode;
                if (!MoveFileExW(L"mode.ack.tmp", L"mode.ack", MOVEFILE_REPLACE_EXISTING))
                    throw std::runtime_error("publish mode acknowledgement");
                last = mode;
            }
            MSG message{};
            while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) DispatchMessageW(&message);
        }
        return 0;
    } catch (const std::exception &error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
