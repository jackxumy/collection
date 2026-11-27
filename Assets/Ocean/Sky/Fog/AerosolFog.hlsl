#ifndef SKY_AEROSOL_FOG_INCLUDED
#define SKY_AEROSOL_FOG_INCLUDED

// Sea-relative layer in world coordinates: bottom, top, extinction (m^-1), steps.
float4 _WorldFogLayer;
float3 _WorldFogSky, _WorldFogSun;
float _WorldFogBeamStrength;
static const float WorldFogDistance = 6000.0;

float FogDensity(float altitude)
{
    float height = (altitude - _WorldFogLayer.x) / max(1.0, _WorldFogLayer.y - _WorldFogLayer.x);
    return _WorldFogLayer.z * step(0.0, height) * exp(-1.4 * max(0.0, height)) *
        (1.0 - smoothstep(10.0 / 14.0, 1.0, height));
}

float FogSunOpticalDepth(float altitude, float elevation)
{
    float bottom = max(altitude, _WorldFogLayer.x);
    float width = max(0.0, _WorldFogLayer.y - bottom) * 0.25;
    float column = 0;
    [unroll] for (int i = 0; i < 4; i++)
        column += FogDensity(bottom + (i + 0.5) * width);
    return column * width / max(0.002, elevation);
}

#endif
