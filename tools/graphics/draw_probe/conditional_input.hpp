#pragma once

namespace conditional_input {
constexpr size_t byte_limit = 48u*1024*1024;
constexpr size_t slot_limit = 16;
inline uint64_t clock_us() {
    LARGE_INTEGER qpc;
    static const auto frequency=[] {LARGE_INTEGER f; QueryPerformanceFrequency(&f); return f.QuadPart;}();
    QueryPerformanceCounter(&qpc);
    return uint64_t(qpc.QuadPart/frequency)*1000000+uint64_t(qpc.QuadPart%frequency)*1000000/frequency;
}

struct texture {
    bool vertex = false;
    unsigned slot = 0, id = 0, view_id = 0;
    DXGI_FORMAT view_format = DXGI_FORMAT_UNKNOWN;
    UINT view_dimension = 0, first_mip = 0, view_mips = 0;
    D3D11_RESOURCE_DIMENSION dimension = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    D3D11_TEXTURE2D_DESC desc{};
    size_t bytes = 0;
    bool bytes_known = false;
};

struct inventory {
    std::vector<texture> textures;
    std::optional<texture> depth;
    std::string error, unsupported;
    size_t bytes = 0;
    bool complete = false, all_bindings_known = true, all_bytes_known = true, depth_inspected = false;
    bool geometry_shader = false, hull_shader = false, domain_shader = false;
    unsigned vs_id = 0, ps_id = 0;
    void reject(const char *reason) { if (unsupported.empty()) unsupported=reason; }
};

inline texture describe(ID3D11View *view, DXGI_FORMAT format, unsigned slot, bool vertex) {
    texture result{};
    result.vertex=vertex; result.slot=slot; result.view_format=format;
    ComPtr<ID3D11Resource> resource; view->GetResource(&resource);
    resource->GetType(&result.dimension);
    auto &ids=draw_identity::session_ids();
    {
        std::lock_guard lock(ids.gate);
        result.id=ids.identify(resource.Get()); result.view_id=ids.identify(view);
    }
    dp::need(result.id && result.view_id,"inventory_object_identity_unavailable");
    ComPtr<ID3D11Texture2D> tex;
    if (SUCCEEDED(resource.As(&tex))) {
        tex->GetDesc(&result.desc);
        try {
            size_t bytes=0;
            for (UINT mip=0;mip<result.desc.MipLevels;++mip) {
                UINT pitch,rows; dp::shape(result.desc,mip,pitch,rows); bytes+=size_t(pitch)*rows;
            }
            result.bytes=bytes; result.bytes_known=true;
        } catch (const std::runtime_error &) {}
    }
    return result;
}

inline void inspect_stage(ID3D11DeviceContext *ctx, bool vertex, const std::string &code, inventory &inv, dp::conditional_refs &refs) {
    ComPtr<ID3D11ShaderReflection> reflection;
    dp::hr(D3DReflect(code.data(),code.size(),IID_PPV_ARGS(&reflection)),"inventory_shader_reflection_missing");
    D3D11_SHADER_DESC shader{}; dp::hr(reflection->GetDesc(&shader),"inventory_shader_description_missing");
    for (UINT n=0;n<shader.BoundResources;++n) {
        D3D11_SHADER_INPUT_BIND_DESC b{};
        dp::hr(reflection->GetResourceBindingDesc(n,&b),"inventory_shader_binding_missing");
        if (b.Type==D3D_SIT_CBUFFER || b.Type==D3D_SIT_SAMPLER) continue;
        if (b.Type!=D3D_SIT_TEXTURE) { inv.all_bindings_known=false; inv.reject("unsupported_shader_binding"); continue; }
        dp::need(b.BindPoint<128 && b.BindCount && b.BindCount<=128-b.BindPoint,"inventory_slot_range");
        for (UINT s=b.BindPoint;s<b.BindPoint+b.BindCount;++s) {
            ComPtr<ID3D11ShaderResourceView> view;
            if (vertex) ctx->VSGetShaderResources(s,1,&view); else ctx->PSGetShaderResources(s,1,&view);
            if (!view) continue;
            dp::need(inv.textures.size()<slot_limit,"inventory_texture_slot_limit");
            D3D11_SHADER_RESOURCE_VIEW_DESC v{}; view->GetDesc(&v);
            auto t=describe(view.Get(),v.Format,s,vertex);
            t.view_dimension=v.ViewDimension;
            if (v.ViewDimension==D3D11_SRV_DIMENSION_TEXTURE2D) { t.first_mip=v.Texture2D.MostDetailedMip; t.view_mips=v.Texture2D.MipLevels; }
            inv.bytes+=t.bytes;
            inv.all_bytes_known &= t.bytes_known;
            if (!t.bytes_known || v.ViewDimension!=D3D11_SRV_DIMENSION_TEXTURE2D || t.desc.MiscFlags || t.desc.CPUAccessFlags ||
                (t.desc.Usage!=D3D11_USAGE_DEFAULT && t.desc.Usage!=D3D11_USAGE_IMMUTABLE))
                inv.reject("unsupported_conditional_texture");
            inv.textures.push_back(t);
            refs.textures.push_back({vertex,s,view});
        }
    }
}

inline void inspect(ID3D11DeviceContext *ctx, inventory &inv, dp::conditional_refs &refs) {
    try {
        ComPtr<ID3D11GeometryShader> gs; ComPtr<ID3D11HullShader> hs; ComPtr<ID3D11DomainShader> ds;
        ctx->GSGetShader(&gs,nullptr,nullptr); ctx->HSGetShader(&hs,nullptr,nullptr); ctx->DSGetShader(&ds,nullptr,nullptr);
        inv.geometry_shader=bool(gs); inv.hull_shader=bool(hs); inv.domain_shader=bool(ds);
        if (gs || hs || ds) inv.reject("requires_vs_ps_only");
        ComPtr<ID3D11DepthStencilView> depth; ctx->OMGetRenderTargets(0,nullptr,&depth);
        refs.depth=depth;
        if (depth) {
            D3D11_DEPTH_STENCIL_VIEW_DESC view{}; depth->GetDesc(&view);
            auto t=describe(depth.Get(),view.Format,0,false);
            t.view_dimension=view.ViewDimension;
            if (view.ViewDimension==D3D11_DSV_DIMENSION_TEXTURE2D) {t.first_mip=view.Texture2D.MipSlice; t.view_mips=1;}
            inv.depth=t; inv.bytes+=t.bytes; inv.all_bytes_known &= t.bytes_known;
            if (!t.bytes_known || view.Format!=DXGI_FORMAT_D24_UNORM_S8_UINT || view.ViewDimension!=D3D11_DSV_DIMENSION_TEXTURE2D ||
                view.Texture2D.MipSlice || t.desc.MiscFlags || t.desc.CPUAccessFlags || t.desc.Usage!=D3D11_USAGE_DEFAULT)
                inv.reject("unsupported_conditional_depth");
        }
        inv.depth_inspected=true;
        ctx->VSGetShader(&refs.vs,nullptr,nullptr); ctx->PSGetShader(&refs.ps,nullptr,nullptr);
        auto &ids=draw_identity::session_ids();
        {std::lock_guard lock(ids.gate); inv.vs_id=ids.identify(refs.vs.Get()); inv.ps_id=ids.identify(refs.ps.Get());}
        inspect_stage(ctx,true,dp::metadata(refs.vs.Get(),"vs_bytecode",dp::metadata_kind::vs),inv,refs);
        inspect_stage(ctx,false,dp::metadata(refs.ps.Get(),"ps_bytecode",dp::metadata_kind::ps),inv,refs);
        inv.complete=inv.all_bindings_known;
        if (inv.bytes>byte_limit) inv.reject("conditional_texture_and_depth_budget");
    } catch (const std::exception &e) { inv.error=e.what(); }
}

inline void fields(std::ostream &out,const texture &t) {
    const auto &d=t.desc;
    out<<",\"viewId\":"<<t.view_id<<",\"resourceId\":"<<t.id<<",\"resourceDimension\":"<<t.dimension
       <<",\"viewDimension\":"<<t.view_dimension<<",\"firstMip\":"<<t.first_mip<<",\"viewMipLevels\":"<<t.view_mips;
    if (t.dimension!=D3D11_RESOURCE_DIMENSION_TEXTURE2D) {out<<",\"rawBytes\":null"; return;}
    out<<",\"usage\":"<<d.Usage
       <<",\"bindFlags\":"<<d.BindFlags<<",\"cpuAccessFlags\":"<<d.CPUAccessFlags<<",\"miscFlags\":"<<d.MiscFlags
       <<",\"format\":"<<d.Format<<",\"viewFormat\":"<<t.view_format<<",\"width\":"<<d.Width
       <<",\"height\":"<<d.Height<<",\"mipLevels\":"<<d.MipLevels<<",\"arraySize\":"<<d.ArraySize
       <<",\"sampleCount\":"<<d.SampleDesc.Count<<",\"sampleQuality\":"<<d.SampleDesc.Quality<<",\"rawBytes\":";
    if (t.bytes_known) out<<t.bytes; else out<<"null";
}
inline void write(std::ostream &out,const inventory &inv) {
    out<<"{\"status\":"<<std::quoted(inv.complete?"complete":"incomplete")
       <<",\"vsId\":"<<inv.vs_id<<",\"psId\":"<<inv.ps_id
       <<",\"scope\":\"reflected_bound_vs_ps_textures\",\"geometryShaderBound\":"<<inv.geometry_shader
       <<",\"hullShaderBound\":"<<inv.hull_shader<<",\"domainShaderBound\":"<<inv.domain_shader<<",\"detail\":"
       <<std::quoted(inv.error.empty()?inv.unsupported:inv.error)<<",\"textureAndDepthBytes\":"<<inv.bytes
       <<",\"textureAndDepthBytesComplete\":"<<(inv.complete && inv.all_bytes_known)<<",\"depthStencil\":{\"inspected\":"<<inv.depth_inspected<<",\"bound\":";
    if (inv.depth_inspected) out<<bool(inv.depth); else out<<"null";
    if (inv.depth) fields(out,*inv.depth);
    out<<"},\"textures\":[";
    for (size_t i=0;i<inv.textures.size();++i) {
        const auto &t=inv.textures[i];
        if (i) out<<',';
        out<<"{\"stage\":"<<std::quoted(t.vertex?"vs":"ps")<<",\"slot\":"<<t.slot; fields(out,t); out<<'}';
    }
    out<<"]}";
}
}
