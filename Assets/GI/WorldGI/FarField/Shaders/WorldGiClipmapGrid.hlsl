#ifndef COLLECTION_WORLDGI_CLIPMAP_GRID_INCLUDED
#define COLLECTION_WORLDGI_CLIPMAP_GRID_INCLUDED

#define WORLDGI_LEVEL_COUNT 4
#define WORLDGI_RES_XZ 64
#define WORLDGI_RES_Y 32
// Cap worst-case DDA steps to prevent warp divergence while spanning all 4 cascades.
#define WORLDGI_MAX_DDA_STEPS 128
#define WORLDGI_DEPTH (WORLDGI_RES_XZ * WORLDGI_LEVEL_COUNT)

static const int3 WorldGiGridSize = int3(WORLDGI_RES_XZ, WORLDGI_RES_Y, WORLDGI_RES_XZ);
float4 _WorldGiClipmapLevels[WORLDGI_LEVEL_COUNT];
float4 _WorldGiClipmapOrigins[WORLDGI_LEVEL_COUNT]; // xyz = ring offset, w = reciprocal voxel size

bool WorldGiInsideGrid(int3 cell)
{
    return all(cell >= 0) && all(cell < WorldGiGridSize);
}

int3 WorldGiPhysicalCell(int3 logical, int3 origin, int level)
{
    int3 physical = (logical + origin) & (WorldGiGridSize - 1);
    physical.z += level * WORLDGI_RES_XZ;
    return physical;
}

uint WorldGiCellIndex(int3 physical)
{
    return (physical.z * WORLDGI_RES_Y + physical.y) * WORLDGI_RES_XZ + physical.x;
}

// Each axis face has its own slice so coarse corners retain both hemispheres.
int3 WorldGiSurfaceAddress(int3 physical, uint faceIndex)
{
    physical.x += (int)faceIndex * WORLDGI_RES_XZ;
    return physical;
}

// Per-face cache. Square-root encoding keeps precision in dark rooms.
// R32_UINT supports in-place typed loads on D3D11. Each thread owns one cell.
uint WorldGiPackSurfaceLight(float3 value, uint face)
{
    uint3 q = (uint3)round(sqrt(saturate(value / 16.0)) * 511.0);
    return q.x | (q.y << 9u) | (q.z << 18u) | (face << 27u);
}

float3 WorldGiUnpackSurfaceLight(uint packed)
{
    float3 q = float3(packed & 511u, (packed >> 9u) & 511u, (packed >> 18u) & 511u);
    return q * q * (16.0 / (511.0 * 511.0));
}

struct WorldGiVoxelSamples
{
    uint3 albedo;
    uint3 emission;
    uint3 metalReflectance;
    uint count;
    uint faces;
    uint smoothness;
    int3 metalNormal;
};

#endif
