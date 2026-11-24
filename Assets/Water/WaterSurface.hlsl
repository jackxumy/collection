#ifndef WATER_SURFACE_INCLUDED
#define WATER_SURFACE_INCLUDED

#include "../Sky/SkyShaders/SkyRadiance.hlsl"
#include "../Sky/Clouds/CloudShadowSampling.hlsl"
#include "../Sky/Fog/AerosolFog.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"

#include "TrainWave.hlsl"

#define WATER_SWELL_COUNT 32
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
    float4 _SwellWaves[WATER_SWELL_COUNT];
    float4 _SwellDirections[WATER_SWELL_COUNT];
    float4 _WaveSettings; // propagation XZ, displaced-grid half-size, horizon distance
    float _WaveHeightScale; // two standard deviations of the displayed surface height
    float _GridSpacing;
    float _HorizonFade;
    float _Roughness;
    float4 _ScatterColor;
    float _SubsurfaceStrength;
    float _HazeDensity;
    float _CapillaryStrength;
    float _SharpCrestStrength;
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

// Stokes-like bound harmonics sharpen crests and broaden troughs.
static const float2 SwellCrestHarmonics = float2(-0.078, 0.037);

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
    float height = sine + dot(swellCrestHarmonics(sine), SwellCrestHarmonics);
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
float3 fftDisplacement(float2 rest, float spacing, out float capillaryHeight)
{
    float3 uvScale = _OceanFFTInvLengths.xyz;
    float3 mips = max(0.0, log2(max(spacing * uvScale * OCEAN_FFT_SIZE, 1e-6)));
    float3 displacement =
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0, sampler_OceanFFTDisplacement0, rest * uvScale.x, mips.x).xyz;
    displacement +=
        SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement1, sampler_OceanFFTDisplacement0, rest * uvScale.y, mips.y).xyz;
    float3 capillary = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement2, sampler_OceanFFTDisplacement0,
        rest * uvScale.z, mips.z).xyz * _CapillaryStrength;
    capillaryHeight = capillary.y * _OceanFFTInvLengths.w;
    return (displacement + capillary) * _OceanFFTInvLengths.w;
}

// Raise only the upper part of a combined swell and wind crest. The profile
// joins the original surface with zero slope and leans in the swell direction.
// Return the analytic height derivative so the normals follow the displacement.
float3 crestDisplacement(float height, float footprint, out float3 derivative)
{
    float heightScale = max(_WaveHeightScale, 1e-3);
    float excess = max(0.0, height / heightScale - 0.50);
    float width = max(1.2, 2.0 * heightScale);
    float strength = 0.95 * (1.0 - smoothstep(width, 3.0 * width, footprint));
    float ratio = excess / (excess + 0.60);
    float3 axis = float3(_WaveSettings.x * 0.25, 1.0, _WaveSettings.y * 0.25);
    derivative = axis * (strength * ratio * (2.0 - ratio));
    return axis * (heightScale * strength * excess * ratio);
}

// Seascape's seaOctave, with analytic derivatives and a small mesh-aware
// regularisation of abs(). Both displacement and shading use this same field.
float seascapeRidgeOctave(float2 uv, float bevel, out float2 gradient)
{
    float2 noiseGradient;
    float noise = 2.0 * valueNoise(uv, noiseGradient) - 1.0;
    noiseGradient *= 2.0;
    float2 phase = uv + noise;
    float2 sine = sin(phase);
    float2 cosine = cos(phase);
    float2 sineRadius = sqrt(sine * sine + bevel * bevel);
    float2 cosineRadius = sqrt(cosine * cosine + bevel * bevel);
    float normalization = sqrt(1.0 + bevel * bevel) - bevel;
    float2 a = 1.0 - (sineRadius - bevel) / normalization;
    float2 b = (cosineRadius - bevel) / normalization;
    float2 da = -sine * cosine / (sineRadius * normalization);
    float2 db = -cosine * sine / (cosineRadius * normalization);
    float2 w = saturate(a * (1.0 + b - a));
    float2 dw = da * (1.0 + b - 2.0 * a) + a * db;
    // Subtracting the value at zero keeps the crest at exactly one, while
    // bounding the fractional-power derivative where two ridge lines cross.
    const float epsilon = 1e-5;
    // Lower than Seascape's 0.65: the near-crest power becomes 0.9,
    // producing a knife ridge instead of a zero-slope rounded maximum.
    const float ridgePower = 0.45;
    float product = w.x * w.y;
    float powerNormalization = pow(1.0 + epsilon, ridgePower) - pow(epsilon, ridgePower);
    float hollow = (pow(product + epsilon, ridgePower) - pow(epsilon, ridgePower)) / powerNormalization;
    float crest = saturate(1.0 - hollow);
    float2 phaseGradient = -4.0 * crest * crest * crest *
        (ridgePower * pow(product + epsilon, ridgePower - 1.0) / powerNormalization) * dw * w.yx;
    gradient = phaseGradient + noiseGradient * (phaseGradient.x + phaseGradient.y);
    return crest * crest * crest * crest;
}

