#ifndef WATER_SURFACE_INCLUDED
#define WATER_SURFACE_INCLUDED
#define OCEAN_VOLUME_LOD

#include "../Sky/SkyShaders/SkyRadiance.hlsl"
#include "../Sky/Clouds/CloudShadowSampling.hlsl"
#include "../Sky/Fog/AerosolFog.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"

#include "Shore/UnderwaterLight.hlsl"
#include "OceanFoam.hlsl"

TEXTURECUBE(_OceanSkyReflection);
SAMPLER(sampler_OceanSkyReflection);
float _OceanSkyReflectionReady;
float _OceanSkyReflectionSize;

TEXTURE2D(_OceanFFTExtra0);
TEXTURE2D(_OceanFFTExtra1);
TEXTURE2D(_OceanFFTExtra2);

CBUFFER_START(UnityPerMaterial)
    float4 _WaveSettings; // propagation XZ, displaced-grid half-size, horizon distance
    float _WaveHeightScale; // two standard deviations of the displayed surface height
    float _HorizonFade;
    float _Roughness;
    float4 _ScatterColor;
    float _SubsurfaceStrength;
    float _HazeDensity;
    float _CapillaryStrength;
    float _SharpCrestStrength;
CBUFFER_END



struct SeaSample
{
    float3 normal;
    float3 reflectionNormal;
    float height;
    float lostVariance; // slope variance of waves too small for the pixel footprint
    float jacobian;     // area change of the choppy displacement; below 1 on compressed crests
};

// One FFT cascade: hardware trilinear/anisotropic filtering band-limits the slopes, and the
// filtered second moments minus the squared mean slope give the roughness lost in the filter.
float OceanSpectrumFootprint(inout float2 dx, inout float2 dy, float angularScale, float pixelWidth)
{
    // Keep a fixed minimum angular filter in the distance, including when the
    // display resolution increases. Near the viewer use the native footprint.
    float distant = smoothstep(0.8, 8.0, pixelWidth * angularScale);
    float antialias = lerp(1.0, max(1.0, angularScale), distant);
    dx *= antialias;
    dy *= antialias;
    bool xMajor = dot(dx, dx) >= dot(dy, dy);
    float2 major = xMajor ? dx : dy;
    float2 minor = xMajor ? dy : dx;
    float majorWidth = max(length(major), 1e-8);
    float2 across = float2(-major.y, major.x) / majorWidth;
    float minorWidth = dot(minor, across);
    // A grazing pixel covers a long strip of sea. It can still resolve wave
    // slopes across that strip. Cap the anisotropy at roughly 4:1.
    float limit = distant * majorWidth * 0.25;
    minor += across * (minorWidth < 0.0 ? -1.0 : 1.0) * max(0.0, limit - abs(minorWidth));
    dx = xMajor ? major : minor;
    dy = xMajor ? minor : major;
    // Retire a band to slope statistics as both axes lose detail. Keep a
    // conservative fraction of the long axis in this test for solar glints.
    return max(majorWidth * 0.40, min(majorWidth, max(abs(minorWidth), limit) * 1.5));
}

