#ifndef WATER_VERTEX_INCLUDED
#define WATER_VERTEX_INCLUDED

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Shore/IslandShore.hlsl"
#include "Shore/Interactions/ShoreInteraction.hlsl"
#include "WaterSurface.hlsl"

struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    float2 restXZ : TEXCOORD1;
    float2 skirtXZ : TEXCOORD2;
    float shoreSpacing : TEXCOORD3;
};

Varyings Vert(float3 positionOS : POSITION, float2 gridSample : TEXCOORD0)
{
    Varyings output;
    float3 rest = TransformObjectToWorld(positionOS);
    float2 center = TransformObjectToWorld(float3(0, 0, 0)).xz;
    // Displacement (Gerstner swell + FFT wind sea) fades out before the grid edge so the
    // grid joins the flat far skirt without cracks. Far waves are still shaded per pixel.
    float halfSize = _WaveSettings.z;
    float weight = 1.0 - smoothstep(halfSize * 0.6, halfSize * 0.95, distance(rest.xz, center));
    float shoreSpacing = gridSample.x > 0.0 ? gridSample.x : halfSize;
    float3 position = rest;
    IslandShoreSample shore = SampleIslandShore(rest);
    [branch] if (weight > 0.0 && IslandShoalWeight(shore) < 1.0)
    {
        float3 displaced = rest;
        displaceSea(displaced, max(gridSample.x, 0.01));
        position = lerp(rest, displaced, weight);
    }
    ShapeIslandWave(rest, shore, position);
    position.y += SampleShoreWater(position.xz).x * (1.0 - smoothstep(.15, .42, shoreSpacing));
    output.positionWS = position;
    output.restXZ = rest.xz;
    output.skirtXZ = positionOS.xz;
    output.shoreSpacing = shoreSpacing;
    output.positionCS = TransformWorldToHClip(position);
    return output;
}

#endif