// Two independently moving, rotated, noise-warped ridge systems. Their
// amplitudes are bounded before summation: no saturation cap can flatten a tip.
// A smooth world-space patch window and the combined sea height select only
// some crests, rather than turning the entire ocean into a ridge lattice.
float sharpCrestDisplacement(float2 rest, float height, float footprint,
    out float2 gradient, out float heightDerivative, out float lostVariance)
{
    gradient = 0.0;
    heightDerivative = 0.0;
    lostVariance = 0.0;
    if (_SharpCrestStrength <= 0.0)
        return 0.0;

    float scale = max(_WaveHeightScale, 1e-3);
    float gate = saturate((height / scale + 0.05) / 0.75);
    float gateWeight = gate * gate * (3.0 - 2.0 * gate);
    float gateDerivative = 6.0 * gate * (1.0 - gate) / (0.75 * scale);
    float2 down = _WaveSettings.xy;
    float2 across = float2(-down.y, down.x);
    float2 patchUV = float2(dot(rest, across), dot(rest, down) - _Time.y * 0.45) / 32.0;
    float2 patchSlope;
    float patchNoise = valueNoise(patchUV + float2(7.3, 19.1), patchSlope);
    float patch = saturate((patchNoise - 0.38) / 0.30);
    float patchWeight = patch * patch * (3.0 - 2.0 * patch);
    float2 patchGradient = 6.0 * patch * (1.0 - patch) / (0.30 * 32.0) *
        (patchSlope.x * across + patchSlope.y * down);
    // Retire the window as well as the carrier before it becomes subpixel.
    float patchFilter = exp2(-4.0 * pow(footprint / 32.0, 2.0));
    float patchMeanSquare = lerp(0.39, patchWeight * patchWeight, patchFilter);
    patchWeight *= patchFilter;
    patchGradient *= patchFilter;

    float ridgeHeight = 0.0;
    float2 ridgeGradient = 0.0;
    [unroll] for (int octave = 0; octave < 2; octave++)
    {
        float frequency = octave == 0 ? 0.16 : 0.293;
        float amplitude = octave == 0 ? 1.0 : 0.34;
        float2 along = octave == 0 ? down : down * 0.819152 + across * 0.573576;
        float2 transverse = float2(-along.y, along.x);
        float2 uv = float2(dot(rest, along), dot(rest, transverse) * 0.75) * frequency;
        uv += octave == 0 ? float2(2.7, 8.1) : float2(17.3, -4.6);
        uv += _Time.y * (octave == 0 ? float2(-0.83, 0.19) : float2(-1.07, -0.23));
        // A finite tip radius avoids unstable subpixel normals. The ridge
        // shoulders are several grid cells wide, so they affect the silhouette.
        float bevel = min(0.5, max(max(0.012, 0.08 * frequency * _GridSpacing),
            0.35 * frequency * max(0.0, footprint - _GridSpacing)));
        float2 uvGradient;
        float ridge = seascapeRidgeOctave(uv, bevel, uvGradient);
        float2 worldGradient = frequency * (uvGradient.x * along + uvGradient.y * 0.75 * transverse);
        // The noise warp and nonlinear profile create frequencies above the
        // carrier. Fade early, using a fixed angular footprint in the distance.
        float phaseWidth = frequency * max(0.0, footprint - _GridSpacing);
        float resolved = exp2(-6.0 * phaseWidth * phaseWidth);
        ridgeHeight += amplitude * resolved * ridge;
        ridgeGradient += amplitude * resolved * worldGradient;
        // Mean slope energy of the removed ridge band. Keep this independent
        // of the unresolved carrier phase, avoiding distant roughness stripes.
        lostVariance += 2.10 * amplitude * amplitude * frequency * frequency * (1.0 - resolved * resolved);
    }
    float strength = _SharpCrestStrength * scale;
    gradient = strength * gateWeight * (patchWeight * ridgeGradient + ridgeHeight * patchGradient);
    heightDerivative = strength * gateDerivative * patchWeight * ridgeHeight;
    lostVariance *= strength * strength * gateWeight * gateWeight * patchMeanSquare;
    return strength * gateWeight * patchWeight * ridgeHeight;
}

