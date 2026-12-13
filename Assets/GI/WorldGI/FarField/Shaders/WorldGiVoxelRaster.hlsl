#ifndef COLLECTION_WORLDGI_VOXEL_RASTER_INCLUDED
#define COLLECTION_WORLDGI_VOXEL_RASTER_INCLUDED

#include "WorldGiClipmapGrid.hlsl"

float4 _WorldGiVoxLevelMinAndSize;
float4 _WorldGiVoxLevelOriginAndIdx;
float4 _WorldGiVoxDirtyMin;
float4 _WorldGiVoxDirtyMax;
int _WorldGiVoxAxis;

RWStructuredBuffer<WorldGiVoxelSamples> _WorldGiVoxelSamples : register(u1);

float4 WorldGiVoxelPositionCS(float3 positionWS)
{
    float3 ndc = (positionWS - _WorldGiVoxLevelMinAndSize.xyz)
        / (WorldGiGridSize * _WorldGiVoxLevelMinAndSize.w) * 2.0 - 1.0;
    float2 xy = _WorldGiVoxAxis == 0 ? ndc.xy : (_WorldGiVoxAxis == 1 ? ndc.zy : ndc.xz);
    return float4(xy, 0.5, 1.0);
}

void WorldGiWriteVoxel(float3 positionWS, float3 normalWS, float3 albedo, float3 emission, float3 metalReflectance, float smoothness = 0.0, bool porous = false)
{
    // Assign plane-aligned triangles to the solid side of the surface.
    float size = _WorldGiVoxLevelMinAndSize.w;
    positionWS -= normalWS * (size * 0.002);
    if (any(positionWS < _WorldGiVoxDirtyMin.xyz) || any(positionWS >= _WorldGiVoxDirtyMax.xyz))
        return;
    int3 logical = (int3)floor((positionWS - _WorldGiVoxLevelMinAndSize.xyz) / size);
    if (!WorldGiInsideGrid(logical))
        return;

    int4 placement = (int4)_WorldGiVoxLevelOriginAndIdx;
    uint index = WorldGiCellIndex(WorldGiPhysicalCell(logical, placement.xyz, placement.w));
    uint3 a = (uint3)round(saturate(albedo) * 1023.0);
    uint3 e = (uint3)round(clamp(emission, 0.0, 32.0) * 256.0);
    uint s = (uint)round(saturate(smoothness) * 1023.0);
    uint faces = porous ? 0u : 64u;
    if (normalWS.x > 0.25)  faces |= 1u;
    if (normalWS.x < -0.25) faces |= 2u;
    if (normalWS.y > 0.25)  faces |= 4u;
    if (normalWS.y < -0.25) faces |= 8u;
    if (normalWS.z > 0.25)  faces |= 16u;
    if (normalWS.z < -0.25) faces |= 32u;

    InterlockedAdd(_WorldGiVoxelSamples[index].albedo.x, a.x);
    InterlockedAdd(_WorldGiVoxelSamples[index].albedo.y, a.y);
    InterlockedAdd(_WorldGiVoxelSamples[index].albedo.z, a.z);
    InterlockedAdd(_WorldGiVoxelSamples[index].emission.x, e.x);
    InterlockedAdd(_WorldGiVoxelSamples[index].emission.y, e.y);
    InterlockedAdd(_WorldGiVoxelSamples[index].emission.z, e.z);
    uint3 m = (uint3)round(saturate(metalReflectance) * 1023.0);
    if (any(m != 0u))
    {
        InterlockedAdd(_WorldGiVoxelSamples[index].metalReflectance.x, m.x);
        InterlockedAdd(_WorldGiVoxelSamples[index].metalReflectance.y, m.y);
        InterlockedAdd(_WorldGiVoxelSamples[index].metalReflectance.z, m.z);
    }
    if (max(m.x, max(m.y, m.z)) > 64u)
    {
        int3 n = (int3)round(normalWS * 1023.0);
        InterlockedAdd(_WorldGiVoxelSamples[index].metalNormal.x, n.x);
        InterlockedAdd(_WorldGiVoxelSamples[index].metalNormal.y, n.y);
        InterlockedAdd(_WorldGiVoxelSamples[index].metalNormal.z, n.z);
    }
    if (s != 0u)
        InterlockedAdd(_WorldGiVoxelSamples[index].smoothness, s);
    InterlockedAdd(_WorldGiVoxelSamples[index].count, 1u);
    InterlockedOr(_WorldGiVoxelSamples[index].faces, faces);
}

// Unified PBR material split shared by both voxel chunks and arbitrary triangle meshes:
// - Diffuse reflectance  = baseColor * (1 - metallic) * (1 - kDielectricF0)
// - Specular reflectance = lerp(kDielectricF0, baseColor, metallic)
// Strictly energy-conserving (diffuse + specular <= 1) with no per-material tint hacks.
void WorldGiWriteVoxelPbr(float3 positionWS, float3 normalWS, float3 baseColor, float metallic, float smoothness, float3 emission, bool porous = false)
{
    float3 c = saturate(baseColor);
    float m = saturate(metallic);
    float3 diffuseReflectance = c * ((1.0 - m) * 0.96);
    float3 specularF0 = lerp(float3(0.04, 0.04, 0.04), c, m);
    WorldGiWriteVoxel(positionWS, normalWS, diffuseReflectance, emission, specularF0, saturate(smoothness), porous);
}

#endif
