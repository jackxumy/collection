#ifndef RADAR_WAVE_SURFACE_INCLUDED
#define RADAR_WAVE_SURFACE_INCLUDED

#include "Atmosphere.hlsl"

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
    float _FoamAmount;
    float _FoamThreshold;
    float _HazeDensity;
    float _Sparkle;
CBUFFER_END

// Sine-free hash adapted from Dave Hoskins.
float rippleHash(float2 p)
{
    float3 q = frac(p.xyx * 0.1031);
    q += dot(q, q.yzx + 33.33);
    return frac((q.x + q.y) * q.z);
}

float valueNoise(float2 p)
{
    float2 cell = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(rippleHash(cell), rippleHash(cell + float2(1, 0)), u.x),
                lerp(rippleHash(cell + float2(0, 1)), rippleHash(cell + 1.0), u.x), u.y);
}

struct SeaSample
{
    float3 normal;
    float height;
    float jacobian;     // horizontal area change; values below one mark compressed crests
    float lostVariance; // slope variance of waves too small for the pixel footprint
};

// Long-crested swell: trochoidal Gerstner waves synthesised from the measured spectrum.
void addGerstner(float2 rest, float4 wave, float3 directionAndOrbit, inout float3 position)
{
    float2 direction = directionAndOrbit.xy;
    float sine, cosine;
    sincos(dot(wave.y * direction, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    float2 horizontal = direction * (directionAndOrbit.z * cosine);
    position += float3(horizontal.x, wave.x * sine, horizontal.y);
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
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement2, sampler_OceanFFTDisplacement0, rest * uvScale.z, mips.z).xyz;
    return displacement * _OceanFFTInvLengths.w;
}

// Vertex displacement: Gerstner swell plus the FFT wind sea. Normals are evaluated per pixel.
void displaceSea(inout float3 position)
{
    float2 rest = position.xz;
    [loop]
    for (int i = 0; i < RADAR_SWELL_COUNT; i++)
        addGerstner(rest, _SwellWaves[i], _SwellDirections[i].xyz, position);
    position += fftDisplacement(rest, _GridSpacing);
}

// Analytic Gerstner derivatives, band-limited by the pixel footprint. Waves that cannot be
// resolved fade out and hand their slope variance to the specular lobe instead of aliasing.
void accumulateWave(float2 rest, float4 wave, float3 directionAndOrbit, float pixelWidth,
                    inout float3 tangentX, inout float3 tangentZ, inout float height,
                    inout float lostVariance)
{
    float k = wave.y;
    float filter = 1.0 - smoothstep(PI / 3.0, PI, k * pixelWidth);
    float slope = wave.x * k;
    lostVariance += 0.5 * slope * slope * (1.0 - filter * filter);
    if (filter <= 0.0)
        return;

    float2 direction = directionAndOrbit.xy;
    float2 waveVector = k * direction;
    float sine, cosine;
    sincos(dot(waveVector, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    height += wave.x * sine * filter;
    float2 horizontalDerivative = direction * (-directionAndOrbit.z * sine * filter);
    float3 phaseDerivative = float3(horizontalDerivative.x, wave.x * cosine * filter, horizontalDerivative.y);
    tangentX += phaseDerivative * waveVector.x;
    tangentZ += phaseDerivative * waveVector.y;
}

// One FFT cascade: hardware trilinear/anisotropic filtering band-limits the slopes, and the
// filtered second moments minus the squared mean slope give the roughness lost in the filter.
#define OCEAN_FFT_CASCADE(index, uv, weight) \
{ \
    float4 slopes = SAMPLE_TEXTURE2D(_OceanFFTSlopes##index, sampler_OceanFFTDisplacement0, uv); \
    float4 moments = SAMPLE_TEXTURE2D(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, uv); \
    height += SAMPLE_TEXTURE2D(_OceanFFTDisplacement##index, sampler_OceanFFTDisplacement0, uv).y * (weight); \
    tangentX += float3(slopes.z, slopes.x, moments.z) * (weight); \
    tangentZ += float3(moments.z, slopes.y, slopes.w) * (weight); \
    lostVariance += (max(0.0, moments.x - slopes.x * slopes.x) + max(0.0, moments.y - slopes.y * slopes.y)) \
                  * (weight) * (weight); \
}

SeaSample evaluateSeaPixel(float2 rest, float pixelWidth, float gust)
{
    float3 tangentX = float3(1, 0, 0);
    float3 tangentZ = float3(0, 0, 1);
    float height = 0.0;
    float lostVariance = 0.0;
    [loop]
    for (int i = 0; i < RADAR_SWELL_COUNT; i++)
        accumulateWave(rest, _SwellWaves[i], _SwellDirections[i].xyz, pixelWidth,
                       tangentX, tangentZ, height, lostVariance);

    // Gusts roughen the short cascades only; the long wind sea is not affected by local gusts.
    float enabled = _OceanFFTInvLengths.w;
    float3 uvScale = _OceanFFTInvLengths.xyz;
    OCEAN_FFT_CASCADE(0, rest * uvScale.x, enabled)
    OCEAN_FFT_CASCADE(1, rest * uvScale.y, enabled * lerp(1.0, gust, 0.5))
    OCEAN_FFT_CASCADE(2, rest * uvScale.z, enabled * gust)

    SeaSample sea;
    sea.normal = SafeNormalize(cross(tangentZ, tangentX));
    sea.height = height;
    sea.jacobian = tangentX.x * tangentZ.z - tangentX.z * tangentZ.x;
    sea.lostVariance = lostVariance;
    return sea;
}

// Gusts: patches of rougher and calmer water drifting downwind (the mottling seen from cliffs).
float windGust(float2 rest)
{
    float2 p = rest - _WaveSettings.xy * (_Time.y * 1.8);
    float n = valueNoise(p / 48.0) * 0.6 + valueNoise(p / 15.0 + 5.3) * 0.3 + valueNoise(p / 5.5 + 11.9) * 0.1;
    return 0.45 + 1.1 * smoothstep(0.2, 0.8, n);
}

// Whitecaps where swell orbits and choppy FFT displacement compress the surface, broken up by drifting noise.
float whitecapCoverage(SeaSample sea, float2 rest, float pixelWidth)
{
    float crest = saturate((_FoamThreshold - sea.jacobian) / 0.06);
    float2 drift = _WaveSettings.xy * (_Time.y * 0.6);
    float breakup = valueNoise((rest - drift) * 0.9) * 0.65 + valueNoise((rest - drift) * 3.1 + 17.0) * 0.35;
    breakup = lerp(breakup, 0.5, smoothstep(0.15, 1.2, pixelWidth));
    return saturate(crest * 1.6 - (1.0 - breakup) * 0.9) * _FoamAmount;
}

float3 SampleOceanSky(float3 direction, float mip)
{
    [branch] if (_OceanSkyReflectionReady > 0.5)
        return max(0, SAMPLE_TEXTURECUBE_LOD(_OceanSkyReflection, sampler_OceanSkyReflection, direction, mip).rgb);
    float3 transmission;
    return max(0, IterationAtmosphereRadiance(_WorldSpaceCameraPos.y, direction,
        _VoxelSunDirection, _VoxelRain, transmission));
}

// Sky radiance just above the horizon in the azimuth of the view ray.
float3 OceanHorizonSky(float3 eye)
{
    float2 horizontal = eye.xz;
    float horizontalLength = length(horizontal);
    horizontal = horizontalLength > 1e-4 ? horizontal / horizontalLength : float2(0, 1);
    return SampleOceanSky(normalize(float3(horizontal.x, 0.02, horizontal.y)), 2.0);
}

// Marine boundary-layer haze: Rayleigh plus sea-salt aerosol at sea level (per kilometre).
// In-scattered light converges to the horizon sky, so the far sea meets the sky without a seam.
float3 ApplyOceanHaze(float3 color, float3 eye, float distanceToEye)
{
    float3 rayleigh = float3(0.0058, 0.0135, 0.0331);
    float3 extinction = rayleigh + _HazeDensity * (1.0 + 3.0 * _VoxelRain);
    float3 transmission = exp(-extinction * (distanceToEye * 0.001));
    return color * transmission + OceanHorizonSky(eye) * (1.0 - transmission);
}

// Hemisphere-averaged sky light. The zenith alone is the darkest part of a clear sky.
float3 OceanSkyAmbient()
{
    float3 ambient = SampleOceanSky(float3(0, 1, 0), 6.0) * 2.0;
    ambient += SampleOceanSky(float3(0.866, 0.5, 0), 6.0);
    ambient += SampleOceanSky(float3(-0.866, 0.5, 0), 6.0);
    ambient += SampleOceanSky(float3(0, 0.5, 0.866), 6.0);
    ambient += SampleOceanSky(float3(0, 0.5, -0.866), 6.0);
    return ambient / 6.0;
}

// Stochastic glitter: of all the facets inside a cell, a few happen to face the half vector and
// flash. A cell lights with probability equal to the aligned-facet fraction and carries the
// energy of the whole cell, so the average matches the smooth glint while single pixels twinkle.
float sparkleCells(float2 rest, float cellSize, float density)
{
    float2 p = rest / cellSize;
    float2 cell = floor(p);
    float seed = rippleHash(cell + 0.37);
    float clock = _Time.y * 6.0 + seed * 17.0;
    float flash = rippleHash(cell * 1.7 + floor(clock) * 0.913);
    float lit = step(flash, density);
    float2 center = 0.5 + (float2(seed, rippleHash(cell + 7.1)) - 0.5) * 0.2;
    float shape = saturate(1.0 - length(frac(p) - center) * 2.5);
    float pulse = sin(PI * frac(clock));
    // Mean of shape^2 over a cell is 0.0838 and of the pulse 2/pi, together about 0.053.
    return lit * shape * shape * pulse / (max(density, 1e-4) * 0.053);
}

float sparkle(float2 rest, float pixelWidth, float density)
{
    float level = log2(max(pixelWidth * 2.0, 0.05));
    float base = floor(level);
    float fine = sparkleCells(rest, exp2(base), density);
    float coarse = sparkleCells(rest + 31.7, exp2(base + 1.0), density);
    return lerp(fine, coarse, level - base);
}

float3 ShadeOcean(SeaSample sea, float3 normal, float lostVariance, float2 rest, float3 positionWS,
                  float3 view, float3 light, float pixelWidth, float foam)
{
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
    float3 sky = SampleOceanSky(reflection, min(mip, 7.0));
    // Soft knee for the bright aureole only; the rest of the sky keeps its true radiance.
    sky /= 1.0 + 0.12 * max(sky.r, max(sky.g, sky.b));

    float3 skyAmbient = OceanSkyAmbient();
    float3 sunIrradiance = _VoxelSunColor * CloudSunVisibility(positionWS);

    // Upwelling light from the water column: irradiance reflectance times downwelling light.
    float3 downwelling = skyAmbient + sunIrradiance * (saturate(light.y) * INV_PI);
    float3 body = _ScatterColor.rgb * downwelling;

    // Sunlight transmitted through thin wave crests when looking toward the sun.
    float crest = saturate(sea.height / max(_WaveHeightScale, 1e-3) * 0.5 + 0.5);
    float forward = pow(saturate(dot(-view, light)), 4.0);
    float3 subsurfaceTint = _ScatterColor.rgb * float3(0.6, 1.35, 0.95);
    float3 subsurface = subsurfaceTint * sunIrradiance * INV_PI * _SubsurfaceStrength
                      * crest * crest * (forward * 3.0 + 0.25) * (1.0 - fresnel);

    float3 color = lerp(body + subsurface, sky, fresnel * visibleSky);

    // A solar glint is visible only on facets aimed at the half vector. Filter its
    // angular width against the screen footprint and the unresolved wave slopes, and
    // compensate the peak for widening so distant glitter becomes a soft sun path.
    float3 halfDirection = SafeNormalize(view + light);
    float3 slopeError = normal - halfDirection;
    float3 dx = ddx(slopeError);
    float3 dy = ddy(slopeError);
    float facetWidth = lerp(0.015, 0.034, _Roughness);
    float facetVariance = facetWidth * facetWidth;
    float variance = facetVariance + 0.14 * max(dot(dx, dx), dot(dy, dy)) + lostVariance;
    float aligned = exp2(-dot(slopeError, slopeError) / variance);
    float glint = aligned * (facetVariance / variance);
    // Break the averaged lobe into discrete flashes where facets are unresolved.
    float glitter = _Sparkle * saturate(lostVariance * 60.0 + 0.25);
    float flashes = sparkle(rest, pixelWidth, saturate(aligned * 0.5));
    glint *= lerp(1.0, min(flashes, 60.0), glitter);
    glint *= smoothstep(0.0, 0.13, nDotL) * smoothstep(0.0, 0.10, nDotV);
    float glintFresnel = 0.02 + 0.98 * pow(1.0 - saturate(dot(view, halfDirection)), 5.0);
    glint *= lerp(1.0, 3.0, saturate((glintFresnel - 0.02) * 5.0));
    color += sunIrradiance * glint * 0.52;

    // Foam is a rough, bright diffuse layer lit by the sun and the whole sky.
    float3 foamRadiance = 0.85 * (skyAmbient + sunIrradiance * (saturate(dot(sea.normal, light)) * INV_PI));
    return lerp(color, foamRadiance, foam);
}

#endif
