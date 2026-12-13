#ifndef COLLECTION_WORLDGI_CONETRACE_INCLUDED
#define COLLECTION_WORLDGI_CONETRACE_INCLUDED

#include "WorldGiClipmapGrid.hlsl"

TEXTURE3D(_WorldGiVoxelRadPosX);
TEXTURE3D(_WorldGiVoxelRadNegX);
TEXTURE3D(_WorldGiVoxelRadPosY);
TEXTURE3D(_WorldGiVoxelRadNegY);
TEXTURE3D(_WorldGiVoxelRadPosZ);
TEXTURE3D(_WorldGiVoxelRadNegZ);

TEXTURE3D(_WorldGiVoxelOpacity);
Texture3D<uint> _WorldGiSurfaceLight;
SAMPLER(sampler_WorldGiVoxelRadPosX);

float4 _WorldGiClipmapCenter;
float4 _WorldGiSunDir;
float4 _WorldGiSunColor;

// Interpolate in local toroidal coordinates. At a wrap in Z, explicitly interpolate
// the two texels in this cascade so hardware filtering cannot reach the next cascade.
float4 WorldGiSampleToroidal(TEXTURE3D_PARAM(volume, volumeSampler), float3 cell, int level)
{
    float3 wrapped = frac(cell / WorldGiGridSize) * WorldGiGridSize;
    float zBase = level * WORLDGI_RES_XZ;
    float3 uvw = float3(wrapped.xy / WorldGiGridSize.xy, (wrapped.z + zBase) / WORLDGI_DEPTH);
    float4 sampleValue = 0.0;
    [branch]
    if (wrapped.z < 0.5 || wrapped.z > WORLDGI_RES_XZ - 0.5)
    {
        uvw.z = (zBase + WORLDGI_RES_XZ - 0.5) / WORLDGI_DEPTH;
        float4 high = SAMPLE_TEXTURE3D_LOD(volume, volumeSampler, uvw, 0);
        uvw.z = (zBase + 0.5) / WORLDGI_DEPTH;
        float4 low = SAMPLE_TEXTURE3D_LOD(volume, volumeSampler, uvw, 0);
        sampleValue = lerp(high, low, frac(wrapped.z - 0.5));
    }
    else
    {
        sampleValue = SAMPLE_TEXTURE3D_LOD(volume, volumeSampler, uvw, 0);
    }
    return sampleValue;
}

void WorldGiSampleOpposingFaces(float3 cell, float3 hitFace, float3 w, float axisBias, int level, out float3 radSum, out float openW, out float maxFaceA)
{
    float4 sX = 0.0, sY = 0.0, sZ = 0.0;

    // Shift along the face normal into the solid side by axisBias (0.5 by default) so trilinear
    // support for a wall face stays strictly on its own side and never bleeds through 1m walls
    // from an exterior sunlit face back into a sealed room.
    if (w.x > 0.06)
    {
        sX = hitFace.x >= 0.0
            ? WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadPosX, sampler_WorldGiVoxelRadPosX), cell + float3(-axisBias, 0.0, 0.0), level)
            : WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadNegX, sampler_WorldGiVoxelRadPosX), cell + float3( axisBias, 0.0, 0.0), level);
    }

    if (w.y > 0.06)
    {
        sY = hitFace.y >= 0.0
            ? WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadPosY, sampler_WorldGiVoxelRadPosX), cell + float3(0.0, -axisBias, 0.0), level)
            : WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadNegY, sampler_WorldGiVoxelRadPosX), cell + float3(0.0,  axisBias, 0.0), level);
    }

    if (w.z > 0.06)
    {
        sZ = hitFace.z >= 0.0
            ? WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadPosZ, sampler_WorldGiVoxelRadPosX), cell + float3(0.0, 0.0, -axisBias), level)
            : WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelRadNegZ, sampler_WorldGiVoxelRadPosX), cell + float3(0.0, 0.0,  axisBias), level);
    }

    radSum = sX.rgb * w.x + sY.rgb * w.y + sZ.rgb * w.z;
    openW = sX.a * w.x + sY.a * w.y + sZ.a * w.z;
    maxFaceA = max(sX.a, max(sY.a, sZ.a));
}

