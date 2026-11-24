#ifndef WATER_SURFACE_INCLUDED
#define WATER_SURFACE_INCLUDED

#include "../Sky/SkyShaders/SkyRadiance.hlsl"
#include "../Sky/Clouds/CloudShadowSampling.hlsl"
#include "../Sky/Fog/AerosolFog.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"

#include "TrainWave.hlsl"

#define OCEAN_FFT_SIZE 256.0
TEXTURECUBE(_OceanSkyReflection);
SAMPLER(sampler_OceanSkyReflection);
float _OceanSkyReflectionReady;
float _OceanSkyReflectionSize;

// FFT wind sea (see OceanFFT.compute): three cascades, global textures shared by all oceans.
TEXTURE2D(_OceanFFTDisplacement0);
SAMPLER(sampler_OceanFFTDisplacement0); // repeat, trilinear, anisotropic
TEXTURE2D(_OceanFFTDisplacement1);
TEXTURE2D(_OceanFFTDisplacement2);
TEXTURE2D(_OceanFFTSlopes0);
SAMPLER(sampler_OceanFFTSlopes0);
TEXTURE2D(_OceanFFTSlopes1);
TEXTURE2D(_OceanFFTSlopes2);
TEXTURE2D(_OceanFFTExtra0);
TEXTURE2D(_OceanFFTExtra1);
TEXTURE2D(_OceanFFTExtra2);
float4 _OceanFFTInvLengths; // xyz: 1 / patch size per cascade, w: enabled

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

float _OceanWaveTime;

struct SeaSample
{
    float3 normal;
    float3 reflectionNormal;
    float height;
    float fineWindHeight;
    float2 fineWindSlope;
    float lostVariance; // slope variance of waves too small for the pixel footprint
};

// Choppy FFT displacement, prefiltered to the vertex spacing so the grid does not alias.
float3 fftDisplacement(float2 rest, float spacing, float transmission, out float fineHeight)
{
    float3 uvScale = _OceanFFTInvLengths.xyz;
    float3 mips = max(0.0, log2(max(spacing * uvScale * OCEAN_FFT_SIZE, 1e-6)));
    float3 displacement =
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0, sampler_OceanFFTDisplacement0, rest * uvScale.x, mips.x).xyz;
    float3 shortWind =
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement1, sampler_OceanFFTDisplacement0, rest * uvScale.y, mips.y).xyz;
    float3 capillary = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement2, sampler_OceanFFTDisplacement0,
        rest * uvScale.z, mips.z).xyz * _CapillaryStrength;
    // Keep locally driven metre-scale chop on both sides of the island.
    // The coast grid receives the complementary low-pass band.
    float coarseMip = max(mips.x, log2(max(1.0,5.5 * uvScale.x * OCEAN_FFT_SIZE)));
    float3 coarse = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0,sampler_OceanFFTDisplacement0,
        rest * uvScale.x,coarseMip).xyz;
    float localWind = lerp(.72,1,transmission);
    float3 fine = (displacement - coarse + shortWind + capillary) * localWind;
    fineHeight = fine.y * _OceanFFTInvLengths.w;
    return (coarse * transmission + fine) * _OceanFFTInvLengths.w;
}

// Evaluate the swell and wind bands independently. The solver supplies the
// long waves inside its domain, while locally generated short wind waves
// disappear as the water column dries.
void displaceSea(inout float3 position, float gridSpacing, float shoal, out float fineHeight)
{
    float2 rest = position.xz;
    float2 shelter = OceanTransmission(rest);
    if (shoal < 1.0)
        position.y += SampleWaveTrain(rest,_OceanWaveTime,gridSpacing,_SharpCrestStrength).x * shelter.x;
    position += fftDisplacement(rest,gridSpacing,shelter.y,fineHeight);
}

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

