// Full-screen and overlay passes: background, infinite grid, volume ray-march, external (Storm) frame, output
// (exposure / gamma), selection outline and the gizmo overlay.

TextureCube g_EnvSpecular : register(t0);
Texture2D<float4> g_NormalDepth : register(t4);
Texture2D<uint> g_Ids : register(t5);
Texture2D<float4> g_Hdr : register(t6);
Texture2D<float4> g_External : register(t7);
Texture3D<float> g_Density : register(t0, space1);
Texture3D<float> g_EmissionGrid : register(t1, space1);
StructuredBuffer<float4> g_Sh : register(t2, space2);
StructuredBuffer<uint> g_Selected : register(t1, space2);

[RootSignature(RS)]
FullscreenOut VSFullscreen(uint id : SV_VertexID)
{
    return FullscreenTriangle(id);
}

[RootSignature(RS)]
float4 PSSky(FullscreenOut i) : SV_Target
{
    float3 d = EnvDirection(PixelRay(i.Position.xy));
    return float4(g_EnvSpecular.SampleLevel(s_Linear, d, g_Frame.Background.w).rgb * g_Frame.Background.rgb, 1.0);
}

float GridLines(float2 c)
{
    float2 w = max(fwidth(c), 1e-6);
    float2 g = abs(frac(c - 0.5) - 0.5) / w;
    return 1.0 - min(min(g.x, g.y), 1.0);
}

struct GridOut
{
    float4 Color : SV_Target;
    float Depth : SV_Depth;
};

[RootSignature(RS)]
GridOut PSGrid(FullscreenOut i)
{
    float3 dir = PixelRay(i.Position.xy);
    float3 up = g_Frame.Up.xyz;
    float3 origin = g_Frame.CameraPos.xyz;
    float denom = dot(dir, up);
    float t = -dot(origin, up) / denom;
    float3 p = origin + dir * t;
    float4 clip = mul(float4(p, 1), g_Frame.ViewProj);
    float depth = clip.z / clip.w;
    // Depth change across one pixel, taken before any discard (derivatives need the whole quad). MSAA samples of a
    // coplanar ground sit up to half a pixel from the centre, so the grid must sit farther than that slope.
    float slope = fwidth(depth);
    if (!(t > 0.0) || abs(denom) < 1e-5) discard;
    if (!(depth > 0.0)) discard;
    bool yUp = up.y > 0.5;
    float2 c = yUp ? p.xz : p.xy;
    float spacing = g_Frame.Up.w;
    float minor = GridLines(c / spacing);
    float major = GridLines(c / (spacing * 10.0));
    float2 w = max(fwidth(c), 1e-6);
    float2 axis = 1.0 - min(abs(c) / (w * 1.5), 1.0);
    float fade = 1.0 - smoothstep(0.25, 1.0, t / g_Frame.Grid.x);
    fade *= saturate(abs(denom) * 6.0);
    float3 color = 0.55.xxx;
    float alpha = max(minor * 0.22, major * 0.45);
    // axis.y: the line where the second plane coordinate is 0 (the X axis); axis.x: the other horizontal axis.
    if (axis.y > 0.0) { color = lerp(color, float3(0.85, 0.12, 0.12), axis.y); alpha = max(alpha, axis.y * 0.85); }
    if (axis.x > 0.0) { color = lerp(color, yUp ? float3(0.12, 0.3, 0.9) : float3(0.2, 0.75, 0.2), axis.x); alpha = max(alpha, axis.x * 0.85); }
    alpha *= fade * g_Frame.Grid.y;
    if (alpha < 1e-3) discard;
    GridOut o;
    o.Color = float4(color * alpha, alpha);
    // Ground planes very often sit exactly on the grid plane: push the grid farther (reverse-Z) by at least 0.03 % and by
    // one pixel's depth slope, so coplanar geometry wins the depth test at every MSAA sample instead of letting grid lines
    // through (visible at grazing angles and low resolutions).
    float bias = isfinite(slope) ? min(slope, depth * 0.05) : 0.0;
    o.Depth = max(min(depth * 0.9997, depth - bias), 0.0);
    return o;
}

struct VolumeConstants
{
    row_major float4x4 IndexFromWorld;
    float4 Dims;      // voxels xyz, w = density scale
    float4 Albedo;    // rgb, w = 1 with an emission grid
    float4 Emission;  // rgb, w = jitter seed
};

ConstantBuffer<VolumeConstants> g_Volume : register(b0);

float Hash(float2 p)
{
    return frac(sin(dot(p, float2(12.9898, 78.233))) * 43758.5453);
}

bool SlabIntersect(float3 o, float3 d, float3 boxMax, out float t0, out float t1)
{
    float3 inv = 1.0 / (abs(d) > 1e-12 ? d : (d >= 0 ? 1e-12 : -1e-12));
    float3 a = (0.0 - o) * inv;
    float3 b = (boxMax - o) * inv;
    float3 lo = min(a, b);
    float3 hi = max(a, b);
    t0 = max(max(lo.x, lo.y), max(lo.z, 0.0));
    t1 = min(min(hi.x, hi.y), hi.z);
    return t1 > t0;
}

float SampleDensity(float3 p)
{
    return g_Density.SampleLevel(s_Linear, p / g_Volume.Dims.xyz, 0) * g_Volume.Dims.w;
}

