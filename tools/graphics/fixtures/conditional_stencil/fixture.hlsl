// Two independently rendered grounds. The refracting foreground reads a copy
// of the real current RT. Its immutable ink is also used by the vertex control.
Texture2D<float4> sceneColor : register(t2);
Texture2D<float4> finishedTarget : register(t0);
Texture2D<float4> printedInk : register(t3);
Texture2D<float4> secondScene : register(t4);

float4 vertex(uint i : SV_VertexID) : SV_Position {
    return float4(i == 1 ? 3 : -1, i == 2 ? -3 : 1, 0, 1);
}
float4 bufferVertex(float value:POSITION, uint i:SV_VertexID):SV_Position {
    float4 p=vertex(i);
    p.z=saturate(value);
    return p;
}
float4 presentColor(float4 p:SV_Position):SV_Target {
    return finishedTarget.Load(int3(uint2(p.xy),0));
}
float4 texturedVertex(uint i : SV_VertexID) : SV_Position {
    float4 p=vertex(i);
    p.z=0.5*printedInk.Load(int3(0,0,0)).r;
    return p;
}

float4 groundReference(float4 p : SV_Position) : SV_Target {
    float ridge = 0.5 + 0.5 * sin(p.x * 0.042 + 2.3 * sin(p.y * 0.078));
    float grain = frac(p.x * 0.3721 + p.y * 0.1736);
    return float4(float3(0.075, 0.090, 0.064) +
                  float3(0.19, 0.11, 0.085) * ridge + grain * 0.03, 0.23 + ridge * 0.32);
}

float4 groundHoldout(float4 p : SV_Position) : SV_Target {
    uint2 tile = uint2(p.xy) / uint2(13, 11);
    float3 ink = ((tile.x ^ tile.y) & 1) ? float3(0.68, 0.045, 0.23) : float3(0.035, 0.69, 0.55);
    float ribbon = 0.5 + 0.5 * cos(p.x * 0.089 - p.y * 0.119);
    return float4(ink * (0.52 + 0.46 * ribbon) + float3(0.03, 0.015, 0.04),
                  0.12 + 0.39 * ribbon);
}

float4 crackForeground(float4 p : SV_Position) : SV_Target {
    p.xy-=float2(1120,630);
    float x = p.x;
    float curve = 85 + 12 * sin(0.057*x) + 6 * sin(0.16*x);
    float spine = abs(p.y - curve);
    float vein = abs(abs(p.y - curve) - 0.69 * (23 - fmod(x, 48)));
    float width = 4.9 + 2.1 * sin(0.033*x);
    float alpha = max(saturate(1 - spine / width), 0.7 * saturate(1 - vein / 2.6));
    alpha *= saturate((x - 21) / 10) * saturate((301 - x) / 10);
    clip(alpha - 0.004);
    float3 tint = printedInk.Load(int3(0,0,0)).rgb;
    return float4(tint * lerp(float3(0.031,0.007,0.002), float3(0.43,0.10,0.018), alpha), alpha * 0.96);
}

float4 smokeForeground(float4 p : SV_Position) : SV_Target {
    p.xy-=float2(1120,630);
    float2 uv = (p.xy - float2(161,91)) / float2(122,61);
    float wisps = 0.60 + 0.16*sin(p.x*0.079+p.y*0.124) + 0.17*cos(p.y*0.14-p.x*0.09);
    float alpha = saturate(1 - dot(uv,uv)) * wisps * 0.88;
    clip(alpha - 0.006);
    return float4(0.46 + 0.14*wisps, 0.32 + 0.11*wisps, 0.22 + 0.028*wisps, alpha);
}

float4 negativeForeground(float4 p : SV_Position) : SV_Target {
    float2 uv = (p.xy - float2(1279,720)) / float2(214,190);
    float alpha = 0.95 * saturate(1 - dot(uv,uv));
    clip(alpha - 0.012);
    int2 offset = int2(7 + round(4 * sin(p.y*0.09)), round(5 * cos(p.x*0.064)));
    int2 xy = clamp(int2(p.xy) + offset, int2(0,0), int2(2559,1439));
    return float4(sceneColor.Load(int3(xy,0)).rgb * printedInk.Load(int3(0,0,0)).rgb, alpha);
}
float4 budgetForeground(float4 p:SV_Position):SV_Target {
    return negativeForeground(p) + secondScene.Load(int3(uint2(p.xy),0)) * 0.2;
}
struct StencilResult {float4 color:SV_Target; float depth:SV_Depth;};
StencilResult stencilForeground(float4 p:SV_Position) {
    StencilResult s;
    clip(210-abs(p.x-1280)); clip(204-abs(p.y-720));
    s.color=float4(printedInk.Load(int3(0,0,0)).rgb*0.82,0.71);
    s.depth=(uint(p.x/16)&1)?0.75:0.25;
    return s;
}
