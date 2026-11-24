#ifndef TRAIN_WAVE_INCLUDED
#define TRAIN_WAVE_INCLUDED
// xy = world wave vector, z = encounter frequency, w = amplitude in metres.
float4 _WaveTrain;

// Nearby wavelengths form travelling groups. Keep their angular spread
// narrow enough to read as rows; each phase advances at its own frequency.
float4 TrainComponent(float2 xz, float clock, float footprint, float2 k,
    float omega, float phaseOffset, float amplitude, float crestStrength)
{
    float2 crossK = float2(-k.y,k.x);
    // A passing packet has finite extent along and across its crest.
    float2 packetK = .17*k + .26*crossK;
    float packetPhase = dot(packetK,xz) - .085*omega*clock + 2.7*phaseOffset;
    float window = .58 + .42*cos(packetPhase);
    float windowSlope = -.42*sin(packetPhase);
    float phase = dot(k,xz) - omega*clock + phaseOffset;
    float sine, cosine;
    sincos(phase,sine,cosine);
    float width = length(k)*footprint;
    float2 gain = amplitude * (1-smoothstep(.65,2.6,width*float2(1,2)));
    float height = gain.x*cosine + .065*crestStrength*gain.y*(2*cosine*cosine-1);
    float derivative = -gain.x*sine - .26*crestStrength*gain.y*sine*cosine;
    return float4(window*height,(window*derivative + .085*height*windowSlope)*omega,
        window*derivative*k + height*windowSlope*packetK);
}

// y is the negative time derivative divided by the carrier frequency.
float4 SampleWaveTrain(float2 xz, float clock, float footprint, float crestStrength)
{
    if (_WaveTrain.w <= 0) return 0;
    float2 k = _WaveTrain.xy;
    float2 across = float2(-k.y,k.x);
    float omega = _WaveTrain.z;
    float intrinsic = sqrt(9.81*length(k));
    float drift = omega-intrinsic;
    // Narrow directional spectrum with unequal frequency intervals and phases.
    // Several short crest segments coincide within a set, then separate again.
    static const float4 bins[9] = {
        float4(.57, .09, 2.17,.13), float4(.69,-.16,-1.39,.19),
        float4(.83, .11,-2.63,.24), float4(.94,-.07, 1.14,.27),
        float4(1.04,.03,  .38,.28), float4(1.18,.14, 2.89,.23),
        float4(1.34,-.19,-.81,.20), float4(1.53,.09,-1.93,.16),
        float4(1.76,-.04,1.84,.12)
    };
    float4 group = 0;
    [unroll] for (int i=0;i<9;i++)
    {
        float4 b=bins[i];
        float2 carrier=b.x*(cos(b.y)*k+sin(b.y)*across);
        group+=TrainComponent(xz,clock,footprint,carrier,
            intrinsic*sqrt(b.x)+drift*b.x*cos(b.y),b.z,b.w,crestStrength);
    }
    group *= _WaveTrain.w;
    group.y /= abs(omega)>.001 ? omega : .001;
    return group;
}
#endif
