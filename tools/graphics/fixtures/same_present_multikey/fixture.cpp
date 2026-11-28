#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <array>
#include <fstream>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>
#include <vector>
using Microsoft::WRL::ComPtr;
constexpr UINT width = 320, height = 180;
constexpr auto fp16 = DXGI_FORMAT_R16G16B16A16_FLOAT;

void check(HRESULT hr, const char *operation) {
    if (FAILED(hr)) {
        std::cerr << operation << " HRESULT " << std::hex << static_cast<unsigned>(hr) << '\n';
        throw std::runtime_error(operation);
    }
}

ComPtr<ID3DBlob> compile(const char *entry, const char *profile) {
    ComPtr<ID3DBlob> code, errors;
    HRESULT hr = D3DCompileFromFile(L"fixture.hlsl", nullptr, nullptr, entry, profile,
                                    D3DCOMPILE_ENABLE_STRICTNESS, 0, &code, &errors);
    if (FAILED(hr) && errors) std::cerr << static_cast<const char *>(errors->GetBufferPointer()) << '\n';
    check(hr, entry);
    std::ofstream out(std::string(entry) + ".dxbc", std::ios::binary);
    out.write(static_cast<const char *>(code->GetBufferPointer()), code->GetBufferSize());
    if (!out) throw std::runtime_error("write shader bytecode");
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

void readback(ID3D11DeviceContext *context, ID3D11Texture2D *src, ID3D11Texture2D *stage,
              const std::string &file) {
    context->CopyResource(stage, src);
    D3D11_MAPPED_SUBRESOURCE map{};
    check(context->Map(stage, 0, D3D11_MAP_READ, 0, &map), "map FP16 plane");
    std::ofstream out(file, std::ios::binary);
    const auto *base = static_cast<const char *>(map.pData);
    for (UINT y = 0; y < height; ++y) out.write(base + y * map.RowPitch, width * 8);
    context->Unmap(stage, 0);
    if (!out) throw std::runtime_error("save FP16 plane");
}

ComPtr<ID3D11BlendState> blend(ID3D11Device *device, D3D11_BLEND sourceAlpha, bool additive=false) {
    D3D11_BLEND_DESC desc{};
    auto &rt = desc.RenderTarget[0];
    rt.BlendEnable = TRUE;
    rt.SrcBlend = additive ? D3D11_BLEND_ONE : D3D11_BLEND_SRC_ALPHA;
    rt.DestBlend = additive ? D3D11_BLEND_ONE : D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOp = D3D11_BLEND_OP_ADD;
    rt.SrcBlendAlpha = sourceAlpha;
    rt.DestBlendAlpha = additive ? D3D11_BLEND_ONE : D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    ComPtr<ID3D11BlendState> state;
    check(device->CreateBlendState(&desc, &state), "create blend state");
    return state;
}

int main() {
    try {
        // Use a local D3D11 swapchain and an offscreen FP16 surface.
        WNDCLASSW wc{};
        wc.hInstance = GetModuleHandleW(nullptr); wc.lpfnWndProc = DefWindowProcW;
        wc.lpszClassName = L"LocalHoldoutFixture";
        if (!RegisterClassW(&wc)) throw std::runtime_error("register fixture window");
        HWND window = CreateWindowW(wc.lpszClassName, L"Local D3D11 holdout", WS_OVERLAPPEDWINDOW,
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
        auto scene = plane(device.Get(), D3D11_BIND_SHADER_RESOURCE);
        auto stage = plane(device.Get(), 0, true);
        ComPtr<ID3D11RenderTargetView> targetRtv;
        ComPtr<ID3D11ShaderResourceView> sceneSrv;
        check(device->CreateRenderTargetView(target.Get(), nullptr, &targetRtv), "create FP16 target view");
        check(device->CreateShaderResourceView(scene.Get(), nullptr, &sceneSrv), "create snapshot view");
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
        ComPtr<ID3D11ShaderResourceView> alternateInk;
        // Separate, equally initialized texture for an identity-only binding change.
        ComPtr<ID3D11Texture2D> alternateInkTexture;
        check(device->CreateTexture2D(&ink, &initialInk, &alternateInkTexture), "create equally colored material");
        check(device->CreateShaderResourceView(alternateInkTexture.Get(), nullptr, &alternateInk), "create alternate material SRV");
        auto vsCode = compile("vertex", "vs_5_0");
        ComPtr<ID3D11VertexShader> vs;
        check(device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs), "create VS");
        const auto pixel = [&](const char *entry) {
            auto code = compile(entry, "ps_5_0");
            ComPtr<ID3D11PixelShader> ps;
            check(device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &ps), "create PS");
            return ps;
        };
        std::array bases{pixel("groundReference"),pixel("groundHoldout")};
        std::array fg{pixel("crackForeground"),pixel("smokeForeground"),pixel("negativeForeground")};
        auto discardAlpha = blend(device.Get(), D3D11_BLEND_ZERO);
        auto overAlpha = blend(device.Get(), D3D11_BLEND_ONE);
        auto additive=blend(device.Get(), D3D11_BLEND_ZERO,true);
        auto spark=pixel("sparkForeground");
        auto alternateTarget=plane(device.Get(),D3D11_BIND_RENDER_TARGET);
        ComPtr<ID3D11RenderTargetView> alternateOutput;
        check(device->CreateRenderTargetView(alternateTarget.Get(),nullptr,&alternateOutput),"alternate RT");
        ComPtr<ID3D11Texture2D> largeMaterial;
        ComPtr<ID3D11ShaderResourceView> largeView;
        const D3D11_VIEWPORT viewport{0, 0, width, height, 0, 1};
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetViewports(1, &viewport);
        context->VSSetShader(vs.Get(), nullptr, 0);
        auto *rtv = targetRtv.Get();
        auto *sceneView = sceneSrv.Get();
        auto *inkSrv = inkView.Get();
        ID3D11ShaderResourceView *unbound = nullptr;
        constexpr float black[] = {0, 0, 0, 1};
        int last = -1;
        const auto deadline = GetTickCount64() + 60000;
        while (GetFileAttributesW(L"stop.flag") == INVALID_FILE_ATTRIBUTES && GetTickCount64() < deadline) {
            int mode = 0;
            std::ifstream("mode.txt") >> mode;
            if (mode < 0 || mode > 24) throw std::runtime_error("unknown mode");
            const int which = mode < 6 ? mode / 2 : mode <= 8 ? mode - 6 : 0;
            const int base = mode < 6 ? mode % 2 : mode==17 ? 1 : 0;
            const bool record = last != mode;
            const std::string prefix = "direct-" + std::to_string(mode);
            context->ClearRenderTargetView(backRtv.Get(), black);
            context->PSSetShaderResources(2, 1, &unbound);
            context->OMSetRenderTargets(1, &rtv, nullptr);
            context->OMSetBlendState(nullptr, nullptr, UINT_MAX);
            context->PSSetShader(bases[base].Get(), nullptr, 0);
            context->Draw(3, 0);  // draw ordinal 1, independent background
            if (mode == 9) context->Draw(3, 0);  // same final ground; shifts the foreground to ordinal 3
            if (mode == 15) for (int filler=0; filler<8192; ++filler) context->Draw(0, 0);
            context->OMSetRenderTargets(0, nullptr, nullptr);
            context->CopyResource(scene.Get(), target.Get());
            if (record) {
                readback(context.Get(), target.Get(), stage.Get(), prefix + ".before.rgba16f");
                readback(context.Get(), scene.Get(), stage.Get(), prefix + ".scene.rgba16f");
            }
            context->OMSetRenderTargets(1, &rtv, nullptr);
            context->PSSetShaderResources(2, 1, which == 2 ? &sceneView : &unbound);
            auto *inkForMode = mode == 10 ? alternateInk.Get() : inkSrv;
            if (mode==24 && !largeMaterial) {
                auto big=ink; big.Width=big.Height=2048;
                std::vector<unsigned char> bytes(2048*2048*4,225);
                D3D11_SUBRESOURCE_DATA data{bytes.data(),8192,0};
                check(device->CreateTexture2D(&big,&data,&largeMaterial),"large immutable input");
                check(device->CreateShaderResourceView(largeMaterial.Get(),nullptr,&largeView),"large material view");
            }
            if(mode==24) inkForMode=largeView.Get();
            context->PSSetShaderResources(3, 1, which == 0 ? &inkForMode : &unbound);
            context->PSSetShader(fg[which].Get(), nullptr, 0);
            context->OMSetBlendState(which == 1 || mode == 11 ? overAlpha.Get() : discardAlpha.Get(), nullptr, UINT_MAX);
            if (mode != 14) context->Draw(mode == 13 ? 6 : 3, 0);
            if (mode == 12) {
                if (record) readback(context.Get(), target.Get(), stage.Get(), prefix + ".first.rgba16f");
                context->Draw(3, 0);
            }
            if (mode>=16) {
                if(record) readback(context.Get(),target.Get(),stage.Get(),prefix+".crack.rgba16f");
                if(mode==20 || mode==23) for(int n=0;n<(mode==20?3:1);++n) context->Draw(3,0);
                if(mode==18) {
                    context->OMSetBlendState(nullptr,nullptr,UINT_MAX); context->PSSetShader(bases[0].Get(),nullptr,0);
                    context->Draw(3,0);
                }
                if(mode==19) {
                    context->OMSetRenderTargets(0,nullptr,nullptr);
                    context->CopyResource(scene.Get(),target.Get()); context->CopyResource(target.Get(),scene.Get());
                    context->OMSetRenderTargets(1,&rtv,nullptr);
                }
                context->PSSetShaderResources(3,1,&unbound);
                context->OMSetBlendState(additive.Get(),nullptr,UINT_MAX); context->PSSetShader(spark.Get(),nullptr,0);
                context->Draw(3,0);
                if(record) readback(context.Get(),target.Get(),stage.Get(),prefix+".spark.rgba16f");
                if(mode==21) {
                    context->OMSetRenderTargets(0,nullptr,nullptr); context->CopyResource(alternateTarget.Get(),target.Get());
                    auto* aux=alternateOutput.Get(); context->OMSetRenderTargets(1,&aux,nullptr);
                }
                if(mode==22) context->PSSetShaderResources(2,1,&sceneView);
                context->OMSetBlendState(mode==22?discardAlpha.Get():overAlpha.Get(),nullptr,UINT_MAX);
                context->PSSetShader(fg[mode==22?2:1].Get(),nullptr,0); context->Draw(3,0);
            }
            context->OMSetRenderTargets(0, nullptr, nullptr);
            if (record) readback(context.Get(), mode==21?alternateTarget.Get():target.Get(), stage.Get(), prefix + ".after.rgba16f");
            check(swapchain->Present(0, 0), "present fixture");
            if (record) {
                std::ofstream(prefix + ".ready") << mode;
                std::ofstream("mode.ack.tmp") << mode;
                if (!MoveFileExW(L"mode.ack.tmp",L"mode.ack",MOVEFILE_REPLACE_EXISTING))
                    throw std::runtime_error("publish mode acknowledgement");
                last = mode;
            }
            Sleep(16);
        }
        context->ClearState();
        DestroyWindow(window);
        return 0;
    } catch (const std::exception &e) { std::cerr << e.what() << std::endl; return 1; }
}

