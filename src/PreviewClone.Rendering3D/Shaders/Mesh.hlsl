// Mesh passes: forward PBR (UsdPreviewSurface parity), cascaded shadow depth, ID buffer, depth-only.

#define TEX_BASE 0
#define TEX_EMISSIVE 1
#define TEX_ROUGHNESS 2
#define TEX_METAL_SPECULAR 3   // metalness, or the specular colour in the specular workflow
#define TEX_OPACITY 4
#define TEX_NORMAL 5
#define TEX_OCCLUSION 6

#define BLEND_OPAQUE 0u
#define BLEND_CUTOUT 1u
#define BLEND_TRANSPARENT 2u

#define DRAW_DOUBLE_SIDED 1u
#define DRAW_MIRRORED 2u
#define DRAW_VERTEX_COLOR 4u

#define MAT_SPECULAR_WORKFLOW 1u

// Channel index of each scalar slot in MaterialConstants.Info.w (MaterialSlots.PackChannels).
#define CHANNEL_ROUGHNESS 0u
#define CHANNEL_METALLIC 4u
#define CHANNEL_OPACITY 8u
#define CHANNEL_OCCLUSION 12u

#define MAT_EXPAND_NORMAL 4u

struct DrawConstants
{
    row_major float4x4 World;
    uint DrawId;
    uint Flags;
    uint Cascade;
    uint Pad0;
};

struct MaterialTexture
{
    float4 Scale;
    float4 Bias;
    float4 Row0;     // m11, m12, m21, m22 of the UsdTransform2d (Matrix3x2)
    float4 Row1;     // m31, m32, wrap s, wrap t
    float4 Fallback;
};

struct MaterialConstants
{
    float4 BaseColor;   // rgb, opacity
    float4 Emissive;    // rgb, opacity threshold
    float4 Specular;    // rgb, ior
    float4 Params;      // metallic, roughness, clearcoat, clearcoat roughness
    uint4 Info;         // x = texture mask, y = flags, z = blend mode, w = scalar channels (4 bits each)
    MaterialTexture Tex[7];
};

struct InstanceData
{
    row_major float4x4 M;
};

struct LightData
{
    float4 PositionType;   // xyz position, w = type (0 distant, 1 point-like, 2 one-sided area)
    float4 Direction;      // xyz direction the light shines along, w = radius
    float4 Color;          // rgb intensity (irradiance for distant lights), w = 1 when shadowed
    float4 Params;         // unused
};

ConstantBuffer<DrawConstants> g_Draw : register(b0);
ConstantBuffer<MaterialConstants> g_Material : register(b2);
TextureCube g_EnvSpecular : register(t0);
Texture2D<float2> g_BrdfLut : register(t1);
Texture2DArray<float> g_ShadowMap : register(t2);
Texture2D g_MatTex[7] : register(t0, space1);
StructuredBuffer<InstanceData> g_Instances : register(t0, space2);
StructuredBuffer<LightData> g_Lights : register(t1, space2);
StructuredBuffer<float4> g_Sh : register(t2, space2);

struct VSIn
{
    float3 Position : POSITION;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float4 Tangent : TANGENT;
    float4 Color : COLOR0;
    uint Instance : SV_InstanceID;
};

struct VSOut
{
    float4 Position : SV_Position;
    float3 WorldPos : WORLDPOS;
    float3 Normal : NORMAL;
    float2 Uv : TEXCOORD0;
    float4 Tangent : TANGENT;
    float4 Color : COLOR0;
    float ViewDepth : VIEWDEPTH;
};

float4x4 WorldMatrix(uint instance)
{
    return mul(g_Instances[instance].M, g_Draw.World);
}

