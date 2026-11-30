#pragma once

namespace draw_identity {

constexpr unsigned version = 1;
constexpr unsigned binding_budget = 32768;
constexpr unsigned object_budget = 1048576;
constexpr GUID identity_key{0x438b295e, 0x8dcc, 0x4a66, {0x93, 0xd2, 0xa8, 0xe7, 0x59, 0x7f, 0x3d, 0x17}};

// The diagnostic owns only this metadata. The D3D object owns the stamp and
// discards it at destruction, so recycled COM addresses cannot inherit IDs.
struct object_stamp {
    std::array<UCHAR, 16> epoch{};
    unsigned id = 0;
};

class object_ids {
public:
    object_ids() {
        if (BCryptGenRandom(nullptr, epoch_.data(), static_cast<ULONG>(epoch_.size()),
                            BCRYPT_USE_SYSTEM_PREFERRED_RNG) < 0) return;
        std::ostringstream token;
        token << std::hex << std::setfill('0');
        for (auto value : epoch_) token << std::setw(2) << unsigned(value);
        session = token.str();
    }

    unsigned identify(ID3D11DeviceChild *object) {
        if (!object || session.empty()) return 0;
        object_stamp stamp{};
        UINT size = sizeof(stamp);
        if (SUCCEEDED(object->GetPrivateData(identity_key, &size, &stamp)) &&
            size == sizeof(stamp) && stamp.epoch == epoch_ && stamp.id) return stamp.id;
        if (next_ > object_budget) return 0;
        stamp = {epoch_, next_};
        if (FAILED(object->SetPrivateData(identity_key, sizeof(stamp), &stamp))) return 0;
        return next_++;
    }

