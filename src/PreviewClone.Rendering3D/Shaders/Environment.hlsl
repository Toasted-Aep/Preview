// Procedural HDR environments: radiance cube generation, mip down-sampling, GGX specular prefiltering, irradiance SH
// projection and the split-sum BRDF look-up table. Environment space is Y-up.

struct EnvConstants
{
    uint Size;          // destination face size (texels)
    uint Preset;        // EnvironmentPreset
    uint SampleCount;
    uint HasDome;       // g_Dome is bound
    float Roughness;
    float SourceSize;   // source cube face size at mip 0
    float SourceMips;
    float Pad1;
};

ConstantBuffer<EnvConstants> g_Env : register(b0);
Texture2DArray<float4> g_SourceArray : register(t0);
TextureCube<float4> g_SourceCube : register(t1);
Texture2D<float4> g_Dome : register(t2);   // textured dome lights, lat-long in environment space (DomeEnvironment.cs)
RWTexture2DArray<float4> g_Target : register(u0);
RWTexture2D<float2> g_Lut : register(u1);
RWStructuredBuffer<float4> g_ShOut : register(u0, space1);

float Softbox(float3 d, float3 axis, float cosEdge, float intensity)
{
    return intensity * smoothstep(cosEdge, lerp(cosEdge, 1.0, 0.35), dot(d, normalize(axis)));
}

// The key light (Studio) and the sun (Outdoor) are not part of the cube: they are analytic shadowed lights (C#).
float3 EnvironmentRadiance(float3 d, uint preset)
{
    float h = d.y;
    if (preset == 0u) // Studio
    {
        float3 c = h < 0.0 ? lerp(0.30.xxx, 0.07.xxx, smoothstep(0.0, -0.4, h)) : lerp(0.30.xxx, 0.52.xxx, smoothstep(0.0, 0.8, h));
        c += Softbox(d, float3(0.85, 0.30, 0.45), 0.93, 2.0);
        c += Softbox(d, float3(-0.15, 0.55, -0.82), 0.96, 3.0);
        c += Softbox(d, float3(0.0, 1.0, 0.0), 0.85, 1.0);
        return c;
    }

    if (preset == 1u) // Neutral
    {
        return 1.0.xxx;
    }

    if (preset == 2u) // Outdoor
    {
        float3 zenith = float3(0.18, 0.32, 0.75);
        float3 horizon = float3(0.80, 0.86, 0.98) * 1.1;
        float3 ground = float3(0.22, 0.20, 0.17);
        float3 sky = lerp(horizon, zenith, sqrt(saturate(h)));
        float3 c = lerp(sky, ground, smoothstep(0.0, -0.05, h));
        float3 sun = normalize(float3(0.45, 0.70, 0.55));
        c += float3(1.0, 0.85, 0.6) * 3.0 * pow(saturate(dot(d, sun)), 64.0) * step(0.0, h);
        return c;
    }

    return 0.025.xxx; // StageLights: dark
}

float3 DomeRadiance(float3 d)
{
    uint w, h;
    g_Dome.GetDimensions(w, h);
    float2 p = float2((atan2(d.x, -d.z) + PI) / (2.0 * PI) * w, acos(clamp(d.y, -1.0, 1.0)) / PI * h) - 0.5;
    int2 i = int2(floor(p));
    float2 f = p - i;
    int x0 = (i.x + int(w)) % int(w);        // longitude wraps
    int x1 = (x0 + 1) % int(w);
    int y0 = clamp(i.y, 0, int(h) - 1);
    int y1 = clamp(i.y + 1, 0, int(h) - 1);
    float3 top = lerp(g_Dome.Load(int3(x0, y0, 0)).rgb, g_Dome.Load(int3(x1, y0, 0)).rgb, f.x);
    float3 bottom = lerp(g_Dome.Load(int3(x0, y1, 0)).rgb, g_Dome.Load(int3(x1, y1, 0)).rgb, f.x);
    return lerp(top, bottom, f.y);
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSGenerate(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Env.Size || id.y >= g_Env.Size) return;
    float2 uv = (float2(id.xy) + 0.5) / g_Env.Size * 2.0 - 1.0;
    float3 d = CubeDirection(id.z, uv);
    float3 radiance = EnvironmentRadiance(d, g_Env.Preset);
    if (g_Env.HasDome != 0u) radiance += DomeRadiance(normalize(d));
    g_Target[id] = float4(radiance, 1.0);
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSDownsample(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Env.Size || id.y >= g_Env.Size) return;
    uint2 s = id.xy * 2;
    float4 c = g_SourceArray.Load(int4(s, id.z, 0)) + g_SourceArray.Load(int4(s + uint2(1, 0), id.z, 0))
             + g_SourceArray.Load(int4(s + uint2(0, 1), id.z, 0)) + g_SourceArray.Load(int4(s + uint2(1, 1), id.z, 0));
    g_Target[id] = c * 0.25;
}

float2 Hammersley(uint i, uint n)
{
    return float2((i + 0.5) / n, reversebits(i) * 2.3283064365386963e-10);
}

float3 ImportanceSampleGgx(float2 xi, float a)
{
    float phi = 2.0 * PI * xi.x;
    float cosTheta = sqrt((1.0 - xi.y) / (1.0 + (a * a - 1.0) * xi.y));
    float sinTheta = sqrt(1.0 - cosTheta * cosTheta);
    return float3(sinTheta * cos(phi), sinTheta * sin(phi), cosTheta);
}