float4 WorldGiSampleGridSixFace(float3 cell, float3 rayDirWS, bool includeCenterOpacity, bool specular, int level)
{
    float solidSmooth = 0.0;
    if (includeCenterOpacity)
    {
        solidSmooth = WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelOpacity, sampler_WorldGiVoxelRadPosX), cell, level).r;
    }
    float4 result = 0.0;
    [branch]
    if (!includeCenterOpacity || solidSmooth > 1e-4)
    {
        float3 hitFace = -rayDirWS;
        float3 w = hitFace * hitFace;

        float3 radSum;
        float openW;
        float maxFaceA;
        WorldGiSampleOpposingFaces(cell, hitFace, w, 0.5, level, radSum, openW, maxFaceA);

        // For glossy specular rays that step past the surface shell into a culled interior solid voxel,
        // recover the surface face radiance from the unbiased cell so hits never turn into solid black blocks.
        if (specular && openW <= 1e-4 && solidSmooth > 0.55)
        {
            WorldGiSampleOpposingFaces(cell, hitFace, w, 0.0, level, radSum, openW, maxFaceA);
        }

        float3 rad = openW > 1e-4 ? (radSum / openW) : 0.0;
        // Preserve the grid-dependent opacity of porous foliage instead of
        // letting face openness (maxFaceA = 1.0) turn leaf blocks into 100% opaque concrete slabs.
        float rawAlpha = includeCenterOpacity ? solidSmooth : maxFaceA;
        // Only sharpen solid geometry (rawAlpha > 0.48) in fine cascades so 1m walls remain watertight
        // while porous tree canopies transmit natural dappled daylight.
        float finalAlpha = (includeCenterOpacity && level <= 1)
            ? lerp(rawAlpha, 1.0, smoothstep(0.48, 0.85, rawAlpha))
            : rawAlpha;
        result = float4(rad, finalAlpha);
    }
    return result;
}

float WorldGiGridEdgeDistance(float3 posWS, float invVoxelSize)
{
    float3 edge = WorldGiGridSize * 0.5 - abs(posWS - _WorldGiClipmapCenter.xyz) * invVoxelSize;
    return min(edge.x, min(edge.y, edge.z));
}

float WorldGiGridEdgeWeight(float3 posWS, int level)
{
    return smoothstep(3.05, 7.05, WorldGiGridEdgeDistance(posWS, _WorldGiClipmapOrigins[level].w));
}

int WorldGiSurfaceLevel(float3 posWS)
{
    [unroll]
    for (int level = 0; level < WORLDGI_LEVEL_COUNT - 1; level++)
        if (WorldGiGridEdgeDistance(posWS, _WorldGiClipmapOrigins[level].w) > 3.05)
            return level;
    return WORLDGI_LEVEL_COUNT - 1;
}

float WorldGiSurfaceVoxelSize(float3 posWS)
{
    float voxelSize = 0.0;
    float totalWeight = 0.0;
    [unroll]
    for (int level = 0; level < WORLDGI_LEVEL_COUNT; level++)
    {
        float4 origin = _WorldGiClipmapOrigins[level];
        float weight = (level == WORLDGI_LEVEL_COUNT - 1)
            ? 1.0
            : smoothstep(3.05, 7.05, WorldGiGridEdgeDistance(posWS, origin.w));
        weight *= 1.0 - totalWeight;
        voxelSize += _WorldGiClipmapLevels[level].w * weight;
        totalWeight += weight;
        if (totalWeight >= 0.999)
            break;
    }
    return voxelSize / max(totalWeight, 1e-4);
}

float4 WorldGiSampleCascade(float3 p, float3 dir, bool centerOpacity, bool specular, int level)
{
    float4 origin = _WorldGiClipmapOrigins[level];
    float3 logical = (p - _WorldGiClipmapLevels[level].xyz) * origin.w;
    return WorldGiSampleGridSixFace(logical + origin.xyz, dir, centerOpacity, specular, level);
}

