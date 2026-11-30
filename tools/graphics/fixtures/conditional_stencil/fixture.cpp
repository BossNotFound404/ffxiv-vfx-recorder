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
using Microsoft::WRL::ComPtr;
constexpr UINT width = 2560, height = 1440, crop = 512;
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
    for (UINT y = (height-crop)/2; y < (height+crop)/2; ++y)
        out.write(base + y * map.RowPitch + (width-crop)/2*8, crop * 8);
    context->Unmap(stage, 0);
    if (!out) throw std::runtime_error("save FP16 plane");
}
void read_d24(ID3D11DeviceContext *ctx,ID3D11Texture2D *source,ID3D11Texture2D *stage,const std::string &file) {
    ctx->CopyResource(stage,source);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    check(ctx->Map(stage,0,D3D11_MAP_READ,0,&mapped),"read stencil ground truth");
    std::ofstream out(file,std::ios::binary);
    for (unsigned y=0;y<height;++y)
        out.write(static_cast<const char *>(mapped.pData)+size_t(y)*mapped.RowPitch,width*4);
    ctx->Unmap(stage,0);
    if (!out) throw std::runtime_error("save depth stencil");
}

ComPtr<ID3D11BlendState> blend(ID3D11Device *device, D3D11_BLEND sourceAlpha) {
    D3D11_BLEND_DESC desc{};
    auto &rt = desc.RenderTarget[0];
    rt.BlendEnable = TRUE;
    rt.SrcBlend = D3D11_BLEND_SRC_ALPHA;
    rt.DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOp = D3D11_BLEND_OP_ADD;
    rt.SrcBlendAlpha = sourceAlpha;
    rt.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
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

        auto target = plane(device.Get(), D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE);
        ComPtr<ID3D11ShaderResourceView> display;
        check(device->CreateShaderResourceView(target.Get(),nullptr,&display),"final view");
        auto scene = plane(device.Get(), D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET);
        D3D11_TEXTURE2D_DESC depthDesc{};
        depthDesc.Width=width; depthDesc.Height=height; depthDesc.ArraySize=depthDesc.MipLevels=depthDesc.SampleDesc.Count=1;
        depthDesc.Format=GetFileAttributesW(L"typed-depth.flag")==INVALID_FILE_ATTRIBUTES ?
            DXGI_FORMAT_R24G8_TYPELESS : DXGI_FORMAT_D24_UNORM_S8_UINT;
        depthDesc.BindFlags=D3D11_BIND_DEPTH_STENCIL;
        ComPtr<ID3D11Texture2D> depth; check(device->CreateTexture2D(&depthDesc,nullptr,&depth),"depth");
        D3D11_DEPTH_STENCIL_VIEW_DESC dv{}; dv.Format=DXGI_FORMAT_D24_UNORM_S8_UINT; dv.ViewDimension=D3D11_DSV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11DepthStencilView> dsv; check(device->CreateDepthStencilView(depth.Get(),&dv,&dsv),"depth view");
        auto readDepthView=dv; readDepthView.Flags=D3D11_DSV_READ_ONLY_DEPTH;
        ComPtr<ID3D11DepthStencilView> readOnlyDepthView;
        check(device->CreateDepthStencilView(depth.Get(),&readDepthView,&readOnlyDepthView),"read-only depth writable stencil view");
        D3D11_DEPTH_STENCIL_DESC ds=CD3D11_DEPTH_STENCIL_DESC(D3D11_DEFAULT);
        ds.DepthWriteMask=D3D11_DEPTH_WRITE_MASK_ZERO; ds.DepthFunc=D3D11_COMPARISON_LESS_EQUAL;
        ComPtr<ID3D11DepthStencilState> readOnly,stencilWrites;
        check(device->CreateDepthStencilState(&ds,&readOnly),"readonly depth");
        ds.StencilEnable=TRUE; ds.FrontFace.StencilPassOp=ds.BackFace.StencilPassOp=D3D11_STENCIL_OP_REPLACE;
        check(device->CreateDepthStencilState(&ds,&stencilWrites),"writing stencil");
        auto depthWriteDesc=ds;
        depthWriteDesc.DepthWriteMask=D3D11_DEPTH_WRITE_MASK_ALL;
        ComPtr<ID3D11DepthStencilState> depthWrites;
        check(device->CreateDepthStencilState(&depthWriteDesc,&depthWrites),"writing depth");
        context->ClearDepthStencilView(dsv.Get(),D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,1,0);
        auto cpuDepth=depthDesc; cpuDepth.Usage=D3D11_USAGE_STAGING; cpuDepth.CPUAccessFlags=D3D11_CPU_ACCESS_READ; cpuDepth.BindFlags=0;
        ComPtr<ID3D11Texture2D> depthStage; check(device->CreateTexture2D(&cpuDepth,nullptr,&depthStage),"control D24S8 staging");
        std::array<ComPtr<ID3D11DepthStencilState>,3> stamps;
        for (unsigned i=0;i<stamps.size();++i) {
            auto q=ds; q.StencilReadMask=15; q.StencilWriteMask=i==0?15:240;
            q.FrontFace.StencilFunc=D3D11_COMPARISON_EQUAL;
            q.FrontFace.StencilPassOp=i==0?D3D11_STENCIL_OP_INCR_SAT:D3D11_STENCIL_OP_REPLACE;
            q.FrontFace.StencilDepthFailOp=i==0?D3D11_STENCIL_OP_DECR_SAT:D3D11_STENCIL_OP_INVERT;
            q.FrontFace.StencilFailOp=D3D11_STENCIL_OP_REPLACE;
            q.BackFace=q.FrontFace;
            check(device->CreateDepthStencilState(&q,&stamps[i]),"adversarial stencil state");
        }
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
        auto vsCode = compile("vertex", "vs_5_0");
        ComPtr<ID3D11VertexShader> vs;
        check(device->CreateVertexShader(vsCode->GetBufferPointer(), vsCode->GetBufferSize(), nullptr, &vs), "create VS");
        auto texturedCode=compile("texturedVertex","vs_5_0");
        ComPtr<ID3D11VertexShader> texturedVs;
        check(device->CreateVertexShader(texturedCode->GetBufferPointer(),texturedCode->GetBufferSize(),nullptr,&texturedVs),"textured VS");
        auto bufferCode=compile("bufferVertex","vs_5_0");
        ComPtr<ID3D11VertexShader> bufferVs;
        check(device->CreateVertexShader(bufferCode->GetBufferPointer(),bufferCode->GetBufferSize(),nullptr,&bufferVs),"buffer VS");
        D3D11_INPUT_ELEMENT_DESC element{"POSITION",0,DXGI_FORMAT_R32_FLOAT,0,0,D3D11_INPUT_PER_VERTEX_DATA,0};
        ComPtr<ID3D11InputLayout> inputLayout;
        check(device->CreateInputLayout(&element,1,bufferCode->GetBufferPointer(),bufferCode->GetBufferSize(),&inputLayout),"buffer input layout");
        D3D11_BUFFER_DESC bufferDesc{};
        bufferDesc.ByteWidth=24*1024*1024; bufferDesc.BindFlags=D3D11_BIND_VERTEX_BUFFER;
        ComPtr<ID3D11Buffer> bigBuffer;
        check(device->CreateBuffer(&bufferDesc,nullptr,&bigBuffer),"large vertex buffer");
        const float positions[3]={0,0,0};
        const D3D11_BOX firstThree{0,0,0,sizeof(positions),1,1};
        context->UpdateSubresource(bigBuffer.Get(),0,&firstThree,positions,0,0);
        const auto pixel = [&](const char *entry) {
            auto code = compile(entry, "ps_5_0");
            ComPtr<ID3D11PixelShader> ps;
            check(device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &ps), "create PS");
            return ps;
        };
        std::array bases{pixel("groundReference"),pixel("groundHoldout")};
        auto presentPs=pixel("presentColor");
        auto stampPs=pixel("stencilForeground");
        std::array fg{pixel("crackForeground"),pixel("smokeForeground"),pixel("negativeForeground"),pixel("budgetForeground")};
        auto discardAlpha = blend(device.Get(), D3D11_BLEND_ZERO);
        auto overAlpha = blend(device.Get(), D3D11_BLEND_ONE);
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
        const auto deadline = GetTickCount64() + 180000;
        while (GetFileAttributesW(L"stop.flag") == INVALID_FILE_ATTRIBUTES && GetTickCount64() < deadline) {
            int mode = 0;
            std::ifstream("mode.txt") >> mode;
            if (mode < 0 || mode>21) throw std::runtime_error("unknown mode");
            const bool stamp=mode>=16;
            const int which = mode < 6 ? mode / 2 : mode==8 ? 3 : 2;
            const int base = mode < 6 ? mode % 2 : 0;
            const bool record = last != mode;
            const std::string prefix = "direct-" + std::to_string(mode);
            context->ClearRenderTargetView(backRtv.Get(), black);
            context->PSSetShaderResources(0,1,&unbound);
            context->VSSetShader(vs.Get(),nullptr,0);
            UINT stride=4,offset=0;
            ID3D11Buffer *noBuffer=nullptr;
            context->IASetInputLayout(nullptr);
            context->IASetVertexBuffers(0,1,&noBuffer,&stride,&offset);
            context->VSSetShaderResources(3,1,&unbound);
            context->PSSetShaderResources(2, 1, &unbound);
            context->PSSetShaderResources(4, 1, &unbound);
            context->OMSetRenderTargets(1, &rtv, nullptr);
            context->OMSetBlendState(nullptr, nullptr, UINT_MAX);
            context->PSSetShader(bases[base].Get(), nullptr, 0);
            context->Draw(3, 0);  // draw ordinal 1, independent background
            context->OMSetRenderTargets(0, nullptr, nullptr);
            context->CopyResource(scene.Get(), target.Get());
            if (record) {
                readback(context.Get(), target.Get(), stage.Get(), prefix + ".before.rgba16f");
                readback(context.Get(), scene.Get(), stage.Get(), prefix + ".scene.rgba16f");
            }
            if(stamp) {
                context->ClearDepthStencilView(dsv.Get(),D3D11_CLEAR_DEPTH|D3D11_CLEAR_STENCIL,0.5f,0x12);
                if(record) read_d24(context.Get(),depth.Get(),depthStage.Get(),prefix+".pre.d24s8");
            }
            context->OMSetRenderTargets(1, &rtv, mode==18?readOnlyDepthView.Get():dsv.Get());
            if (mode==7) { context->VSSetShader(texturedVs.Get(),nullptr,0); context->VSSetShaderResources(3,1,&inkSrv); }
            if (mode==19) {
                auto *vb=bigBuffer.Get();
                context->IASetInputLayout(inputLayout.Get());
                context->IASetVertexBuffers(0,1,&vb,&stride,&offset);
                context->VSSetShader(bufferVs.Get(),nullptr,0);
            }
            context->OMSetDepthStencilState(mode==6 ? stencilWrites.Get() : readOnly.Get(),1);
            context->PSSetShaderResources(2, 1, which >= 2 ? &sceneView : &unbound);
            context->PSSetShaderResources(4, 1, which == 3 ? &sceneView : &unbound);
            context->PSSetShaderResources(3, 1, which != 1 ? &inkSrv : &unbound);
            context->PSSetShader(stamp && mode!=21?stampPs.Get():fg[which].Get(), nullptr, 0);
            context->OMSetBlendState(which == 1 ? overAlpha.Get() : discardAlpha.Get(), nullptr, UINT_MAX);
            if(stamp && mode!=21) context->OMSetDepthStencilState(mode==20?depthWrites.Get():stamps[mode==19?0:mode-16].Get(),mode==16?0xa2:mode==17?0xa3:0x52);
            if (mode != 14) context->Draw(3, 0);
            if (mode==21) {
                context->PSSetShader(stampPs.Get(),nullptr,0);
                context->OMSetDepthStencilState(stamps[0].Get(),0xa2);
                context->Draw(3,0);
            }
            context->OMSetRenderTargets(0, nullptr, nullptr);
            if(record && stamp) read_d24(context.Get(),depth.Get(),depthStage.Get(),prefix+".post.d24s8");
            if (record) readback(context.Get(), target.Get(), stage.Get(), prefix + ".after.rgba16f");
            auto *backView=backRtv.Get(); auto *displayView=display.Get();
            context->OMSetRenderTargets(1,&backView,nullptr);
            context->OMSetBlendState(nullptr,nullptr,UINT_MAX);
            context->VSSetShader(vs.Get(),nullptr,0);
            context->PSSetShader(presentPs.Get(),nullptr,0);
            context->PSSetShaderResources(0,1,&displayView);
            context->Draw(3,0);
            check(swapchain->Present(0, 0), "present fixture");
            if (record) {
                { std::ofstream ack("mode.pending.ack"); ack << mode; ack.close(); if (!ack) throw std::runtime_error("write mode acknowledgement"); }
                if (!MoveFileExW(L"mode.pending.ack",L"mode.ack",MOVEFILE_REPLACE_EXISTING)) throw std::runtime_error("publish mode acknowledgement");
                last = mode;
            }
            Sleep(16);
        }
        context->ClearState();
        DestroyWindow(window);
        return 0;
    } catch (const std::exception &e) { std::cerr << e.what() << std::endl; return 1; }
}