float3 ToWorld(float3 v, float3 n)
{
    float3 up = abs(n.z) < 0.999 ? float3(0, 0, 1) : float3(1, 0, 0);
    float3 t = normalize(cross(up, n));
    float3 b = cross(n, t);
    return t * v.x + b * v.y + n * v.z;
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSPrefilter(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Env.Size || id.y >= g_Env.Size) return;
    float2 uv = (float2(id.xy) + 0.5) / g_Env.Size * 2.0 - 1.0;
    float3 n = CubeDirection(id.z, uv);
    if (g_Env.Roughness < 0.01)
    {
        float lod0 = max(log2(g_Env.SourceSize / g_Env.Size), 0.0);
        g_Target[id] = float4(g_SourceCube.SampleLevel(s_Linear, n, lod0).rgb, 1.0);
        return;
    }

    float a = g_Env.Roughness * g_Env.Roughness;
    float a2 = a * a;
    float saTexel = 4.0 * PI / (6.0 * g_Env.SourceSize * g_Env.SourceSize);
    float3 sum = 0;
    float weight = 0;
    for (uint k = 0; k < g_Env.SampleCount; k++)
    {
        float3 h = ToWorld(ImportanceSampleGgx(Hammersley(k, g_Env.SampleCount), a), n);
        float3 l = 2.0 * dot(n, h) * h - n;
        float nol = dot(n, l);
        if (nol <= 0.0) continue;
        float noh = saturate(dot(n, h));
        float d = noh * noh * (a2 - 1.0) + 1.0;
        float D = a2 / (PI * d * d);
        float pdf = D * 0.25;
        float saSample = 1.0 / (g_Env.SampleCount * pdf + 1e-6);
        float lod = clamp(0.5 * log2(saSample / saTexel) + 1.0, 0.0, g_Env.SourceMips - 1.0);
        sum += g_SourceCube.SampleLevel(s_Linear, l, lod).rgb * nol;
        weight += nol;
    }

    g_Target[id] = float4(sum / max(weight, 1e-6), 1.0);
}

groupshared float3 gs_Sh[256][9];
groupshared float gs_Weight[256];

[RootSignature(RS)]
[numthreads(256, 1, 1)]
void CSProjectSh(uint tid : SV_GroupIndex)
{
    float3 acc[9];
    [unroll] for (int k = 0; k < 9; k++) acc[k] = 0;
    float wsum = 0;
    uint size = g_Env.Size;
    uint total = 6 * size * size;
    for (uint idx = tid; idx < total; idx += 256)
    {
        uint face = idx / (size * size);
        uint rem = idx - face * size * size;
        uint y = rem / size;
        uint x = rem - y * size;
        float2 uv = (float2(x, y) + 0.5) / size * 2.0 - 1.0;
        float w = 4.0 / (size * size * pow(1.0 + dot(uv, uv), 1.5));
        float3 dir = CubeDirection(face, uv);
        float3 c = g_SourceArray.Load(int4(x, y, face, 0)).rgb;
        float b[9];
        ShBasis(dir, b);
        [unroll] for (int j = 0; j < 9; j++) acc[j] += c * b[j] * w;
        wsum += w;
    }

    // Partial sums are reduced unnormalised; the total texel solid angle (~4 pi) normalises the integral once.
    [unroll] for (int j = 0; j < 9; j++) gs_Sh[tid][j] = acc[j];
    gs_Weight[tid] = wsum;
    GroupMemoryBarrierWithGroupSync();
    for (uint stride = 128; stride > 0; stride >>= 1)
    {
        if (tid < stride)
        {
            [unroll] for (int j = 0; j < 9; j++) gs_Sh[tid][j] += gs_Sh[tid + stride][j];
            gs_Weight[tid] += gs_Weight[tid + stride];
        }

        GroupMemoryBarrierWithGroupSync();
    }

    if (tid < 9)
    {
        // Irradiance / pi = sum c_k Y_k with c = L * A_l / pi (A0 = pi, A1 = 2pi/3, A2 = pi/4).
        float band = tid == 0 ? 1.0 : (tid < 4 ? 2.0 / 3.0 : 0.25);
        g_ShOut[tid] = float4(gs_Sh[0][tid] / max(gs_Weight[0], 1e-6) * (4.0 * PI) * band, 0);
    }
}

float V_SmithCorrelatedLut(float nov, float nol, float a)
{
    float a2 = a * a;
    float gv = nol * sqrt(nov * nov * (1.0 - a2) + a2);
    float gl = nov * sqrt(nol * nol * (1.0 - a2) + a2);
    return 0.5 / max(gv + gl, 1e-6);
}

[RootSignature(RS)]
[numthreads(8, 8, 1)]
void CSBrdfLut(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Env.Size || id.y >= g_Env.Size) return;
    float nov = (id.x + 0.5) / g_Env.Size;
    float roughness = (id.y + 0.5) / g_Env.Size;
    float a = roughness * roughness;
    float3 v = float3(sqrt(1.0 - nov * nov), 0, nov);
    float2 r = 0;
    for (uint k = 0; k < g_Env.SampleCount; k++)
    {
        float3 h = ImportanceSampleGgx(Hammersley(k, g_Env.SampleCount), a);
        float3 l = 2.0 * dot(v, h) * h - v;
        float nol = saturate(l.z);
        float noh = saturate(h.z);
        float voh = saturate(dot(v, h));
        if (nol <= 0.0) continue;
        float g = V_SmithCorrelatedLut(nov, nol, a) * 4.0 * nol * voh / max(noh, 1e-6);
        float fc = pow(1.0 - voh, 5.0);
        r += float2((1.0 - fc) * g, fc * g);
    }

    g_Lut[id.xy] = r / g_Env.SampleCount;
}
