#ifndef RADAR_WAVE_SURFACE_INCLUDED
#define RADAR_WAVE_SURFACE_INCLUDED

#include "../Sky/SkyShaders/SkyRadiance.hlsl"
#include "../Sky/Clouds/CloudShadowSampling.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"

#define RADAR_SWELL_COUNT 32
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
TEXTURE2D(_OceanFFTSlopes1);
TEXTURE2D(_OceanFFTSlopes2);
TEXTURE2D(_OceanFFTExtra0);
TEXTURE2D(_OceanFFTExtra1);
TEXTURE2D(_OceanFFTExtra2);
float4 _OceanFFTInvLengths; // xyz: 1 / patch size per cascade, w: enabled

CBUFFER_START(UnityPerMaterial)
    float4 _SwellWaves[RADAR_SWELL_COUNT];
    float4 _SwellDirections[RADAR_SWELL_COUNT];
    float4 _WaveSettings; // propagation XZ, displaced-grid half-size, horizon distance
    float _WaveHeightScale; // two standard deviations of the displayed surface height
    float _GridSpacing;
    float _HorizonFade;
    float _Roughness;
    float4 _ScatterColor;
    float _SubsurfaceStrength;
    float _HazeDensity;
    float _CapillaryStrength;
CBUFFER_END

