#ifndef OCEAN_INCIDENT_INCLUDED
#define OCEAN_INCIDENT_INCLUDED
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

#endif