float4 WorldGiSampleCone(float3 p, float3 dir, float diameter, bool centerOpacity, bool specular, out float stepSize)
{
    // Fast single-cascade path outside the transition shell; smooth 2-cascade lerp inside it
    // so axis-aligned cascade boxes never produce rectangular seams on walls or floors.
    float edgeHi = 7.05;
    float sizeLo = 1.50;
    float sizeHi = 2.40;

    int chosen = -1;
    float chosenWeight = 0.0;
    [unroll]
    for (int level = 0; level < WORLDGI_LEVEL_COUNT; level++)
    {
        float4 origin = _WorldGiClipmapOrigins[level];
        float wEdge = smoothstep(3.05, edgeHi, WorldGiGridEdgeDistance(p, origin.w));
        float wSize = (level < WORLDGI_LEVEL_COUNT - 1) ? (1.0 - smoothstep(sizeLo, sizeHi, diameter * origin.w)) : 1.0;
        float w = wEdge * wSize;
        if (w > 0.001)
        {
            chosen = level;
            chosenWeight = w;
            break;
        }
    }
    if (chosen < 0)
    {
        stepSize = 0.0;
        return 0.0;
    }

    float voxel0 = _WorldGiClipmapLevels[chosen].w;
    float4 value0 = WorldGiSampleCascade(p, dir, centerOpacity, specular, chosen);
    float fastThreshold = 0.995;
    if (chosenWeight >= fastThreshold || chosen >= WORLDGI_LEVEL_COUNT - 1)
    {
        stepSize = voxel0;
        return value0;
    }

    int nextLevel = chosen + 1;
    float voxel1 = _WorldGiClipmapLevels[nextLevel].w;
    float4 value1 = WorldGiSampleCascade(p, dir, centerOpacity, specular, nextLevel);

    stepSize = lerp(voxel1, voxel0, chosenWeight);
    float alpha = lerp(value1.a, value0.a, chosenWeight);
    float3 radPremul = lerp(value1.rgb * value1.a, value0.rgb * value0.a, chosenWeight);
    return float4(radPremul / max(alpha, 1e-4), alpha);
}

float3 WorldGiOutdoorFallbackIrradiance(float3 dirWS, float3 skyColor)
{
    float skyHemi = saturate(dirWS.y * 0.5 + 0.5);
    float sunUp = saturate(_WorldGiSunDir.y * 1.5);
    float3 skyTerm = skyColor * (0.40 + 0.60 * skyHemi);
    float3 groundBounce = _WorldGiSunColor.rgb * (sunUp * float3(0.32, 0.32, 0.22)) + skyColor * 0.25;
    return lerp(groundBounce, skyTerm, saturate(skyHemi * 1.15 - 0.05));
}

