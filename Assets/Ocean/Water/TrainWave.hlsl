#ifndef TRAIN_WAVE_INCLUDED
#define TRAIN_WAVE_INCLUDED
// xy = world wave vector, z = encounter frequency, w = offshore amplitude (metres).
float4 _WaveTrain;

// Scale the whole wave before breaking so the crest stays rounded. The
// limiting crest-to-trough height in very shallow water is 0.78 times depth.
float SwellDepthTransmission(float depth, float amplitude)
{
    float limit = .39 * max(0.0, depth);
    if (amplitude <= 0.0 || limit >= 2.0 * amplitude) return 1.0;
    float ratio = limit / amplitude;
    return ratio * (1.0 - .25 * ratio);
}

// Returns elevation, negative time derivative / encounter frequency, and world XZ slope.
float4 SampleWaveTrainWithPhase(float2 xz, float clock, float footprint, float crestStrength,
                                float phaseOffset, float2 gradientOffset)
{
    if (_WaveTrain.w <= 0) return 0;
    float2 k = _WaveTrain.xy;
    float omega = _WaveTrain.z;
    float2 across = float2(-k.y, k.x);

    // Bend the crest lines with two travelling modulations in phase space.
    // This varies their spacing and direction without rescaling their height.
    float2 k1 = .19 * k + .28 * across;
    float2 k2 = .31 * k - .17 * across;
    float p1 = dot(k1, xz) - .10 * omega * clock + 2.17;
    float p2 = dot(k2, xz) - .16 * omega * clock - 1.39;
    float s1, c1, s2, c2;
    sincos(p1, s1, c1);
    sincos(p2, s2, c2);
    float phase = dot(k, xz) + phaseOffset - omega * clock + 1.2 * s1 + .65 * s2;
    float2 phaseSlope = k + gradientOffset + 1.2 * c1 * k1 + .65 * c2 * k2;
    float phaseSpeed = 1.0 + .12 * c1 + .104 * c2;

    float sine, x;
    sincos(phase, sine, x);
    float width = length(k) * footprint;
    float amplitude = _WaveTrain.w * (1.0 - smoothstep(.65, 2.6, width));
    float sharpness = .025 * clamp(crestStrength, 0.0, 2.0) * (1.0 - smoothstep(.65, 2.6, 4.0 * width));
    // cos(4p) - cos(2p) has zero mean and vanishes at both extrema.
    // The shaped profile is monotone in x on [-1,1] throughout the sharpness range.
    float x2 = x * x;
    float profile = x + sharpness * (x2 - 1.0) * (8.0 * x2 - 2.0);
    float derivative = -sine * (1.0 + sharpness * x * (32.0 * x2 - 20.0));
    return amplitude * float4(profile, derivative * phaseSpeed, derivative * phaseSlope);
}
float4 SampleWaveTrain(float2 xz, float clock, float footprint, float crestStrength)
{
    return SampleWaveTrainWithPhase(xz,clock,footprint,crestStrength,0,0);
}
#endif
