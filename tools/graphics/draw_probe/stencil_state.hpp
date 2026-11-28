#pragma once
#include <d3d11.h>
#include <ostream>

namespace dp {
inline void write_stencil_state(std::ostream &out,const D3D11_DEPTH_STENCIL_DESC &d,UINT reference,UINT flags) {
    auto face=[&](const D3D11_DEPTH_STENCILOP_DESC &f) {
        out<<"{\"failOp\":"<<f.StencilFailOp<<",\"depthFailOp\":"<<f.StencilDepthFailOp
           <<",\"passOp\":"<<f.StencilPassOp<<",\"func\":"<<f.StencilFunc<<'}';
    };
    out<<"{\"depthTestEnabled\":"<<(d.DepthEnable?"true":"false")<<",\"depthWriteMask\":"<<d.DepthWriteMask
       <<",\"depthFunc\":"<<d.DepthFunc<<",\"stencilTestEnabled\":"<<(d.StencilEnable?"true":"false")
       <<",\"readMask\":"<<unsigned(d.StencilReadMask)<<",\"writeMask\":"<<unsigned(d.StencilWriteMask)
       <<",\"reference\":"<<reference<<",\"depthStencilViewFlags\":"<<flags<<",\"front\":";
    face(d.FrontFace); out<<",\"back\":"; face(d.BackFace); out<<'}';
}
inline bool same_stencil_state(const D3D11_DEPTH_STENCIL_DESC &a,const D3D11_DEPTH_STENCIL_DESC &b) {
    auto face=[](const D3D11_DEPTH_STENCILOP_DESC &x,const D3D11_DEPTH_STENCILOP_DESC &y) {
        return x.StencilFailOp==y.StencilFailOp && x.StencilDepthFailOp==y.StencilDepthFailOp &&
               x.StencilPassOp==y.StencilPassOp && x.StencilFunc==y.StencilFunc;
    };
    return a.DepthEnable==b.DepthEnable && a.DepthWriteMask==b.DepthWriteMask && a.DepthFunc==b.DepthFunc &&
           a.StencilEnable==b.StencilEnable && a.StencilReadMask==b.StencilReadMask &&
           a.StencilWriteMask==b.StencilWriteMask && face(a.FrontFace,b.FrontFace) && face(a.BackFace,b.BackFace);
}
}