// Vertex displacement: Gerstner swell plus the FFT wind sea. Normals are evaluated per pixel.
void displaceSea(inout float3 position, float gridSpacing)
{
    float2 rest = position.xz;
    float baseHeight = position.y;
    [loop]
    for (int i = 0; i < WATER_SWELL_COUNT; i++)
        addGerstner(rest, _SwellWaves[i], _SwellDirections[i].xyz, position);
    float2 dRestX, dRestZ;
    float2 windRest = windSeaCoordinates(rest, 0, dRestX, dRestZ);
    float spacing = gridSpacing * max(length(dRestX), length(dRestZ));
    float2 envelopeGradient;
    float meanSquare;
    float envelope = windEnvelope(rest, 0, envelopeGradient, meanSquare);
    float capillaryHeight;
    position += fftDisplacement(windRest, spacing, capillaryHeight) * envelope;
    float3 crestDerivative;
    float crestHeight = position.y - baseHeight - capillaryHeight * envelope;
    position += crestDisplacement(crestHeight, gridSpacing, crestDerivative);
    float2 sharpGradient;
    float sharpHeightDerivative, sharpVariance;
    position.y += SampleWaveTrain(rest, _Time.y, gridSpacing).x;
    position.y += sharpCrestDisplacement(rest, crestHeight, gridSpacing,
        sharpGradient, sharpHeightDerivative, sharpVariance);
}

