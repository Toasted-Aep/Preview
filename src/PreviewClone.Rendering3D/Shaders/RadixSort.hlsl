// Stable LSD radix sort of 32-bit keys with 32-bit values: 4 passes x 8 bits. Each pass sorts 256-key tiles locally
// (8 one-bit splits), writes per-tile digit histograms (digit-major), scans them (exclusive prefix sums) and scatters.

#define TILE 256

struct SortConstants
{
    uint Count;
    uint Shift;
    uint TileCount;
    uint ScanCount;
};

ConstantBuffer<SortConstants> g_Sort : register(b0);

// UAV table: u0 in keys, u1 in values, u2 tile keys, u3 tile values, u4 histogram, u5 out keys, u6 out values.
RWStructuredBuffer<uint> g_InKeys : register(u0);
RWStructuredBuffer<uint> g_InValues : register(u1);
RWStructuredBuffer<uint> g_TileKeys : register(u2);
RWStructuredBuffer<uint> g_TileValues : register(u3);
RWStructuredBuffer<uint> g_Histogram : register(u4);
RWStructuredBuffer<uint> g_OutKeys : register(u5);
RWStructuredBuffer<uint> g_OutValues : register(u6);

// Scan: root UAVs.
RWStructuredBuffer<uint> g_ScanData : register(u0, space1);
RWStructuredBuffer<uint> g_ScanSums : register(u1, space1);

groupshared uint gs_Scan[TILE];
groupshared uint gs_Keys[TILE];
groupshared uint gs_Values[TILE];
groupshared uint gs_Counts[TILE];

// Exclusive prefix sum over the group (Hillis-Steele); returns the exclusive value, total in gs_Scan[TILE - 1] + value.
uint GroupExclusiveScan(uint tid, uint value, out uint total)
{
    gs_Scan[tid] = value;
    GroupMemoryBarrierWithGroupSync();
    [unroll] for (uint offset = 1; offset < TILE; offset <<= 1)
    {
        uint t = tid >= offset ? gs_Scan[tid - offset] : 0u;
        GroupMemoryBarrierWithGroupSync();
        gs_Scan[tid] += t;
        GroupMemoryBarrierWithGroupSync();
    }

    uint inclusive = gs_Scan[tid];
    total = gs_Scan[TILE - 1];
    GroupMemoryBarrierWithGroupSync();
    return inclusive - value;
}

[RootSignature(RS)]
[numthreads(TILE, 1, 1)]
void CSLocalSort(uint tid : SV_GroupIndex, uint3 group : SV_GroupID)
{
    uint index = group.x * TILE + tid;
    bool valid = index < g_Sort.Count;
    uint key = valid ? g_InKeys[index] : 0xFFFFFFFFu;
    uint value = valid ? g_InValues[index] : 0u;
    uint digit = valid ? (key >> g_Sort.Shift) & 0xFFu : 0xFFu;
    // Invalid (padding) entries carry digit 255 and stay behind valid ones with the same digit (stable splits).
    uint position = tid;
    uint packed = digit | (valid ? 0u : 0x100u);
    gs_Counts[tid] = 0u;
    [loop] for (uint bit = 0; bit < 8; bit++)
    {
        uint ones = (packed >> bit) & 1u;
        uint totalZeros;
        uint zerosBefore = GroupExclusiveScan(position, 1u - ones, totalZeros);
        uint destination = ones != 0u ? totalZeros + (position - zerosBefore) : zerosBefore;
        gs_Keys[destination] = key;
        gs_Values[destination] = value;
        gs_Scan[destination] = packed;
        GroupMemoryBarrierWithGroupSync();
        key = gs_Keys[tid];
        value = gs_Values[tid];
        packed = gs_Scan[tid];
        position = tid;
        GroupMemoryBarrierWithGroupSync();
    }

    uint tileBase = group.x * TILE;
    g_TileKeys[tileBase + tid] = key;
    g_TileValues[tileBase + tid] = value;
    if ((packed & 0x100u) == 0u) InterlockedAdd(gs_Counts[packed & 0xFFu], 1u);
    GroupMemoryBarrierWithGroupSync();
    g_Histogram[tid * g_Sort.TileCount + group.x] = gs_Counts[tid];
}

[RootSignature(RS)]
[numthreads(TILE, 1, 1)]
void CSScatter(uint tid : SV_GroupIndex, uint3 group : SV_GroupID)
{
    uint index = group.x * TILE + tid;
    bool valid = index < g_Sort.Count;
    uint key = valid ? g_TileKeys[index] : 0u;
    uint value = valid ? g_TileValues[index] : 0u;
    uint digit = (key >> g_Sort.Shift) & 0xFFu;
    gs_Counts[tid] = 0u;
    GroupMemoryBarrierWithGroupSync();
    if (valid) InterlockedAdd(gs_Counts[digit], 1u);
    GroupMemoryBarrierWithGroupSync();
    uint total;
    uint start = GroupExclusiveScan(tid, gs_Counts[tid], total);
    gs_Counts[tid] = start;
    GroupMemoryBarrierWithGroupSync();
    if (valid)
    {
        uint destination = g_Histogram[digit * g_Sort.TileCount + group.x] + (tid - gs_Counts[digit]);
        g_OutKeys[destination] = key;
        g_OutValues[destination] = value;
    }
}

// Exclusive scan of 512-element blocks in place; block totals go to g_ScanSums.
[RootSignature(RS)]
[numthreads(TILE, 1, 1)]
void CSScanBlocks(uint tid : SV_GroupIndex, uint3 group : SV_GroupID)
{
    uint i0 = group.x * TILE * 2 + tid * 2;
    uint a = i0 < g_Sort.ScanCount ? g_ScanData[i0] : 0u;
    uint b = i0 + 1 < g_Sort.ScanCount ? g_ScanData[i0 + 1] : 0u;
    uint total;
    uint e = GroupExclusiveScan(tid, a + b, total);
    if (i0 < g_Sort.ScanCount) g_ScanData[i0] = e;
    if (i0 + 1 < g_Sort.ScanCount) g_ScanData[i0 + 1] = e + a;
    if (tid == 0) g_ScanSums[group.x] = total;
}

[RootSignature(RS)]
[numthreads(TILE, 1, 1)]
void CSScanAdd(uint3 id : SV_DispatchThreadID)
{
    if (id.x < g_Sort.ScanCount) g_ScanData[id.x] += g_ScanSums[id.x / (TILE * 2)];
}
