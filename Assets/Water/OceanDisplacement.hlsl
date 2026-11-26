#ifndef OCEAN_DISPLACEMENT_INCLUDED
#define OCEAN_DISPLACEMENT_INCLUDED
#include "TrainWave.hlsl"
#define OCEAN_FFT_SIZE 256.0
// FFT wind sea (see OceanFFT.compute): three cascades, global textures shared by all oceans.
TEXTURE2D(_OceanFFTDisplacement0);
SAMPLER(sampler_OceanFFTDisplacement0); // repeat, trilinear, anisotropic
TEXTURE2D(_OceanFFTDisplacement1);
TEXTURE2D(_OceanFFTDisplacement2);
float4 _OceanFFTInvLengths;

float3 OceanWindDisplacement(float2 rest, float spacing, float capillary)
{
    float3 uv = _OceanFFTInvLengths.xyz;
    float3 mip = max(0.0, log2(max(spacing * uv * OCEAN_FFT_SIZE, 1e-6)));
    float3 a = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement0, sampler_OceanFFTDisplacement0, rest * uv.x, mip.x).xyz;
    float3 b = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement1, sampler_OceanFFTDisplacement0, rest * uv.y, mip.y).xyz;
    float3 c = SAMPLE_TEXTURE2D_LOD(_OceanFFTDisplacement2, sampler_OceanFFTDisplacement0, rest * uv.z, mip.z).xyz;
    return (a + b + capillary * c) * _OceanFFTInvLengths.w;
}

float3 OceanDisplacement(float2 rest, float spacing, float clock, float crests, float capillary)
{
    float3 offset = OceanWindDisplacement(rest, spacing, capillary);
    offset.y += SampleWaveTrain(rest, clock, spacing, crests).x;
    return offset;
}
#endif
