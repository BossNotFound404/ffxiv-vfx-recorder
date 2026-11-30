// All geometry/time/foreground parameters are immutable. The two ground shaders
// draw independently. Only negativeForeground reads the copy of the current RT.
Texture2D<float4> sceneColor : register(t2);
Texture2D<float4> cachedReference : register(t3);

float4 blackGround() : SV_Target { return float4(0,0,0,0.38); }
float4 whiteGround() : SV_Target { return float4(1,1,1,0.38); }
float4 grayGround() : SV_Target { return float4(.5,.5,.5,0.38); }
float4 sparkForeground(float4 p : SV_Position) : SV_Target {
    float2 uv = (p.xy - float2(158, 94)) / float2(105,39);
    float a = 0.65 * saturate(1-dot(uv,uv)) * (0.73+0.25*cos(p.x*0.065+p.y*0.084));
    clip(a-0.004);
    return float4(float3(0.68, 0.29, 0.045)*a,0);
}
float4 unrelatedInk(float4 p : SV_Position) : SV_Target {
    uint2 tile=uint2(p.xy)/uint2(7,6);
    float b = ((tile.x + tile.y) & 1) ? .8 : .25;
    return float4(.044+.06*b,.4+.48*b,.71-.26*b,.85);
}
float4 cachedGround(float4 p : SV_Position) : SV_Target { return cachedReference.Load(int3(int2(p.xy),0)); }

float4 vertex(uint i : SV_VertexID) : SV_Position {
    return float4(i == 1 ? 3 : -1, i == 2 ? -3 : 1, 0, 1);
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
    float x = p.x;
    float curve = 85 + 12 * sin(0.057*x) + 6 * sin(0.16*x);
    float spine = abs(p.y - curve);
    float vein = abs(abs(p.y - curve) - 0.69 * (23 - fmod(x, 48)));
    float width = 4.9 + 2.1 * sin(0.033*x);
    float alpha = max(saturate(1 - spine / width), 0.7 * saturate(1 - vein / 2.6));
    alpha *= saturate((x - 21) / 10) * saturate((301 - x) / 10);
    clip(alpha - 0.004);
    return float4(lerp(float3(0.031,0.007,0.002), float3(0.43,0.10,0.018), alpha), alpha * 0.96);
}

float4 smokeForeground(float4 p : SV_Position) : SV_Target {
    float2 uv = (p.xy - float2(161,91)) / float2(122,61);
    float wisps = 0.60 + 0.16*sin(p.x*0.079+p.y*0.124) + 0.17*cos(p.y*0.14-p.x*0.09);
    float alpha = saturate(1 - dot(uv,uv)) * wisps * 0.88;
    clip(alpha - 0.006);
    return float4(0.46 + 0.14*wisps, 0.32 + 0.11*wisps, 0.22 + 0.028*wisps, alpha);
}

float4 negativeForeground(float4 p : SV_Position) : SV_Target {
    float2 uv = (p.xy - float2(159,90)) / float2(124,64);
    float alpha = 0.95 * saturate(1 - dot(uv,uv));
    clip(alpha - 0.012);
    int2 offset = int2(7 + round(4 * sin(p.y*0.09)), round(5 * cos(p.x*0.064)));
    int2 xy = clamp(int2(p.xy) + offset, int2(0,0), int2(319,179));
    return float4(sceneColor.Load(int3(xy,0)).rgb, alpha);
}
