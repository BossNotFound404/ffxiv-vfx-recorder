// Generic affine operation fixture. All parameters are immutable.
// Ground shaders draw a full-screen triangle; foregrounds approximate an
// earth fan: a stencil-writing crack, an unrelated additive spark between
// targets, and smoke whose vertex count changes every frame.
Texture2D<float4> printedInk : register(t3);
#ifndef FIXTURE_SCALE
#define FIXTURE_SCALE 1
#endif
// Pixel-space shapes are authored at 320x180; larger targets scale them up.
#define SCALED(p) float4((p).xy / FIXTURE_SCALE, (p).zw)

float4 vertex(uint i : SV_VertexID) : SV_Position {
    return float4(i == 1 ? 3 : -1, i == 2 ? -3 : 1, 0, 1);
}

// Smoke particles: triangle 0 covers the left plume, triangle 1 the right.
float4 smokeVertex(uint i : SV_VertexID) : SV_Position {
    const float2 corners[6] = {float2(-0.95, 0.85), float2(0.10, 0.55), float2(-0.80, -0.90),
                               float2(-0.15, 0.80), float2(0.95, 0.30), float2(0.20, -0.85)};
    return float4(corners[i % 6], 0, 1);
}

float4 groundReference(float4 q : SV_Position) : SV_Target {
    float4 p = SCALED(q);
    float ridge = 0.5 + 0.5 * sin(p.x * 0.042 + 2.3 * sin(p.y * 0.078));
    float grain = frac(p.x * 0.3721 + p.y * 0.1736);
    return float4(float3(0.075, 0.090, 0.064) +
                  float3(0.19, 0.11, 0.085) * ridge + grain * 0.03, 0.23 + ridge * 0.32);
}

float4 groundHoldout(float4 q : SV_Position) : SV_Target {
    float4 p = SCALED(q);
    uint2 tile = uint2(p.xy) / uint2(13, 11);
    float3 ink = ((tile.x ^ tile.y) & 1) ? float3(0.68, 0.045, 0.23) : float3(0.035, 0.69, 0.55);
    float ribbon = 0.5 + 0.5 * cos(p.x * 0.089 - p.y * 0.119);
    return float4(ink * (0.52 + 0.46 * ribbon) + float3(0.03, 0.015, 0.04),
                  0.12 + 0.39 * ribbon);
}

float4 crackForeground(float4 q : SV_Position) : SV_Target {
    float4 p = SCALED(q);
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

float4 sparkForeground(float4 q : SV_Position) : SV_Target {
    float4 p = SCALED(q);
    float2 uv = (p.xy-float2(158,94))/float2(104,41);
    float alpha = .7*saturate(1-dot(uv,uv))*(.75+.21*cos(p.x*.06+p.y*.08));
    clip(alpha-.004);
    return float4(float3(.65,.28,.05)*alpha,0);
}

float4 smokeForeground(float4 q : SV_Position) : SV_Target {
    float4 p = SCALED(q);
    float2 uv = (p.xy - float2(161,91)) / float2(122,61);
    float wisps = 0.60 + 0.16*sin(p.x*0.079+p.y*0.124) + 0.17*cos(p.y*0.14-p.x*0.09);
    float alpha = saturate(1 - 0.6 * dot(uv,uv)) * wisps * 0.88;
    clip(alpha - 0.006);
    return float4(0.46 + 0.14*wisps, 0.32 + 0.11*wisps, 0.22 + 0.028*wisps, alpha);
}
