// Shared declarations of the PreviewClone 3D renderer (prepended to every shader file by ShaderLibrary).
// One root signature serves every graphics and compute pipeline:
//   0  b0        32 root constants (per draw / per dispatch)
//   1  b1        frame constants (root CBV)
//   2  b2        material / pass constants (root CBV)
//   3  t0..t15   frame table (space0)
//   4  t0..t7    material or volume table (space1)
//   5  u0..u7    UAV table (space0)
//   6..8  t0..t2 (space2) root SRVs (structured / raw buffers; DATA_VOLATILE: splat sort buffers and frame targets are
//         rewritten within one command list, which DATA_STATIC_WHILE_SET_AT_EXECUTE forbids without a rebind)
//   9..11 u0..u2 (space1) root UAVs (structured / raw buffers)
#define RS \
    "RootFlags(ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT)," \
    "RootConstants(num32BitConstants=32, b0)," \
    "CBV(b1), CBV(b2)," \
    "DescriptorTable(SRV(t0, numDescriptors=16, flags=DESCRIPTORS_VOLATILE | DATA_VOLATILE))," \
    "DescriptorTable(SRV(t0, space=1, numDescriptors=8, flags=DESCRIPTORS_VOLATILE))," \
    "DescriptorTable(UAV(u0, numDescriptors=8, flags=DESCRIPTORS_VOLATILE | DATA_VOLATILE))," \
    "SRV(t0, space=2, flags=DATA_VOLATILE), SRV(t1, space=2, flags=DATA_VOLATILE), SRV(t2, space=2, flags=DATA_VOLATILE)," \
    "UAV(u0, space=1), UAV(u1, space=1), UAV(u2, space=1)," \
    "StaticSampler(s0, filter=FILTER_ANISOTROPIC, maxAnisotropy=8, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)," \
    "StaticSampler(s1, filter=FILTER_MIN_MAG_MIP_LINEAR, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)," \
    "StaticSampler(s2, filter=FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT, comparisonFunc=COMPARISON_LESS_EQUAL, addressU=TEXTURE_ADDRESS_BORDER, addressV=TEXTURE_ADDRESS_BORDER, addressW=TEXTURE_ADDRESS_BORDER, borderColor=STATIC_BORDER_COLOR_OPAQUE_WHITE)," \
    "StaticSampler(s3, filter=FILTER_MIN_MAG_MIP_POINT, addressU=TEXTURE_ADDRESS_CLAMP, addressV=TEXTURE_ADDRESS_CLAMP, addressW=TEXTURE_ADDRESS_CLAMP)"

#define PI 3.14159265358979
#define FLAG_SHADOWS 1u
#define FLAG_TRANSPARENT_BACKGROUND 2u

// Mirrors FrameConstantsData (C#); matrices are System.Numerics row-vector matrices (p' = p · M).
struct FrameConstants
{
    row_major float4x4 View;
    row_major float4x4 Proj;
    row_major float4x4 ViewProj;
    row_major float4x4 RayFromNdc; // (ndc.x, ndc.y, 1) to a world direction (FrameView.RayFromNdc)
    row_major float4x4 EnvFromWorld;
    row_major float4x4 ShadowViewProj[3];
    float4 CameraPos;      // xyz, w = near
    float4 CameraForward;  // xyz, w = far
    float4 Viewport;       // width, height, 1/width, 1/height
    float4 ShadowSplits;   // view-depth ends of the three cascades, w = 1 / shadow map size
    float4 Ambient;        // uniform (dome) radiance rgb, w = specular mip count
    float4 Background;     // background scale rgb, w = background mip
    float4 Exposure;       // x = 2^EV, y = gamma exponent (2.2 / gamma), z = transparent background, w = time code
    float4 Up;             // world up, w = grid spacing
    float4 Grid;           // x = fade distance, y = opacity, z = camera distance, w = unused
    float4 Selection;      // selection outline colour (linear, premultiplied)
    float4 KeyLight;       // direction towards the dominant light, w = 1 when present
    float4 KeyRadiance;    // irradiance of the dominant light
    uint4 Counts;          // x = lights, y = flags, z = preset, w = selection mask length
    float4 Focal;          // x = fx, y = fy (pixels), z = principal point x offset, w = y offset (pixels)
    float4 TanBounds;      // frustum bounds in tangent space: min x, max x, min y, max y
    float4 ExternalRect;   // the part of the external (Storm) frame this view shows: offset xy, size zw (0..1)
};

ConstantBuffer<FrameConstants> g_Frame : register(b1);

SamplerState s_Aniso : register(s0);
SamplerState s_Linear : register(s1);
SamplerComparisonState s_Shadow : register(s2);
SamplerState s_Point : register(s3);

// Order-3 real SH basis (same normalisation as the 3DGS constants).
void ShBasis(float3 n, out float b[9])
{
    b[0] = 0.282095;
    b[1] = 0.488603 * n.y;
    b[2] = 0.488603 * n.z;
    b[3] = 0.488603 * n.x;
    b[4] = 1.092548 * n.x * n.y;
    b[5] = 1.092548 * n.y * n.z;
    b[6] = 0.315392 * (3.0 * n.z * n.z - 1.0);
    b[7] = 1.092548 * n.x * n.z;
    b[8] = 0.546274 * (n.x * n.x - n.y * n.y);
}

// Direction of a cube texel (D3D face order +X, -X, +Y, -Y, +Z, -Z); uv in [-1, 1].
float3 CubeDirection(uint face, float2 uv)
{
    float3 d;
    switch (face)
    {
        case 0: d = float3(1, -uv.y, -uv.x); break;
        case 1: d = float3(-1, -uv.y, uv.x); break;
        case 2: d = float3(uv.x, 1, uv.y); break;
        case 3: d = float3(uv.x, -1, -uv.y); break;
        case 4: d = float3(uv.x, -uv.y, 1); break;
        default: d = float3(-uv.x, -uv.y, -1); break;
    }
    return normalize(d);
}

float3 EnvDirection(float3 worldDir)
{
    return normalize(mul(float4(worldDir, 0), g_Frame.EnvFromWorld).xyz);
}

// World ray direction through a pixel centre (SV_Position.xy).
float3 PixelRay(float2 pixel)
{
    float2 ndc = float2(pixel.x * g_Frame.Viewport.z * 2.0 - 1.0, 1.0 - pixel.y * g_Frame.Viewport.w * 2.0);
    return normalize(mul(float3(ndc, 1.0), (float3x3)g_Frame.RayFromNdc));
}

struct FullscreenOut
{
    float4 Position : SV_Position;
};

FullscreenOut FullscreenTriangle(uint id)
{
    FullscreenOut o;
    float2 uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}