[RootSignature(RS)]
float4 PSVolume(FullscreenOut i) : SV_Target
{
    float3 dir = PixelRay(i.Position.xy);
    float3 o = mul(float4(g_Frame.CameraPos.xyz, 1), g_Volume.IndexFromWorld).xyz;
    float3 d = mul(float4(dir, 0), g_Volume.IndexFromWorld).xyz;   // index units per world unit
    float t0, t1;
    if (!SlabIntersect(o, d, g_Volume.Dims.xyz, t0, t1)) discard;

    float4 nd = g_NormalDepth.Load(int3(i.Position.xy, 0));
    if (g_Ids.Load(int3(i.Position.xy, 0)) != 0u)
    {
        float tSurface = nd.w / max(dot(dir, g_Frame.CameraForward.xyz), 1e-6);
        t1 = min(t1, tSurface);
    }

    if (!(t1 > t0)) discard;
    float voxelsPerUnit = length(d);
    uint steps = (uint)clamp(ceil((t1 - t0) * voxelsPerUnit * 2.0), 1.0, 768.0);
    float dt = (t1 - t0) / steps;
    float jitter = Hash(i.Position.xy + g_Volume.Emission.w);

    float3 lightDirIndex = mul(float4(g_Frame.KeyLight.xyz, 0), g_Volume.IndexFromWorld).xyz;
    bool hasLight = g_Frame.KeyLight.w > 0.5;
    float3 ambient = max(g_Sh[0].rgb * 0.282095, 0) + g_Frame.Ambient.rgb;
    float3 radiance = 0;
    float transmittance = 1.0;
    for (uint k = 0; k < steps; k++)
    {
        float t = t0 + (k + jitter) * dt;
        float3 p = o + d * t;
        float sigma = SampleDensity(p);
        float3 emission = g_Volume.Albedo.w > 0.5 ? g_EmissionGrid.SampleLevel(s_Linear, p / g_Volume.Dims.xyz, 0) * g_Volume.Emission.rgb
                                                  : sigma * g_Volume.Emission.rgb;
        if (sigma <= 0.0 && all(emission <= 0.0)) continue;
        float3 inScatter = ambient;
        if (hasLight && any(g_Volume.Albedo.rgb > 0.0))
        {
            float lt0, lt1;
            float lightT = 1.0;
            if (SlabIntersect(p, lightDirIndex, g_Volume.Dims.xyz, lt0, lt1))
            {
                float ldt = lt1 / 6.0;
                float optical = 0;
                [unroll] for (int s = 0; s < 6; s++) optical += SampleDensity(p + lightDirIndex * (s + 0.5) * ldt);
                lightT = exp(-optical * ldt);
            }

            inScatter += g_Frame.KeyRadiance.rgb * lightT / (4.0 * PI);
        }

        float3 source = sigma * g_Volume.Albedo.rgb * inScatter + emission;
        float stepT = exp(-sigma * dt);
        float weight = sigma > 1e-6 ? (1.0 - stepT) / sigma : dt;
        radiance += transmittance * source * weight;
        transmittance *= stepT;
        if (transmittance < 1e-4) { transmittance = 0; break; }
    }

    return float4(radiance, 1.0 - transmittance);
}

[RootSignature(RS)]
float4 PSExternal(FullscreenOut i) : SV_Target
{
    return g_External.SampleLevel(s_Linear, g_Frame.ExternalRect.xy + (i.Position.xy * g_Frame.Viewport.zw * g_Frame.ExternalRect.zw), 0);
}

[RootSignature(RS)]
float4 PSOutput(FullscreenOut i) : SV_Target
{
    float4 c = g_Hdr.Load(int3(i.Position.xy, 0));
    float a = saturate(c.a);
    float3 rgb = a > 1e-6 ? c.rgb / a : 0.0.xxx;
    rgb = pow(max(rgb * g_Frame.Exposure.x, 0.0), g_Frame.Exposure.y);
    return float4(rgb * a, a);
}

bool IsSelected(int2 p)
{
    p = clamp(p, int2(0, 0), int2(g_Frame.Viewport.xy) - 1);
    uint id = g_Ids.Load(int3(p, 0));
    return id != 0u && id < g_Frame.Counts.w && g_Selected[id] != 0u;
}

[RootSignature(RS)]
float4 PSOutline(FullscreenOut i) : SV_Target
{
    int2 p = int2(i.Position.xy);
    if (IsSelected(p)) discard;
    static const int2 offsets[12] =
    {
        int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1),
        int2(2, 0), int2(-2, 0), int2(0, 2), int2(0, -2),
        int2(1, 1), int2(-1, 1), int2(1, -1), int2(-1, -1),
    };
    [unroll] for (int k = 0; k < 12; k++)
    {
        if (IsSelected(p + offsets[k])) return g_Frame.Selection;
    }

    discard;
    return 0;
}

struct GizmoVertex
{
    float3 Position : POSITION;
    float4 Color : COLOR0;
};

struct GizmoOut
{
    float4 Position : SV_Position;
    float4 Color : COLOR0;
};

[RootSignature(RS)]
GizmoOut VSGizmo(GizmoVertex v)
{
    GizmoOut o;
    o.Position = mul(float4(v.Position, 1), g_Frame.ViewProj);
    o.Position.z = o.Position.w; // always in front (reverse-Z near plane)
    o.Color = v.Color;
    return o;
}

[RootSignature(RS)]
float4 PSGizmo(GizmoOut i) : SV_Target
{
    return i.Color;
}