#define OCEAN_FFT_CASCADE(index, uv, weight, footprintScale) \
{ \
    float2 sampleUV = uv; \
    float2 footprintX = ddx(sampleUV) * (footprintScale); \
    float2 footprintY = ddy(sampleUV) * (footprintScale); \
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

SeaSample evaluateSeaPixel(float2 rest, float3 viewRay, float pixelWidth)
{
    float3 tangentX = float3(1, 0, 0);
    float3 tangentZ = float3(0, 0, 1);
    float height = 0.0;
    float lostVariance = 0.0;
    float angularWidth = max(length(ddx(viewRay)), length(ddy(viewRay)));
    float angularScale = 0.002 / max(angularWidth, 1e-5);
    float2 shelter = OceanTransmission(rest);
    float enabled = _OceanFFTInvLengths.w * shelter.y;
    float3 uvScale = _OceanFFTInvLengths.xyz;
    float localWind = _OceanFFTInvLengths.w * lerp(.72,1,shelter.y);
    OCEAN_FFT_CASCADE(0, rest * uvScale.x, localWind, 1.0)
    float coarseMip = log2(max(1.0,max(pixelWidth,5.5) * uvScale.x * OCEAN_FFT_SIZE));
    float2 coarseSlope = SAMPLE_TEXTURE2D_LOD(_OceanFFTSlopes0,sampler_OceanFFTSlopes0,
        rest*uvScale.x,coarseMip).xy;
    float coarseHeight = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0,sampler_OceanFFTDisplacement0,
        rest*uvScale.x,coarseMip).y;
    tangentX.y += (enabled-localWind)*coarseSlope.x;
    tangentZ.y += (enabled-localWind)*coarseSlope.y;
    height += (enabled-localWind)*coarseHeight;
    OCEAN_FFT_CASCADE(1, rest * uvScale.y, localWind, 1.0)
    float3 longerTangentX = tangentX;
    float3 longerTangentZ = tangentZ;
    // Give the shortest waves a wider footprint so their normals do not alias into glints.
    OCEAN_FFT_CASCADE(2, rest * uvScale.z, localWind * _CapillaryStrength, 1.6)

    float fineHeight = height - enabled*coarseHeight;
    float2 fineSlope = float2(tangentX.y,tangentZ.y) - enabled*coarseSlope;
    float4 train = SampleWaveTrain(rest, _OceanWaveTime, pixelWidth,_SharpCrestStrength) * shelter.x;
    height += train.x;
    float2 trainSlope = train.zw;
    tangentX.y += trainSlope.x;
    tangentZ.y += trainSlope.y;
    longerTangentX.y += trainSlope.x;
    longerTangentZ.y += trainSlope.y;
    SeaSample sea;
    sea.normal = SafeNormalize(cross(tangentZ, tangentX));
    // Capillary detail still shapes the solar glints. The broad sky reflection
    // responds primarily to the longer waves that carry recognizable cloud shapes.
    float3 reflectionTangentX = lerp(longerTangentX, tangentX, 0.30);
    float3 reflectionTangentZ = lerp(longerTangentZ, tangentZ, 0.30);
    sea.reflectionNormal = SafeNormalize(cross(reflectionTangentZ, reflectionTangentX));
    sea.height = height;
    sea.fineWindHeight = fineHeight;
    sea.fineWindSlope = fineSlope;
    sea.lostVariance = lostVariance;
    return sea;
}

float3 SampleOceanSky(float3 direction, float mip, float altitude)
{
    [branch] if (_OceanSkyReflectionReady > 0.5)
        return max(0, SAMPLE_TEXTURECUBE_LOD(_OceanSkyReflection, sampler_OceanSkyReflection, direction, mip).rgb);
    return SkyRadiance(direction, altitude, 0.0);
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
    float3 extinction = rayleigh + _HazeDensity * (1.0 + 3.0 * _VoxelRain);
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
    [branch] if (_OceanSkyReflectionReady < 0.5)
        return OceanSkyReflection(normal, view, ray, 0.0, altitude, fresnelLimit, horizonWidth);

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
    // The quadrature already spreads the glossy lobe across nine directions.
    // Filter the space within each tap without applying the full lobe again.
    float sampleWidth = max(angularFootprint, 0.35 * sqrt(unresolved));
    float mip = clamp(log2(max(1.0, probeSize * sampleWidth)), 0.0, log2(probeSize));
    static const float offsets[3] = { -1.7320508, 0.0, 1.7320508 };
    static const float weights[3] = { 1.0 / 6.0, 2.0 / 3.0, 1.0 / 6.0 };
    float4 reflected = 0;
    [unroll] for (int y = 0; y < 3; y++)
    {
        [unroll] for (int x = 0; x < 3; x++)
        {
            float3 facet = SafeNormalize(normal + spreadX * offsets[x] + spreadY * offsets[y]);
            float3 reflectedRay = reflect(-view, facet);
            reflected += weights[x] * weights[y] *
                OceanSkyReflection(facet, view, reflectedRay, mip, altitude, fresnelLimit, horizonWidth);
        }
    }
    return reflected;
}