// Trace through the finest available cascade and widen the footprint with distance.
float3 WorldGiTraceSingleCone(float3 originWS, float3 dirWS, float voxelSize, float3 skyColor, float aperture, bool specular, float jitter)
{
    float3 accumRadiance = 0.0;
    float accumAlpha = 0.0;

    float t = voxelSize * (specular ? 0.22 + (jitter - 0.5) * saturate((aperture - 0.14) * 2.0) * 0.18 : 0.45);
    float previousT = 0.0;
    float previousOpacity = 0.0;
    bool refined = false;
    bool escaped = false;
    int maxSteps = specular ? 16 : 7;

    [loop]
    for (int step = 0; step < maxSteps; step++)
    {
        if (accumAlpha >= 0.92)
            break;

        // Keep stepFrac strictly <= 0.95 so cones can never tunnel through 1m-thick walls.
        float stepFrac = specular ? (step < 2 ? 0.65 : 0.94) : (step < 1 ? 0.85 : 0.95);
        float3 samplePos = originWS + dirWS * t;
        float stepSize;
        // Diffuse cones widen smoothly into coarse cascades for soft hemisphere integration;
        // glossy specular cones stay sharp on nearby props (steps 0..5) then gracefully transition
        // to Level 1/2 so reflections span full 11m+ indoor rooms without black range cutoffs.
        float specAperture = step >= 6 ? max(aperture, 0.28) : aperture;
        float footprint = specular
            ? max(voxelSize * 0.38, t * specAperture)
            : max(0.0, t - 0.30 * voxelSize) * 1.42;
        float4 voxel = WorldGiSampleCone(samplePos, dirWS, footprint, t >= voxelSize * (specular ? 0.45 : 0.75), specular, stepSize);
        if (stepSize <= 0.0)
        {
            escaped = true;
            break;
        }

        float hitCoverage = 1.0;
        if (specular && !refined && previousOpacity < 0.35 && voxel.a >= 0.35 && step > 0)
        {
            float hitT = lerp(previousT, t, (0.35 - previousOpacity) / max(1e-4, voxel.a - previousOpacity));
            float refinedSize;
            float4 hit = WorldGiSampleCone(originWS + dirWS * hitT, dirWS, max(voxelSize * 0.35, hitT * aperture), true, true, refinedSize);
            if (hit.a > 0.05)
                voxel.rgb = lerp(voxel.rgb, hit.rgb, saturate(hit.a * 1.35));
            hitCoverage = lerp(0.55, 1.0, saturate((t - hitT) / max(t - previousT, 1e-4)));
            refined = true;
        }

        float absorption = specular ? 3.0 : (voxel.a > 0.45 ? 4.0 : 1.6);
        float sampleAlpha = voxel.a > 0.94 ? 1.0 : saturate(1.0 - exp(-voxel.a * absorption * stepFrac * hitCoverage));
        float weight = (1.0 - accumAlpha) * sampleAlpha;
        accumRadiance += voxel.rgb * weight;
        accumAlpha += weight;

        previousT = t;
        previousOpacity = voxel.a;
        t += stepFrac * stepSize;
    }

    // For open-air diffuse cones that have not hit anything yet, run a cheap opacity-only
    // march through outer Level 3 all the way to the clipmap boundary (~58m) so horizontal
    // and under-canopy cones genuinely reach open sky while 1m indoor walls stay 100% watertight.
    if (!specular && !escaped && accumAlpha < 0.78 && dirWS.y > -0.15)
    {
        const int outerLevel = WORLDGI_LEVEL_COUNT - 1;
        float outerVoxel = _WorldGiClipmapLevels[outerLevel].w;
        float4 outerOrigin = _WorldGiClipmapOrigins[outerLevel];
        float3 outerMin = _WorldGiClipmapLevels[outerLevel].xyz;
        [loop]
        for (int s = 0; s < 8; s++)
        {
            float3 p = originWS + dirWS * t;
            if (WorldGiGridEdgeDistance(p, outerOrigin.w) <= 3.05)
            {
                escaped = true;
                break;
            }
            float3 cell = (p - outerMin) * outerOrigin.w + outerOrigin.xyz;
            float op = WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelOpacity, sampler_WorldGiVoxelRadPosX), cell, outerLevel).r;
            float outerAlpha = op > 0.42 ? 1.0 : saturate(1.0 - exp(-op * 1.6));
            accumAlpha += (1.0 - accumAlpha) * outerAlpha;
            if (accumAlpha >= 0.90)
                break;
            // Steps 0..2 stay <= 1.8m (first two < 1.0m) so 1m indoor walls/roofs within 11m+ stay watertight;
            // steps 3..7 accelerate cleanly to the 58m sky rim in 8 total taps.
            float mult = s < 2 ? 0.45 : (s == 2 ? 0.90 : (s == 3 ? 1.60 : 5.50));
            t += outerVoxel * mult;
        }
        if (!escaped && accumAlpha < 0.08 && dirWS.y > 0.0)
            escaped = true;
    }

    // Do not add residual sky unless the cone genuinely escaped the clipmap (prevents sealed-room sky leaks).
    float skyVis = saturate((0.92 - accumAlpha) / 0.92);
    float skyHemi = saturate(dirWS.y * 0.5 + 0.5);
    if (specular && escaped)
        accumRadiance += skyColor * (skyVis * (0.40 + 0.60 * skyHemi));
    else if (escaped && skyVis > 0.0)
        accumRadiance += WorldGiDaylightRadiance(skyColor, max(0.0, dirWS.y)) * skyVis * smoothstep(-0.15, 0.02, dirWS.y);

    return accumRadiance;
}

float WorldGiSampleSurfaceOpacity(float3 posWS, int level)
{
    float3 cell = (posWS - _WorldGiClipmapLevels[level].xyz) * _WorldGiClipmapOrigins[level].w + _WorldGiClipmapOrigins[level].xyz;
    return WorldGiSampleToroidal(TEXTURE3D_ARGS(_WorldGiVoxelOpacity, sampler_WorldGiVoxelRadPosX), cell, level).r;
}