[RootSignature(RS)]
VSOut VSMain(VSIn v)
{
    float4x4 world = WorldMatrix(v.Instance);
    float4 wp = mul(float4(v.Position, 1), world);
    float3x3 m = (float3x3)world;
    float det = dot(m[0], cross(m[1], m[2]));
    float3x3 cof = float3x3(cross(m[1], m[2]), cross(m[2], m[0]), cross(m[0], m[1]));
    float s = det < 0 ? -1.0 : 1.0;
    VSOut o;
    o.Position = mul(wp, g_Frame.ViewProj);
    o.WorldPos = wp.xyz;
    o.Normal = mul(v.Normal, cof) * s;
    o.Tangent = float4(mul(v.Tangent.xyz, m), v.Tangent.w * s);
    o.Uv = v.Uv;
    o.Color = v.Color;
    o.ViewDepth = dot(wp.xyz - g_Frame.CameraPos.xyz, g_Frame.CameraForward.xyz);
    return o;
}

[RootSignature(RS)]
float4 VSShadow(VSIn v) : SV_Position
{
    float4 wp = mul(float4(v.Position, 1), WorldMatrix(v.Instance));
    return mul(wp, g_Frame.ShadowViewProj[g_Draw.Cascade]);
}

struct ShadowCutoutOut
{
    float4 Position : SV_Position;
    float2 Uv : TEXCOORD0;
};

[RootSignature(RS)]
ShadowCutoutOut VSShadowCutout(VSIn v)
{
    ShadowCutoutOut o;
    float4 wp = mul(float4(v.Position, 1), WorldMatrix(v.Instance));
    o.Position = mul(wp, g_Frame.ShadowViewProj[g_Draw.Cascade]);
    o.Uv = v.Uv;
    return o;
}

float WrapCoordinate(float x, uint mode)
{
    if (mode == 2u) return saturate(x);                       // clamp
    if (mode == 4u) { float m = frac(x * 0.5) * 2.0; return m > 1.0 ? 2.0 - m : m; } // mirror
    if (mode == 1u) return x;                                 // black: fallback outside [0, 1]
    return frac(x);                                           // repeat (and metadata default)
}

// UsdUVTexture: st -> UsdTransform2d -> wrap -> sample (USD st has v up; D3D textures have v down) -> scale/bias.
float4 SampleMaterial(Texture2D tex, MaterialTexture t, float2 st)
{
    float2 uv = float2(st.x * t.Row0.x + st.y * t.Row0.z + t.Row1.x, st.x * t.Row0.y + st.y * t.Row0.w + t.Row1.y);
    float2 tc = float2(uv.x, 1.0 - uv.y);
    float2 dx = ddx(tc);
    float2 dy = ddy(tc);
    uint ws = (uint)t.Row1.z;
    uint wt = (uint)t.Row1.w;
    bool outside = (ws == 1u && (tc.x < 0.0 || tc.x > 1.0)) || (wt == 1u && (tc.y < 0.0 || tc.y > 1.0));
    float4 value = tex.SampleGrad(s_Aniso, float2(WrapCoordinate(tc.x, ws), WrapCoordinate(tc.y, wt)), dx, dy);
    if (outside) value = t.Fallback;
    return value * t.Scale + t.Bias;
}

bool HasTexture(uint slot)
{
    return (g_Material.Info.x & (1u << slot)) != 0;
}

float SelectChannel(float4 value, uint shift)
{
    return value[(g_Material.Info.w >> shift) & 3u];
}

float3 BaseColor(float2 uv, float4 vertexColor)
{
    float3 c = g_Material.BaseColor.rgb;
    if ((g_Draw.Flags & DRAW_VERTEX_COLOR) != 0) c = vertexColor.rgb;
    if (HasTexture(TEX_BASE)) c = SampleMaterial(g_MatTex[TEX_BASE], g_Material.Tex[TEX_BASE], uv).rgb;
    return max(c, 0);
}

float Opacity(float2 uv, float4 vertexColor)
{
    float o = g_Material.BaseColor.a;
    if ((g_Draw.Flags & DRAW_VERTEX_COLOR) != 0) o *= vertexColor.a;
    if (HasTexture(TEX_OPACITY))
    {
        o = SelectChannel(SampleMaterial(g_MatTex[TEX_OPACITY], g_Material.Tex[TEX_OPACITY], uv), CHANNEL_OPACITY);
    }
    return saturate(o);
}

