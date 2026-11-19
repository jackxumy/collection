#ifndef SHORE_INTERACTION_INCLUDED
#define SHORE_INTERACTION_INCLUDED

TEXTURE2D(_ShoreInteractionField);
SAMPLER(sampler_ShoreInteractionField);
TEXTURE2D(_ShoreWaterState);
SAMPLER(sampler_ShoreWaterState);
float4 _ShoreInteractionBounds; // origin XZ, inverse extent XZ

float4 ReadShoreInteraction(float2 xz)
{
    float2 uv = (xz - _ShoreInteractionBounds.xy) * _ShoreInteractionBounds.zw;
    [branch] if (_ShoreInteractionBounds.z <= 0.0 || any(uv <= 0.0) || any(uv >= 1.0))
        return 0;
    float edge = saturate(min(min(uv.x, uv.y), min(1.0 - uv.x, 1.0 - uv.y)) * 18.0);
    return SAMPLE_TEXTURE2D_LOD(_ShoreInteractionField, sampler_ShoreInteractionField, uv, 0) * edge;
}

float2 SampleShoreWater(float2 xz)
{
    float2 uv = (xz - _ShoreInteractionBounds.xy) * _ShoreInteractionBounds.zw;
    [branch] if (_ShoreInteractionBounds.z <= 0.0 || any(uv <= 0.0) || any(uv >= 1.0))
        return 0;
    return SAMPLE_TEXTURE2D_LOD(_ShoreWaterState, sampler_ShoreWaterState, uv, 0).ra;
}

float2 ShoreRippleSlope(float2 xz, float footprint)
{
    float spacing = max(.055, footprint);
    float2 x = float2(spacing, 0);
    return float2(SampleShoreWater(xz + x).x - SampleShoreWater(xz - x).x,
        SampleShoreWater(xz + x.yx).x - SampleShoreWater(xz - x.yx).x) / (2.0 * spacing);
}

#endif