    std::mutex gate;
    std::string session;

private:
    std::array<UCHAR, 16> epoch_{};
    unsigned next_ = 1;
};

inline object_ids &session_ids() {
    static object_ids ids;
    return ids;
}

struct binding {
    unsigned slot = 0, view_id = 0, resource_id = 0;
    unsigned view_dimension = 0;
    DXGI_FORMAT view_format = DXGI_FORMAT_UNKNOWN, resource_format = DXGI_FORMAT_UNKNOWN;
    D3D11_RESOURCE_DIMENSION resource_dimension = D3D11_RESOURCE_DIMENSION_UNKNOWN;
    unsigned width = 0, height = 0, depth = 0, array_size = 0, mip_levels = 0;
    unsigned sample_count = 0, sample_quality = 0;
    unsigned view_flags = 0;
    unsigned first_mip = 0, mip_count = 0, first_slice = 0, slice_count = 0;
};

struct depth_stencil {
    binding target;
    bool bound = false, default_state = false;
    bool depth_test_enabled = false, stencil_test_enabled = false;
    unsigned depth_write_mask = 0, stencil_write_mask = 0;
    bool depth_may_write = false, stencil_may_write = false;
};

struct row {
    unsigned vs_id = 0, ps_id = 0;
    std::vector<binding> ps_srvs, render_targets;
    std::array<UINT8, D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT> color_write_masks{};
    depth_stencil depth;
    const char *incomplete_reason = nullptr;
    bool predicated = false;
};

struct frame_cache {
    // Accessed only under session_ids().gate, never retains COM references.
    std::unordered_map<unsigned, binding> bindings;
    unsigned used_bindings = 0;
};

inline bool read_resource_shape(const ComPtr<ID3D11Resource> &resource, binding &result) {
    resource->GetType(&result.resource_dimension);
    result.sample_count = 1;
    switch (result.resource_dimension) {
    case D3D11_RESOURCE_DIMENSION_BUFFER: {
        ComPtr<ID3D11Buffer> buffer;
        if (FAILED(resource.As(&buffer))) return false;
        D3D11_BUFFER_DESC desc{};
        buffer->GetDesc(&desc);
        result.width = desc.ByteWidth;
        return true;
    }
    case D3D11_RESOURCE_DIMENSION_TEXTURE1D: {
        ComPtr<ID3D11Texture1D> texture;
        if (FAILED(resource.As(&texture))) return false;
        D3D11_TEXTURE1D_DESC desc{};
        texture->GetDesc(&desc);
        result.width = desc.Width;
        result.height = result.depth = 1;
        result.array_size = desc.ArraySize;
        result.mip_levels = desc.MipLevels;
        result.resource_format = desc.Format;
        return true;
    }
    case D3D11_RESOURCE_DIMENSION_TEXTURE2D: {
        ComPtr<ID3D11Texture2D> texture;
        if (FAILED(resource.As(&texture))) return false;
        D3D11_TEXTURE2D_DESC desc{};
        texture->GetDesc(&desc);
        result.width = desc.Width;
        result.height = desc.Height;
        result.depth = 1;
        result.array_size = desc.ArraySize;
        result.mip_levels = desc.MipLevels;
        result.resource_format = desc.Format;
        result.sample_count = desc.SampleDesc.Count;
        result.sample_quality = desc.SampleDesc.Quality;
        return true;
    }
    case D3D11_RESOURCE_DIMENSION_TEXTURE3D: {
        ComPtr<ID3D11Texture3D> texture;
        if (FAILED(resource.As(&texture))) return false;
        D3D11_TEXTURE3D_DESC desc{};
        texture->GetDesc(&desc);
        result.width = desc.Width;
        result.height = desc.Height;
        result.depth = desc.Depth;
        result.array_size = 1;
        result.mip_levels = desc.MipLevels;
        result.resource_format = desc.Format;
        return true;
    }
    default:
        return false;
    }
}

inline void set_incomplete(row &result, const char *reason) {
    if (!result.incomplete_reason) result.incomplete_reason = reason;
}

// Some views describe subranges of one resource. Record cube ranges in faces
// and 3D render-target ranges in W slices of the selected mip.
inline void set_view_range(binding &result, unsigned mip, unsigned mip_count,
                           unsigned slice = 0, unsigned slice_count = 1) {
    result.first_mip = mip;
    result.mip_count = mip_count == UINT_MAX && result.mip_levels >= mip ? result.mip_levels - mip : mip_count;
    result.first_slice = slice;
    result.slice_count = slice_count;
}

inline void read_view_range(binding &result, const D3D11_SHADER_RESOURCE_VIEW_DESC &desc) {
    switch (desc.ViewDimension) {
    case D3D11_SRV_DIMENSION_TEXTURE1D:
        set_view_range(result, desc.Texture1D.MostDetailedMip, desc.Texture1D.MipLevels); break;
    case D3D11_SRV_DIMENSION_TEXTURE1DARRAY:
        set_view_range(result, desc.Texture1DArray.MostDetailedMip, desc.Texture1DArray.MipLevels,
                       desc.Texture1DArray.FirstArraySlice, desc.Texture1DArray.ArraySize); break;
    case D3D11_SRV_DIMENSION_TEXTURE2D:
        set_view_range(result, desc.Texture2D.MostDetailedMip, desc.Texture2D.MipLevels); break;
    case D3D11_SRV_DIMENSION_TEXTURE2DARRAY:
        set_view_range(result, desc.Texture2DArray.MostDetailedMip, desc.Texture2DArray.MipLevels,
                       desc.Texture2DArray.FirstArraySlice, desc.Texture2DArray.ArraySize); break;
    case D3D11_SRV_DIMENSION_TEXTURE2DMS:
        set_view_range(result, 0, 1); break;
    case D3D11_SRV_DIMENSION_TEXTURE2DMSARRAY:
        set_view_range(result, 0, 1, desc.Texture2DMSArray.FirstArraySlice, desc.Texture2DMSArray.ArraySize); break;
    case D3D11_SRV_DIMENSION_TEXTURE3D:
        set_view_range(result, desc.Texture3D.MostDetailedMip, desc.Texture3D.MipLevels, 0, 0); break;
    case D3D11_SRV_DIMENSION_TEXTURECUBE:
        set_view_range(result, desc.TextureCube.MostDetailedMip, desc.TextureCube.MipLevels, 0, 6); break;
    case D3D11_SRV_DIMENSION_TEXTURECUBEARRAY:
        set_view_range(result, desc.TextureCubeArray.MostDetailedMip, desc.TextureCubeArray.MipLevels,
                       desc.TextureCubeArray.First2DArrayFace, 6u * desc.TextureCubeArray.NumCubes); break;
    default: break;
    }
}

inline void read_view_range(binding &result, const D3D11_RENDER_TARGET_VIEW_DESC &desc) {
    switch (desc.ViewDimension) {
    case D3D11_RTV_DIMENSION_TEXTURE1D:
        set_view_range(result, desc.Texture1D.MipSlice, 1); break;
    case D3D11_RTV_DIMENSION_TEXTURE1DARRAY:
        set_view_range(result, desc.Texture1DArray.MipSlice, 1, desc.Texture1DArray.FirstArraySlice,
                       desc.Texture1DArray.ArraySize); break;
    case D3D11_RTV_DIMENSION_TEXTURE2D:
        set_view_range(result, desc.Texture2D.MipSlice, 1); break;
    case D3D11_RTV_DIMENSION_TEXTURE2DARRAY:
        set_view_range(result, desc.Texture2DArray.MipSlice, 1, desc.Texture2DArray.FirstArraySlice,
                       desc.Texture2DArray.ArraySize); break;
    case D3D11_RTV_DIMENSION_TEXTURE2DMS:
        set_view_range(result, 0, 1); break;
    case D3D11_RTV_DIMENSION_TEXTURE2DMSARRAY:
        set_view_range(result, 0, 1, desc.Texture2DMSArray.FirstArraySlice, desc.Texture2DMSArray.ArraySize); break;
    case D3D11_RTV_DIMENSION_TEXTURE3D:
        set_view_range(result, desc.Texture3D.MipSlice, 1, desc.Texture3D.FirstWSlice, desc.Texture3D.WSize); break;
    default: break;
    }
}

inline void read_view_range(binding &result, const D3D11_DEPTH_STENCIL_VIEW_DESC &desc) {
    result.view_flags = desc.Flags;
    switch (desc.ViewDimension) {
    case D3D11_DSV_DIMENSION_TEXTURE1D:
        set_view_range(result, desc.Texture1D.MipSlice, 1); break;
    case D3D11_DSV_DIMENSION_TEXTURE1DARRAY:
        set_view_range(result, desc.Texture1DArray.MipSlice, 1, desc.Texture1DArray.FirstArraySlice,
                       desc.Texture1DArray.ArraySize); break;
    case D3D11_DSV_DIMENSION_TEXTURE2D:
        set_view_range(result, desc.Texture2D.MipSlice, 1); break;
    case D3D11_DSV_DIMENSION_TEXTURE2DARRAY:
        set_view_range(result, desc.Texture2DArray.MipSlice, 1, desc.Texture2DArray.FirstArraySlice,
                       desc.Texture2DArray.ArraySize); break;
    case D3D11_DSV_DIMENSION_TEXTURE2DMS:
        set_view_range(result, 0, 1); break;
    case D3D11_DSV_DIMENSION_TEXTURE2DMSARRAY:
        set_view_range(result, 0, 1, desc.Texture2DMSArray.FirstArraySlice, desc.Texture2DMSArray.ArraySize); break;
    default: break;
    }
}

template<class View, class Desc>
binding read_binding(View *view, unsigned slot, object_ids &ids, frame_cache &cache, row &result) {
    binding description;
    description.slot = slot;
    description.view_id = ids.identify(view);
    if (description.view_id) {
        const auto found = cache.bindings.find(description.view_id);
        if (found != cache.bindings.end()) {
            description = found->second;
            description.slot = slot;
            return description;
        }
    }

    Desc desc{};
    view->GetDesc(&desc);
    description.view_format = desc.Format;
    description.view_dimension = desc.ViewDimension;
    ComPtr<ID3D11Resource> resource;
    view->GetResource(&resource);
    description.resource_id = ids.identify(resource.Get());
    if (!description.view_id || !description.resource_id) set_incomplete(result, "object_identity_unavailable");
    const bool shape = resource && read_resource_shape(resource, description);
    if (!shape) set_incomplete(result, "resource_shape_unavailable");
    read_view_range(description, desc);
    if (description.view_id && description.resource_id && shape)
        cache.bindings.emplace(description.view_id, description);
    return description;
}

inline bool stencil_ops_may_write(const D3D11_DEPTH_STENCILOP_DESC &ops) {
    return ops.StencilFailOp != D3D11_STENCIL_OP_KEEP ||
           ops.StencilDepthFailOp != D3D11_STENCIL_OP_KEEP ||
           ops.StencilPassOp != D3D11_STENCIL_OP_KEEP;
}

inline void read_depth(ID3D11DeviceContext *context, ID3D11DepthStencilView *view,
                       object_ids &ids, frame_cache &cache, row &result) {
    auto &depth = result.depth;
    ComPtr<ID3D11DepthStencilState> state;
    context->OMGetDepthStencilState(&state, nullptr);
    D3D11_DEPTH_STENCIL_DESC desc = CD3D11_DEPTH_STENCIL_DESC(D3D11_DEFAULT);
    if (state) state->GetDesc(&desc);
    depth.bound = view != nullptr;
    depth.default_state = !state;
    depth.depth_test_enabled = desc.DepthEnable != FALSE;
    depth.stencil_test_enabled = desc.StencilEnable != FALSE;
    depth.depth_write_mask = desc.DepthWriteMask;
    depth.stencil_write_mask = desc.StencilWriteMask;
    if (!view) return;

    depth.target = read_binding<ID3D11DepthStencilView, D3D11_DEPTH_STENCIL_VIEW_DESC>(view, 0, ids, cache, result);
    depth.depth_may_write = !(depth.target.view_flags & D3D11_DSV_READ_ONLY_DEPTH) &&
                            depth.depth_test_enabled && desc.DepthWriteMask == D3D11_DEPTH_WRITE_MASK_ALL;
    const bool has_stencil = depth.target.view_format == DXGI_FORMAT_D24_UNORM_S8_UINT ||
                             depth.target.view_format == DXGI_FORMAT_D32_FLOAT_S8X24_UINT;
    depth.stencil_may_write = has_stencil && !(depth.target.view_flags & D3D11_DSV_READ_ONLY_STENCIL) &&
                             depth.stencil_test_enabled && desc.StencilWriteMask &&
                             (stencil_ops_may_write(desc.FrontFace) || stencil_ops_may_write(desc.BackFace));
}

template<size_t Size>
void capture(ID3D11DeviceContext *context, ID3D11PixelShader *pixel_shader,
             ID3D11ShaderResourceView *const (&srvs)[Size], frame_cache &cache, row &result) {
    auto &ids = session_ids();
    // Concurrent draw callbacks cannot assign different IDs to the same object.
    std::lock_guard lock(ids.gate);
    ComPtr<ID3D11VertexShader> vertex_shader;
    context->VSGetShader(&vertex_shader, nullptr, nullptr);
    result.vs_id = ids.identify(vertex_shader.Get());
    result.ps_id = ids.identify(pixel_shader);
    if ((vertex_shader && !result.vs_id) || (pixel_shader && !result.ps_id) || ids.session.empty())
        set_incomplete(result, "shader_identity_unavailable");

    std::array<ComPtr<ID3D11RenderTargetView>, D3D11_SIMULTANEOUS_RENDER_TARGET_COUNT> targets;
    ID3D11RenderTargetView *raw_targets[targets.size()]{};
    ComPtr<ID3D11DepthStencilView> depth;
    context->OMGetRenderTargets(static_cast<UINT>(targets.size()), raw_targets, &depth);
    for (size_t slot = 0; slot < targets.size(); ++slot) targets[slot].Attach(raw_targets[slot]);
    read_depth(context, depth.Get(), ids, cache, result);

    ComPtr<ID3D11Predicate> predicate;
    BOOL predicate_value = FALSE;
    context->GetPredication(&predicate, &predicate_value);
    result.predicated = predicate != nullptr;

    for (unsigned slot = 0; slot < targets.size(); ++slot) {
        if (!targets[slot]) continue;
        if (cache.used_bindings == binding_budget) {
            set_incomplete(result, "binding_budget_exhausted");
            break;
        }
        ++cache.used_bindings;
        using view = ID3D11RenderTargetView;
        using desc = D3D11_RENDER_TARGET_VIEW_DESC;
        result.render_targets.push_back(read_binding<view, desc>(targets[slot].Get(), slot, ids, cache, result));
    }
    for (unsigned slot = 0; slot < Size; ++slot) {
        if (!srvs[slot]) continue;
        if (cache.used_bindings == binding_budget) {
            set_incomplete(result, "binding_budget_exhausted");
            break;
        }
        ++cache.used_bindings;
        using view = ID3D11ShaderResourceView;
        using desc = D3D11_SHADER_RESOURCE_VIEW_DESC;
        result.ps_srvs.push_back(read_binding<view, desc>(srvs[slot], slot, ids, cache, result));
    }
}

inline void write_binding(std::ostringstream &out, const binding &value) {
    out << "\"viewId\":" << value.view_id << ",\"resourceId\":" << value.resource_id
        << ",\"viewFormat\":" << value.view_format << ",\"resourceFormat\":" << value.resource_format
        << ",\"width\":" << value.width << ",\"height\":" << value.height << ",\"depth\":" << value.depth
        << ",\"arraySize\":" << value.array_size << ",\"mipLevels\":" << value.mip_levels
        << ",\"sampleCount\":" << value.sample_count << ",\"sampleQuality\":" << value.sample_quality
        << ",\"resourceDimension\":" << value.resource_dimension << ",\"viewDimension\":" << value.view_dimension
        << ",\"firstMip\":" << value.first_mip << ",\"mipCount\":" << value.mip_count
        << ",\"firstSlice\":" << value.first_slice << ",\"sliceCount\":" << value.slice_count;
}

inline void write_bindings(std::ostringstream &out, const std::vector<binding> &values) {
    out << '[';
    for (size_t i = 0; i < values.size(); ++i) {
        if (i) out << ',';
        out << "{\"slot\":" << values[i].slot << ',';
        write_binding(out, values[i]);
        out << '}';
    }
    out << ']';
}

inline void write_row(std::ostringstream &out, const row &value) {
    out << ",\"identity\":{\"status\":\"" << (value.incomplete_reason ? "incomplete" : "complete") << '"';
    if (value.incomplete_reason) out << ",\"reason\":" << std::quoted(value.incomplete_reason);
    out << ",\"vsId\":" << value.vs_id << ",\"psId\":" << value.ps_id
        << ",\"predicated\":" << value.predicated << ",\"psSrvs\":";
    write_bindings(out, value.ps_srvs);
    out << ",\"renderTargets\":";
    write_bindings(out, value.render_targets);
    out << ",\"colorWriteMasks\":[";
    for (size_t slot = 0; slot < value.color_write_masks.size(); ++slot) {
        if (slot) out << ',';
        out << unsigned(value.color_write_masks[slot]);
    }
    const auto &depth = value.depth;
    out << "],\"depthStencil\":{";
    write_binding(out, depth.target);
    out << ",\"bound\":" << depth.bound << ",\"viewFlags\":" << depth.target.view_flags
        << ",\"defaultState\":" << depth.default_state << ",\"depthTestEnabled\":" << depth.depth_test_enabled
        << ",\"stencilTestEnabled\":" << depth.stencil_test_enabled
        << ",\"depthWriteMask\":" << depth.depth_write_mask << ",\"stencilWriteMask\":" << depth.stencil_write_mask
        << ",\"depthMayWrite\":" << depth.depth_may_write << ",\"stencilMayWrite\":" << depth.stencil_may_write << "}}";
}

} // namespace draw_identity