void AlphaTest(float2 uv, float4 vertexColor)
{
    if (g_Material.Info.z == BLEND_CUTOUT && Opacity(uv, vertexColor) < g_Material.Emissive.w) discard;
}

[RootSignature(RS)]
void PSShadowCutout(ShadowCutoutOut i)
{
    AlphaTest(i.Uv, float4(1, 1, 1, 1));
}

float3 FacingNormal(VSOut i, bool front)
{
    float3 n = normalize(i.Normal);
    bool mirrored = (g_Draw.Flags & DRAW_MIRRORED) != 0;
    if ((g_Draw.Flags & DRAW_DOUBLE_SIDED) != 0 && (front == mirrored)) n = -n;
    return n;
}

struct Surface
{
    float3 Diffuse;
    float3 F0;
    float Alpha;       // GGX alpha = roughness^2
    float Roughness;
    float3 Emissive;
    float Opacity;
    float Occlusion;
    float3 N;
    float Clearcoat;
    float ClearcoatAlpha;
};

Surface EvaluateSurface(VSOut i, bool front)
{
    Surface s;
    float2 uv = i.Uv;
    float3 base = BaseColor(uv, i.Color);
    s.Opacity = Opacity(uv, i.Color);
    float metallic = g_Material.Params.x;
    float roughness = g_Material.Params.y;
    if (HasTexture(TEX_ROUGHNESS))
        roughness = SelectChannel(SampleMaterial(g_MatTex[TEX_ROUGHNESS], g_Material.Tex[TEX_ROUGHNESS], uv), CHANNEL_ROUGHNESS);

    float ior = max(g_Material.Specular.w, 1.0);
    float f0Dielectric = pow((1.0 - ior) / (1.0 + ior), 2.0);
    if ((g_Material.Info.y & MAT_SPECULAR_WORKFLOW) != 0)
    {
        float3 spec = g_Material.Specular.rgb;
        if (HasTexture(TEX_METAL_SPECULAR)) spec = SampleMaterial(g_MatTex[TEX_METAL_SPECULAR], g_Material.Tex[TEX_METAL_SPECULAR], uv).rgb;
        s.F0 = saturate(spec);
        s.Diffuse = base;
    }
    else
    {
        if (HasTexture(TEX_METAL_SPECULAR))
            metallic = SelectChannel(SampleMaterial(g_MatTex[TEX_METAL_SPECULAR], g_Material.Tex[TEX_METAL_SPECULAR], uv), CHANNEL_METALLIC);
        metallic = saturate(metallic);
        s.F0 = lerp(f0Dielectric.xxx, base, metallic);
        s.Diffuse = base * (1.0 - metallic);
    }

    s.Roughness = clamp(roughness, 0.03, 1.0);
    s.Alpha = s.Roughness * s.Roughness;
    s.Emissive = g_Material.Emissive.rgb;
    if (HasTexture(TEX_EMISSIVE)) s.Emissive = SampleMaterial(g_MatTex[TEX_EMISSIVE], g_Material.Tex[TEX_EMISSIVE], uv).rgb;
    s.Occlusion = HasTexture(TEX_OCCLUSION) ? saturate(SelectChannel(SampleMaterial(g_MatTex[TEX_OCCLUSION], g_Material.Tex[TEX_OCCLUSION], uv), CHANNEL_OCCLUSION)) : 1.0;

    float3 n = FacingNormal(i, front);
    if (HasTexture(TEX_NORMAL) && dot(i.Tangent.xyz, i.Tangent.xyz) > 1e-12)
    {
        float3 tn = SampleMaterial(g_MatTex[TEX_NORMAL], g_Material.Tex[TEX_NORMAL], uv).xyz;
        if ((g_Material.Info.y & MAT_EXPAND_NORMAL) != 0) tn = tn * 2.0 - 1.0;
        float3 t = normalize(i.Tangent.xyz - n * dot(n, i.Tangent.xyz));
        float3 b = cross(n, t) * (i.Tangent.w < 0 ? -1.0 : 1.0);
        float3 mapped = normalize(tn.x * t + tn.y * b + max(tn.z, 1e-3) * n);
        if (all(isfinite(mapped))) n = mapped;
    }

    s.N = n;
    s.Clearcoat = saturate(g_Material.Params.z);
    float ccr = clamp(g_Material.Params.w, 0.03, 1.0);
    s.ClearcoatAlpha = ccr * ccr;
    return s;
}