// Push cone origins cleanly outside the surface's own voxel shell so non-grid-aligned
// triangle meshes (spheres, cylinders, pedestals) never self-occlude into rectangular dark patches.
float3 WorldGiSafeConeOrigin(float3 posWS, float3 normalWS, float3 extraDir, float voxelSize, int level, float baseNormalOffset, float extraOffset)
{
    float3 originWS = posWS + normalWS * (voxelSize * baseNormalOffset) + extraDir * (voxelSize * extraOffset);
    float solidity = WorldGiSampleSurfaceOpacity(originWS, level);
    [branch]
    if (solidity > 0.45)
    {
        float3 pushedWS = posWS + normalWS * (voxelSize * (baseNormalOffset + 0.55)) + extraDir * (voxelSize * extraOffset);
        float pushedSolidity = WorldGiSampleSurfaceOpacity(pushedWS, level);
        if (pushedSolidity < solidity)
        {
            originWS = pushedWS;
        }
        else
        {
            float3 nearAir = posWS + normalWS * (voxelSize * 0.20);
            float nearSolidity = WorldGiSampleSurfaceOpacity(nearAir, level);
            if (nearSolidity < solidity)
                originWS = lerp(nearAir, originWS, saturate((0.45 - nearSolidity) / max(1e-4, solidity - nearSolidity)));
        }
    }
    return originWS;
}

// Reconstruct irradiance on the receiver plane. Never interpolate across a
// wall or between opposing normals. Off-axis and missing samples use cones.
float4 WorldGiReceiverLight(float3 p, float3 n, int level)
{
    float3 axis = abs(n);
    float major = max(axis.x, max(axis.y, axis.z));
    if (major < 0.85) return 0;
    int3 normal = (int3)(sign(n) * step(0.8, abs(n)));
    uint face = normal.x != 0 ? (normal.x > 0 ? 1u : 2u) :
                normal.y != 0 ? (normal.y > 0 ? 3u : 4u) : (normal.z > 0 ? 5u : 6u);
    int3 u = abs(normal.zxy);
    int3 v = abs(normal.yzx);
    float4 origin = _WorldGiClipmapOrigins[level];
    float3 q = (p - _WorldGiClipmapLevels[level].xyz) * origin.w - normal * 0.45;
    int3 baseCell = (int3)floor(q);
    float3 delta = frac(q) - 0.5;
    float2 f = float2(dot(delta, u), dot(delta, v));
    // A separable world-space Gaussian with compact support. Keep the radius
    // similar between adjacent cascades and reject other face directions.
    float falloff = lerp(0.48, 1.2, saturate(_WorldGiClipmapLevels[level].w * 2.0 - 0.5));
    float4 sum = 0;
    float total = 0;
    [loop]
    for (int j = -2; j <= 2; ++j)
    [unroll]
    for (int i = -2; i <= 2; ++i)
    {
        int3 cell = baseCell + i*u + j*v;
        int3 addr = WorldGiSurfaceAddress(WorldGiPhysicalCell(cell, (int3)origin.xyz, level), face - 1u);
        uint packed = _WorldGiSurfaceLight.Load(int4(addr, 0));
        float2 d = float2(i,j) - f;
        float w = exp2(-falloff * dot(d,d)) * saturate(2.5 - max(abs(d.x), abs(d.y)));
        total += w;
        if ((packed >> 27u) != face || !WorldGiInsideGrid(cell)) continue;
        sum += float4(WorldGiUnpackSurfaceLight(packed), 1) * w;
    }
    float confidence = smoothstep(0.035, 0.36, sum.a / total) * smoothstep(0.85, 0.98, major);
    return float4(sum.rgb / max(1e-5, sum.a), confidence);
}

