// Included inside the standalone replay's anonymous namespace.
std::string read_private_d24s8(replay &r, ID3D11Texture2D *texture) {
    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    need((desc.Format==DXGI_FORMAT_R24G8_TYPELESS || desc.Format==DXGI_FORMAT_D24_UNORM_S8_UINT) &&
         desc.MipLevels==1 && desc.ArraySize==1 &&
         desc.SampleDesc.Count==1 && !desc.SampleDesc.Quality && desc.Width==r.h.width && desc.Height==r.h.height,
         "stencil_requires_matching_d24s8");
    desc.Usage=D3D11_USAGE_STAGING;
    desc.MiscFlags=desc.BindFlags=0;
    desc.CPUAccessFlags=D3D11_CPU_ACCESS_READ;
    ComPtr<ID3D11Texture2D> staging;
    hr(r.dev->CreateTexture2D(&desc,nullptr,&staging),"stencil_staging_create");
    r.c->OMSetRenderTargets(0,nullptr,nullptr);
    r.c->CopyResource(staging.Get(),texture);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    hr(r.c->Map(staging.Get(),0,D3D11_MAP_READ,0,&mapped),"stencil_map");
    struct unmap_guard {
        ID3D11DeviceContext *context; ID3D11Texture2D *texture;
        ~unmap_guard() { context->Unmap(texture,0); }
    } unmap{r.c.Get(),staging.Get()};
    const size_t pitch=size_t(desc.Width)*4;
    need(mapped.pData && mapped.RowPitch>=pitch,"stencil_pitch");
    std::string result;
    result.reserve(pitch*desc.Height);
    for (UINT y=0;y<desc.Height;++y)
        result.append(static_cast<const char *>(mapped.pData)+size_t(y)*mapped.RowPitch,pitch);
    return result;
}

bool stencil_can_change(const D3D11_DEPTH_STENCILOP_DESC &state) {
    return state.StencilFailOp!=D3D11_STENCIL_OP_KEEP || state.StencilDepthFailOp!=D3D11_STENCIL_OP_KEEP ||
           state.StencilPassOp!=D3D11_STENCIL_OP_KEEP;
}

