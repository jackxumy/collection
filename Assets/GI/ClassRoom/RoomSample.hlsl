#ifndef CLASSROOM_SAMPLE_INCLUDED
#define CLASSROOM_SAMPLE_INCLUDED
// Shared lookup for the half-resolution reconstruction and full-resolution edge fallback.
float4 _RoomProbeOrigin, _RoomProbeStep, _RoomProbeCount;
Texture3D<float4> _RoomProbeR, _RoomProbeG, _RoomProbeB;
Texture3D<float> _RoomProbeConfidence;

float3 ProbeIrradiance(float3 p, float3 n)
{
    float3 coord=(p+n*.16-_RoomProbeOrigin.xyz)/_RoomProbeStep.xyz;
    float3 margin=min(coord,_RoomProbeCount.xyz-1-coord);
    float validity=saturate(1.8+min(margin.x,min(margin.y,margin.z)));
    // Constrain trilinear interpolation at the long wall between the corridor and
    // classroom. Probe visibility links still allow light through the actual openings.
    coord.x=p.x < 2.54 ? min(coord.x,15.0) : max(coord.x,16.0);
    float3 uvw=(coord+.5)/_RoomProbeCount.xyz;
    float4 basis=float4(n,1);
    float3 sh=float3(dot(_RoomProbeR.SampleLevel(sampler_LinearClamp,uvw,0),basis),
                     dot(_RoomProbeG.SampleLevel(sampler_LinearClamp,uvw,0),basis),
                     dot(_RoomProbeB.SampleLevel(sampler_LinearClamp,uvw,0),basis));
    return sh * (validity / max(.2,_RoomProbeConfidence.SampleLevel(sampler_LinearClamp,uvw,0)));
}
#endif
