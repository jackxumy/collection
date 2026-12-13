#ifndef COLLECTION_WORLDGI_COMMON_INCLUDED
#define COLLECTION_WORLDGI_COMMON_INCLUDED

#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Packing.hlsl"

// Energy convention (URP 14.0.12 Lighting.hlsl):
// - Direct diffuse = albedo * lightColor * atten * NdotL (no 1/PI).
// - Indirect diffuse (bakedGI / WorldGI) has semantics E / PI, multiplied by brdf.diffuse.

static const float WORLDGI_MIN_SPECULAR_SMOOTHNESS = 0.15;
static const float WORLDGI_SPECULAR_FADE_END = 0.28;
static const float WORLDGI_PI = 3.14159265359;
static const float WORLDGI_HALF_PI = 1.57079632679;
static const float WORLDGI_TWO_PI = 6.28318530718;
static const float WORLDGI_INV_PI = 0.31830988618;

float WorldGiSpecularFade(float smoothness)
{
    return smoothstep(WORLDGI_MIN_SPECULAR_SMOOTHNESS, WORLDGI_SPECULAR_FADE_END, smoothness);
}

float3 WorldGiUnpackSceneNormal(float3 packedNormal)
{
#if defined(_GBUFFER_NORMALS_OCT)
    half2 remapped = half2(Unpack888ToFloat2(packedNormal));
    half2 oct = remapped * half(2.0) - half(1.0);
    return normalize((float3)UnpackNormalOctQuadEncode(oct));
#else
    float lenSq = dot(packedNormal, packedNormal);
    return lenSq > 1e-6 ? packedNormal * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
#endif
}

// Interleaved Gradient Noise (Jimenez 2014) with R2 temporal offset for low-discrepancy
// spatiotemporal slice rotation without requiring an external LUT.
float WorldGiIgn(float2 pixelCoord, uint frameIndex)
{
    uint f = frameIndex & 63u;
    float2 p = pixelCoord + 5.588238 * float(f);
    return frac(52.9829189 * frac(0.06711056 * p.x + 0.00583715 * p.y));
}

// Secondary uncorrelated hash for step jitter along a slice.
float WorldGiHash(uint2 pixelCoord, uint frameIndex)
{
    uint n = pixelCoord.x * 1664525u + pixelCoord.y * 1013904223u + (frameIndex & 255u) * 374761393u;
    n = (n ^ (n >> 13u)) * 1274126177u;
    return float((n ^ (n >> 16u)) & 0x00ffffffu) * (1.0 / 16777216.0);
}

int2 WorldGiSourcePixel(int2 tracePixel, int2 screenSize, float4 grid)
{
    return min(tracePixel * (int)grid.z + (int)grid.w, screenSize - 1);
}

int2 WorldGiHalfSourcePixel(int2 halfPixel, int2 screenSize)
{
    return min(halfPixel * 2 + 1, screenSize - 1);
}

bool WorldGiIsValidDepth(float rawDepth)
{
#if UNITY_REVERSED_Z
    return rawDepth > 1e-6;
#else
    return rawDepth < (1.0 - 1e-6);
#endif
}

float WorldGiReconstructClipDepth(float rawDepth)
{
#if UNITY_REVERSED_Z
    return rawDepth;
#else
    return lerp(UNITY_NEAR_CLIP_VALUE, 1.0, rawDepth);
#endif
}

float3 WorldGiReconstructWorldPos(float2 uv, float rawDepth, float4x4 invViewProj)
{
    float2 ndcXY = uv * 2.0 - 1.0;
#if UNITY_UV_STARTS_AT_TOP
    ndcXY.y = -ndcXY.y;
#endif
    float clipZ = WorldGiReconstructClipDepth(rawDepth);
    float4 world = mul(invViewProj, float4(ndcXY, clipZ, 1.0));
    return world.xyz / max(abs(world.w), 1e-6);
}

bool WorldGiProjectToUv(float3 worldPos, float4x4 viewProj, out float2 uv, out float clipW)
{
    float4 clip = mul(viewProj, float4(worldPos, 1.0));
    clipW = clip.w;
    if (clip.w <= 1e-5)
    {
        uv = 0.0;
        return false;
    }
    float2 ndc = clip.xy / clip.w;
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    uv = ndc * 0.5 + 0.5;
    return all(uv > 0.0) && all(uv < 1.0);
}

// Smooth physical daylight sky dome (gentle horizon brightening without narrow laser spikes).
float3 WorldGiDaylightRadiance(float3 sky, float elevation)
{
    float zenith = saturate(elevation);
    return sky * lerp(1.35, 0.85, zenith);
}

float WorldGiLuminance(float3 color)
{
    return dot(color, float3(0.2126, 0.7152, 0.0722));
}

// Smoothly compresses extreme HDR specular spikes without hard clipping hues.
float3 WorldGiSoftClampRadiance(float3 radiance, float maxLuma)
{
    float luma = WorldGiLuminance(radiance);
    if (luma <= 1e-5)
        return 0.0;
    float compressed = (luma * maxLuma) / (luma + maxLuma);
    return radiance * (compressed / luma);
}

// Lagarde physically based specular occlusion from diffuse visibility and roughness.
float WorldGiSpecularOcclusion(float nDotV, float visibility, float roughness)
{
    return saturate(pow(max(nDotV + visibility, 1e-4), exp2(-16.0 * roughness - 1.0)) - 1.0 + visibility);
}

float3 WorldGiStylizeBounce(float3 bounce, float saturation)
{
    if (abs(saturation - 1.0) < 1e-3)
        return bounce;
    float luma = WorldGiLuminance(bounce);
    return max(0.0, lerp(luma.xxx, bounce, saturation));
}

#endif // COLLECTION_WORLDGI_COMMON_INCLUDED
