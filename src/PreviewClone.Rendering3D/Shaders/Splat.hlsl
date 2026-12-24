// 3D Gaussian splats: per-splat projection (EWA covariance, conic, radius, SH colour, culling, sort key) and the
// instanced elliptical-quad draw (colour pass and ID pass). Mirrors SplatMath (Core) exactly.

struct SplatData
{
    float3 Position;
    float Opacity;
    float3 CovA;   // xx, xy, xz (prim-local covariance)
    float3 CovB;   // yy, yz, zz
};

struct Projected
{
    float2 Center;       // pixels, top-left origin
    float DepthNdc;      // reverse-Z NDC depth of the centre
    float Radius;        // pixels (0 = culled)
    float4 ConicOpacity; // conic a, b, c and opacity
    float4 Color;        // rgb, w = asfloat(prim id)
};

struct ProjectConstants
{
    row_major float4x4 World;
    float4 LocalFromWorld0;
    float4 LocalFromWorld1;
    float4 LocalFromWorld2;
    uint Count;
    uint Offset;
    uint ShDegree;
    uint ShStride;   // halfs per splat (even)
};

struct DrawConstants
{
    uint Count;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

#ifdef SPLAT_PROJECT
ConstantBuffer<ProjectConstants> g_Project : register(b0);
StructuredBuffer<SplatData> g_Splats : register(t0, space2);
ByteAddressBuffer g_ShHalfs : register(t1, space2);
RWStructuredBuffer<uint> g_Keys : register(u0, space1);
RWStructuredBuffer<uint> g_Values : register(u1, space1);
RWStructuredBuffer<Projected> g_ProjectedOut : register(u2, space1);

static const float C1 = 0.4886025119029199;
static const float C2[5] = { 1.0925484305920792, -1.0925484305920792, 0.31539156525252005, -1.0925484305920792, 0.5462742152960396 };
static const float C3[7] = { -0.5900435899266435, 2.890611442640554, -0.4570457994644658, 0.3731763325901154, -0.4570457994644658, 1.445305721320277, -0.5900435899266435 };

float ShHalf(uint index)
{
    uint byteOffset = index * 2;
    uint word = g_ShHalfs.Load(byteOffset & ~3u);
    return f16tof32((byteOffset & 2u) != 0 ? (word >> 16) : (word & 0xFFFFu));
}

float3 ShCoefficient(uint baseIndex, uint k)
{
    uint i = baseIndex + k * 3;
    return float3(ShHalf(i), ShHalf(i + 1), ShHalf(i + 2));
}

float3 EvaluateSh(uint baseIndex, uint degree, float3 dir)
{
    float3 result = 0.28209479177387814 * ShCoefficient(baseIndex, 0);
    if (degree > 0)
    {
        float x = dir.x, y = dir.y, z = dir.z;
        result += -C1 * y * ShCoefficient(baseIndex, 1) + C1 * z * ShCoefficient(baseIndex, 2) - C1 * x * ShCoefficient(baseIndex, 3);
        if (degree > 1)
        {
            float xx = x * x, yy = y * y, zz = z * z, xy = x * y, yz = y * z, xz = x * z;
            result += C2[0] * xy * ShCoefficient(baseIndex, 4) + C2[1] * yz * ShCoefficient(baseIndex, 5)
                    + C2[2] * (2.0 * zz - xx - yy) * ShCoefficient(baseIndex, 6) + C2[3] * xz * ShCoefficient(baseIndex, 7)
                    + C2[4] * (xx - yy) * ShCoefficient(baseIndex, 8);
            if (degree > 2)
            {
                result += C3[0] * y * (3.0 * xx - yy) * ShCoefficient(baseIndex, 9) + C3[1] * xy * z * ShCoefficient(baseIndex, 10)
                        + C3[2] * y * (4.0 * zz - xx - yy) * ShCoefficient(baseIndex, 11)
                        + C3[3] * z * (2.0 * zz - 3.0 * xx - 3.0 * yy) * ShCoefficient(baseIndex, 12)
                        + C3[4] * x * (4.0 * zz - xx - yy) * ShCoefficient(baseIndex, 13) + C3[5] * z * (xx - yy) * ShCoefficient(baseIndex, 14)
                        + C3[6] * x * (xx - 3.0 * yy) * ShCoefficient(baseIndex, 15);
            }
        }
    }

    return max(result + 0.5, 0.0);
}

void Cull(uint globalIndex)
{
    Projected p = (Projected)0;
    g_ProjectedOut[globalIndex] = p;
    g_Keys[globalIndex] = 0xFFFFFFFFu;
    g_Values[globalIndex] = globalIndex;
}

[RootSignature(RS)]
[numthreads(256, 1, 1)]
void CSProject(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= g_Project.Count) return;
    uint globalIndex = g_Project.Offset + id.x;
    SplatData s = g_Splats[id.x];
    float3 wp = mul(float4(s.Position, 1), g_Project.World).xyz;
    float3 vp = mul(float4(wp, 1), g_Frame.View).xyz;
    float depth = -vp.z;
    if (!(depth > g_Frame.CameraPos.w * 0.5) || s.Opacity < 1.0 / 255.0) { Cull(globalIndex); return; }

    float4 clip = mul(float4(wp, 1), g_Frame.ViewProj);
    float3 ndc = clip.xyz / clip.w;
    if (any(abs(ndc.xy) > 1.3)) { Cull(globalIndex); return; }

    float3x3 m = (float3x3)g_Project.World;
    float3x3 local = float3x3(s.CovA.x, s.CovA.y, s.CovA.z, s.CovA.y, s.CovB.x, s.CovB.y, s.CovA.z, s.CovB.y, s.CovB.z);
    float3x3 sigma = mul(transpose(m), mul(local, m));

