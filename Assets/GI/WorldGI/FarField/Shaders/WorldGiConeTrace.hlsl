#ifndef COLLECTION_WORLDGI_CONETRACE_INCLUDED
#define COLLECTION_WORLDGI_CONETRACE_INCLUDED

TEXTURE3D(_WorldGiVoxelRadPosX);
TEXTURE3D(_WorldGiVoxelRadNegX);
TEXTURE3D(_WorldGiVoxelRadPosY);
TEXTURE3D(_WorldGiVoxelRadNegY);
TEXTURE3D(_WorldGiVoxelRadPosZ);
TEXTURE3D(_WorldGiVoxelRadNegZ);

TEXTURE3D(_WorldGiVoxelRadMip1PosX);
TEXTURE3D(_WorldGiVoxelRadMip1NegX);
TEXTURE3D(_WorldGiVoxelRadMip1PosY);
TEXTURE3D(_WorldGiVoxelRadMip1NegY);
TEXTURE3D(_WorldGiVoxelRadMip1PosZ);
TEXTURE3D(_WorldGiVoxelRadMip1NegZ);

TEXTURE3D(_WorldGiVoxelOpacity);
TEXTURE3D(_WorldGiVoxelOpacityMip1);
SAMPLER(sampler_WorldGiVoxelRadPosX);

float4 _WorldGiClipmapLevels[3];  // [0]: xyz = minWS, w = voxelSize (single uniform 128x64x128 grid, zero LOD)
float4 _WorldGiClipmapOrigins[3]; // [0]: xyz = toroidal origin [0..Res)
float4 _WorldGiSunDir;
float4 _WorldGiSunColor;

// Samples the 6-face watertight uniform 128x64x128 toroidal 3D radiance volume with face-plane alignment.
// Each cardinal face k physically lies on the boundary of its voxel (+0.5 * faceNormal from voxel center),
// so shifting the lookup by -0.5 * faceNormal maps the physical face plane directly to texel center (i + 0.5)
// and guarantees ZERO trilinear bleed from the exterior backside of any 1-block wall, roof, or floor!
float4 WorldGiSampleGridSixFace(float3 posWS, float3 rayDirWS, bool includeCenterOpacity, out bool inside)
{
    float3 levelMin = _WorldGiClipmapLevels[0].xyz;
    float voxelSize = max(_WorldGiClipmapLevels[0].w, 1e-4);
    float3 logical = (posWS - levelMin) / voxelSize;

    if (any(logical < 1.0) ||
        logical.x >= 127.0 || logical.y >= 63.0 || logical.z >= 127.0)
    {
        inside = false;
        return 0.0;
    }

    inside = true;
    float3 origin = _WorldGiClipmapOrigins[0].xyz;
    const float3 invRes = float3(1.0 / 128.0, 1.0 / 64.0, 1.0 / 128.0);

    float3 hitFace = -rayDirWS;
    float3 w = hitFace * hitFace;

    float4 sX = 0.0, sY = 0.0, sZ = 0.0;

    if (w.x > 1e-4)
    {
        if (hitFace.x >= 0.0)
        {
            float3 uvwX = frac((logical + origin + float3(-0.5, 0.0, 0.0)) * invRes);
            sX = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadPosX, sampler_WorldGiVoxelRadPosX, uvwX, 0);
        }
        else
        {
            float3 uvwX = frac((logical + origin + float3(0.5, 0.0, 0.0)) * invRes);
            sX = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadNegX, sampler_WorldGiVoxelRadPosX, uvwX, 0);
        }
    }

    if (w.y > 1e-4)
    {
        if (hitFace.y >= 0.0)
        {
            float3 uvwY = frac((logical + origin + float3(0.0, -0.5, 0.0)) * invRes);
            sY = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadPosY, sampler_WorldGiVoxelRadPosX, uvwY, 0);
        }
        else
        {
            float3 uvwY = frac((logical + origin + float3(0.0, 0.5, 0.0)) * invRes);
            sY = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadNegY, sampler_WorldGiVoxelRadPosX, uvwY, 0);
        }
    }

    if (w.z > 1e-4)
    {
        if (hitFace.z >= 0.0)
        {
            float3 uvwZ = frac((logical + origin + float3(0.0, 0.0, -0.5)) * invRes);
            sZ = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadPosZ, sampler_WorldGiVoxelRadPosX, uvwZ, 0);
        }
        else
        {
            float3 uvwZ = frac((logical + origin + float3(0.0, 0.0, 0.5)) * invRes);
            sZ = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadNegZ, sampler_WorldGiVoxelRadPosX, uvwZ, 0);
        }
    }

    float3 radSum = sX.rgb * w.x + sY.rgb * w.y + sZ.rgb * w.z;
    float openW = sX.a * w.x + sY.a * w.y + sZ.a * w.z;
    float3 rad = openW > 1e-4 ? (radSum / openW) : 0.0;

    float opacity = max(sX.a, max(sY.a, sZ.a));
    if (includeCenterOpacity)
    {
        // Smooth trilinear solidity plugs buried 45-degree corner blocks (whose interior faces are closed)
        // without nearest-neighbor voxel blockiness or near-origin self-shadowing.
        float3 uvwCenter = frac((logical + origin) * invRes);
        float solidSmooth = SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelOpacity, sampler_WorldGiVoxelRadPosX, uvwCenter, 0).r;
        opacity = max(opacity, solidSmooth);
    }

    return float4(rad, opacity);
}

