#ifndef COLLECTION_WORLDGI_CONETRACE_INCLUDED
#define COLLECTION_WORLDGI_CONETRACE_INCLUDED

TEXTURE3D(_WorldGiVoxelRadiance);
SAMPLER(sampler_WorldGi_trilinear_clamp);

float4 _WorldGiClipmapLevels[3];  // xyz = minWS, w = voxelSize
float4 _WorldGiClipmapOrigins[3]; // xyz = toroidal origin [0..Res)

// Samples a specific cascade level (0..2) with hardware trilinear filtering
// while clamping Z strictly inside the level's 64-slice band to prevent inter-level bleed.
float4 WorldGiSampleClipmapLevel(float3 posWS, int level, out bool inside)
{
    float3 levelMin = _WorldGiClipmapLevels[level].xyz;
    float voxelSize = _WorldGiClipmapLevels[level].w;
    float3 logical = (posWS - levelMin) / max(voxelSize, 1e-4);

    if (any(logical < 0.5) ||
        logical.x >= 63.5 || logical.y >= 31.5 || logical.z >= 63.5)
    {
        inside = false;
        return 0.0;
    }

    inside = true;
    float3 origin = _WorldGiClipmapOrigins[level].xyz;
    float u = frac((logical.x + origin.x) * (1.0 / 64.0));
    float v = frac((logical.y + origin.y) * (1.0 / 32.0));
    float wLocal = frac((logical.z + origin.z) * (1.0 / 64.0));

    // Clamp W inside [level*64 + 0.5, level*64 + 63.5] / 192.0 so level boundaries never bleed.
    float wSlice = clamp(wLocal * 64.0, 0.5, 63.5) + float(level) * 64.0;
    float w = wSlice * (1.0 / 192.0);

    return SAMPLE_TEXTURE3D_LOD(_WorldGiVoxelRadiance, sampler_WorldGi_trilinear_clamp, float3(u, v, w), 0);
}

// Samples the finest cascade whose voxelSize >= desiredDiameter and contains posWS.
float4 WorldGiSampleClipmap(float3 posWS, float desiredDiameter, out bool hitVolume)
{
    hitVolume = false;
    float baseSize = _WorldGiClipmapLevels[0].w;
    int startLevel = 0;
    if (desiredDiameter > baseSize * 2.2)
        startLevel = 1;
    if (desiredDiameter > baseSize * 4.4)
        startLevel = 2;

    float4 result = 0.0;
    [unroll]
    for (int level = 0; level < 3; level++)
    {
        if (hitVolume || level < startLevel)
            continue;
        bool inside = false;
        float4 val = WorldGiSampleClipmapLevel(posWS, level, inside);
        if (inside)
        {
            hitVolume = true;
            result = val;
        }
    }

    return result;
}

// Traces a single diffuse cone (~60 deg aperture) through the 3-level toroidal clipmap.
float3 WorldGiTraceSingleCone(float3 originWS, float3 dirWS, float baseVoxelSize, float3 skyColor)
{
    float3 accumRadiance = 0.0;
    float accumAlpha = 0.0;

    float t = baseVoxelSize * 1.15;
    const float aperture = 1.15; // tan(halfAngle) * 2 for ~60 deg diffuse cone

    [unroll]
    for (int step = 0; step < 7; step++)
    {
        if (accumAlpha >= 0.96)
            break;

        float diam = max(baseVoxelSize, t * aperture);
        float3 samplePos = originWS + dirWS * t;

        bool inside = false;
        float4 voxel = WorldGiSampleClipmap(samplePos, diam, inside);
        if (!inside)
            break;

        // Soft opacity accumulation scaled by step ratio so cones integrate smoothly.
        float sampleAlpha = saturate(voxel.a * 0.85);
        float weight = (1.0 - accumAlpha) * sampleAlpha;
        accumRadiance += voxel.rgb * weight;
        accumAlpha += weight;

        t += max(baseVoxelSize * 0.85, diam * 0.72);
    }

    // Unoccluded cone fraction receives real-time sky irradiance (closed caves have accumAlpha -> 1 => pitch black).
    float skyVis = saturate(1.0 - accumAlpha);
    // Weight sky slightly toward upper hemisphere.
    float skyHemi = saturate(dirWS.y * 0.5 + 0.5);
    accumRadiance += skyColor * (skyVis * (0.35 + 0.65 * skyHemi));

    return accumRadiance;
}

// Traces 5 cosine-weighted diffuse cones around bentNormalWS (0 random noise, hardware trilinear smooth).
float3 WorldGiTraceFarFieldDiffuse(float3 posWS, float3 normalWS, float3 bentNormalWS, float3 skyColor)
{
    float baseVoxelSize = max(_WorldGiClipmapLevels[0].w, 0.1);
    float3 originWS = posWS + normalWS * (baseVoxelSize * 1.15);

    float3 N = normalize(bentNormalWS);
    float3 up = abs(N.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 T = normalize(cross(up, N));
    float3 B = cross(N, T);

    // 1 center cone + 4 cones tilted 60 degrees around N (cos60 = 0.5, sin60 = 0.8660254)
    const float c60 = 0.5;
    const float s60 = 0.8660254;

    float3 sum = 0.0;
    sum += 0.28 * WorldGiTraceSingleCone(originWS, N, baseVoxelSize, skyColor);
    sum += 0.18 * WorldGiTraceSingleCone(originWS, normalize(N * c60 + T * s60), baseVoxelSize, skyColor);
    sum += 0.18 * WorldGiTraceSingleCone(originWS, normalize(N * c60 - T * s60), baseVoxelSize, skyColor);
    sum += 0.18 * WorldGiTraceSingleCone(originWS, normalize(N * c60 + B * s60), baseVoxelSize, skyColor);
    sum += 0.18 * WorldGiTraceSingleCone(originWS, normalize(N * c60 - B * s60), baseVoxelSize, skyColor);

    return sum;
}

// Traces a single glossy specular cone along reflDirWS whose aperture adapts to perceptual roughness.
float3 WorldGiTraceSpecularCone(float3 posWS, float3 normalWS, float3 reflDirWS, float perceptualRoughness, float3 skyColor)
{
    float baseVoxelSize = max(_WorldGiClipmapLevels[0].w, 0.1);
    float3 originWS = posWS + normalWS * (baseVoxelSize * 1.15);

    // Narrow aperture for smooth surfaces, wider aperture for rough surfaces.
    float aperture = lerp(0.14, 1.05, saturate(perceptualRoughness * perceptualRoughness));
    float3 accumRadiance = 0.0;
    float accumAlpha = 0.0;
    float t = baseVoxelSize * 1.1;

    [unroll]
    for (int step = 0; step < 8; step++)
    {
        if (accumAlpha >= 0.96)
            break;

        float diam = max(baseVoxelSize, t * aperture);
        float3 samplePos = originWS + reflDirWS * t;

        bool inside = false;
        float4 voxel = WorldGiSampleClipmap(samplePos, diam, inside);
        if (!inside)
            break;

        float sampleAlpha = saturate(voxel.a * 0.9);
        float weight = (1.0 - accumAlpha) * sampleAlpha;
        accumRadiance += voxel.rgb * weight;
        accumAlpha += weight;

        t += max(baseVoxelSize * 0.75, diam * 0.65);
    }

    float skyVis = saturate(1.0 - accumAlpha);
    float skyHemi = saturate(reflDirWS.y * 0.5 + 0.5);
    accumRadiance += skyColor * (skyVis * (0.35 + 0.65 * skyHemi));
    return accumRadiance;
}

#endif // COLLECTION_WORLDGI_CONETRACE_INCLUDED
