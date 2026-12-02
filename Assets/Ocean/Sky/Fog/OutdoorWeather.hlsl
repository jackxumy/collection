#ifndef COLLECTION_OUTDOOR_WEATHER_INCLUDED
#define COLLECTION_OUTDOOR_WEATHER_INCLUDED

#define FOG_OUTDOOR_SHELTER
float4 _WeatherShelterMin;
float3 _WeatherShelterMax;

float2 WeatherShelterInterval(float3 origin, float3 ray)
{
    if (_WeatherShelterMin.w < 0.5)
        return 0.0;
    float3 inverse = rcp(lerp(-1.0, 1.0, step(0.0, ray)) * max(abs(ray), 1e-7));
    float3 a = (_WeatherShelterMin.xyz - origin) * inverse;
    float3 b = (_WeatherShelterMax - origin) * inverse;
    float3 lo = min(a, b), hi = max(a, b);
    float enter = max(0.0, max(lo.x, max(lo.y, lo.z)));
    return float2(enter, max(enter, min(hi.x, min(hi.y, hi.z))));
}

float OutdoorFogFraction(float start, float end, float limit, float2 shelter)
{
    end = min(end, limit);
    float covered = max(0.0, min(end, shelter.y) - max(start, shelter.x));
    return 1.0 - saturate(covered / max(1e-6, end - start));
}

#endif