    // Clamped Jacobian of u = fx x / d, v = -fy y / d (SplatMath.ProjectCovariance).
    float4 tb = g_Frame.TanBounds;
    float2 tanCenter = float2(tb.x + tb.y, tb.z + tb.w) * 0.5;
    float2 tanHalf = float2(tb.y - tb.x, tb.w - tb.z) * 0.5 * 1.3;
    float tx = clamp(vp.x / depth, tanCenter.x - tanHalf.x, tanCenter.x + tanHalf.x) * depth;
    float ty = clamp(vp.y / depth, tanCenter.y - tanHalf.y, tanCenter.y + tanHalf.y) * depth;
    float fx = g_Frame.Focal.x;
    float fy = g_Frame.Focal.y;
    float d2 = depth * depth;
    float3x3 j = float3x3(fx / depth, 0, fx * tx / d2, 0, -fy / depth, -fy * ty / d2, 0, 0, 0);
    float3x3 w = transpose((float3x3)g_Frame.View);
    float3x3 t = mul(j, w);
    float3x3 cov = mul(t, mul(sigma, transpose(t)));
    float a = cov[0][0] + 0.3;
    float b = cov[0][1];
    float c = cov[1][1] + 0.3;
    float det = a * c - b * b;
    if (!(det > 0.0)) { Cull(globalIndex); return; }

    float inv = 1.0 / det;
    float mid = 0.5 * (a + c);
    float lambda = mid + sqrt(max(0.1, mid * mid - det));
    float radius = ceil(3.0 * sqrt(lambda));
    float2 center = float2((ndc.x * 0.5 + 0.5) * g_Frame.Viewport.x, (0.5 - ndc.y * 0.5) * g_Frame.Viewport.y);
    if (center.x + radius < 0.0 || center.y + radius < 0.0 || center.x - radius > g_Frame.Viewport.x || center.y - radius > g_Frame.Viewport.y)
    {
        Cull(globalIndex);
        return;
    }

    float3 dirWorld = normalize(wp - g_Frame.CameraPos.xyz);
    // SH are evaluated in the prim's frame; a scaled prim transform must not change the colour, so renormalise.
    float3 dirLocal = normalize(dirWorld.x * g_Project.LocalFromWorld0.xyz + dirWorld.y * g_Project.LocalFromWorld1.xyz + dirWorld.z * g_Project.LocalFromWorld2.xyz);
    float3 color = EvaluateSh(id.x * g_Project.ShStride, g_Project.ShDegree, dirLocal);

    Projected p;
    p.Center = center;
    p.DepthNdc = ndc.z;
    p.Radius = radius;
    p.ConicOpacity = float4(c * inv, -b * inv, a * inv, s.Opacity);
    p.Color = float4(color, asfloat(g_Project.LocalFromWorld0.w));
    g_ProjectedOut[globalIndex] = p;
    g_Keys[globalIndex] = 0xFFFFFFFEu - asuint(depth);
    g_Values[globalIndex] = globalIndex;
}
#endif

#ifdef SPLAT_DRAW
StructuredBuffer<uint> g_Sorted : register(t0, space2);
StructuredBuffer<Projected> g_Projected : register(t1, space2);

struct SplatOut
{
    float4 Position : SV_Position;
    nointerpolation float2 Center : CENTER;
    nointerpolation float4 ConicOpacity : CONIC;
    nointerpolation float4 Color : COLOR0;
    nointerpolation float DepthNdc : DEPTHNDC;
};

[RootSignature(RS)]
SplatOut VSSplat(uint vid : SV_VertexID, uint instance : SV_InstanceID)
{
    SplatOut o;
    Projected p = g_Projected[g_Sorted[instance]];
    o.Center = p.Center;
    o.ConicOpacity = p.ConicOpacity;
    o.Color = p.Color;
    o.DepthNdc = p.DepthNdc;
    if (p.Radius <= 0.0)
    {
        o.Position = float4(2, 2, 2, 1);
        return o;
    }

    float2 corner = float2((vid & 1u) != 0 ? 1.0 : -1.0, (vid & 2u) != 0 ? 1.0 : -1.0);
    float2 pixel = p.Center + corner * p.Radius;
    o.Position = float4(pixel.x * g_Frame.Viewport.z * 2.0 - 1.0, 1.0 - pixel.y * g_Frame.Viewport.w * 2.0, p.DepthNdc, 1.0);
    return o;
}

float SplatAlpha(SplatOut i)
{
    float2 d = i.Position.xy - i.Center;
    float4 co = i.ConicOpacity;
    float power = -0.5 * (co.x * d.x * d.x + co.z * d.y * d.y) - co.y * d.x * d.y;
    if (power > 0.0) return 0.0;
    float alpha = min(0.99, co.w * exp(power));
    return alpha < 1.0 / 255.0 ? 0.0 : alpha;
}

[RootSignature(RS)]
float4 PSSplat(SplatOut i) : SV_Target
{
    float alpha = SplatAlpha(i);
    if (alpha <= 0.0) discard;
    return float4(i.Color.rgb * alpha, alpha);
}

struct SplatIdOut
{
    uint Id : SV_Target0;
    float4 NormalDepth : SV_Target1;
};

[RootSignature(RS)]
SplatIdOut PSSplatId(SplatOut i)
{
    if (SplatAlpha(i) < 0.3) discard;
    SplatIdOut o;
    o.Id = asuint(i.Color.w);
    float viewDepth = g_Frame.Proj[3][2] / (i.DepthNdc + g_Frame.Proj[2][2]);
    o.NormalDepth = float4(-g_Frame.CameraForward.xyz, viewDepth);
    return o;
}
#endif