// Integrate 5 world-space-deterministic, fully symmetric cosine-weighted cones (1 zenith + 4 diagonal at
// 65 deg from normal = 25 deg above tangent plane). Zero screen-space phase jitter and zero frame-index
// noise guarantee 100% static/motion pixel stability while letting under-canopy surfaces see open horizon
// sky, eliminating zenith donut holes, and keeping vertical walls/trunks strictly symmetric.
float3 WorldGiTraceFarFieldDiffuse(float3 posWS, float3 geoNormalWS, float3 bentNormalWS, float3 skyColor)
{
    int level = WorldGiSurfaceLevel(posWS);
    float voxelSize = _WorldGiClipmapLevels[level].w;
    float3 N = normalize(bentNormalWS);
    float edgeWeight = WorldGiGridEdgeWeight(posWS, WORLDGI_LEVEL_COUNT - 1);
    float3 fallbackSky = WorldGiOutdoorFallbackIrradiance(N, skyColor);
    if (edgeWeight <= 1e-3)
        return fallbackSky;

    float4 cached = WorldGiReceiverLight(posWS, geoNormalWS, level);
    // Give overlap a wide shoulder rather than changing the transport
    // scale within just four cells as the camera approaches.
    float fineWeight = smoothstep(3.05, 13.0, WorldGiGridEdgeDistance(posWS, _WorldGiClipmapOrigins[level].w));
    if (level < WORLDGI_LEVEL_COUNT - 1 && fineWeight < 0.999)
    {
        float4 coarse = WorldGiReceiverLight(posWS, geoNormalWS, level + 1);
        float2 weights = float2(cached.a * fineWeight, coarse.a * (1.0 - fineWeight));
        cached.a = weights.x + weights.y;
        cached.rgb = (cached.rgb * weights.x + coarse.rgb * weights.y) / max(cached.a, 1e-5);
    }
    if (cached.a >= 0.999)
        return lerp(fallbackSky, cached.rgb, edgeWeight);

    // Fast single-tap self-occlusion guard for non-grid-aligned triangle meshes (spheres, cylinders, pedestals).
    float3 originWS = posWS + geoNormalWS * (voxelSize * 0.65);
    if (WorldGiSampleSurfaceOpacity(originWS, level) > 0.65)
        originWS += geoNormalWS * (voxelSize * 0.50);

    // Anchor the azimuth strictly to the receiver's geometric normal for 100% camera-invariant stability.
    float3 up = abs(geoNormalWS.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 receiverTangent = normalize(cross(up, geoNormalWS));
    float3 T = normalize(receiverTangent - N * dot(receiverTangent, N));
    float3 B = cross(N, T);

    // Exact left-right AND up-down symmetric 5-cone cosine-weighted quadrature:
    // Cone 0: zenith along N (weight 0.24).
    // Cones 1..4: 65-degree diagonal cones (cos = 0.4226, sin/sqrt(2) = 0.6409), weight 0.19 each.
    static const float3 dirs[5] =
    {
        float3( 0.0,        0.0,        1.0),
        float3( 0.6408564,  0.6408564,  0.4226183),
        float3(-0.6408564,  0.6408564,  0.4226183),
        float3( 0.6408564, -0.6408564,  0.4226183),
        float3(-0.6408564, -0.6408564,  0.4226183)
    };
    static const float weights[5] = { 0.24, 0.19, 0.19, 0.19, 0.19 };

    float3 sum = 0.0;
    [unroll]
    for (int cone = 0; cone < 5; cone++)
    {
        float3 d = dirs[cone];
        float3 coneDir = N * d.z + T * d.x + B * d.y;
        float alignment = dot(coneDir, geoNormalWS);
        coneDir = normalize(coneDir + geoNormalWS * max(0.0, 0.08 - alignment));
        sum += weights[cone] * WorldGiTraceSingleCone(originWS, coneDir, voxelSize, skyColor, 0.85, false, 0.0);
    }
    return lerp(fallbackSky, lerp(sum, cached.rgb, cached.a), edgeWeight);
}

// Traces a single glossy specular cone along reflDirWS through the 6-face face-aligned uniform grid.
float3 WorldGiTraceSpecularCone(float3 posWS, float3 normalWS, float3 reflDirWS, float perceptualRoughness, float3 skyColor, float jitter)
{
    int level = WorldGiSurfaceLevel(posWS);
    float voxelSize = WorldGiSurfaceVoxelSize(posWS);
    float edgeWeight = WorldGiGridEdgeWeight(posWS, WORLDGI_LEVEL_COUNT - 1);
    float3 fallbackSky = WorldGiOutdoorFallbackIrradiance(reflDirWS, skyColor);
    if (edgeWeight <= 1e-3)
        return fallbackSky;

    float3 originWS = WorldGiSafeConeOrigin(posWS, normalWS, reflDirWS, voxelSize, level, 0.55, 0.20);

    float aperture = lerp(0.16, 0.72, perceptualRoughness * perceptualRoughness);
    float3 reflected = WorldGiTraceSingleCone(originWS, reflDirWS, voxelSize, fallbackSky, aperture, true, jitter);
    return lerp(fallbackSky, reflected, edgeWeight);
}

#endif
