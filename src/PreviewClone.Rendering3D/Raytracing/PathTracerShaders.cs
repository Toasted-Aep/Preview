namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// HLSL of the DXR 1.1 path tracer (inline raytracing: one <c>cs_6_5</c> megakernel with <c>RayQuery</c>) and of the
/// composite pass that draws the accumulated image and its primary-hit depth into the forward renderer's MSAA target.
/// The BSDF, light and environment code mirrors the managed tracer (<see cref="CpuPathTracer"/>) line by line.
/// </summary>
internal static class PathTracerShaders
{
    /// <summary>The path tracer compute shader (entry <c>CSPathTrace</c>, root signature <c>RTRS</c>).</summary>
    public const string PathTrace = """
// Root signature of the path tracer (own; the forward renderer's RS has no unbounded tables).
#define RTRS \
    "CBV(b0)," \
    "SRV(t0), SRV(t1), SRV(t2), SRV(t3), SRV(t4), SRV(t5), SRV(t6), SRV(t7), SRV(t8)," \
    "UAV(u0), UAV(u1)," \
    "DescriptorTable(SRV(t0, space=1, numDescriptors=unbounded, flags=DESCRIPTORS_VOLATILE))," \
    "DescriptorTable(SRV(t0, space=2, numDescriptors=unbounded, flags=DESCRIPTORS_VOLATILE))," \
    "DescriptorTable(SRV(t0, space=3, numDescriptors=unbounded, flags=DESCRIPTORS_VOLATILE))," \
    "StaticSampler(s0, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)"

#define PI 3.14159265358979
#define MIN_ROUGHNESS 0.03
#define LUT_SIZE 32
#define ENV_W 512
#define ENV_H 256

#define FLAG_TRANSPARENT_BACKGROUND 1u
#define FLAG_WRITE_DEPTH 2u
#define FLAG_RESET 4u

#define PART_VERTEX_COLOR 1u
#define INSTANCE_ALPHA 1u

#define TEX_BASE 0
#define TEX_EMISSIVE 1
#define TEX_ROUGHNESS 2
#define TEX_METAL_SPECULAR 3   // metalness, or the specular colour in the specular workflow
#define TEX_OPACITY 4
#define TEX_NORMAL 5
#define TEX_OCCLUSION 6
#define MAT_SPECULAR_WORKFLOW 1u
#define CHANNEL_ROUGHNESS 0u
#define CHANNEL_METALLIC 4u
#define CHANNEL_OPACITY 8u
#define MAT_EXPAND_NORMAL 4u
#define BLEND_CUTOUT 1u

struct RtConstants
{
    row_major float4x4 RayFromNdc; // (ndc.x, ndc.y, 1) to a world direction (FrameView.RayFromNdc)
    row_major float4x4 ViewProj;
    row_major float4x4 EnvFromWorld;
    float4 CameraPos;      // xyz
    float4 Background;     // rgb background scale, w = shadow distance (<0: unlimited)
    uint Width;
    uint Height;
    uint SampleBase;       // samples accumulated before this dispatch (RNG stream)
    uint SamplesPerDispatch;
    uint MaxBounces;
    uint LightCount;
    uint VolumeCount;
    uint Flags;
    float EnvSelect;       // probability of sampling the environment in next-event estimation (0 when black, 1 without lights)
    float EnvTotal;        // > 0 when the environment can be sampled
    float Seed;
    float Pad0;
};

struct MaterialTexture { float4 Scale; float4 Bias; float4 Row0; float4 Row1; float4 Fallback; };
struct MaterialConstants
{
    float4 BaseColor;   // rgb, opacity
    float4 Emissive;    // rgb, opacity threshold
    float4 Specular;    // rgb, ior
    float4 Params;      // metallic, roughness, clearcoat, clearcoat roughness
    uint4 Info;         // texture mask, flags, blend mode, scalar channels (4 bits each)
    MaterialTexture Tex[7];
    float4 Pad[8];      // 768-byte stride (the forward renderer's CBV array)
};

struct InstanceRecord { uint PartBase; uint Flags; uint Pad0; uint Pad1; };
struct PartRecord { uint Material; uint TextureBase; uint VertexBuffer; uint IndexBuffer; uint StartIndex; uint Flags; uint Pad0; uint Pad1; };
struct LightRecord { float4 PositionType; float4 U; float4 V; float4 N; float4 Radiance; };
struct VolumeRecord
{
    row_major float4x4 IndexFromWorld;
    float4 Dims;        // xyz voxels, w = density scale
    float4 Albedo;      // rgb, w = 1 with an emission grid
    float4 Emission;    // rgb emission colour, w = majorant (max extinction per world unit)
    uint DensityGrid;
    uint EmissionGrid;
    uint Pad0;
    uint Pad1;
};

ConstantBuffer<RtConstants> g_Rt : register(b0);
RaytracingAccelerationStructure g_Scene : register(t0);
StructuredBuffer<InstanceRecord> g_Instances : register(t1);
StructuredBuffer<PartRecord> g_Parts : register(t2);
StructuredBuffer<LightRecord> g_Lights : register(t3);
StructuredBuffer<MaterialConstants> g_Materials : register(t4);
StructuredBuffer<VolumeRecord> g_Volumes : register(t5);
StructuredBuffer<float4> g_Env : register(t6);
StructuredBuffer<float> g_EnvCdf : register(t7);
StructuredBuffer<float2> g_SpecLut : register(t8);
RWStructuredBuffer<float4> g_Accum : register(u0);
RWStructuredBuffer<float> g_Depth : register(u1);
Texture2D<float4> g_Textures[] : register(t0, space1);
ByteAddressBuffer g_Buffers[] : register(t0, space2);
Texture3D<float> g_Grids[] : register(t0, space3);
SamplerState s_Linear : register(s0);

// ------------------------------------------------------------------ random numbers (PCG, as PcgRandom in C#)

uint PcgHash(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float Rand(inout uint s)
{
    s = s * 747796405u + 2891336453u;
    uint word = ((s >> ((s >> 28u) + 4u)) ^ s) * 277803737u;
    word = (word >> 22u) ^ word;
    return (word >> 8u) * (1.0 / 16777216.0);
}

// ------------------------------------------------------------------ GGX (mirrors Ggx in RtMath.cs)

float Luminance(float3 c) { return dot(c, float3(0.2126, 0.7152, 0.0722)); }

float D_Ggx(float noh, float a)
{
    float a2 = a * a;
    float d = noh * noh * (a2 - 1.0) + 1.0;
    return a2 / (PI * d * d);
}

float Lambda(float c, float a)
{
    float c2 = max(c * c, 1e-8);
    float tan2 = max(1.0 - c2, 0.0) / c2;
    return 0.5 * (-1.0 + sqrt(1.0 + a * a * tan2));
}

float G1(float c, float a) { return 1.0 / (1.0 + Lambda(c, a)); }
float G2(float nov, float nol, float a) { return 1.0 / (1.0 + Lambda(nov, a) + Lambda(nol, a)); }

float3 Schlick(float3 f0, float c)
{
    float m = saturate(1.0 - c);
    float m5 = m * m * m * m * m;
    return f0 + (1.0 - f0) * m5;
}

float FresnelDielectric(float cosI, float eta)
{
    cosI = saturate(cosI);
    float sin2T = eta * eta * (1.0 - cosI * cosI);
    if (sin2T >= 1.0) return 1.0;
    float cosT = sqrt(1.0 - sin2T);
    float rs = (eta * cosI - cosT) / (eta * cosI + cosT);
    float rp = (cosI - eta * cosT) / (cosI + eta * cosT);
    return 0.5 * (rs * rs + rp * rp);
}

float3 SampleVndf(float3 v, float a, float u1, float u2)
{
    float3 vh = normalize(float3(a * v.x, a * v.y, v.z));
    float lensq = vh.x * vh.x + vh.y * vh.y;
    float3 t1 = lensq > 1e-12 ? float3(-vh.y, vh.x, 0) / sqrt(lensq) : float3(1, 0, 0);
    float3 t2 = cross(vh, t1);
    float r = sqrt(u1);
    float phi = 2.0 * PI * u2;
    float p1 = r * cos(phi);
    float p2 = r * sin(phi);
    float s = 0.5 * (1.0 + vh.z);
    p2 = (1.0 - s) * sqrt(max(1.0 - p1 * p1, 0.0)) + s * p2;
    float3 nh = p1 * t1 + p2 * t2 + sqrt(max(0.0, 1.0 - p1 * p1 - p2 * p2)) * vh;
    return normalize(float3(a * nh.x, a * nh.y, max(1e-6, nh.z)));
}

float ReflectionPdf(float noh, float nov, float a) { return D_Ggx(noh, a) * G1(nov, a) / (4.0 * max(nov, 1e-6)); }

void Basis(float3 n, out float3 t, out float3 b)
{
    float sgn = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (sgn + n.z);
    float bb = n.x * n.y * a;
    t = float3(1.0 + sgn * n.x * n.x * a, sgn * bb, -sgn * n.x);
    b = float3(bb, sgn + n.y * n.y * a, -n.y);
}

float3 ToWorld(float3 l, float3 t, float3 b, float3 n) { return l.x * t + l.y * b + l.z * n; }
float3 ToLocal(float3 w, float3 t, float3 b, float3 n) { return float3(dot(w, t), dot(w, b), dot(w, n)); }

float2 SpecLut(float nov, float roughness)
{
    float x = clamp(nov * LUT_SIZE - 0.5, 0.0, LUT_SIZE - 1.0);
    float y = clamp(roughness * LUT_SIZE - 0.5, 0.0, LUT_SIZE - 1.0);
    uint x0 = (uint)x, y0 = (uint)y;
    uint x1 = min(x0 + 1u, LUT_SIZE - 1u), y1 = min(y0 + 1u, LUT_SIZE - 1u);
    float fx = x - x0, fy = y - y0;
    float2 top = lerp(g_SpecLut[y0 * LUT_SIZE + x0], g_SpecLut[y0 * LUT_SIZE + x1], fx);
    float2 bottom = lerp(g_SpecLut[y1 * LUT_SIZE + x0], g_SpecLut[y1 * LUT_SIZE + x1], fx);
    return lerp(top, bottom, fy);
}

float3 SpecAlbedo(float3 f0, float nov, float roughness)
{
    float2 ab = SpecLut(nov, roughness);
    return saturate(f0 * ab.x + ab.y);
}

// ------------------------------------------------------------------ surfaces

struct Surface
{
    float3 P;          // world position
    float3 N;          // shading normal (two-sided: on the incoming ray's side)
    float3 Ng;         // geometric normal (same side as N)
    float3 NgOut;      // geometric normal on the mesh's outward side (follows the vertex normals)
    float3 Diffuse;
    float3 F0;
    float3 Emissive;
    float Roughness;
    float Clearcoat;
    float CcRoughness;
    float Opacity;
    float Ior;
};

float WrapCoordinate(float x, uint mode)
{
    if (mode == 2u) return saturate(x);
    if (mode == 4u) { float m = frac(x * 0.5) * 2.0; return m > 1.0 ? 2.0 - m : m; }
    if (mode == 1u) return x;
    return frac(x);
}

float4 SampleMaterial(uint descriptor, MaterialTexture t, float2 st)
{
    float2 uv = float2(st.x * t.Row0.x + st.y * t.Row0.z + t.Row1.x, st.x * t.Row0.y + st.y * t.Row0.w + t.Row1.y);
    float2 tc = float2(uv.x, 1.0 - uv.y);
    uint ws = (uint)t.Row1.z;
    uint wt = (uint)t.Row1.w;
    bool outside = (ws == 1u && (tc.x < 0.0 || tc.x > 1.0)) || (wt == 1u && (tc.y < 0.0 || tc.y > 1.0));
    float4 value = g_Textures[NonUniformResourceIndex(descriptor)].SampleLevel(s_Linear, float2(WrapCoordinate(tc.x, ws), WrapCoordinate(tc.y, wt)), 0);
    if (outside) value = t.Fallback;
    return value * t.Scale + t.Bias;
}

bool HasTexture(MaterialConstants m, uint slot) { return (m.Info.x & (1u << slot)) != 0; }

float SelectChannel(MaterialConstants m, float4 value, uint shift) { return value[(m.Info.w >> shift) & 3u]; }

struct Vertex { float3 P; float3 N; float2 Uv; float4 T; float4 C; };

Vertex LoadVertex(uint buffer, uint index)
{
    ByteAddressBuffer vb = g_Buffers[NonUniformResourceIndex(buffer)];
    uint o = index * 64u;
    Vertex v;
    v.P = asfloat(vb.Load3(o));
    v.N = asfloat(vb.Load3(o + 12u));
    v.Uv = asfloat(vb.Load2(o + 24u));
    v.T = asfloat(vb.Load4(o + 32u));
    v.C = asfloat(vb.Load4(o + 48u));
    return v;
}

uint3 LoadTriangle(PartRecord part, uint primitive)
{
    ByteAddressBuffer ib = g_Buffers[NonUniformResourceIndex(part.IndexBuffer)];
    return ib.Load3((part.StartIndex + primitive * 3u) * 4u);
}

// Interpolated uv and vertex colour (for alpha tests on candidates).
void LoadUvColor(PartRecord part, uint primitive, float2 bary, out float2 uv, out float4 color)
{
    uint3 tri = LoadTriangle(part, primitive);
    Vertex a = LoadVertex(part.VertexBuffer, tri.x), b = LoadVertex(part.VertexBuffer, tri.y), c = LoadVertex(part.VertexBuffer, tri.z);
    float w = 1.0 - bary.x - bary.y;
    uv = a.Uv * w + b.Uv * bary.x + c.Uv * bary.y;
    color = a.C * w + b.C * bary.x + c.C * bary.y;
}

float MaterialOpacity(PartRecord part, MaterialConstants m, float2 uv, float4 color)
{
    float o = m.BaseColor.a;
    if ((part.Flags & PART_VERTEX_COLOR) != 0) o *= color.a;
    if (HasTexture(m, TEX_OPACITY))
    {
        o = SelectChannel(m, SampleMaterial(part.TextureBase + TEX_OPACITY, m.Tex[TEX_OPACITY], uv), CHANNEL_OPACITY);
    }
    return saturate(o);
}

// 0 = commit (blocks), 1 = ignore (cutout hole), 2 = transmissive (opacity < 1).
uint CandidateKind(uint instanceId, uint geometry, uint primitive, float2 bary, out float transmit)
{
    transmit = 0.0;
    PartRecord part = g_Parts[g_Instances[instanceId].PartBase + geometry];
    MaterialConstants m = g_Materials[part.Material];
    float2 uv; float4 color;
    LoadUvColor(part, primitive, bary, uv, color);
    float opacity = MaterialOpacity(part, m, uv, color);
    if (m.Info.z == BLEND_CUTOUT) return opacity < m.Emissive.w ? 1u : 0u;
    if (opacity < 1.0) { transmit = 1.0 - opacity; return 2u; }
    return 0u;
}

Surface LoadSurface(uint instanceId, uint geometry, uint primitive, float2 bary, float3x4 objectToWorld, float3x4 worldToObject, float3 rayDir, out PartRecord partOut)
{
    PartRecord part = g_Parts[g_Instances[instanceId].PartBase + geometry];
    partOut = part;
    MaterialConstants m = g_Materials[part.Material];
    uint3 tri = LoadTriangle(part, primitive);
    Vertex a = LoadVertex(part.VertexBuffer, tri.x), b = LoadVertex(part.VertexBuffer, tri.y), c = LoadVertex(part.VertexBuffer, tri.z);
    float w = 1.0 - bary.x - bary.y;
    float3 pObj = a.P * w + b.P * bary.x + c.P * bary.y;
    float3 nObj = a.N * w + b.N * bary.x + c.N * bary.y;
    float2 uv = a.Uv * w + b.Uv * bary.x + c.Uv * bary.y;
    float4 tObj = a.T * w + b.T * bary.x + c.T * bary.y;
    float4 color = a.C * w + b.C * bary.x + c.C * bary.y;

    Surface s;
    s.P = mul(objectToWorld, float4(pObj, 1.0));
    float3x3 normalMatrix = (float3x3)worldToObject;
    float3 ng = normalize(mul(cross(b.P - a.P, c.P - a.P), normalMatrix));
    float3 n = mul(nObj, normalMatrix);
    n = dot(n, n) > 1e-20 ? normalize(n) : ng;
    if (dot(ng, n) < 0.0) ng = -ng;          // winding-independent: follow the vertex normals
    s.NgOut = ng;

    float3 base = m.BaseColor.rgb;
    if ((part.Flags & PART_VERTEX_COLOR) != 0) base = color.rgb;
    if (HasTexture(m, TEX_BASE)) base = SampleMaterial(part.TextureBase + TEX_BASE, m.Tex[TEX_BASE], uv).rgb;
    base = max(base, 0.0);
    s.Opacity = MaterialOpacity(part, m, uv, color);
    float metallic = m.Params.x;
    float roughness = m.Params.y;
    if (HasTexture(m, TEX_ROUGHNESS))
        roughness = SelectChannel(m, SampleMaterial(part.TextureBase + TEX_ROUGHNESS, m.Tex[TEX_ROUGHNESS], uv), CHANNEL_ROUGHNESS);

    s.Ior = max(m.Specular.w, 1.0);
    float f0d = pow((1.0 - s.Ior) / (1.0 + s.Ior), 2.0);
    if ((m.Info.y & MAT_SPECULAR_WORKFLOW) != 0)
    {
        float3 spec = m.Specular.rgb;
        if (HasTexture(m, TEX_METAL_SPECULAR)) spec = SampleMaterial(part.TextureBase + TEX_METAL_SPECULAR, m.Tex[TEX_METAL_SPECULAR], uv).rgb;
        s.F0 = saturate(spec);
        s.Diffuse = base;
    }
    else
    {
        if (HasTexture(m, TEX_METAL_SPECULAR))
            metallic = SelectChannel(m, SampleMaterial(part.TextureBase + TEX_METAL_SPECULAR, m.Tex[TEX_METAL_SPECULAR], uv), CHANNEL_METALLIC);
        metallic = saturate(metallic);
        s.F0 = lerp(f0d.xxx, base, metallic);
        s.Diffuse = base * (1.0 - metallic);
    }

    s.Roughness = clamp(roughness, MIN_ROUGHNESS, 1.0);
    s.Emissive = m.Emissive.rgb;
    if (HasTexture(m, TEX_EMISSIVE)) s.Emissive = SampleMaterial(part.TextureBase + TEX_EMISSIVE, m.Tex[TEX_EMISSIVE], uv).rgb;
    s.Clearcoat = saturate(m.Params.z);
    s.CcRoughness = clamp(m.Params.w, MIN_ROUGHNESS, 1.0);
    if (m.Info.z == BLEND_CUTOUT) s.Opacity = 1.0;

    if (HasTexture(m, TEX_NORMAL) && dot(tObj.xyz, tObj.xyz) > 1e-12)
    {
        float3 t = mul(objectToWorld, float4(tObj.xyz, 0.0));
        float3 tn = SampleMaterial(part.TextureBase + TEX_NORMAL, m.Tex[TEX_NORMAL], uv).xyz;
        if ((m.Info.y & MAT_EXPAND_NORMAL) != 0) tn = tn * 2.0 - 1.0;
        t = normalize(t - n * dot(n, t));
        float3 bt = cross(n, t) * (tObj.w < 0 ? -1.0 : 1.0);
        float3 mapped = normalize(tn.x * t + tn.y * bt + max(tn.z, 1e-3) * n);
        if (all(isfinite(mapped))) n = mapped;
    }

    // Two-sided shading: both normals on the side the ray arrives from.
    float3 v = -rayDir;
    if (dot(ng, v) < 0.0) { ng = -ng; n = -n; }
    if (dot(n, v) < 1e-4) n = ng;
    s.N = n;
    s.Ng = ng;
    return s;
}

// ------------------------------------------------------------------ BSDF (mirrors CpuPathTracer.Bsdf)

struct Lobes { float Ecc; float BaseScale; float3 WDiffuse; float PCc; float PSpec; float PDiff; };

Lobes ComputeLobes(Surface s, float nov)
{
    Lobes l;
    l.Ecc = s.Clearcoat > 0.0 ? s.Clearcoat * SpecAlbedo(0.04.xxx, nov, s.CcRoughness).x : 0.0;
    l.BaseScale = 1.0 - l.Ecc;
    float3 espec = SpecAlbedo(s.F0, nov, s.Roughness);
    l.WDiffuse = (1.0 - espec) * s.Diffuse * l.BaseScale;
    float pc = l.Ecc, ps = Luminance(espec) * l.BaseScale, pd = Luminance(l.WDiffuse);
    float sum = pc + ps + pd;
    float inv = sum > 0.0 ? 1.0 / sum : 0.0;
    l.PCc = pc * inv; l.PSpec = ps * inv; l.PDiff = pd * inv;
    return l;
}

float3 EvalBsdf(Surface s, Lobes lobes, float3 v, float3 l, out float pdf)
{
    pdf = 0.0;
    float nol = dot(s.N, l);
    float nov = max(dot(s.N, v), 1e-4);
    if (nol <= 0.0 || dot(s.Ng, l) <= 0.0) return 0.0;
    float3 h = normalize(v + l);
    float noh = saturate(dot(s.N, h));
    float voh = saturate(dot(v, h));
    float a = s.Roughness * s.Roughness;
    float3 spec = D_Ggx(noh, a) * G2(nov, nol, a) / (4.0 * nov * nol) * Schlick(s.F0, voh);
    float3 f = lobes.BaseScale * spec + lobes.WDiffuse / PI;
    pdf = lobes.PSpec * ReflectionPdf(noh, nov, a) + lobes.PDiff * nol / PI;
    if (lobes.PCc > 0.0)
    {
        float ac = s.CcRoughness * s.CcRoughness;
        f += s.Clearcoat * D_Ggx(noh, ac) * G2(nov, nol, ac) / (4.0 * nov * nol) * Schlick(0.04.xxx, voh);
        pdf += lobes.PCc * ReflectionPdf(noh, nov, ac);
    }
    return f * nol;
}

bool SampleBsdf(Surface s, Lobes lobes, float3 v, inout uint rng, out float3 l, out float3 weight, out float pdf)
{
    float3 t, b;
    Basis(s.N, t, b);
    float3 vl = ToLocal(v, t, b, s.N);
    float u = Rand(rng), u1 = Rand(rng), u2 = Rand(rng);
    if (u < lobes.PDiff)
    {
        float r = sqrt(u1), phi = 2.0 * PI * u2;
        l = ToWorld(float3(r * cos(phi), r * sin(phi), sqrt(max(0.0, 1.0 - u1))), t, b, s.N);
    }
    else
    {
        float a = u < lobes.PDiff + lobes.PSpec ? s.Roughness * s.Roughness : s.CcRoughness * s.CcRoughness;
        float3 hl = SampleVndf(vl, a, u1, u2);
        l = ToWorld(reflect(-vl, hl), t, b, s.N);
    }

    float3 value = EvalBsdf(s, lobes, v, l, pdf);
    weight = pdf > 0.0 ? value / pdf : 0.0;
    return pdf > 0.0;
}

// Sample-only dielectric event (opacity < 1): exact Fresnel about a GGX visible normal. Returns false on absorption.
bool SampleDielectric(Surface s, float3 rayDir, inout uint rng, out float3 l, out float3 weight)
{
    float3 v = -rayDir;
    bool entering = dot(s.NgOut, v) > 0.0;
    float eta = entering ? 1.0 / s.Ior : s.Ior;
    float3 n = entering ? s.N : s.N;   // s.N is already on the incoming side
    float a = s.Roughness * s.Roughness;
    float3 t, b;
    Basis(n, t, b);
    float3 vl = ToLocal(v, t, b, n);
    float3 m = vl.z > 0.0 ? ToWorld(SampleVndf(vl, a, Rand(rng), Rand(rng)), t, b, n) : n;
    float cosI = dot(v, m);
    float f = FresnelDielectric(cosI, eta);
    weight = 1.0.xxx;
    if (Rand(rng) < f)
    {
        l = reflect(-v, m);
        if (dot(l, s.Ng) <= 0.0) return false;
    }
    else
    {
        float k = 1.0 - eta * eta * (1.0 - cosI * cosI);
        if (k < 0.0) return false;
        l = normalize(eta * -v + (eta * cosI - sqrt(k)) * m);
        if (dot(l, s.Ng) >= 0.0) return false;
    }

    float nov = max(dot(n, v), 1e-4);
    float nol = abs(dot(n, l));
    weight *= G2(nov, nol, a) / G1(nov, a);
    return true;
}

// ------------------------------------------------------------------ environment

float3 EnvDir(float3 worldDir) { return normalize(mul(float4(worldDir, 0), g_Rt.EnvFromWorld).xyz); }
float3 WorldDir(float3 envDir) { return normalize(mul(g_Rt.EnvFromWorld, float4(envDir, 0)).xyz); }

float2 DirToUv(float3 d)
{
    return float2((atan2(d.x, -d.z) + PI) / (2.0 * PI), acos(clamp(d.y, -1.0, 1.0)) / PI);
}

float3 UvToDir(float u, float v)
{
    float theta = v * PI;
    float phi = u * 2.0 * PI - PI;
    float st = sin(theta);
    return float3(st * sin(phi), cos(theta), -st * cos(phi));
}

uint2 EnvTexel(float2 uv) { return uint2(clamp((int)(uv.x * ENV_W), 0, ENV_W - 1), clamp((int)(uv.y * ENV_H), 0, ENV_H - 1)); }

float3 EnvLookup(float3 worldDir)
{
    uint2 p = EnvTexel(DirToUv(EnvDir(worldDir)));
    return g_Env[p.y * ENV_W + p.x].rgb;
}

float3 EnvBackground(float3 worldDir)
{
    float2 uv = DirToUv(EnvDir(worldDir));
    float x = uv.x * ENV_W - 0.5;
    float y = clamp(uv.y * ENV_H - 0.5, 0.0, ENV_H - 1.0);
    int x0 = (int)floor(x);
    int y0 = (int)y;
    float fx = x - x0, fy = y - y0;
    int y1 = min(y0 + 1, ENV_H - 1);
    x0 = ((x0 % ENV_W) + ENV_W) % ENV_W;
    int x1 = (x0 + 1) % ENV_W;
    float3 top = lerp(g_Env[y0 * ENV_W + x0].rgb, g_Env[y0 * ENV_W + x1].rgb, fx);
    float3 bottom = lerp(g_Env[y1 * ENV_W + x0].rgb, g_Env[y1 * ENV_W + x1].rgb, fx);
    return lerp(top, bottom, fy);
}

float EnvPdf(float3 worldDir)
{
    if (g_Rt.EnvTotal <= 0.0) return 0.0;
    float3 d = EnvDir(worldDir);
    float st = sqrt(max(1.0 - d.y * d.y, 0.0));
    if (st <= 1e-6) return 0.0;
    uint2 p = EnvTexel(DirToUv(d));
    uint row = ENV_H + 1 + p.y * (ENV_W + 1);
    float pdfUv = (g_EnvCdf[p.y + 1] - g_EnvCdf[p.y]) * ENV_H * (g_EnvCdf[row + p.x + 1] - g_EnvCdf[row + p.x]) * ENV_W;
    return pdfUv / (2.0 * PI * PI * st);
}

uint CdfSearch(uint offset, uint count, float u)
{
    uint lo = 0, hi = count - 1;
    [loop] while (lo < hi)
    {
        uint mid = (lo + hi + 1) >> 1;
        if (g_EnvCdf[offset + mid] <= u) lo = mid; else hi = mid - 1;
    }
    return lo;
}

float3 SampleEnv(float u1, float u2, out float3 radiance, out float pdf)
{
    uint j = CdfSearch(0, ENV_H, u1);
    float dv = (u1 - g_EnvCdf[j]) / max(g_EnvCdf[j + 1] - g_EnvCdf[j], 1e-12);
    uint row = ENV_H + 1 + j * (ENV_W + 1);
    uint i = CdfSearch(row, ENV_W, u2);
    float du = (u2 - g_EnvCdf[row + i]) / max(g_EnvCdf[row + i + 1] - g_EnvCdf[row + i], 1e-12);
    float u = (i + saturate(du)) / ENV_W;
    float v = (j + saturate(dv)) / ENV_H;
    float st = sin(v * PI);
    float pdfUv = (g_EnvCdf[j + 1] - g_EnvCdf[j]) * ENV_H * (g_EnvCdf[row + i + 1] - g_EnvCdf[row + i]) * ENV_W;
    pdf = st > 1e-6 ? pdfUv / (2.0 * PI * PI * st) : 0.0;
    radiance = g_Env[j * ENV_W + i].rgb;
    return WorldDir(UvToDir(u, v));
}

// ------------------------------------------------------------------ lights

float LightSelect() { return g_Rt.LightCount == 0 ? 0.0 : (1.0 - g_Rt.EnvSelect) / g_Rt.LightCount; }

// Samples light k from p: direction, distance, radiance and solid-angle pdf (< 0: delta direction).
bool SampleLight(uint k, float3 p, float u1, float u2, out float3 dir, out float dist, out float3 radiance, out float pdf)
{
    LightRecord light = g_Lights[k];
    uint kind = (uint)light.PositionType.w;
    radiance = light.Radiance.rgb;
    dist = 1e30;
    if (kind == 0u)
    {
        float cosMax = light.U.w;
        float3 axis = light.PositionType.xyz;
        if (cosMax >= 0.9999999)
        {
            dir = axis; pdf = -1.0;
            return true;
        }
        float solid = 2.0 * PI * (1.0 - cosMax);
        float c = 1.0 - u1 * (1.0 - cosMax);
        float sn = sqrt(max(0.0, 1.0 - c * c));
        float phi = 2.0 * PI * u2;
        float3 t, b;
        Basis(axis, t, b);
        dir = normalize(t * (sn * cos(phi)) + b * (sn * sin(phi)) + axis * c);
        radiance /= solid;
        pdf = 1.0 / solid;
        return true;
    }

    if (kind == 1u)
    {
        float3 c = light.PositionType.xyz;
        float r = light.U.w;
        float3 toC = c - p;
        float d2 = dot(toC, toC);
        if (d2 <= r * r * 1.0001)
        {
            return false;    // inside the light
        }
        float d = sqrt(d2);
        float3 axis = toC / d;
        float sin2 = r * r / d2;
        float oneMinusCos = sin2 / (1.0 + sqrt(max(1.0 - sin2, 0.0)));
        float cosT = 1.0 - u1 * oneMinusCos;
        float sinT = sqrt(max(0.0, 1.0 - cosT * cosT));
        float phi = 2.0 * PI * u2;
        float3 t, b;
        Basis(axis, t, b);
        dir = normalize(t * (sinT * cos(phi)) + b * (sinT * sin(phi)) + axis * cosT);
        float proj = dot(toC, dir);
        float disc = r * r - (d2 - proj * proj);
        dist = proj - sqrt(max(disc, 0.0));
        pdf = 1.0 / (2.0 * PI * oneMinusCos);
        return true;
    }

    float3 q;
    if (kind == 2u)
    {
        q = light.PositionType.xyz + light.U.xyz * (2.0 * u1 - 1.0) + light.V.xyz * (2.0 * u2 - 1.0);
    }
    else
    {
        float r = sqrt(u1), phi = 2.0 * PI * u2;
        q = light.PositionType.xyz + light.U.xyz * (r * cos(phi)) + light.V.xyz * (r * sin(phi));
    }
    float3 toQ = q - p;
    float dd = dot(toQ, toQ);
    dist = sqrt(dd);
    dir = toQ / max(dist, 1e-12);
    float cosL = -dot(dir, light.N.xyz);
    if (cosL <= 1e-6 || dist <= 1e-6) return false;
    pdf = dd / (light.N.w * cosL);
    return true;
}

// Nearest light hit along a ray (sphere, rect, disk): returns the light index or -1, with t, radiance and pdf.
int IntersectLights(float3 o, float3 d, float tMax, out float tHit, out float3 radiance, out float pdf)
{
    int best = -1;
    tHit = tMax;
    radiance = 0;
    pdf = 0;
    for (uint k = 0; k < g_Rt.LightCount; k++)
    {
        LightRecord light = g_Lights[k];
        uint kind = (uint)light.PositionType.w;
        if (kind == 0u) continue;
        float3 c = light.PositionType.xyz;
        if (kind == 1u)
        {
            float r = light.U.w;
            float3 oc = o - c;
            float bq = dot(oc, d);
            float cq = dot(oc, oc) - r * r;
            if (cq <= 0.0) continue;
            float disc = bq * bq - cq;
            if (disc < 0.0) continue;
            float t = -bq - sqrt(disc);
            if (t > 1e-4 && t < tHit)
            {
                float d2 = dot(oc, oc);
                float sin2 = r * r / d2;
                float oneMinusCos = sin2 / (1.0 + sqrt(max(1.0 - sin2, 0.0)));
                tHit = t; best = (int)k; radiance = light.Radiance.rgb; pdf = 1.0 / (2.0 * PI * oneMinusCos);
            }
            continue;
        }

        float denom = dot(d, light.N.xyz);
        if (denom >= -1e-8) continue;              // one-sided: the ray must face the emitting side
        float t = dot(c - o, light.N.xyz) / denom;
        if (t <= 1e-4 || t >= tHit) continue;
        float3 q = o + d * t - c;
        float su = dot(q, light.U.xyz) / dot(light.U.xyz, light.U.xyz);
        float sv = dot(q, light.V.xyz) / dot(light.V.xyz, light.V.xyz);
        bool inside = kind == 2u ? (abs(su) <= 1.0 && abs(sv) <= 1.0) : (su * su + sv * sv <= 1.0);
        if (!inside) continue;
        tHit = t; best = (int)k; radiance = light.Radiance.rgb; pdf = t * t / (light.N.w * -denom);
    }
    return best;
}

// Radiance of the distant lights whose cones contain a direction, with the summed (selection-weighted) pdf.
float3 DistantRadiance(float3 d, out float pdfSum)
{
    float3 sum = 0;
    pdfSum = 0;
    for (uint k = 0; k < g_Rt.LightCount; k++)
    {
        LightRecord light = g_Lights[k];
        if ((uint)light.PositionType.w != 0u || light.U.w >= 0.9999999) continue;
        if (dot(d, light.PositionType.xyz) >= light.U.w)
        {
            float solid = 2.0 * PI * (1.0 - light.U.w);
            sum += light.Radiance.rgb / solid;
            pdfSum += LightSelect() / solid;
        }
    }
    return sum;
}

float PowerHeuristic(float a, float b) { float a2 = a * a; return a2 / max(a2 + b * b, 1e-30); }

// ------------------------------------------------------------------ volumes (delta tracking)

float SampleGrid(VolumeRecord vol, float3 p)
{
    return g_Grids[NonUniformResourceIndex(vol.DensityGrid)].SampleLevel(s_Linear, p / vol.Dims.xyz, 0) * vol.Dims.w;
}

float3 SampleEmission(VolumeRecord vol, float3 p, float sigma)
{
    if (vol.Albedo.w > 0.5) return g_Grids[NonUniformResourceIndex(vol.EmissionGrid)].SampleLevel(s_Linear, p / vol.Dims.xyz, 0) * vol.Emission.rgb;
    return sigma * vol.Emission.rgb;
}

bool VolumeInterval(VolumeRecord vol, float3 o, float3 d, float tMax, out float3 io, out float3 id, out float t0, out float t1)
{
    io = mul(float4(o, 1.0), vol.IndexFromWorld).xyz;
    id = mul(float4(d, 0.0), vol.IndexFromWorld).xyz;
    float3 inv = 1.0 / id;
    float3 a = (0.0 - io) * inv;
    float3 b = (vol.Dims.xyz - io) * inv;
    float3 lo = min(a, b), hi = max(a, b);
    t0 = max(max(lo.x, lo.y), max(lo.z, 0.0));
    t1 = min(min(hi.x, hi.y), min(hi.z, tMax));
    return t1 > t0;
}

// First real collision before tMax over all volumes (competing delta-tracking processes); accumulates emission.
bool TrackVolumes(float3 o, float3 d, float tMax, inout uint rng, inout float3 radiance, float3 throughput, out float tCollision, out uint volumeIndex)
{
    tCollision = tMax;
    volumeIndex = 0;
    bool collided = false;
    for (uint k = 0; k < g_Rt.VolumeCount; k++)
    {
        VolumeRecord vol = g_Volumes[k];
        float majorant = vol.Emission.w;
        float3 io, id; float t0, t1;
        if (majorant <= 0.0 || !VolumeInterval(vol, o, d, tCollision, io, id, t0, t1)) continue;
        float t = t0;
        [loop] for (uint step = 0; step < 1024u; step++)
        {
            t -= log(1.0 - Rand(rng)) / majorant;
            if (t >= t1) break;
            float3 p = io + id * t;
            float sigma = SampleGrid(vol, p);
            radiance += throughput * SampleEmission(vol, p, sigma) / majorant;
            if (Rand(rng) * majorant < sigma)
            {
                tCollision = t; volumeIndex = k; collided = true;
                break;
            }
        }
    }
    return collided;
}

// Ratio-tracking transmittance through every volume up to tMax.
float VolumeTransmittance(float3 o, float3 d, float tMax, inout uint rng)
{
    float tr = 1.0;
    for (uint k = 0; k < g_Rt.VolumeCount && tr > 0.0; k++)
    {
        VolumeRecord vol = g_Volumes[k];
        float majorant = vol.Emission.w;
        float3 io, id; float t0, t1;
        if (majorant <= 0.0 || !VolumeInterval(vol, o, d, tMax, io, id, t0, t1)) continue;
        float t = t0;
        [loop] for (uint step = 0; step < 256u; step++)
        {
            t -= log(1.0 - Rand(rng)) / majorant;
            if (t >= t1) break;
            tr *= 1.0 - saturate(SampleGrid(vol, io + id * t) / majorant);
            if (tr < 1e-3) { tr = 0.0; break; }
        }
    }
    return tr;
}

// ------------------------------------------------------------------ ray queries

struct Hit { bool Found; float T; uint Instance; uint Geometry; uint Primitive; float2 Bary; float3x4 ObjectToWorld; float3x4 WorldToObject; };

// Closest hit; cutout holes are skipped, and with skipTransmissive surfaces with opacity < 1 too (primary depth).
Hit TraceClosest(float3 o, float3 d, float tMax, bool skipTransmissive)
{
    RayDesc ray;
    ray.Origin = o; ray.Direction = d; ray.TMin = 0.0; ray.TMax = tMax;
    RayQuery<RAY_FLAG_NONE> q;
    q.TraceRayInline(g_Scene, RAY_FLAG_NONE, 0xFF, ray);
    [loop] while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            float transmit;
            uint kind = CandidateKind(q.CandidateInstanceID(), q.CandidateGeometryIndex(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), transmit);
            if (kind == 0u || (kind == 2u && !skipTransmissive)) q.CommitNonOpaqueTriangleHit();
        }
    }

    Hit h;
    h.Found = q.CommittedStatus() == COMMITTED_TRIANGLE_HIT;
    h.T = h.Found ? q.CommittedRayT() : tMax;
    h.Instance = h.Found ? q.CommittedInstanceID() : 0;
    h.Geometry = h.Found ? q.CommittedGeometryIndex() : 0;
    h.Primitive = h.Found ? q.CommittedPrimitiveIndex() : 0;
    h.Bary = h.Found ? q.CommittedTriangleBarycentrics() : 0;
    h.ObjectToWorld = q.CommittedObjectToWorld3x4();
    h.WorldToObject = q.CommittedWorldToObject3x4();
    return h;
}

// Visibility along a segment: 0 when blocked, otherwise the product of straight (ior 1) transmissions and volumes.
float Visibility(float3 o, float3 d, float tMax, inout uint rng)
{
    if (g_Rt.Background.w >= 0.0)
    {
        // Shadow Distance: occluders further than the (stochastically softened) range do not shadow.
        tMax = min(tMax, g_Rt.Background.w * (0.75 + 0.25 * Rand(rng)));
    }
    if (tMax <= 0.0) return 1.0;

    RayDesc ray;
    ray.Origin = o; ray.Direction = d; ray.TMin = 0.0; ray.TMax = tMax;
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH> q;
    q.TraceRayInline(g_Scene, RAY_FLAG_NONE, 0xFF, ray);
    float transmit = 1.0;
    [loop] while (q.Proceed())
    {
        if (q.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
        {
            float t;
            uint kind = CandidateKind(q.CandidateInstanceID(), q.CandidateGeometryIndex(), q.CandidatePrimitiveIndex(), q.CandidateTriangleBarycentrics(), t);
            if (kind == 1u) continue;
            PartRecord part = g_Parts[g_Instances[q.CandidateInstanceID()].PartBase + q.CandidateGeometryIndex()];
            if (kind == 2u && g_Materials[part.Material].Specular.w <= 1.0001)
            {
                transmit *= t;
                continue;
            }
            q.CommitNonOpaqueTriangleHit();
            q.Abort();
        }
    }

    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT) return 0.0;
    return transmit * VolumeTransmittance(o, d, tMax, rng);
}

// ------------------------------------------------------------------ next-event estimation

// Light (or environment) sample from a surface (isSurface) or a volume vertex; returns the MIS-weighted contribution.
// The environment and the soft distant lights form one "sky" emitter sampled by a mixture (environment CDF with
// probability EnvSelect, each distant cone with LightSelect); area lights are separate strategies; delta lights skip MIS.
float3 SampleDirect(float3 p, float3 offsetNormal, bool isSurface, Surface s, Lobes lobes, float3 v, inout uint rng)
{
    if (g_Rt.EnvSelect <= 0.0 && g_Rt.LightCount == 0) return 0.0;
    float u = Rand(rng), u1 = Rand(rng), u2 = Rand(rng);
    float3 dir, radiance;
    float dist = 1e30, lightPdf = 0.0;
    bool delta = false, sky = false;
    if (u < g_Rt.EnvSelect)
    {
        float envPdf;
        dir = SampleEnv(u1, u2, radiance, envPdf);
        if (envPdf <= 0.0) return 0.0;
        sky = true;
    }
    else
    {
        uint k = min((uint)((u - g_Rt.EnvSelect) / (1.0 - g_Rt.EnvSelect) * g_Rt.LightCount), g_Rt.LightCount - 1);
        float pdf;
        if (!SampleLight(k, p, u1, u2, dir, dist, radiance, pdf)) return 0.0;
        if (pdf < 0.0) delta = true;
        else if ((uint)g_Lights[k].PositionType.w == 0u) sky = true;
        else lightPdf = pdf * LightSelect();
    }

    if (sky)
    {
        float pdfDistant;
        radiance = EnvLookup(dir) + DistantRadiance(dir, pdfDistant);
        lightPdf = EnvPdf(dir) * g_Rt.EnvSelect + pdfDistant;
        if (lightPdf <= 0.0) return 0.0;
    }

    float bsdfPdf;
    float3 f;
    if (isSurface)
    {
        f = EvalBsdf(s, lobes, v, dir, bsdfPdf);
    }
    else
    {
        f = (1.0 / (4.0 * PI)).xxx;
        bsdfPdf = 1.0 / (4.0 * PI);
    }
    if (all(f <= 0.0)) return 0.0;

    float side = isSurface ? (dot(dir, offsetNormal) >= 0.0 ? 1.0 : -1.0) : 0.0;
    float3 origin = p + offsetNormal * side * 1e-3 * (1.0 + length(p) * 1e-3);
    float vis = Visibility(origin, dir, dist * 0.9999, rng);
    if (vis <= 0.0) return 0.0;
    if (delta) return f * radiance * vis / LightSelect();
    return f * radiance * vis * PowerHeuristic(lightPdf, bsdfPdf) / lightPdf;
}

// ------------------------------------------------------------------ path

float4 TracePath(float3 origin, float3 dir, inout uint rng)
{
    float3 radiance = 0;
    float3 throughput = 1.0;
    float alpha = 0.0;
    bool transparentBg = (g_Rt.Flags & FLAG_TRANSPARENT_BACKGROUND) != 0;
    bool specularChain = true;      // only pass-through / delta events so far (camera-visible background)
    bool lastDelta = true;
    float lastPdf = 0.0;
    uint depth = 0;
    [loop] for (uint iteration = 0; iteration < 64u; iteration++)
    {
        Hit hit = TraceClosest(origin, dir, 1e30, false);
        float tSurface = hit.T;

        // Volumes in front of the surface.
        float tVolume; uint volumeIndex;
        if (g_Rt.VolumeCount > 0 && TrackVolumes(origin, dir, tSurface, rng, radiance, throughput, tVolume, volumeIndex))
        {
            alpha = 1.0;
            specularChain = false;
            if (depth >= g_Rt.MaxBounces) break;
            VolumeRecord vol = g_Volumes[volumeIndex];
            throughput *= vol.Albedo.rgb;
            float3 p = origin + dir * tVolume;
            Surface none = (Surface)0;
            Lobes noLobes = (Lobes)0;
            radiance += throughput * SampleDirect(p, 0.0, false, none, noLobes, -dir, rng);
            float z = 1.0 - 2.0 * Rand(rng), phi = 2.0 * PI * Rand(rng), r = sqrt(max(0.0, 1.0 - z * z));
            origin = p;
            dir = float3(r * cos(phi), r * sin(phi), z);
            lastDelta = false;
            lastPdf = 1.0 / (4.0 * PI);
            depth++;
        }
        else
        {
            // Emitters in front of the surface (not visible to camera rays).
            float tLight, lightPdf; float3 lightRadiance;
            int light = depth > 0 || !specularChain ? IntersectLights(origin, dir, tSurface, tLight, lightRadiance, lightPdf) : -1;
            if (light >= 0)
            {
                float w = lastDelta ? 1.0 : PowerHeuristic(lastPdf, lightPdf * LightSelect());
                radiance += throughput * lightRadiance * w;
                alpha = 1.0;
                break;
            }

            if (!hit.Found)
            {
                if (specularChain)
                {
                    if (!transparentBg) { radiance += throughput * EnvBackground(dir) * g_Rt.Background.rgb; alpha = 1.0; }
                }
                else
                {
                    float pdfDistant;
                    float3 le = EnvLookup(dir) + DistantRadiance(dir, pdfDistant);
                    float envPdf = EnvPdf(dir) * g_Rt.EnvSelect + pdfDistant;
                    float w = lastDelta ? 1.0 : PowerHeuristic(lastPdf, envPdf);
                    radiance += throughput * le * w;
                    alpha = 1.0;
                }
                break;
            }

            PartRecord part;
            Surface s = LoadSurface(hit.Instance, hit.Geometry, hit.Primitive, hit.Bary, hit.ObjectToWorld, hit.WorldToObject, dir, part);
            if (s.Opacity < 1.0 && Rand(rng) >= s.Opacity)
            {
                // Transmission event (opacity < 1): refraction by ior, straight through when ior = 1.
                float3 l, weight;
                bool straight = s.Ior <= 1.0001;
                if (!SampleDielectric(s, dir, rng, l, weight)) break;
                if (!straight) { specularChain = false; alpha = 1.0; }
                throughput *= weight;
                origin = s.P + s.Ng * (dot(l, s.Ng) >= 0.0 ? 1.0 : -1.0) * 1e-3 * (1.0 + length(s.P) * 1e-3);
                dir = l;
                if (!straight)
                {
                    // Shadow rays stop at refracting surfaces, so emitters seen through them are not double counted.
                    lastDelta = true;
                    depth++;
                    if (depth > g_Rt.MaxBounces) break;
                }
                // A straight pass-through keeps the previous vertex's MIS state (shadow rays transmit through it).
                continue;
            }

            alpha = 1.0;
            specularChain = false;
            radiance += throughput * s.Emissive;
            if (depth >= g_Rt.MaxBounces) break;
            float3 v = -dir;
            float nov = max(dot(s.N, v), 1e-4);
            Lobes lobes = ComputeLobes(s, nov);
            radiance += throughput * SampleDirect(s.P, s.Ng, true, s, lobes, v, rng);

            float3 l, weight; float pdf;
            if (!SampleBsdf(s, lobes, v, rng, l, weight, pdf)) break;
            throughput *= weight;
            origin = s.P + s.Ng * 1e-3 * (1.0 + length(s.P) * 1e-3);
            dir = l;
            lastDelta = false;
            lastPdf = pdf;
            depth++;
        }

        if (depth >= 3)
        {
            float q = clamp(max(throughput.r, max(throughput.g, throughput.b)), 0.05, 0.95);
            if (Rand(rng) >= q) break;
            throughput /= q;
        }
        if (!all(isfinite(throughput))) break;
    }

    if (!all(isfinite(radiance))) radiance = 0;
    return float4(radiance, alpha);
}

float3 PixelDirection(float2 pixel)
{
    float2 ndc = float2(pixel.x / g_Rt.Width * 2.0 - 1.0, 1.0 - pixel.y / g_Rt.Height * 2.0);
    return normalize(mul(float3(ndc, 1.0), (float3x3)g_Rt.RayFromNdc));
}

[RootSignature(RTRS)]
[numthreads(8, 8, 1)]
void CSPathTrace(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Rt.Width || id.y >= g_Rt.Height) return;
    uint index = id.y * g_Rt.Width + id.x;
    float4 sum = 0;
    for (uint s = 0; s < g_Rt.SamplesPerDispatch; s++)
    {
        uint rng = PcgHash(index ^ PcgHash(g_Rt.SampleBase + s + 0x9E3779B9u + asuint(g_Rt.Seed)));
        float2 jitter = float2(Rand(rng), Rand(rng));
        float3 dir = PixelDirection(float2(id.xy) + jitter);
        sum += TracePath(g_Rt.CameraPos.xyz, dir, rng);
    }

    bool reset = (g_Rt.Flags & FLAG_RESET) != 0;
    g_Accum[index] = reset ? sum : g_Accum[index] + sum;

    if ((g_Rt.Flags & FLAG_WRITE_DEPTH) != 0)
    {
        float3 dir = PixelDirection(float2(id.xy) + 0.5);
        Hit hit = TraceClosest(g_Rt.CameraPos.xyz, dir, 1e30, true);
        float depth = 0.0;
        if (hit.Found)
        {
            float4 clip = mul(float4(g_Rt.CameraPos.xyz + dir * hit.T, 1.0), g_Rt.ViewProj);
            depth = saturate(clip.z / clip.w);
        }
        g_Depth[index] = depth;
    }
}
""";

    /// <summary>The composite pass (forward renderer root signature): accumulated radiance and primary-hit depth.</summary>
    public const string Composite = """
struct CompositeConstants { uint Width; float InvSamples; uint Pad0; uint Pad1; };
ConstantBuffer<CompositeConstants> g_Composite : register(b0);
StructuredBuffer<float4> g_Accum : register(t0, space2);
StructuredBuffer<float> g_TraceDepth : register(t1, space2);

struct VSOut { float4 Position : SV_Position; };

VSOut VSComposite(uint id : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

struct PSOut { float4 Color : SV_Target; float Depth : SV_Depth; };

PSOut PSComposite(VSOut i)
{
    uint2 p = uint2(i.Position.xy);
    uint index = p.y * g_Composite.Width + p.x;
    PSOut o;
    float4 c = g_Accum[index] * g_Composite.InvSamples;
    o.Color = float4(max(c.rgb, 0.0), saturate(c.a));
    o.Depth = g_TraceDepth[index];
    return o;
}
""";
}