// Analytic Gerstner derivatives, band-limited by the pixel footprint. Waves that cannot be
// resolved fade out and hand their slope variance to the specular lobe instead of aliasing.
void accumulateWave(float2 rest, float4 wave, float3 directionAndOrbit, float pixelWidth,
                    float2 pixelDx, float2 pixelDy,
                    inout float3 tangentX, inout float3 tangentZ, inout float height,
                    inout float lostVariance, inout float2 distantSwellSlope)
{
    float k = wave.y;
    float phaseWidth = k * pixelWidth;
    float2 direction = directionAndOrbit.xy;
    float2 waveVector = k * direction;
    // Specular shading introduces frequencies above the wave's own frequency.
    // Transfer slope energy to the lobe before a visible wave hits Nyquist.
    float filter = 1.0 - smoothstep(PI / 4.0, 2.0 * PI / 3.0, phaseWidth);
    float2 harmonicFilter = 1.0 - smoothstep(PI / 4.0, 2.0 * PI / 3.0, phaseWidth * float2(2, 4));
    float longSwell = 1.0 - smoothstep(2.0 * PI / 45.0, 2.0 * PI / 18.0, k);
    // Long swells lose contrast across several footprint sizes as their apparent
    // wavelength shrinks. The Gaussian attenuates before the original cutoff
    // and leaves a small low-contrast tail beyond it.
    float3 phaseWidths = phaseWidth * float3(1.0, 2.0, 4.0);
    float3 gradualFilter = exp2(-0.86 * phaseWidths * phaseWidths);
    float swellTransition = longSwell * smoothstep(0.8, 4.0, pixelWidth);
    filter = lerp(filter, gradualFilter.x, swellTransition);
    harmonicFilter = lerp(harmonicFilter, gradualFilter.yz, swellTransition);
    float2 envelopeGradient;
    float envelopeResolution;
    float envelope = swellEnvelope(rest, wave, direction, pixelWidth, envelopeGradient, envelopeResolution);
    float slope = wave.x * k * sqrt(lerp(1.0, envelope * envelope, envelopeResolution));
    lostVariance += 0.5 * slope * slope * (1.0 - filter * filter);
    float2 harmonicSlope = slope * SwellCrestHarmonics * float2(2, 4);
    lostVariance += 0.5 * dot(harmonicSlope * harmonicSlope, 1.0 - harmonicFilter * harmonicFilter);
    // A grazing pixel can still resolve a broad swell across its short axis.
    // Keep that slope in the low-frequency sky reflection.
    float phaseSpan = abs(dot(waveVector, pixelDx)) + abs(dot(waveVector, pixelDy));
    float reflectionSwell = 0.65 * longSwell * (1.0 - filter) * exp2(-2.5 * phaseSpan * phaseSpan);
    if (filter <= 1e-4 && reflectionSwell <= 1e-4)
        return;

    float sine, cosine;
    sincos(dot(waveVector, rest) - wave.z * _Time.y + wave.w, sine, cosine);
    distantSwellSlope += reflectionSwell * wave.x * cosine * (waveVector * envelope);
    float2 harmonics = swellCrestHarmonics(sine);
    float2 crestHarmonics = SwellCrestHarmonics * harmonicFilter;
    float shapedHeight = wave.x * (sine * filter + dot(harmonics, crestHarmonics));
    float2 harmonicDerivative = -4.0 * sine * cosine * float2(1, 4.0 * harmonics.x);
    float shapedSlope = wave.x * (cosine * filter + dot(harmonicDerivative, crestHarmonics));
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
    float4 slopes = SAMPLE_TEXTURE2D_GRAD(_OceanFFTSlopes##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float4 moments = SAMPLE_TEXTURE2D_GRAD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY); \
    float3 displacement = SAMPLE_TEXTURE2D_GRAD(_OceanFFTDisplacement##index, sampler_OceanFFTDisplacement0, sampleUV, footprintX, footprintY).xyz; \
    /* Unresolved waves still contribute roughness, including broad variations across a tile. */ \
    /* Spread the transition across several octaves of apparent wave size. */ \
    float footprintOctaves = log2(max(1.0, 64.0 * footprint)); \
    float statisticalWeight = smoothstep(0.0, 3.25, footprintOctaves); \
    [branch] if (statisticalWeight > 0.0) \
    { \
        float2 tileMoments = SAMPLE_TEXTURE2D_LOD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, \
            float2(0.5, 0.5), log2(OCEAN_FFT_SIZE)).xy; \
        float momentsMip = min(log2(OCEAN_FFT_SIZE), log2(OCEAN_FFT_SIZE * (0.125 + 1.5 * footprint))); \
        float2 broadMoments = SAMPLE_TEXTURE2D_LOD(_OceanFFTExtra##index, sampler_OceanFFTDisplacement0, \
            sampleUV, momentsMip).xy; \
        moments.xy = lerp(moments.xy, lerp(tileMoments, broadMoments, 0.65), statisticalWeight); \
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

SeaSample evaluateSeaPixel(float2 rest, float3 viewRay, float pixelWidth)
{
    float3 tangentX = float3(1, 0, 0);
    float3 tangentZ = float3(0, 0, 1);
    float height = 0.0;
    float lostVariance = 0.0;
    float2 distantSwellSlope = 0.0;
    float2 pixelDx = ddx(rest);
    float2 pixelDy = ddy(rest);
    float angularWidth = max(length(ddx(viewRay)), length(ddy(viewRay)));
    float angularScale = 0.002 / max(angularWidth, 1e-5);
    [loop]
    for (int i = 0; i < WATER_SWELL_COUNT; i++)
        accumulateWave(rest, _SwellWaves[i], _SwellDirections[i].xyz, pixelWidth, pixelDx, pixelDy,
                       tangentX, tangentZ, height, lostVariance, distantSwellSlope);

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
    float crestHeight = height;
    // Give the shortest waves a wider footprint so their normals do not alias into glints.
    OCEAN_FFT_CASCADE(2, windRest * uvScale.z, enabled * _CapillaryStrength, 1.6)

    float3 crestDerivative;
    height += crestDisplacement(crestHeight, max(_GridSpacing, pixelWidth), crestDerivative).y;
    float2 sharpGradient;
    float sharpHeightDerivative, sharpVariance;
    float sharpAngularFilter = lerp(1.0, max(1.0, angularScale), smoothstep(0.8, 8.0, pixelWidth * angularScale));
    height += sharpCrestDisplacement(rest, crestHeight, max(_GridSpacing, pixelWidth * sharpAngularFilter),
        sharpGradient, sharpHeightDerivative, sharpVariance);
    lostVariance += sharpVariance;
    float3 crestTangentX = crestDerivative * longerTangentX.y +
        float3(0, sharpGradient.x + sharpHeightDerivative * longerTangentX.y, 0);
    float3 crestTangentZ = crestDerivative * longerTangentZ.y +
        float3(0, sharpGradient.y + sharpHeightDerivative * longerTangentZ.y, 0);
    tangentX += crestTangentX;
    tangentZ += crestTangentZ;
    longerTangentX += crestTangentX;
    longerTangentZ += crestTangentZ;

    float4 train = SampleWaveTrain(rest, _Time.y, pixelWidth);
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
    float3 reflectionTangentX = lerp(longerTangentX, tangentX, 0.30) + float3(0, distantSwellSlope.x, 0);
    float3 reflectionTangentZ = lerp(longerTangentZ, tangentZ, 0.30) + float3(0, distantSwellSlope.y, 0);
    sea.reflectionNormal = SafeNormalize(cross(reflectionTangentZ, reflectionTangentX));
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
