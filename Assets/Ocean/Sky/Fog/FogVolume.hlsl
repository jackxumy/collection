#ifndef SKY_FOG_VOLUME_INCLUDED
#define SKY_FOG_VOLUME_INCLUDED

#include "FogCloudShadow.hlsl"

#if defined(FOG_SCENE_SHADOWS)
    #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonMaterial.hlsl"
    #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
    int _FogSceneShadowCascades;
#endif

float FogSceneSunVisibility(float3 position, bool filterReceiver)
{
    #if defined(FOG_SCENE_SHADOWS)
        float result = 1.0;
        float fade = GetMainLightShadowFade(position);
        [branch] if (_FogSceneShadowCascades > 0 && _MainLightShadowParams.x > 0 && fade < 1)
        {
            int cascade = _FogSceneShadowCascades > 1 ? (int)ComputeCascadeIndex(position) : 0;
            [branch] if (cascade < _FogSceneShadowCascades)
            {
                float4 coord = float4(mul(_MainLightWorldToShadow[cascade], float4(position, 1)).xyz, 0);
                [branch] if (!(BEYOND_SHADOW_FAR(coord)))
                {
                    float visibility = 1;
                    if (filterReceiver && _MainLightShadowmapSize.z > 0)
                        visibility = SampleShadowmapFilteredMediumQuality(
                            TEXTURE2D_SHADOW_ARGS(_MainLightShadowmapTexture, sampler_LinearClampCompare),
                            coord, GetMainLightShadowSamplingData());
                    else
                        visibility = SAMPLE_TEXTURE2D_SHADOW(_MainLightShadowmapTexture, sampler_LinearClampCompare, coord.xyz);
                    result = lerp(1.0, visibility, (1.0 - fade) * _MainLightShadowParams.x);
                }
            }
        }
        return result;
    #else
        return 1.0;
    #endif
}

float FogSceneSunVisibility(float3 position)
{
    return FogSceneSunVisibility(position, false);
}

// Filter comparison results over the length actually occupied by fog, so
// a palm silhouette crossing a march interval contributes fractional light.
float SceneIntervalVisibility(float3 origin, float3 ray, float start, float end)
{
    #if defined(FOG_SCENE_SHADOWS)
        float result = 1;
        [branch] if (_FogSceneShadowCascades > 0 && _CollectionSunDirection.y > 0 &&
            _MainLightShadowParams.x > 0 && GetMainLightShadowFade(origin + ray * start) < 1)
        {
            float lengthWS = end - start;
    #if defined(OCEAN_VOLUME_LOD)
            int count = (int)clamp(ceil(lengthWS / .55), 1.0, 6.0);
    #else
            int count = (int)clamp(ceil(lengthWS / .32), 2.0, 12.0);
    #endif
            float visibility = 0;
            [loop] for (int i = 0; i < count; i++)
                visibility += FogSceneSunVisibility(origin + ray * (start + (i + .5) * lengthWS / count));
            result = visibility / count;
        }
        return result;
    #else
        return 1;
    #endif
}

// x is diffuse sunlight, y is direct sunlight modulated by cloud transmission.
float2 FogSource(float3 position, float footprint, float solarPhase, bool cloudShadows)
{
    float elevation = _CollectionSunDirection.y;
    if (elevation <= 0.0) return 0;
    float sunlight = exp(-min(20.0, FogSunOpticalDepth(position.y, elevation)));
    float visibility = cloudShadows && sunlight > 1e-4 ? FogCloudSunVisibility(position, footprint) : 1.0;
    return float2((0.25 / PI) * (1.0 - sunlight) * saturate(elevation * 8.0),
        solarPhase * sunlight * visibility);
}

float4 IntegrateFog(float4 fog, float3 sourceStart, float3 sourceEnd, float opticalDepth)
{
    float transmission = exp(-opticalDepth);
    float opacity = 1.0 - transmission;
    // Mean position under Beer–Lambert extinction for a linear source.
    float mean = opticalDepth < 0.05 ? 0.5 - opticalDepth / 12.0 :
        rcp(opticalDepth) - transmission / opacity;
    return float4(fog.rgb + fog.a * opacity * lerp(sourceStart, sourceEnd, mean), fog.a * transmission);
}

void AccumulateFog(float start, float end, float limit, float cloudDistance, float density,
    float2 lightStart, float2 lightEnd, float3 origin, float3 ray, float3 ambient, inout float4 fog, inout float4 front)
{
    float clippedEnd = min(end, limit);
    if (start >= clippedEnd)
        return;

    float2 clippedLight = lerp(lightStart, lightEnd, (clippedEnd - start) / (end - start));
    if (cloudDistance > start && cloudDistance < clippedEnd)
    {
        float2 cloudLight = lerp(lightStart, lightEnd, (cloudDistance - start) / (end - start));
        float nearVis = SceneIntervalVisibility(origin, ray, start, cloudDistance);
        front = IntegrateFog(fog, ambient + _WorldFogSun * dot(lightStart, float2(1,nearVis)),
            ambient + _WorldFogSun * dot(cloudLight, float2(1,nearVis)), density * (cloudDistance - start));
        fog = front;
        start = cloudDistance;
        lightStart = cloudLight;
    }
    float visibility = SceneIntervalVisibility(origin, ray, start, clippedEnd);
    float2 weights = float2(1, visibility);
    fog = IntegrateFog(fog, ambient + _WorldFogSun * dot(lightStart, weights),
        ambient + _WorldFogSun * dot(clippedLight, weights), density * (clippedEnd - start));
    if (cloudDistance >= clippedEnd)
        front = fog;
}