// Smoothly fades to 0 only near the outer edge of the 128m x 64m x 128m uniform grid (beyond ~56m radius).
float WorldGiGridEdgeWeight(float3 posWS)
{
    float3 levelMin = _WorldGiClipmapLevels[0].xyz;
    float voxelSize = max(_WorldGiClipmapLevels[0].w, 1e-4);
    float3 logical = (posWS - levelMin) / voxelSize;
    float3 dMin = logical;
    float3 dMax = float3(128.0, 64.0, 128.0) - logical;
    float minDist = min(min(min(dMin.x, dMax.x), min(dMin.y, dMax.y)), min(dMin.z, dMax.z));
    return saturate((minDist - 1.5) * (1.0 / 8.0));
}

// Physically matched outdoor hemispherical fallback (only used beyond ~60m outside the uniform grid).
float3 WorldGiOutdoorFallbackIrradiance(float3 dirWS, float3 skyColor)
{
    float skyHemi = saturate(dirWS.y * 0.5 + 0.5);
    float sunUp = saturate(_WorldGiSunDir.y * 1.5);
    float3 skyTerm = skyColor * (0.40 + 0.60 * skyHemi);
    float3 groundBounce = _WorldGiSunColor.rgb * (sunUp * float3(0.32, 0.32, 0.22)) + skyColor * 0.25;
    return lerp(groundBounce, skyTerm, saturate(skyHemi * 1.15 - 0.05));
}

// Traces a single watertight diffuse cone through the 6-face face-aligned 128x64x128 volume.
float3 WorldGiTraceSingleCone(float3 originWS, float3 dirWS, float voxelSize, float3 skyColor)
{
    float3 accumRadiance = 0.0;
    float accumAlpha = 0.0;

    float t = voxelSize * 0.35;

    [loop]
    for (int step = 0; step < 22; step++)
    {
        if (accumAlpha >= 0.94)
            break;

        // Sub-voxel 0.55 step near the surface for zero banding, widening to 0.95 (<1.0, never tunnels 1-block walls)
        // for ~19m reach so large sealed rooms never falsely fall through to skyColor.
        float stepFrac = (step < 6) ? 0.55 : 0.95;
        float stepLen = voxelSize * stepFrac;

        float3 samplePos = originWS + dirWS * t;
        bool inside = false;
        float4 voxel = WorldGiSampleGridSixFace(samplePos, dirWS, t >= voxelSize * 0.85, inside);
        if (!inside)
            break;

        float sampleAlpha = saturate(1.0 - exp(-voxel.a * 3.0 * stepFrac));
        float weight = (1.0 - accumAlpha) * sampleAlpha;
        accumRadiance += voxel.rgb * weight;
        accumAlpha += weight;

        t += stepLen;
    }

    float skyVis = saturate(1.0 - accumAlpha);
    float skyHemi = saturate(dirWS.y * 0.5 + 0.5);
    accumRadiance += skyColor * (skyVis * (0.40 + 0.60 * skyHemi));

    return accumRadiance;
}