// Sine-free hash adapted from Dave Hoskins.
float rippleHash(float2 p)
{
    float3 q = frac(p.xyx * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

float valueNoise(float2 p, out float2 gradient)
{
    float2 cell = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = rippleHash(cell);
    float b = rippleHash(cell + float2(1, 0));
    float c = rippleHash(cell + float2(0, 1));
    float d = rippleHash(cell + 1.0);
    gradient = 6.0 * f * (1.0 - f) * float2(lerp(b - a, d - c, u.y), lerp(c - a, d - b, u.x));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

struct SeaSample
{
    float3 normal;
    float3 reflectionNormal;
    float height;
    float lostVariance; // slope variance of waves too small for the pixel footprint
};

static const float SwellCrestHarmonic = 0.022;

float2 swellCrestHarmonics(float sine)
{
    float second = 1.0 - 2.0 * sine * sine;
    return float2(second, 2.0 * second * second - 1.0);
}

// Each swell phase has a separate slowly travelling transverse envelope. The
// squared window brings each segment to zero with zero slope at its ends.
float swellEnvelope(float2 rest, float4 wave, float2 direction, float pixelWidth,
    out float2 gradient, out float resolved)
{
    float2 across = float2(-direction.y, direction.x);
    float2 packetVector = wave.y * (across * 0.65 + direction * 0.10);
    float sine, cosine;
    sincos(dot(packetVector, rest) + wave.w * 2.37 - wave.z * _Time.y * 0.05, sine, cosine);
    float phaseWidth = length(packetVector) * pixelWidth;
    resolved = 1.0 - smoothstep(PI / 3.0, PI, phaseWidth);
    float overtone = 1.0 - smoothstep(PI / 3.0, PI, 2.0 * phaseWidth);
    gradient = 1.91 * 0.5 * cosine * (resolved + sine * overtone) * packetVector;
    return 1.91 * (0.375 + 0.5 * sine * resolved - 0.125 * (1.0 - 2.0 * sine * sine) * overtone);
}

void addGerstner(float2 rest, float4 wave, float3 directionAndOrbit, inout float3 position)
{
    float2 direction = directionAndOrbit.xy;
    float sine, cosine;
    sincos(dot(wave.y * direction, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    float2 horizontal = direction * (directionAndOrbit.z * cosine);
    float2 envelopeGradient;
    float envelopeResolution;
    float envelope = swellEnvelope(rest, wave, direction, 0, envelopeGradient, envelopeResolution);
    // Two weak harmonics narrow the crest and round the trough. Their sum is
    // zero at both extrema and averages to zero over a period.
    float height = sine + SwellCrestHarmonic * dot(swellCrestHarmonics(sine), float2(1, 1));
    position += float3(horizontal.x, wave.x * height, horizontal.y) * envelope;
}

// Wind crests decorrelate more quickly across the wind than along it.
float windEnvelope(float2 rest, float pixelWidth, out float2 gradient, out float meanSquare)
{
    float2 down = _WaveSettings.xy;
    float2 across = float2(-down.y, down.x);
    float2 p = float2(dot(rest, across) / 7.0, (dot(rest, down) - _Time.y * 0.65) / 23.0);
    float2 coarseSlope, fineSlope;
    float coarse = valueNoise(p, coarseSlope);
    float fine = valueNoise(p * 2.1 + float2(13.7, 4.4), fineSlope);
    // The envelope modulates both resolved slopes and subpixel roughness.
    // Filter each octave before applying the nonlinear wind window.
    float2 resolved = 1.0 - smoothstep(0.35, 1.6, pixelWidth / 7.0 * float2(1.0, 2.1));
    coarse = lerp(0.5, coarse, resolved.x);
    fine = lerp(0.5, fine, resolved.y);
    float patch = 0.72 * coarse + 0.28 * fine;
    float2 patchSlope = 0.72 * coarseSlope * resolved.x + 0.588 * fineSlope * resolved.y;
    float window = saturate((patch - 0.22) / 0.52);
    float derivative = 1.30 * 6.0 * window * (1.0 - window) / 0.52;
    gradient = derivative * (patchSlope.x * across / 7.0 + patchSlope.y * down / 23.0);
    float amplitude = 0.06 + 1.30 * window * window * (3.0 - 2.0 * window);
    // Preserve the average wave energy as the modulation stops being resolved.
    meanSquare = lerp(0.775, amplitude * amplitude, dot(resolved, float2(0.72, 0.28)));
    return amplitude;
}
// Slowly varying phase offsets curve the tile over the world. Keep the Jacobian
// for filtering the vertex displacement and differentiating the same field in the fragment.
float2 windSeaCoordinates(float2 rest, float pixelWidth, out float2 dRestX, out float2 dRestZ)
{
    const float2 k0 = float2(0.041, 0.024);
    const float2 k1 = float2(-0.018, 0.061);
    const float2 k2 = float2(0.057, -0.033);
    float3 resolved = 1.0 - smoothstep(PI / 3.0, PI, pixelWidth * float3(length(k0), length(k1), length(k2)));
    float2 offset0 = float2(3.6, -2.1) * resolved.x;
    float2 offset1 = float2(4.5, 1.4) * resolved.y;
    float2 offset2 = float2(-1.5, 2.8) * resolved.z;
    float s0, s1, s2, c0, c1, c2;
    sincos(dot(rest, k0), s0, c0);
    sincos(dot(rest, k1) + 1.7, s1, c1);
    sincos(dot(rest, k2) - 0.8, s2, c2);
    dRestX = float2(1, 0) + offset0 * (k0.x * c0) + offset1 * (k1.x * c1) + offset2 * (k2.x * c2);
    dRestZ = float2(0, 1) + offset0 * (k0.y * c0) + offset1 * (k1.y * c1) + offset2 * (k2.y * c2);
    return rest + offset0 * s0 + offset1 * s1 + offset2 * s2;
}

// Choppy FFT displacement, prefiltered to the vertex spacing so the grid does not alias.
float3 fftDisplacement(float2 rest, float spacing)
{
    float3 uvScale = _OceanFFTInvLengths.xyz;
    float3 mips = max(0.0, log2(max(spacing * uvScale * OCEAN_FFT_SIZE, 1e-6)));
    float3 displacement =
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0, sampler_OceanFFTDisplacement0, rest * uvScale.x, mips.x).xyz;
    displacement +=
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement1, sampler_OceanFFTDisplacement0, rest * uvScale.y, mips.y).xyz;
    displacement +=
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement2, sampler_OceanFFTDisplacement0, rest * uvScale.z, mips.z).xyz * _CapillaryStrength;
    return displacement * _OceanFFTInvLengths.w;
}

// Vertex displacement: Gerstner swell plus the FFT wind sea. Normals are evaluated per pixel.
void displaceSea(inout float3 position)
{
    float2 rest = position.xz;
    [loop]
    for (int i = 0; i < RADAR_SWELL_COUNT; i++)
        addGerstner(rest, _SwellWaves[i], _SwellDirections[i].xyz, position);
    float2 dRestX, dRestZ;
    float2 windRest = windSeaCoordinates(rest, 0, dRestX, dRestZ);
    float spacing = _GridSpacing * max(length(dRestX), length(dRestZ));
    float2 envelopeGradient;
    float meanSquare;
    position += fftDisplacement(windRest, spacing) * windEnvelope(rest, 0, envelopeGradient, meanSquare);
}

// Analytic Gerstner derivatives, band-limited by the pixel footprint. Waves that cannot be
// resolved fade out and hand their slope variance to the specular lobe instead of aliasing.
void accumulateWave(float2 rest, float4 wave, float3 directionAndOrbit, float pixelWidth,
                    inout float3 tangentX, inout float3 tangentZ, inout float height,
                    inout float lostVariance)
{
    float k = wave.y;
    float phaseWidth = k * pixelWidth;
    // Specular shading introduces frequencies above the wave's own frequency.
    // Transfer slope energy to the lobe before a visible wave hits Nyquist.
    float filter = 1.0 - smoothstep(PI / 4.0, 2.0 * PI / 3.0, phaseWidth);
    float2 harmonicFilter = 1.0 - smoothstep(PI / 4.0, 2.0 * PI / 3.0, phaseWidth * float2(2, 4));
    float2 direction = directionAndOrbit.xy;
    float2 envelopeGradient;
    float envelopeResolution;
    float envelope = swellEnvelope(rest, wave, direction, pixelWidth, envelopeGradient, envelopeResolution);
    float slope = wave.x * k * sqrt(lerp(1.0, envelope * envelope, envelopeResolution));
    lostVariance += 0.5 * slope * slope * (1.0 - filter * filter);
    float2 harmonicSlope = slope * SwellCrestHarmonic * float2(2, 4);
    lostVariance += 0.5 * dot(harmonicSlope * harmonicSlope, 1.0 - harmonicFilter * harmonicFilter);
    if (filter <= 0.0)
        return;

    float2 waveVector = k * direction;
    float sine, cosine;
    sincos(dot(waveVector, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    float2 harmonics = swellCrestHarmonics(sine);
    float shapedHeight = wave.x * (sine * filter + SwellCrestHarmonic * dot(harmonics, harmonicFilter));
    float2 harmonicDerivative = -4.0 * sine * cosine * float2(1, 4.0 * harmonics.x);
    float shapedSlope = wave.x * (cosine * filter
        + SwellCrestHarmonic * dot(harmonicDerivative, harmonicFilter));
    float2 horizontal = direction * (directionAndOrbit.z * cosine * filter);
    float3 displacement = float3(horizontal.x, shapedHeight, horizontal.y);
    height += shapedHeight * envelope;
    float2 horizontalDerivative = direction * (-directionAndOrbit.z * sine * filter);
    float3 phaseDerivative = float3(horizontalDerivative.x, shapedSlope, horizontalDerivative.y);
    tangentX += phaseDerivative * (waveVector.x * envelope) + displacement * envelopeGradient.x;
    tangentZ += phaseDerivative * (waveVector.y * envelope) + displacement * envelopeGradient.y;
}

// One FFT cascade: hardware trilinear/anisotropic filtering band-limits the slopes, and the
// filtered second moments minus the squared mean slope give the roughness lost in the filter.
void LimitOceanAnisotropy(inout float2 dx, inout float2 dy, float pixelWidth)
{
    bool xMajor = dot(dx, dx) >= dot(dy, dy);
    float2 major = xMajor ? dx : dy;
    float2 minor = xMajor ? dy : dx;
    float majorWidth = max(length(major), 1e-8);
    float2 across = float2(-major.y, major.x) / majorWidth;
    float minorWidth = dot(minor, across);
    float limit = smoothstep(0.8, 8.0, pixelWidth) * majorWidth * 0.75;
    minor += across * (minorWidth < 0.0 ? -1.0 : 1.0) * max(0.0, limit - abs(minorWidth));
    dx = xMajor ? major : minor;
    dy = xMajor ? minor : major;
}

#define OCEAN_FFT_CASCADE(index, uv, weight, footprintScale) \
{ \
    float2 sampleUV = uv; \
    float2 footprintX = ddx(sampleUV) * (footprintScale); \
    float2 footprintY = ddy(sampleUV) * (footprintScale); \
    LimitOceanAnisotropy(footprintX, footprintY, pixelWidth); \
    float4 slopes = SAMPLE_TEXTURE2D_GRAD(_OceanFFTSlopes##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float4 moments = SAMPLE_TEXTURE2D_GRAD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float3 displacement = SAMPLE_TEXTURE2D_GRAD(_OceanFFTDisplacement##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY).xyz; \
    /* Use the whole tile's slope moments for unresolved waves. Its mean slope is zero. */ \
    float footprint = max(length(footprintX), length(footprintY)); \
    float statisticalWeight = smoothstep(1.0 / 48.0, 1.0 / 8.0, footprint); \
    [branch] if (statisticalWeight > 0.0) \
    { \
        float2 tileMoments = SAMPLE_TEXTURE2D_LOD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, \
            float2(0.5, 0.5), log2(OCEAN_FFT_SIZE)).xy; \
        moments.xy = lerp(moments.xy, tileMoments, statisticalWeight); \
        moments.z *= 1.0 - statisticalWeight; \
        slopes *= 1.0 - statisticalWeight; \
        displacement *= 1.0 - statisticalWeight; \
    } \
    height += displacement.y * envelope * (weight); \
    float3 derivativeX = float3(slopes.z, slopes.x, moments.z); \
    float3 derivativeZ = float3(moments.z, slopes.y, slopes.w); \
    tangentX += ((derivativeX * dRestX.x + derivativeZ * dRestX.y) * envelope + displacement * envelopeGradient.x) * (weight); \
    tangentZ += ((derivativeX * dRestZ.x + derivativeZ * dRestZ.y) * envelope + displacement * envelopeGradient.y) * (weight); \
    float2 variance = max(0.0, moments.xy - slopes.xy * slopes.xy); \
    float2 warpScale = lerp(dRestX * dRestX + dRestZ * dRestZ, float2(1.0, 1.0), statisticalWeight); \
    lostVariance += dot(variance, warpScale) * envelopeMeanSquare * (weight) * (weight); \
}

SeaSample evaluateSeaPixel(float2 rest, float pixelWidth)
{
    float3 tangentX = float3(1, 0, 0);
    float3 tangentZ = float3(0, 0, 1);
    float height = 0.0;
    float lostVariance = 0.0;
    [loop]
    for (int i = 0; i < RADAR_SWELL_COUNT; i++)
        accumulateWave(rest, _SwellWaves[i], _SwellDirections[i].xyz, pixelWidth,
                       tangentX, tangentZ, height, lostVariance);

    float enabled = _OceanFFTInvLengths.w;
    float3 uvScale = _OceanFFTInvLengths.xyz;
    float2 dRestX, dRestZ;
    float2 windRest = windSeaCoordinates(rest, pixelWidth, dRestX, dRestZ);
    float2 envelopeGradient;
    float envelopeMeanSquare;
    float envelope = windEnvelope(rest, pixelWidth, envelopeGradient, envelopeMeanSquare);
    OCEAN_FFT_CASCADE(0, windRest * uvScale.x, enabled, 1.0)
    OCEAN_FFT_CASCADE(1, windRest * uvScale.y, enabled, 1.0)
    float3 longerTangentX = tangentX;
    float3 longerTangentZ = tangentZ;
    // Give the shortest waves a wider footprint so their normals do not alias into glints.
    OCEAN_FFT_CASCADE(2, windRest * uvScale.z, enabled * _CapillaryStrength, 1.6)

    SeaSample sea;
    sea.normal = SafeNormalize(cross(tangentZ, tangentX));
    // Capillary detail still shapes the solar glints. The broad sky reflection
    // responds primarily to the longer waves that carry recognizable cloud shapes.
    sea.reflectionNormal = SafeNormalize(cross(lerp(longerTangentZ, tangentZ, 0.30),
        lerp(longerTangentX, tangentX, 0.30)));
    sea.height = height;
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

float3 ShadeOcean(SeaSample sea, float3 positionWS, float3 view, float3 light)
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

    // Upwelling light from the water column: irradiance reflectance times downwelling light.
    float3 downwelling = skyAmbient + sunIrradiance * (saturate(light.y) * INV_PI);
    float3 body = _ScatterColor.rgb * downwelling;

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
    float variance = roughness * roughness + 0.45 * lostVariance
        + 0.15 * max(dot(dx, dx), dot(dy, dy));
    float nDotH2 = nDotH * nDotH;
    float distribution = exp(-(1.0 - nDotH2) / (variance * nDotH2))
        / (PI * variance * nDotH2 * nDotH2);
    float maskV = sqrt(nDotV * nDotV * (1.0 - variance) + variance);
    float maskL = sqrt(nDotL * nDotL * (1.0 - variance) + variance);
    float visibility = 0.5 / max(1e-4, nDotL * maskV + nDotV * maskL);
    float solarFresnel = 0.02 + 0.98 * pow(1.0 - vDotH, 5.0);
    float glint = distribution * visibility * solarFresnel * nDotL;
    glint *= smoothstep(0.0, 0.055, nDotV);
    return color + sunIrradiance * glint * 0.18;
}

#endif