float D_Ggx(float noh, float a)
{
    float a2 = a * a;
    float d = noh * noh * (a2 - 1.0) + 1.0;
    return a2 / (PI * d * d);
}

float V_SmithCorrelated(float nov, float nol, float a)
{
    float a2 = a * a;
    float gv = nol * sqrt(nov * nov * (1.0 - a2) + a2);
    float gl = nov * sqrt(nol * nol * (1.0 - a2) + a2);
    return 0.5 / max(gv + gl, 1e-6);
}

float3 F_Schlick(float3 f0, float c)
{
    return f0 + (1.0 - f0) * pow(saturate(1.0 - c), 5.0);
}

float3 F_SchlickRoughness(float3 f0, float c, float roughness)
{
    return f0 + (max((1.0 - roughness).xxx, f0) - f0) * pow(saturate(1.0 - c), 5.0);
}

float ShadowFactor(float3 worldPos, float3 n, float viewDepth)
{
    if ((g_Frame.Counts.y & FLAG_SHADOWS) == 0) return 1.0;
    uint cascade = viewDepth < g_Frame.ShadowSplits.x ? 0u : (viewDepth < g_Frame.ShadowSplits.y ? 1u : (viewDepth < g_Frame.ShadowSplits.z ? 2u : 3u));
    if (cascade > 2u) return 1.0;
    float texel = g_Frame.ShadowSplits.w;
    float4 c = mul(float4(worldPos, 1), g_Frame.ShadowViewProj[cascade]);
    float3 p = c.xyz / c.w;
    float2 uv = float2(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5);
    if (any(uv < 0.0) || any(uv > 1.0) || p.z > 1.0) return 1.0;
    float bias = 0.0015 * (1.0 + cascade);
    float sum = 0;
    [unroll] for (int y = -1; y <= 1; y++)
    {
        [unroll] for (int x = -1; x <= 1; x++)
        {
            sum += g_ShadowMap.SampleCmpLevelZero(s_Shadow, float3(uv + float2(x, y) * texel, cascade), p.z - bias);
        }
    }
    return sum / 9.0;
}

float3 Irradiance(float3 n)
{
    float b[9];
    ShBasis(EnvDirection(n), b);
    float3 e = 0;
    [unroll] for (int k = 0; k < 9; k++) e += g_Sh[k].rgb * b[k];
    return max(e, 0) + g_Frame.Ambient.rgb;
}

float3 PrefilteredSpecular(float3 r, float roughness)
{
    float mips = max(g_Frame.Ambient.w - 1.0, 0.0);
    return g_EnvSpecular.SampleLevel(s_Linear, EnvDirection(r), roughness * mips).rgb + g_Frame.Ambient.rgb;
}

struct Lit
{
    float3 Diffuse;
    float3 Specular;
};