void verify_stencil(const fs::path &packet_path,const fs::path &before_path,const fs::path &after_path,
                    const fs::path &post_path,const fs::path &output) {
    constexpr size_t budget=48u*1024*1024;
    need(!fs::exists(output),"output_directory_already_exists");
    const auto packet_size=fs::file_size(packet_path), post_size=fs::file_size(post_path);
    need(post_size && post_size<=budget && packet_size<=budget-post_size,"stencil_diagnostic_budget");
    const auto packet=read_file(packet_path);
    need(packet.size()==packet_size && packet.size()>=sizeof(header),"stencil_input_changed");
    header h{};
    std::memcpy(&h,packet.data(),sizeof(h));
    need(h.version==1 && h.w && h.h && h.w<=512 && h.h<=512 && h.width<=8192 && h.height<=8192 &&
         post_size==size_t(h.width)*h.height*4 && fs::file_size(before_path)==size_t(h.w)*h.h*8 &&
         fs::file_size(after_path)==size_t(h.w)*h.h*8,"stencil_geometry_mismatch");
    const auto before=read_file(before_path), after=read_file(after_path), post=read_file(post_path);
    need(before.size()==size_t(h.w)*h.h*8 && after.size()==before.size() && post.size()==post_size,"stencil_input_changed");
    replay r(packet); // The captured adapter LUID is required.
    need(r.original_depth && r.private_depth && r.dsv,"stencil_output_missing");
    D3D11_DEPTH_STENCIL_VIEW_DESC view{};
    r.dsv->GetDesc(&view);
    const auto &ds=r.h.depth;
    need(view.Format==DXGI_FORMAT_D24_UNORM_S8_UINT && view.ViewDimension==D3D11_DSV_DIMENSION_TEXTURE2D &&
         !view.Texture2D.MipSlice && !(view.Flags&D3D11_DSV_READ_ONLY_STENCIL) && ds.StencilEnable && ds.StencilWriteMask &&
         (stencil_can_change(ds.FrontFace) || stencil_can_change(ds.BackFace)) &&
         (!ds.DepthEnable || ds.DepthWriteMask==D3D11_DEPTH_WRITE_MASK_ZERO || (view.Flags&D3D11_DSV_READ_ONLY_DEPTH)),
         "requires_stencil_only_secondary_output");
    const auto pre=read_private_d24s8(r,r.original_depth.Get());
    std::string actual_color,actual_post;
    const FLOAT seed[]={0,0,0,1};
    for (unsigned pass=0;pass<2;++pass) {
        actual_color=r.draw(seed,&before);
        need(actual_color==after,"replayed_rgba_mismatch");
        actual_post=read_private_d24s8(r,r.private_depth.Get());
        need(actual_post==post,"replayed_post_d24s8_mismatch");
    }
    size_t color_changes=0,stencil_changes=0;
    std::array<size_t,256> new_values{};
    for (size_t i=0;i<post.size();i+=4) {
        need(!std::memcmp(pre.data()+i,post.data()+i,3),"unexpected_depth_change");
        const auto a=uint8_t(pre[i+3]),b=uint8_t(post[i+3]);
        if (a==b) continue;
        need(((a^b)&~ds.StencilWriteMask)==0,"unmasked_stencil_change");
        ++stencil_changes; ++new_values[b];
    }
    for (size_t i=0;i<after.size();i+=8)
        color_changes+=std::memcmp(before.data()+i,after.data()+i,6)!=0;
    std::ostringstream meta;
    meta.exceptions(std::ios::badbit|std::ios::failbit);
    meta<<"{\"status\":\"frozen_color_and_stencil_exact\",\"sceneIndependence\":\"unverified\",\"mergeable\":false"
        <<",\"resetDraws\":2,\"sequence\":"<<r.h.sequence<<",\"targetWidth\":"<<r.h.width<<",\"targetHeight\":"<<r.h.height
        <<",\"x\":"<<r.h.x<<",\"y\":"<<r.h.y<<",\"width\":"<<r.h.w<<",\"height\":"<<r.h.h
        <<",\"comparedD24S8Bytes\":"<<post.size()<<",\"comparedRGBABytes\":"<<after.size()<<",\"changedStencil\":"<<stencil_changes
        <<",\"changedRgb\":"<<color_changes<<",\"changedDepth\":0,\"writeMask\":"<<unsigned(ds.StencilWriteMask)
        <<",\"readMask\":"<<unsigned(ds.StencilReadMask)<<",\"reference\":"<<r.h.stencilRef<<",\"depthStencilViewFlags\":"<<view.Flags
        <<",\"capturedAdapterLuid\":["<<r.h.adapter.HighPart<<','<<r.h.adapter.LowPart<<"],\"replayAdapterLuid\":["
        <<r.adapter_desc.AdapterLuid.HighPart<<','<<r.adapter_desc.AdapterLuid.LowPart<<"],\"stencilState\":";
    write_stencil_state(meta,ds,r.h.stencilRef,view.Flags);
    meta<<",\"newStencilValues\":{";
    bool first=true;
    for (unsigned i=0;i<new_values.size();++i) if (new_values[i]) {
        if (!first) meta<<',';
        first=false; meta<<'"'<<i<<"\":"<<new_values[i];
    }
    meta<<"}}";
    need(fs::create_directory(output),"output_directory_already_exists");
    try {
        save(output/"original.rgba16f",actual_color);
        save(output/"post.d24s8",actual_post);
        save(output/"result.pending",meta.str());
        fs::rename(output/"result.pending",output/"result.json");
    } catch (...) {
        std::error_code ec;
        for (const wchar_t *name:{L"result.pending",L"original.rgba16f",L"post.d24s8"}) fs::remove(output/name,ec);
        fs::remove(output,ec); throw;
    }
}
