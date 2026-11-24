#ifndef TRAIN_WAVE_INCLUDED
#define TRAIN_WAVE_INCLUDED
// xy = world wave vector, z = encounter frequency, w = amplitude in metres.
float4 _WaveTrain;

// Return elevation, phase derivative and world-space gradient. Filter the bound harmonic separately.
float4 SampleWaveTrain(float2 xz, float clock, float footprint)
{
    float phase = dot(_WaveTrain.xy, xz) - _WaveTrain.z * clock;
    float2 across = float2(-_WaveTrain.y, _WaveTrain.x);
    float lateral = dot(across, xz);
    float bend = lateral * .095;
    phase += .20 * sin(bend);
    float2 waveVector = _WaveTrain.xy + across * (.019 * cos(bend));
    // Slow variation along the crest lets the underlying wind chop show through.
    float envelope = .82 + .18 * cos(lateral * .16);
    float2 envelopeGradient = -.0288 * sin(lateral * .16) * across;
    float width = length(waveVector) * footprint;
    float2 gain = _WaveTrain.w * (1.0 - smoothstep(.65, 2.6, width * float2(1,2)));
    float sine, cosine;
    sincos(phase, sine, cosine);
    float elevation = gain.x * cosine + .065 * gain.y * (2*cosine*cosine-1);
    float derivative = -gain.x * sine - .26 * gain.y * sine*cosine;
    return float4(envelope * elevation, envelope * derivative,
        envelope * derivative * waveVector + elevation * envelopeGradient);
}
#endif