float3 ShadeOcean(SeaSample sea, float3 positionWS, float3 view, float3 light, float pixelWidth,
    IslandShoreSample shore, float2 rippleSlope)
{
    float3 normal = sea.normal;
    float lostVariance = sea.lostVariance;
    float nDotV = saturate(dot(normal, view));
    float nDotL = saturate(dot(normal, light));

    // Schlick Fresnel for water (F0 = 0.02). Unresolved facets mask each other at
    // grazing angles, which keeps the distant sea from turning into a pure mirror.
    float fresnelLimit = lerp(0.95, 0.55, saturate(lostVariance * 25.0));
    float fresnel = OceanFresnel(nDotV, fresnelLimit);
    float4 skyReflection = FilteredOceanSky(sea.reflectionNormal, view, positionWS.y, lostVariance, fresnelLimit);

    float3 skyAmbient = OceanSkyAmbient(positionWS.y);
    float3 sunIrradiance = _VoxelSunColor * CloudSunVisibility(positionWS);
    if (_WorldFogLayer.z > 0.0 && _VoxelSunDirection.y > 0.0)
        sunIrradiance *= exp(-min(20.0, FogSunOpticalDepth(positionWS.y, _VoxelSunDirection.y)));

    // Upwelling light from the water column: irradiance reflectance times downwelling light.
    float3 downwelling = skyAmbient + sunIrradiance * (saturate(light.y) * INV_PI);
    float3 body = _ScatterColor.rgb * downwelling;
    body = IslandWaterBody(body, positionWS, view, light, downwelling, shore, rippleSlope);

    // Sunlight transmitted through thin wave crests when looking toward the sun.
    float crest = saturate(sea.height / max(_WaveHeightScale, 1e-3) * 0.5 + 0.5);
    float forward = pow(saturate(dot(-view, light)), 4.0);
    float3 subsurfaceTint = _ScatterColor.rgb * float3(0.75, 1.05, 1.0);
    float3 subsurface = subsurfaceTint * sunIrradiance * INV_PI * _SubsurfaceStrength
                      * crest * crest * (forward * 3.0 + 0.25) * (1.0 - fresnel);

    float3 color = (body + subsurface) * (1.0 - skyReflection.a) + skyReflection.rgb;

    // Approximate a finite solar disc with a Beckmann lobe. Resolved slopes
    // orient the glint; subpixel slope moments widen it while preserving energy.
    float3 halfDirection = SafeNormalize(view + light);
    float nDotH = clamp(dot(normal, halfDirection), 0.01, 1.0);
    float vDotH = saturate(dot(view, halfDirection));
    float3 slopeError = normal - halfDirection;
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
    float maskV = sqrt(nDotV * nDotV * (1.0 - variance) + variance);
    float maskL = sqrt(nDotL * nDotL * (1.0 - variance) + variance);
    float visibility = 0.5 / max(1e-4, nDotL * maskV + nDotV * maskL);
    float solarFresnel = 0.02 + 0.98 * pow(1.0 - vDotH, 5.0);
    float glint = distribution * visibility * solarFresnel * nDotL;
    // At grazing angles the unresolved wave faces mask one another over the
    // slope distribution's angular width. Ease out their directional glint.
    float grazingWidth = 0.055 + unresolvedGlints * sqrt(lostVariance);
    glint *= smoothstep(0.0, grazingWidth, nDotV);
    return color + sunIrradiance * glint * 0.18;
}

#endif