// Traces 6 cosine-weighted diffuse cones around geometric face normal (1 center + 5 pentagon cones at 52 deg).
// Using geoNormalWS for origin offset and basis treats multi-block walls/floors as one continuous uniform plane!
float3 WorldGiTraceFarFieldDiffuse(float3 posWS, float3 geoNormalWS, float3 shadingNormalWS, float3 skyColor)
{
    float voxelSize = max(_WorldGiClipmapLevels[0].w, 0.25);
    float3 N = normalize(geoNormalWS);
    float edgeWeight = WorldGiGridEdgeWeight(posWS);
    float3 fallbackSky = WorldGiOutdoorFallbackIrradiance(N, skyColor);
    if (edgeWeight <= 1e-3)
        return fallbackSky;

    // Face-aligned sampling keeps zero bleed even right next to the wall, so a small 0.25-voxel normal offset suffices!
    float3 originWS = posWS + N * (voxelSize * 0.25);

    float3 up = abs(N.y) < 0.99 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 T = normalize(cross(up, N));
    float3 B = cross(N, T);

    const float c52 = 0.6156615;
    const float s52 = 0.7880108;

    float3 sum = 0.20 * WorldGiTraceSingleCone(originWS, N, voxelSize, skyColor);
    sum += 0.16 * WorldGiTraceSingleCone(originWS, normalize(N * c52 + (T *  1.000000 + B *  0.000000) * s52), voxelSize, skyColor);
    sum += 0.16 * WorldGiTraceSingleCone(originWS, normalize(N * c52 + (T *  0.309017 + B *  0.951057) * s52), voxelSize, skyColor);
    sum += 0.16 * WorldGiTraceSingleCone(originWS, normalize(N * c52 + (T * -0.809017 + B *  0.587785) * s52), voxelSize, skyColor);
    sum += 0.16 * WorldGiTraceSingleCone(originWS, normalize(N * c52 + (T * -0.809017 + B * -0.587785) * s52), voxelSize, skyColor);
    sum += 0.16 * WorldGiTraceSingleCone(originWS, normalize(N * c52 + (T *  0.309017 + B * -0.951057) * s52), voxelSize, skyColor);

    return lerp(fallbackSky, sum, edgeWeight);
}

// Traces a single glossy specular cone along reflDirWS through the 6-face face-aligned uniform grid.
float3 WorldGiTraceSpecularCone(float3 posWS, float3 normalWS, float3 reflDirWS, float perceptualRoughness, float3 skyColor)
{
    float voxelSize = max(_WorldGiClipmapLevels[0].w, 0.25);
    float edgeWeight = WorldGiGridEdgeWeight(posWS);
    float3 fallbackSky = WorldGiOutdoorFallbackIrradiance(reflDirWS, skyColor);
    if (edgeWeight <= 1e-3)
        return fallbackSky;

    float3 originWS = posWS + normalWS * (voxelSize * 0.25);
    float stepScale = lerp(0.55, 0.90, saturate(perceptualRoughness * perceptualRoughness));

    float3 accumRadiance = 0.0;
    float accumAlpha = 0.0;
    float t = voxelSize * 0.40;

    [loop]
    for (int step = 0; step < 18; step++)
    {
        if (accumAlpha >= 0.96)
            break;

        float3 samplePos = originWS + reflDirWS * t;
        bool inside = false;
        float4 voxel = WorldGiSampleGridSixFace(samplePos, reflDirWS, t >= voxelSize * 0.85, inside);
        if (!inside)
            break;

        float sampleAlpha = saturate(1.0 - exp(-voxel.a * 2.4 * stepScale));
        float weight = (1.0 - accumAlpha) * sampleAlpha;
        accumRadiance += voxel.rgb * weight;
        accumAlpha += weight;

        t += voxelSize * stepScale;
    }

    float skyVis = saturate(1.0 - accumAlpha);
    accumRadiance += fallbackSky * skyVis;
    return lerp(fallbackSky, accumRadiance, edgeWeight);
}

#endif // COLLECTION_WORLDGI_CONETRACE_INCLUDED