float FogStep(float distance, float enter, float quality, float pixelSpread)
{
    float travel = distance - enter;
    float stepSize = 192.0 + 2.5 * travel;
    #if defined(FOG_SCENE_SHADOWS)
        // Resolve nearby tree and rock shadows before transitioning to the broad cloud march.
        stepSize = lerp(24.0 + 1.6 * travel, stepSize, smoothstep(35.0, 120.0, travel));
    #endif
#if defined(OCEAN_VOLUME_LOD)
    float stride = lerp(2.5,1.0,smoothstep(.0003,.003,_WorldFogLayer.z));
    return max(stride * stepSize / quality, pixelSpread * distance * 0.5);
#else
    return max(stepSize / quality, pixelSpread * distance * 0.5);
#endif
}

// Share one near-to-far sampling grid for fog on both sides of the cloud.
float4 MarchFog(float3 origin, float3 ray, float enter, float layerExit, float limit,
    float cloudDistance, float quality, float pixelSpread, out float4 front)
{
    float4 fog = float4(0, 0, 0, 1);
    front = fog;
    float3 ambient = lerp(SkyLuminance(_WorldFogSky).xxx, _WorldFogSky, 0.08) * (0.32 / PI);
    float elevation = _CollectionSunDirection.y;
    float2 sunSlope = _CollectionSunDirection.xz / max(0.002, elevation);
    float shadowSweep = length(ray.xz - ray.y * sunSlope);
    float pixelProjection = pixelSpread / max(0.06, elevation);
    bool cloudShadows = _CollectionCloudsEnabled > 0.5 && _CollectionCloudCoverage > 0.0;
    float cosine = clamp(dot(ray, _CollectionSunDirection), -1.0, 1.0);
    float solarPhase = (CloudPhase(cosine, 0.65) * 0.85 + 0.24) * _WorldFogBeamStrength +
        0.12 + 0.18 * saturate(elevation);

    // Use the same approach as the cloud march: fine near steps, then scale
    // the sampling and filtering with distance and the projected pixel size.
    float distance = enter;
    #if defined(FOG_OUTDOOR_SHELTER)
    float2 shelter = WeatherShelterInterval(origin, ray);
    #endif
    float stepSize = FogStep(distance, enter, quality, pixelSpread);
    float2 startSource = FogSource(origin + ray * distance,
        max(stepSize * shadowSweep * 0.5, pixelProjection * distance), solarPhase, cloudShadows);
    [loop] for (int i = 0; i < 128 && distance < limit && fog.a > 0.003; i++)
    {
        float end = min(layerExit, distance + stepSize);
        float center = (distance + end) * 0.5;
        float nextStep = FogStep(end, enter, quality, pixelSpread);
        float2 endSource = FogSource(origin + ray * end,
            max(nextStep * shadowSweep * 0.5, pixelProjection * end), solarPhase, cloudShadows);
#if defined(OCEAN_VOLUME_LOD)
        float2 centerSource = .5*(startSource+endSource);
#else
        float2 centerSource = FogSource(origin + ray * center,
            max((stepSize + nextStep) * shadowSweep * 0.25, pixelProjection * center),
            solarPhase, cloudShadows);
#endif
        float nearDensity = FogDensity(origin.y + ray.y * ((distance + center) * 0.5));
        float farDensity = FogDensity(origin.y + ray.y * ((center + end) * 0.5));
        #if defined(FOG_OUTDOOR_SHELTER)
        nearDensity *= OutdoorFogFraction(distance, center, limit, shelter);
        farDensity *= OutdoorFogFraction(center, end, limit, shelter);
        #endif
        AccumulateFog(distance, center, limit, cloudDistance, nearDensity, startSource, centerSource, origin, ray, ambient, fog, front);
        AccumulateFog(center, end, limit, cloudDistance, farDensity, centerSource, endSource, origin, ray, ambient, fog, front);
        distance = end;
        stepSize = nextStep;
        startSource = endSource;
    }
    return fog;
}

float4 CompositeFog(float3 origin, float3 ray, float surfaceDistance, float pixelSpread,
                    float4 cloud, float cloudDistance)
{
    if (_WorldFogLayer.z <= 0.0)
        return cloud;

    float enter = 0.0;
    float layerExit = WorldFogDistance;
    if (abs(ray.y) > 1e-5)
    {
        float bottom = (_WorldFogLayer.x - origin.y) / ray.y;
        float top = (_WorldFogLayer.y - origin.y) / ray.y;
        enter = max(enter, min(bottom, top));
        layerExit = min(layerExit, max(bottom, top));
    }
    else if (origin.y < _WorldFogLayer.x || origin.y >= _WorldFogLayer.y)
        return cloud;

    float limit = min(surfaceDistance, layerExit);
    if (limit <= enter)
        return cloud;

    float quality = clamp(_WorldFogLayer.w, 8.0, 48.0);
    if (_CollectionReflectionPass > 0.5)
#if defined(OCEAN_VOLUME_LOD)
        quality = min(quality, 12.0);
#else
        quality = min(quality, 24.0);
#endif

    float4 front;
    float4 fog = MarchFog(origin, ray, enter, layerExit, limit, cloudDistance, quality, pixelSpread, front);
    // The cloud attenuates only the fog behind its opacity-weighted depth.
    return float4(lerp(front.rgb, fog.rgb, cloud.a) + front.a * cloud.rgb, fog.a * cloud.a);
}

float4 WorldVolume(float3 origin, float3 ray, float surfaceDistance, float pixelSpread)
{
    float cloudDistance;
    float4 cloud = CloudVolume(origin,ray,surfaceDistance,pixelSpread,cloudDistance);
    return CompositeFog(origin,ray,surfaceDistance,pixelSpread,cloud,cloudDistance);
}
#endif