Lit Shade(Surface s, float3 worldPos, float viewDepth)
{
    Lit lit;
    lit.Diffuse = 0;
    lit.Specular = 0;
    float3 v = normalize(g_Frame.CameraPos.xyz - worldPos);
    float3 n = s.N;
    float nov = max(dot(n, v), 1e-4);
    float3 ccFresnel = F_Schlick(0.04.xxx, nov) * s.Clearcoat;
    float ccAttenuation = 1.0 - ccFresnel.x;

    for (uint li = 0; li < g_Frame.Counts.x; li++)
    {
        LightData light = g_Lights[li];
        float3 l;
        float3 radiance;
        uint type = (uint)light.PositionType.w;
        if (type == 0u)
        {
            l = -light.Direction.xyz;
            radiance = light.Color.rgb;
        }
        else
        {
            float3 toLight = light.PositionType.xyz - worldPos;
            float d2 = dot(toLight, toLight);
            l = toLight * rsqrt(max(d2, 1e-12));
            float r = light.Direction.w;
            radiance = light.Color.rgb / max(d2 + r * r, 1e-8);
            if (type == 2u) radiance *= saturate(dot(light.Direction.xyz, -l));
        }

        float nol = dot(n, l);
        if (nol <= 0.0) continue;
        if (light.Color.w > 0.5) radiance *= ShadowFactor(worldPos, n, viewDepth);
        float3 h = normalize(v + l);
        float noh = saturate(dot(n, h));
        float voh = saturate(dot(v, h));
        float3 f = F_Schlick(s.F0, voh);
        float3 spec = D_Ggx(noh, s.Alpha) * V_SmithCorrelated(nov, nol, s.Alpha) * f;
        float3 diff = (1.0 - f) * s.Diffuse / PI;
        float3 cc = s.Clearcoat * D_Ggx(noh, s.ClearcoatAlpha) * V_SmithCorrelated(nov, nol, s.ClearcoatAlpha) * F_Schlick(0.04.xxx, voh);
        lit.Diffuse += diff * radiance * nol * ccAttenuation;
        lit.Specular += (spec * ccAttenuation + cc) * radiance * nol;
    }

    float2 brdf = g_BrdfLut.SampleLevel(s_Linear, float2(nov, s.Roughness), 0);
    float3 fr = F_SchlickRoughness(s.F0, nov, s.Roughness);
    float3 r = reflect(-v, n);
    lit.Diffuse += (1.0 - fr) * s.Diffuse * Irradiance(n) * s.Occlusion * ccAttenuation;
    lit.Specular += PrefilteredSpecular(r, s.Roughness) * (s.F0 * brdf.x + brdf.y) * s.Occlusion * ccAttenuation;
    if (s.Clearcoat > 0.0)
    {
        float2 ccBrdf = g_BrdfLut.SampleLevel(s_Linear, float2(nov, sqrt(s.ClearcoatAlpha)), 0);
        lit.Specular += s.Clearcoat * PrefilteredSpecular(r, sqrt(s.ClearcoatAlpha)) * (0.04 * ccBrdf.x + ccBrdf.y) * s.Occlusion;
    }

    return lit;
}

[RootSignature(RS)]
float4 PSMain(VSOut i, bool front : SV_IsFrontFace) : SV_Target
{
    Surface s = EvaluateSurface(i, front);
    uint blend = g_Material.Info.z;
    if (blend == BLEND_CUTOUT && s.Opacity < g_Material.Emissive.w) discard;
    Lit lit = Shade(s, i.WorldPos, i.ViewDepth);
    if (blend == BLEND_TRANSPARENT)
    {
        return float4((lit.Diffuse + s.Emissive) * s.Opacity + lit.Specular, s.Opacity);
    }

    return float4(lit.Diffuse + lit.Specular + s.Emissive, 1.0);
}

struct IdOut
{
    uint Id : SV_Target0;
    float4 NormalDepth : SV_Target1;
};

[RootSignature(RS)]
IdOut PSId(VSOut i, bool front : SV_IsFrontFace)
{
    uint blend = g_Material.Info.z;
    if (blend != BLEND_OPAQUE)
    {
        float o = Opacity(i.Uv, i.Color);
        if ((blend == BLEND_CUTOUT && o < g_Material.Emissive.w) || (blend == BLEND_TRANSPARENT && o < 0.02)) discard;
    }

    IdOut o;
    o.Id = g_Draw.DrawId;
    o.NormalDepth = float4(FacingNormal(i, front), i.ViewDepth);
    return o;
}

[RootSignature(RS)]
void PSDepthCutout(VSOut i)
{
    AlphaTest(i.Uv, i.Color);
}
