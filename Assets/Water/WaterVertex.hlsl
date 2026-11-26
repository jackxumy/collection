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
};

Varyings Vert(float3 positionOS : POSITION, float2 gridSample : TEXCOORD0)
{
    Varyings output;
    float3 rest = TransformObjectToWorld(positionOS);
    float2 center = TransformObjectToWorld(float3(0, 0, 0)).xz;
    // Displacement (swell wave trains + FFT wind sea) fades out before the grid edge so the
    // grid joins the flat far skirt without cracks. Far waves are still shaded per pixel.
    float halfSize = _WaveSettings.z;
    float weight = 1.0 - smoothstep(halfSize * 0.6, halfSize * 0.95, distance(rest.xz, center));
    float shoreSpacing = gridSample.x > 0.0 ? gridSample.x : halfSize;
    float3 position = rest;
    [branch] if (weight > 0.0)
        position += weight * OceanDisplacement(rest.xz, max(gridSample.y > 0 ? gridSample.y : gridSample.x, .01), _OceanWaveTime,
            _SharpCrestStrength, _CapillaryStrength);
    float storm = smoothstep(2,12,_WaveTrain.w);
    float offshoreY = position.y;
    if (storm < 1)
    {
        position.y += WaveCorrection(position.xz);
        IslandShoreSample shore = SampleIslandShore(position);
        if (_IslandSolutionReady > .5 && shore.coverage > 0)
        {
            float4 water = ShoreState(shore);
            float sheet = shore.coverage * (1 - smoothstep(.08, .65, water.y));
            position.y = lerp(position.y, _IslandShoreLevels.z + water.x, sheet);
        }
    }
    if (storm > 0) position.y = lerp(position.y,IslandSurfaceHeight(position.xz,offshoreY),storm);
    position.y += SampleShoreWater(position.xz).x * (1.0 - smoothstep(.15, .42, shoreSpacing));
    output.positionWS = position;
    output.restXZ = rest.xz;
    output.skirtXZ = positionOS.xz;
    output.positionCS = TransformWorldToHClip(position);
    return output;
}

#endif