#define OCEAN_FFT_CASCADE(index, frequency, weight, footprintScale) \
{ \
    float2 sampleUV = rest * (frequency); \
    float2 footprintX = restDx * (frequency) * (footprintScale); \
    float2 footprintY = restDy * (frequency) * (footprintScale); \
    float footprint = OceanSpectrumFootprint(footprintX, footprintY, angularScale, pixelWidth); \
    float4 slopes = SAMPLE_TEXTURE2D_GRAD(_OceanFFTSlopes##index, sampler_OceanFFTSlopes0, sampleUV, footprintX, footprintY); \
    float4 moments = SAMPLE_TEXTURE2D_GRAD(_OceanFFTExtra##index, sampler_OceanFFTSlopes0, sampleUV, footprintX, footprintY); \
    float3 displacement = SAMPLE_TEXTURE2D_GRAD(_OceanFFTDisplacement##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY).xyz; \
    /* Unresolved waves still contribute roughness, including broad variations across a tile. */ \
    /* Spread the transition across several octaves of apparent wave size. */ \
    float footprintOctaves = log2(max(1.0, 64.0 * footprint)); \
    float statisticalWeight = smoothstep(0.0, 3.25, footprintOctaves); \
    [branch] if (statisticalWeight > 0.0) \
    { \
        float2 tileMoments = SAMPLE_TEXTURE2D_LOD(_OceanFFTExtra##index, sampler_OceanFFTSlopes0, \
            float2(0.5, 0.5), log2(OCEAN_FFT_SIZE)).xy; \
        float momentsMip = min(log2(OCEAN_FFT_SIZE), log2(OCEAN_FFT_SIZE * (0.125 + 1.5 * footprint))); \
        float2 broadMoments = SAMPLE_TEXTURE2D_LOD(_OceanFFTExtra##index, sampler_OceanFFTSlopes0, \
            sampleUV, momentsMip).xy; \
        moments.xy = lerp(moments.xy, lerp(tileMoments, broadMoments, 0.65), statisticalWeight); \
        moments.z *= 1.0 - statisticalWeight; \
        slopes *= 1.0 - statisticalWeight; \
        displacement *= 1.0 - statisticalWeight; \
    } \
    height += displacement.y * (weight); \
    float3 derivativeX = float3(slopes.z, slopes.x, moments.z); \
    float3 derivativeZ = float3(moments.z, slopes.y, slopes.w); \
    tangentX += derivativeX * (weight); \
    tangentZ += derivativeZ * (weight); \
    float2 variance = max(0.0, moments.xy - slopes.xy * slopes.xy); \
    lostVariance += (variance.x + variance.y) * (weight) * (weight); \
}

SeaSample evaluateSeaPixel(float2 rest, float3 position, float3 viewRay, float distanceToEye,
    out float pixelWidth, out float2 waterDx, out float2 waterDy)
{
    float3 tangentX = float3(1, 0, 0);
    float3 tangentZ = float3(0, 0, 1);
    float height = 0.0;
    float lostVariance = 0.0;
    float3 rayDx = ddx(viewRay), rayDy = ddy(viewRay);
    float angularWidth = max(length(rayDx), length(rayDy));
    float2 restDx = ddx(rest), restDy = ddy(rest);
    waterDx = ddx(position.xz);
    waterDy = ddy(position.xz);
    float weight = _IslandSolutionReady > .5 ?
        1-smoothstep(.43,.49,length(IslandSimulationUV(position.xz)-.5)) : 0;
    float3 wave = 0;
    [branch] if (weight > 0)
    {
        // Intersect adjacent camera rays with the smooth wave tangent plane.
        // Mesh derivatives otherwise jump at each diagonal on steep breakers.
        wave = ResolvedIslandWave(position.xz);
        float3 n = normalize(float3(-wave.y,1,-wave.z));
        float incidence = dot(viewRay,n);
        float inv = (incidence > 0 ? 1.0 : -1.0) / max(.08,abs(incidence));
        float2 dx = distanceToEye * (rayDx.xz - viewRay.xz * (dot(rayDx,n)*inv));
        float2 dy = distanceToEye * (rayDy.xz - viewRay.xz * (dot(rayDy,n)*inv));
        waterDx = lerp(waterDx,dx,weight);
        waterDy = lerp(waterDy,dy,weight);
        restDx = lerp(restDx,dx,weight);
        restDy = lerp(restDy,dy,weight);
    }
    pixelWidth = max(length(restDx),length(restDy));
    float angularScale = 0.002 / max(angularWidth, 1e-5);
    float enabled = _OceanFFTInvLengths.w;
    float3 uvScale = _OceanFFTInvLengths.xyz;
    OCEAN_FFT_CASCADE(0, uvScale.x, enabled, 1.0)
    OCEAN_FFT_CASCADE(1, uvScale.y, enabled, 1.0)
    float3 longerTangentX = tangentX;
    float3 longerTangentZ = tangentZ;
    // Give the shortest waves a wider footprint so their normals do not alias into glints.
    OCEAN_FFT_CASCADE(2, uvScale.z, enabled * _CapillaryStrength, 1.6)
    // Folding of the resolved gravity waves. Capillaries do not break.
    float jacobian = longerTangentX.x * longerTangentZ.z - longerTangentX.z * longerTangentZ.x;

    float4 train = SampleWaveTrain(rest, _OceanWaveTime, pixelWidth,_SharpCrestStrength);
    height += train.x;
    tangentX.y += train.z;
    tangentZ.y += train.w;
    longerTangentX.y += train.z;
    longerTangentZ.y += train.w;
    SeaSample sea;
    sea.normal = SafeNormalize(cross(tangentZ, tangentX));
    // Capillary detail still shapes the solar glints. The broad sky reflection
    // responds primarily to the longer waves that carry recognizable cloud shapes.
    float3 reflectionTangentX = lerp(longerTangentX, tangentX, 0.30);
    float3 reflectionTangentZ = lerp(longerTangentZ, tangentZ, 0.30);
    sea.reflectionNormal = SafeNormalize(cross(reflectionTangentZ, reflectionTangentX));
    if (weight > 0)
    {
        float3 optical = AddOpticalDetail(wave,position.xz,max(.08,pixelWidth));
        float3 n = normalize(float3(-optical.y,1,-optical.z));
        sea.normal = normalize(lerp(sea.normal,n,weight));
        sea.reflectionNormal = normalize(lerp(sea.reflectionNormal,n,weight));
        height = lerp(height,position.y-_OceanOptics.x,weight);
    }
    sea.height = height;
    sea.lostVariance = lostVariance;
    sea.jacobian = jacobian;
    return sea;
}

float3 SampleOceanSky(float3 direction, float mip, float altitude)
{
    float3 sky = 0;
    [branch] if (_OceanSkyReflectionReady > 0.5)
        sky = max(0, SAMPLE_TEXTURECUBE_LOD(_OceanSkyReflection, sampler_OceanSkyReflection, direction, mip).rgb);
    else
        sky = SkyRadiance(direction, altitude, 0.0);
    return sky;
}

// Marine haze approaches the atmospheric horizon radiance. Clouds along the
// sightline are integrated separately against the opaque water depth.
float3 OceanHorizonSky(float3 eye, float altitude)
{
    float2 horizontal = eye.xz;
    float horizontalLength = length(horizontal);
    horizontal = horizontalLength > 1e-4 ? horizontal / horizontalLength : float2(0, 1);
    return SkyRadiance(normalize(float3(horizontal.x, 0.02, horizontal.y)), altitude, 0.0);
}

// Marine boundary-layer haze: Rayleigh plus sea-salt aerosol at sea level (per kilometre).
// In-scattered light converges to the horizon sky, so the far sea meets the sky without a seam.
float3 ApplyOceanHaze(float3 color, float3 horizon, float distanceToEye)
{
    float3 rayleigh = float3(0.0058, 0.0135, 0.0331);
    float3 extinction = rayleigh + _HazeDensity * (1.0 + 3.0 * _CollectionRain);
    float3 transmission = exp(-extinction * (distanceToEye * 0.001));
    return color * transmission + horizon * (1.0 - transmission);
}

// Hemisphere-averaged sky light. The zenith alone is the darkest part of a clear sky.
float3 OceanSkyAmbient(float altitude)
{
    float3 ambient = SampleOceanSky(float3(0, 1, 0), 6.0, altitude) * 2.0;
    ambient += SampleOceanSky(float3(0.866, 0.5, 0), 6.0, altitude);
    ambient += SampleOceanSky(float3(-0.866, 0.5, 0), 6.0, altitude);
    ambient += SampleOceanSky(float3(0, 0.5, 0.866), 6.0, altitude);
    ambient += SampleOceanSky(float3(0, 0.5, -0.866), 6.0, altitude);
    return ambient / 6.0;
}

float OceanFresnel(float nDotV, float limit)
{
    return min(0.02 + 0.98 * pow(1.0 - saturate(nDotV), 5.0), limit);
}

// Returns premultiplied reflected radiance and the fraction of the outgoing
// light assigned to the sky. Integrate visibility and Fresnel at each slope.
float4 OceanSkyReflection(float3 normal, float3 view, float3 ray, float mip, float altitude,
    float fresnelLimit, float horizonWidth)
{
    float weight = smoothstep(-horizonWidth, horizonWidth, ray.y) * OceanFresnel(dot(normal, view), fresnelLimit);
    // Extend the sky across the horizon for filtering without collapsing all
    // below-horizon samples onto the same row of the cubemap.
    ray.y = abs(ray.y);
    float3 sky = SampleOceanSky(ray, mip, altitude);
    sky /= 1.0 + 0.22 * max(sky.r, max(sky.g, sky.b));
    return float4(sky * weight, weight);
}

float4 FilteredOceanSky(float3 normal, float3 view, float altitude, float lostVariance, float fresnelLimit)
{
    float3 ray = reflect(-view, normal);
    float3 rayDx = ddx(ray);
    float3 rayDy = ddy(ray);
    float3 normalDx = ddx(normal);
    float3 normalDy = ddy(normal);

    float probeSize = max(1.0, _OceanSkyReflectionSize);
    float angularFootprint = max(length(rayDx), length(rayDy));
    float horizonWidth = max(0.025, 0.4 * (abs(rayDx.y) + abs(rayDy.y)));
    float4 reflected = 0;
    [branch] if (_OceanSkyReflectionReady < 0.5)
        reflected = OceanSkyReflection(normal, view, ray, 0.0, altitude, fresnelLimit, horizonWidth);
    else
    {
        // The normal's tangent-plane covariance combines resolved subpixel slope
        // changes, the FFT/swell variance removed by filtering, and material roughness.
        // Use the water's vertical axis as the frame pole so the quadrature
        // orientation stays continuous across the normally visible wave slopes.
        float3x3 frame = GetLocalFrame(normal.xzy);
        float3 tangent = frame[0].xzy;
        float3 bitangent = frame[1].xzy;
        float2 slopeDx = float2(dot(normalDx, tangent), dot(normalDx, bitangent));
        float2 slopeDy = float2(dot(normalDy, tangent), dot(normalDy, bitangent));
        float slopeRoughness = lerp(0.035, 0.17, _Roughness);
        float unresolved = slopeRoughness * slopeRoughness + 0.5 * lostVariance;
        float2 variance = unresolved + (slopeDx * slopeDx + slopeDy * slopeDy) / 12.0;
        float covariance = (slopeDx.x * slopeDx.y + slopeDy.x * slopeDy.y) / 12.0;
        float sigmaX = sqrt(variance.x);
        float shear = covariance / sigmaX;
        float sigmaY = sqrt(max(0, variance.y - shear * shear));
        float3 spreadX = tangent * sigmaX + bitangent * shear;
        float3 spreadY = bitangent * sigmaY;

        // Prefilter within each quadrature sample. The explicit angular footprint
        // protects the cubemap even when the water pixel is very narrow on one axis.
        // The quadrature already spreads the glossy lobe across five directions.
        // Filter the space within each tap without applying the full lobe again.
        float sampleWidth = max(angularFootprint, 0.35 * sqrt(unresolved));
        float mip = clamp(log2(max(1.0, probeSize * sampleWidth)), 0.0, log2(probeSize));
        // Centre + two symmetric pairs preserve both axes of the covariance
        // without the four diagonal cubemap fetches of a tensor product.
        reflected = OceanSkyReflection(normal,view,ray,mip,altitude,fresnelLimit,horizonWidth)/3;
        [unroll] for (int i = 0; i < 4; i++)
        {
            float3 axis = i < 2 ? spreadX : spreadY;
            float3 facet = SafeNormalize(normal + axis * ((i & 1) ? 1.7320508 : -1.7320508));
            reflected += OceanSkyReflection(facet,view,reflect(-view,facet),mip,altitude,fresnelLimit,horizonWidth)/6;
        }
    }
    return reflected;
}

float3 ShadeOcean(SeaSample sea, float3 positionWS, float3 view, float3 light, float pixelWidth,
    IslandShoreSample shore, float2 screenUV, OceanFoam foam)
{
    float3 normal = sea.normal;
    float lostVariance = sea.lostVariance;
    float nDotV = saturate(dot(normal, view));

    // Schlick Fresnel for water (F0 = 0.02). Unresolved facets mask each other at
    // grazing angles, which keeps the distant sea from turning into a pure mirror.
    float fresnelLimit = lerp(0.95, 0.55, saturate(lostVariance * 25.0));
    float fresnel = OceanFresnel(nDotV, fresnelLimit);
    float4 skyReflection = FilteredOceanSky(sea.reflectionNormal, view, positionWS.y, lostVariance, fresnelLimit);

    float3 skyAmbient = OceanSkyAmbient(positionWS.y);
    float3 sunIrradiance = _CollectionSunColor * CloudSunVisibility(positionWS);
    if (_WorldFogLayer.z > 0.0 && _CollectionSunDirection.y > 0.0)
        sunIrradiance *= exp(-min(20.0, FogSunOpticalDepth(positionWS.y, _CollectionSunDirection.y)));

    // Upwelling light from the water column: irradiance reflectance times downwelling light.
    float3 downwelling = skyAmbient + sunIrradiance * (saturate(light.y) * INV_PI);
    float3 body = _OceanBodyColor.rgb * (_ScatterColor.rgb / ClearWaterColor) * downwelling;
    body = IslandWaterBody(body, positionWS, view, sea.reflectionNormal, shore, screenUV);

    // Sunlight transmitted through thin wave crests when looking toward the sun.
    float crest = saturate(sea.height / max(_WaveHeightScale, 1e-3) * 0.5 + 0.5);
    float forward = pow(saturate(dot(-view, light)), 4.0);
    float3 subsurfaceTint = lerp(_ScatterColor.rgb * float3(0.75, 1.05, 1.0),
        _OceanBodyColor.rgb * (_ScatterColor.rgb / ClearWaterColor), _OceanBodyColor.a);
    // A crest compressed by the choppy motion is thinner, and a wind wave about
    // to break is sharp-topped: both glow more strongly when backlit.
    float thinning = saturate(1.0 - sea.jacobian);
    float3 subsurface = subsurfaceTint * sunIrradiance * INV_PI * _SubsurfaceStrength
                      * (crest * crest + 1.6 * thinning) * (forward * 3.0 + 0.25) * (1.0 - fresnel);

    // Entrained bubbles under and around the foam scatter the light that
    // penetrates the surface back up: aerated water turns pale turquoise.
    float3 bubbleTint = lerp(float3(0.55, 0.86, 0.84), 1.0, 0.35 + 0.4 * _OceanBodyColor.a);
    // Additive: the refracted seabed in shallow water must stay visible.
    body += bubbleTint * downwelling * (0.10 * foam.aeration);
    subsurface *= 1.0 + foam.aeration;

    float3 color = (body + subsurface) * (1.0 - skyReflection.a) + skyReflection.rgb;

    // Approximate a finite solar disc with a Beckmann lobe. Resolved slopes
    // orient the glint; subpixel slope moments widen it while preserving energy.
    float3 halfDirection = SafeNormalize(view + light);
    float nDotL = saturate(dot(normal,light));
    float vDotH = saturate(dot(view, halfDirection));
    // Surface roughness changes over the coastal fetch, not at the outline
    // of a submerged ledge. Keep a soft depth response under passing waves.
    float column = max(0,positionWS.y-shore.bed);
    float coast = 1-smoothstep(0,38,max(0,shore.distanceToLand));
    float shallow = shore.coverage * coast / (1 + .075*column);
    // Let neighbouring wind-wave faces tilt into the reflection together.
    // The long-wave normal gives the glint patch its shape, and the filtered
    // short-wave slope breaks that patch into moving highlights.
    float2 facetTilt = normal.xz * (1 + .65 * shallow) + .40 * shallow * sea.reflectionNormal.xz;
    // Sample the animated mid-band wind spectrum at a shorter optical scale.
    // Large wave faces bend the ripple fronts, so distant crests do not
    // share a straight repeat seam. Filter short slopes at grazing angles.
    float rippleStrength = shallow * _CapillaryStrength * _OceanFFTInvLengths.w
        * smoothstep(.02, .22, positionWS.y - shore.bed);
    float2 opticalUV = (positionWS.xz + 1.8 * sea.reflectionNormal.xz)
        * (2.7 * _OceanFFTInvLengths.y);
    float2 opticalDx = ddx(opticalUV) * 1.6;
    float2 opticalDy = ddy(opticalUV) * 1.6;
    if (rippleStrength > 0)
    {
        float2 ripple = SAMPLE_TEXTURE2D_GRAD(_OceanFFTSlopes1, sampler_OceanFFTSlopes0,
            opticalUV, opticalDx, opticalDy).xy;
        facetTilt -= ripple * (2.4 * rippleStrength);
    }
    float3 glintNormal = SafeNormalize(float3(facetTilt.x, normal.y, facetTilt.y));
    float nDotH = clamp(dot(glintNormal, halfDirection), .01, 1);
    float3 slopeError = glintNormal - halfDirection;
    float3 dx = ddx(slopeError);
    float3 dy = ddy(slopeError);
    float roughness = lerp(0.024, 0.058, _Roughness);
    // As fine glints become unresolved, spread their energy into the broader
    // lobe of the slope distribution, gradually across the footprint range.
    float unresolvedGlints = smoothstep(1.0, 22.0, pixelWidth);
    float variance = roughness * roughness + lerp(0.45, 0.70, unresolvedGlints) * lostVariance
        + 0.15 * max(dot(dx, dx), dot(dy, dy));
    float nDotH2 = nDotH * nDotH;
    float distribution = exp(-(1.0 - nDotH2) / (variance * nDotH2))
        / (PI * variance * nDotH2 * nDotH2);
    // A broader microfacet tail catches sunlight on the shoulders of
    // resolved ripples. Use the same footprint variance as the central glint.
    float tailVariance = min(1, .040 + variance);
    float denom = 1 - nDotH2 * (1 - tailVariance);
    distribution = lerp(distribution, tailVariance / (PI * denom * denom), .82 * shallow);
    float maskV = sqrt(nDotV * nDotV * (1.0 - variance) + variance);
    float maskL = sqrt(nDotL * nDotL * (1.0 - variance) + variance);
    float visibility = 0.5 / max(1e-4, nDotL * maskV + nDotV * maskL);
    float solarFresnel = 0.02 + 0.98 * pow(1.0 - vDotH, 5.0);
    float glint = distribution * visibility * solarFresnel * nDotL;
    // At grazing angles the unresolved wave faces mask one another over the
    // slope distribution's angular width. Ease out their directional glint.
    float grazingWidth = 0.055 + unresolvedGlints * sqrt(lostVariance);
    glint *= smoothstep(0.0, grazingWidth, nDotV);
    float sceneSun = 1;
    if ((shallow > 0 || foam.coverage > 0.002) && _CollectionDaylight > 0)
        sceneSun = FogSceneSunVisibility(positionWS,true);
    // Only the solar disc is occluded by a palm. The surrounding bright
    // sky still reflects from the same moving ripples in its shadow.
    float shoreGlint = shallow * _CollectionDaylight;
    float3 skyGlint = skyAmbient * min(glint,.12) * 1.6;
    color += sunIrradiance * glint * (.18 + 1.65 * shoreGlint * sceneSun)
        + skyGlint * .45 * shoreGlint * (1-sceneSun);

    [branch] if (foam.coverage > 0.002)
    {
        float3 tint = _ScatterColor.rgb / max(1e-4, max(_ScatterColor.r, max(_ScatterColor.g, _ScatterColor.b)));
        float3 foamColor = ShadeFoam(foam, view, light, sunIrradiance * sceneSun, skyAmbient,
            lerp(1.0, tint, 0.45));
        // The thinnest lace lets a little of the water show through.
        color = lerp(color, foamColor, foam.coverage * lerp(0.82, 1.0, foam.thickness));
    }
    return color;
}

#endif
