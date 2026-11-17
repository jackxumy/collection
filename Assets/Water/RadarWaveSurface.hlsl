#ifndef RADAR_WAVE_SURFACE_INCLUDED
#define RADAR_WAVE_SURFACE_INCLUDED

#include "../Sky/SkyShaders/SkyRadiance.hlsl"
#include "../Sky/Clouds/CloudShadowSampling.hlsl"

#define RADAR_SWELL_COUNT 32
#define OCEAN_FFT_SIZE 256.0
TEXTURECUBE(_OceanSkyReflection);
SAMPLER(sampler_OceanSkyReflection);
float _OceanSkyReflectionReady;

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
float swellEnvelope(float2 rest, float4 wave, float2 direction, out float2 gradient)
{
    float2 across = float2(-direction.y, direction.x);
    float2 packetVector = wave.y * (across * 0.65 + direction * 0.10);
    float sine, cosine;
    sincos(dot(packetVector, rest) + wave.w * 2.37 - wave.z * _Time.y * 0.05, sine, cosine);
    float window = 0.5 + 0.5 * sine;
    gradient = 1.91 * window * cosine * packetVector;
    return 1.91 * window * window; // Unit RMS over a complete window.
}

void addGerstner(float2 rest, float4 wave, float3 directionAndOrbit, inout float3 position)
{
    float2 direction = directionAndOrbit.xy;
    float sine, cosine;
    sincos(dot(wave.y * direction, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    float2 horizontal = direction * (directionAndOrbit.z * cosine);
    float2 envelopeGradient;
    float envelope = swellEnvelope(rest, wave, direction, envelopeGradient);
    // Two weak harmonics narrow the crest and round the trough. Their sum is
    // zero at both extrema and averages to zero over a period.
    float height = sine + SwellCrestHarmonic * dot(swellCrestHarmonics(sine), float2(1, 1));
    position += float3(horizontal.x, wave.x * height, horizontal.y) * envelope;
}

// Wind crests decorrelate more quickly across the wind than along it.
float windEnvelope(float2 rest, out float2 gradient)
{
    float2 down = _WaveSettings.xy;
    float2 across = float2(-down.y, down.x);
    float2 p = float2(dot(rest, across) / 7.0, (dot(rest, down) - _Time.y * 0.65) / 23.0);
    float2 coarseSlope, fineSlope;
    float coarse = valueNoise(p, coarseSlope);
    float fine = valueNoise(p * 2.1 + float2(13.7, 4.4), fineSlope);
    float patch = 0.72 * coarse + 0.28 * fine;
    float2 patchSlope = 0.72 * coarseSlope + 0.588 * fineSlope;
    float window = saturate((patch - 0.22) / 0.52);
    float derivative = 1.30 * 6.0 * window * (1.0 - window) / 0.52;
    gradient = derivative * (patchSlope.x * across / 7.0 + patchSlope.y * down / 23.0);
    return 0.06 + 1.30 * window * window * (3.0 - 2.0 * window);
}
// Slowly varying phase offsets curve the tile over the world. Keep the Jacobian
// for filtering the vertex displacement and differentiating the same field in the fragment.
float2 windSeaCoordinates(float2 rest, out float2 dRestX, out float2 dRestZ)
{
    const float2 k0 = float2(0.041, 0.024);
    const float2 k1 = float2(-0.018, 0.061);
    const float2 k2 = float2(0.057, -0.033);
    const float2 offset0 = float2(3.6, -2.1);
    const float2 offset1 = float2(4.5, 1.4);
    const float2 offset2 = float2(-1.5, 2.8);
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
    float2 windRest = windSeaCoordinates(rest, dRestX, dRestZ);
    float spacing = _GridSpacing * max(length(dRestX), length(dRestZ));
    float2 envelopeGradient;
    position += fftDisplacement(windRest, spacing) * windEnvelope(rest, envelopeGradient);
}

// Analytic Gerstner derivatives, band-limited by the pixel footprint. Waves that cannot be
// resolved fade out and hand their slope variance to the specular lobe instead of aliasing.
void accumulateWave(float2 rest, float4 wave, float3 directionAndOrbit, float pixelWidth,
                    inout float3 tangentX, inout float3 tangentZ, inout float height,
                    inout float lostVariance)
{
    float k = wave.y;
    float phaseWidth = k * pixelWidth;
    float filter = 1.0 - smoothstep(PI / 3.0, PI, phaseWidth);
    float2 harmonicFilter = 1.0 - smoothstep(PI / 3.0, PI, phaseWidth * float2(2, 4));
    float2 direction = directionAndOrbit.xy;
    float2 envelopeGradient;
    float envelope = swellEnvelope(rest, wave, direction, envelopeGradient);
    float slope = wave.x * k * envelope;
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
#define OCEAN_FFT_CASCADE(index, uv, weight, footprintScale) \
{ \
    float2 sampleUV = uv; \
    float2 footprintX = ddx(sampleUV) * (footprintScale); \
    float2 footprintY = ddy(sampleUV) * (footprintScale); \
    float4 slopes = SAMPLE_TEXTURE2D_GRAD(_OceanFFTSlopes##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float4 moments = SAMPLE_TEXTURE2D_GRAD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float3 displacement = SAMPLE_TEXTURE2D_GRAD(_OceanFFTDisplacement##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY).xyz; \
    height += displacement.y * envelope * (weight); \
    float3 derivativeX = float3(slopes.z, slopes.x, moments.z); \
    float3 derivativeZ = float3(moments.z, slopes.y, slopes.w); \
    tangentX += ((derivativeX * dRestX.x + derivativeZ * dRestX.y) * envelope + displacement * envelopeGradient.x) * (weight); \
    tangentZ += ((derivativeX * dRestZ.x + derivativeZ * dRestZ.y) * envelope + displacement * envelopeGradient.y) * (weight); \
    float2 variance = max(0.0, moments.xy - slopes.xy * slopes.xy); \
    lostVariance += dot(variance, dRestX * dRestX + dRestZ * dRestZ) * pow(envelope * (weight), 2.0); \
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
    float2 windRest = windSeaCoordinates(rest, dRestX, dRestZ);
    float2 envelopeGradient;
    float envelope = windEnvelope(rest, envelopeGradient);
    OCEAN_FFT_CASCADE(0, windRest * uvScale.x, enabled, 1.0)
    OCEAN_FFT_CASCADE(1, windRest * uvScale.y, enabled, 1.0)
    // Give the shortest waves a wider footprint so their normals do not alias into glints.
    OCEAN_FFT_CASCADE(2, windRest * uvScale.z, enabled * _CapillaryStrength, 1.6)

    SeaSample sea;
    sea.normal = SafeNormalize(cross(tangentZ, tangentX));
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

float3 ShadeOcean(SeaSample sea, float3 positionWS, float3 view, float3 light, float pixelWidth)
{
    float3 normal = sea.normal;
    float lostVariance = sea.lostVariance;
    float nDotV = saturate(dot(normal, view));
    float nDotL = saturate(dot(normal, light));

    // Schlick Fresnel for water (F0 = 0.02). Unresolved facets mask each other at
    // grazing angles, which keeps the distant sea from turning into a pure mirror.
    float fresnel = 0.02 + 0.98 * pow(1.0 - nDotV, 5.0);
    fresnel = min(fresnel, lerp(0.95, 0.55, saturate(lostVariance * 25.0)));

    // Sub-meter ripples break the reflection without erasing the outline of the clouds.
    float3 skyNormal = SafeNormalize(lerp(sea.normal, normal, 0.85));
    float3 reflection = reflect(-view, skyNormal);
    float visibleSky = smoothstep(-0.13, 0.04, reflection.y);
    reflection.y = max(reflection.y, 0.002);
    reflection = normalize(reflection);
    float mip = _Roughness * 3.0 + 1.2 * smoothstep(0.10, 0.85, pixelWidth) + 8.0 * sqrt(lostVariance);
    float3 sky = SampleOceanSky(reflection, min(mip, 7.0), positionWS.y);
    // Soft knee for the bright aureole only; the rest of the sky keeps its true radiance.
    sky /= 1.0 + 0.22 * max(sky.r, max(sky.g, sky.b));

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

    float3 color = lerp(body + subsurface, sky, fresnel * visibleSky);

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
