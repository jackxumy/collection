#ifndef SKY_FOG_CLOUD_SHADOW_INCLUDED
#define SKY_FOG_CLOUD_SHADOW_INCLUDED

#include "../Clouds/CloudVolume.hlsl"

TEXTURE2D(_FogCloudShadowTexture);
TEXTURE2D(_FogCloudShadowNextTexture);
SAMPLER(sampler_FogCloudShadowTexture);
float _FogCloudShadowBlend;
// XZ corner, inverse width in metres, texels per metre.
float4 _FogCloudShadowRegion;

float TraceFogCloudSunVisibility(float3 position, float shadowFootprint)
{
    float enter, exit;
    if (!CloudRayInterval(position, _CollectionSunDirection, CloudDrawDistance(), enter, exit))
        return 1.0;

    // Account for the footprint of the view segment and the solar disc at the
    // cloud layer. At low sun angles a small height change travels far in XZ.
    float width = (exit - enter) * 0.25;
    float penumbra = (enter + exit) * 0.00465 / max(0.06, _CollectionSunDirection.y);
    float3 mips = CloudFilterMips(max(shadowFootprint, max(width * 0.5, penumbra)));
    float column = 0;
    [unroll] for (int i = 0; i < 4; i++)
    {
        float3 samplePosition = position + _CollectionSunDirection * (enter + (i + 0.5) * width);
        column += CloudDensities(samplePosition, false, mips.x, mips.y, mips.z).x;
    }
    return exp(-column * width * 0.85 * _CollectionCloudLayer.z);
}

float FogCloudSunVisibility(float3 position, float shadowFootprint)
{
    float elevation = _CollectionSunDirection.y;
    float travel = (_CollectionCloudLayer.x - position.y) / max(1e-4, elevation);
    if (position.y >= _CollectionCloudLayer.y || travel >= CloudDrawDistance())
        return 1.0;
    if (_FogCloudShadowRegion.z <= 0.0 || travel < 0.0)
        return TraceFogCloudSunVisibility(position, shadowFootprint);

    float2 projected = position.xz + travel * _CollectionSunDirection.xz;
    float2 uv = (projected - _FogCloudShadowRegion.xy) * _FogCloudShadowRegion.z;
    float edge = min(min(uv.x, uv.y), min(1.0 - uv.x, 1.0 - uv.y));
    float lightPath = (_CollectionCloudLayer.y - position.y) / max(1e-4, elevation);
    float penumbra = lightPath * 0.0093 / max(0.06, elevation);
    // Mips average transmission itself. Filtering density before exponentiating
    // leaves high-contrast shadow transitions even with a wide sample footprint.
    float width = max(2.0 * shadowFootprint, penumbra);
    float edgeFade = smoothstep(0.0, max(0.05, width * _FogCloudShadowRegion.z), edge);
    float rangeFade = 1.0 - smoothstep(0.9, 1.0, lightPath / CloudDrawDistance());
    float useMap = edgeFade * rangeFade;
    if (useMap <= 0.0)
        return TraceFogCloudSunVisibility(position, shadowFootprint);
    float mip = log2(max(1.0, width * _FogCloudShadowRegion.w));
    float filtered = SAMPLE_TEXTURE2D_LOD(_FogCloudShadowTexture, sampler_FogCloudShadowTexture, uv, mip).r;
    [branch] if (_FogCloudShadowBlend > 0)
        filtered = lerp(filtered, SAMPLE_TEXTURE2D_LOD(_FogCloudShadowNextTexture,
            sampler_FogCloudShadowTexture, uv, mip).r, _FogCloudShadowBlend);
    if (useMap >= 0.999)
        return filtered;
    return lerp(TraceFogCloudSunVisibility(position, shadowFootprint), filtered, useMap);
}

float4 ShadowVert(uint vertexID : SV_VertexID) : SV_POSITION
{
    return GetFullScreenTriangleVertexPosition(vertexID);
}

float ShadowFrag(float4 position : SV_POSITION) : SV_Target
{
    float2 xz = _FogCloudShadowRegion.xy + position.xy / _FogCloudShadowRegion.w;
    return TraceFogCloudSunVisibility(float3(xz.x, _CollectionCloudLayer.x, xz.y),
        rcp(_FogCloudShadowRegion.w));
}

#endif
