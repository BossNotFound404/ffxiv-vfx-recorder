#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wrl/client.h>
#include <array>
#include <fstream>
#include <filesystem>
#include <iostream>
#include <limits>
#include <stdexcept>
#include <string>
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

ComPtr<ID3D11BlendState> blend(ID3D11Device *device, D3D11_BLEND sourceAlpha, bool additive=false, bool masked=false) {
    D3D11_BLEND_DESC desc{};
    auto &rt = desc.RenderTarget[0];
    rt.BlendEnable = TRUE;
    rt.SrcBlend = additive ? D3D11_BLEND_ONE : D3D11_BLEND_SRC_ALPHA;
    rt.DestBlend = additive ? D3D11_BLEND_ONE : D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOp = D3D11_BLEND_OP_ADD;
    rt.SrcBlendAlpha = sourceAlpha;
    rt.DestBlendAlpha = additive ? D3D11_BLEND_ONE : D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = masked ? 0 : D3D11_COLOR_WRITE_ENABLE_ALL;
    ComPtr<ID3D11BlendState> state;
    check(device->CreateBlendState(&desc, &state), "create blend state");
    return state;
}

int main() {
    try {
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
        auto vsCode = compile("vertex", "vs_5_0");
        ComPtr<ID3D11VertexShader> vs;
        check(device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs), "create VS");
        const auto pixel = [&](const char *entry) {
            auto code = compile(entry, "ps_5_0");
            ComPtr<ID3D11PixelShader> ps;
            check(device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &ps), "create PS");
            return ps;
        };
        std::array bases{pixel("groundReference"),pixel("groundHoldout"),pixel("blackGround"),pixel("whiteGround"),pixel("grayGround")};
        const auto crack=pixel("crackForeground"), spark=pixel("sparkForeground"), haze=pixel("smokeForeground"),
                   shifted=pixel("negativeForeground"), ink=pixel("unrelatedInk"), camouflage=pixel("cachedGround");
        auto cached=plane(device.Get(), D3D11_BIND_SHADER_RESOURCE);
        ComPtr<ID3D11ShaderResourceView> cachedSrv;
        check(device->CreateShaderResourceView(cached.Get(),nullptr,&cachedSrv),"create reference lookup");
        auto discardAlpha = blend(device.Get(), D3D11_BLEND_ZERO);
        auto overAlpha = blend(device.Get(), D3D11_BLEND_ONE);
        auto addBlend = blend(device.Get(), D3D11_BLEND_ZERO,true);
        auto maskedBlend = blend(device.Get(), D3D11_BLEND_ZERO,false,true);
        D3D11_RASTERIZER_DESC raster{};
        raster.FillMode=D3D11_FILL_SOLID; raster.CullMode=D3D11_CULL_NONE;
        raster.DepthClipEnable=TRUE; raster.ScissorEnable=TRUE;
        ComPtr<ID3D11RasterizerState> rasterState;
        check(device->CreateRasterizerState(&raster,&rasterState),"create fixed scissors");
        context->RSSetState(rasterState.Get());
        const D3D11_VIEWPORT viewport{0, 0, width, height, 0, 1};
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetViewports(1, &viewport);
        context->VSSetShader(vs.Get(), nullptr, 0);
        auto *rtv = targetRtv.Get();
        auto *sceneView = sceneSrv.Get();
        ID3D11ShaderResourceView *unbound[2]{};
        auto *cachedView=cachedSrv.Get();
        const D3D11_RECT full{0,0,320,180}, subject{18,24,302,156}, apart{0,0,319,17}, overlap{76,48,242,137};
        const auto draws = [&](ID3D11PixelShader *ps, ID3D11BlendState *bs, const D3D11_RECT &rect) {
            context->OMSetRenderTargets(1,&rtv,nullptr); context->RSSetScissorRects(1,&rect);
            context->OMSetBlendState(bs,nullptr,UINT_MAX); context->PSSetShader(ps,nullptr,0);
            ComPtr<ID3D11PixelShader> actualPs; ComPtr<ID3D11VertexShader> actualVs;
            ComPtr<ID3D11RenderTargetView> actualRtv; ComPtr<ID3D11DepthStencilView> actualDs;
            ComPtr<ID3D11BlendState> actualBs; ComPtr<ID3D11RasterizerState> actualRaster;
            FLOAT factors[4]{}; UINT sampleMask=0, rectCount=1;
            D3D11_RECT actualRect{};
            context->PSGetShader(&actualPs,nullptr,nullptr); context->VSGetShader(&actualVs,nullptr,nullptr);
            context->OMGetRenderTargets(1,&actualRtv,&actualDs); context->OMGetBlendState(&actualBs,factors,&sampleMask);
            context->RSGetState(&actualRaster); context->RSGetScissorRects(&rectCount,&actualRect);
            if(actualRtv.Get()!=rtv || actualDs || actualPs.Get()!=ps || actualVs.Get()!=vs.Get() || actualBs.Get()!=bs ||
                actualRaster.Get()!=rasterState.Get() || rectCount!=1 || !EqualRect(&actualRect,&rect) || sampleMask!=UINT_MAX)
                throw std::runtime_error("native RT, shaders, state or scissor differ from recorded identity");
            context->Draw(3,0); context->OMSetRenderTargets(0,nullptr,nullptr);
        };
        // Fixed reference texture for the deceptive zero-delta draw, prepared before any measured Present.
        draws(bases[0].Get(),nullptr,full); draws(crack.Get(),discardAlpha.Get(),subject);
        context->CopyResource(cached.Get(),target.Get());
        check(swapchain->Present(0,0),"prepare fixed texture");
        std::filesystem::create_directory("capture");
        std::ofstream trace("capture/events.tsv");
        trace<<"present\tscenario\ttake\tordinal\trole\tshader\tsrc\tdst\tsrcAlpha\tdstAlpha\twriteMask\tscissor\ttarget\tbefore\tafter\n";
        int present=1;
        const std::array<std::string,6> cases{"contiguous","masked","disjoint","overlap","camouflage","refraction"};
        const std::array<std::string,9> takes{"reference","holdout","reference-underlay","holdout-underlay","black-targets","white-targets","gray-targets","holdout-targets","holdout-other-on-top"};
        const std::array<const char*,5> baseNames{"groundReference","groundHoldout","blackGround","whiteGround","grayGround"};
        for (const auto &kind:cases) for (int take=0;take<9;++take) {
            ++present;
            const auto dir="capture/"+kind+"/"+takes[take];
            std::filesystem::create_directories(dir);
            const int base=take<4 ? take%2 : take>=7 ? 1 : take-2;
            const bool includeTargets=take!=2 && take!=3;
            const bool includeGap=(take<4 || take==8) && kind!="contiguous" && kind!="refraction";
            const bool evidence=take<2;
            int ordinal=0;
            context->PSSetShaderResources(2,2,unbound);
            auto measure=[&](const char *role, const char *name, ID3D11PixelShader *ps,ID3D11BlendState *bs,const D3D11_RECT &rect) {
                ++ordinal;
                const auto prefix=dir+"/"+std::to_string(ordinal)+"-"+name;
                bool snapshots=evidence && ordinal>1;
                if (snapshots) readback(context.Get(),target.Get(),stage.Get(),prefix+".before.rgba16f");
                draws(ps,bs,rect);
                if (snapshots) readback(context.Get(),target.Get(),stage.Get(),prefix+".after.rgba16f");
                D3D11_BLEND_DESC desc{};
                if(bs) bs->GetDesc(&desc);
                auto &b=desc.RenderTarget[0];
                trace<<present<<'\t'<<kind<<'\t'<<takes[take]<<'\t'<<ordinal<<'\t'<<role<<'\t'<<name<<'\t'
                     <<(bs?b.SrcBlend:D3D11_BLEND_ONE)<<'\t'<<(bs?b.DestBlend:D3D11_BLEND_ZERO)<<'\t'
                     <<(bs?b.SrcBlendAlpha:D3D11_BLEND_ONE)<<'\t'<<(bs?b.DestBlendAlpha:D3D11_BLEND_ZERO)<<'\t'
                     <<(bs?unsigned(b.RenderTargetWriteMask):15)<<'\t'<<rect.left<<','<<rect.top<<','<<rect.right<<','<<rect.bottom
                     <<"\tFP16-fixed-RT0\t"<<(snapshots?prefix+".before.rgba16f":"")
                     <<'\t'<<(snapshots?prefix+".after.rgba16f":"")<<'\n';
            };
            measure("base",baseNames[base],bases[base].Get(),nullptr,full);
            if (includeTargets) measure("target","crackForeground",crack.Get(),discardAlpha.Get(),subject);
            const auto other=[&] {
                if (kind=="camouflage") {
                    context->PSSetShaderResources(3,1,&cachedView);
                    measure("other","cachedGround",camouflage.Get(),nullptr,overlap);
                } else measure("other","unrelatedInk",ink.Get(),kind=="masked"?maskedBlend.Get():discardAlpha.Get(),
                               kind=="disjoint"?apart:overlap);
            };
            if (includeGap && take!=8) other();
            if (includeTargets) {
                measure("target","sparkForeground",spark.Get(),addBlend.Get(),subject);
                if(kind=="refraction") {
                    context->CopyResource(scene.Get(),target.Get());
                    context->PSSetShaderResources(2,1,&sceneView);
                    measure("target","negativeForeground",shifted.Get(),discardAlpha.Get(),subject);
                } else measure("target","smokeForeground",haze.Get(),overAlpha.Get(),subject);
            }
            if (includeGap && take==8) other();
            readback(context.Get(),target.Get(),stage.Get(),dir+"/final.rgba16f");
            check(swapchain->Present(0,0),"end measured present");
        }
        if (!trace) throw std::runtime_error("cannot write trace");
        context->ClearState();
        DestroyWindow(window);
        return 0;
    } catch (const std::exception &e) { std::cerr << e.what() << std::endl; return 1; }
}
