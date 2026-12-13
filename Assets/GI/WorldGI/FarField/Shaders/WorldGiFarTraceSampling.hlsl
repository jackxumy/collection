#ifndef COLLECTION_WORLDGI_FAR_TRACE_SAMPLING_INCLUDED
#define COLLECTION_WORLDGI_FAR_TRACE_SAMPLING_INCLUDED

#include "../../Core/Shaders/WorldGiCommon.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"

TEXTURE2D(_WorldGiHiZDepth);
float4x4 _WorldGiInvVP;
float4 _WorldGiFarScreenSize; // full resolution size and reciprocal
float4 _WorldGiFarGrid;       // trace size, sample stride and center pixel

int2 WorldGiFarSourcePixel(int2 gridPixel)
{
    return min(gridPixel * (int)_WorldGiFarGrid.z + (int)_WorldGiFarGrid.w, (int2)_WorldGiFarScreenSize.xy - 1);
}

float3 WorldGiFarWorldPosition(int2 pixel, float depth)
{
    return WorldGiReconstructWorldPos((pixel + 0.5) * _WorldGiFarScreenSize.zw, depth, _WorldGiInvVP);
}

float3 WorldGiFarGeometryNormal(int2 pixel)
{
    float3 normalWS = LoadSceneNormals(pixel);
    float lengthSq = dot(normalWS, normalWS);
    return lengthSq > 1e-4 ? normalWS * rsqrt(lengthSq) : 0.0;
}

#endif
