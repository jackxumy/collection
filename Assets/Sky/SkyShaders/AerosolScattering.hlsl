#ifndef SKY_AEROSOL_SCATTERING_INCLUDED
#define SKY_AEROSOL_SCATTERING_INCLUDED
#include "../Clouds/CloudShadowSampling.hlsl"
float _VoxelVolumetricLight;
float _VoxelAerosolBeamStrength;
// One aerosol medium: base altitude, top altitude, strength (0-10), anisotropy.
float4 _VoxelAerosolLayer;
float AerosolBandShape(float altitude)
{
    float thickness=max(.001,_VoxelAerosolLayer.y-_VoxelAerosolLayer.x);
    // Keep usable density throughout the layer. The old exp(-above*.4)
    // removed over 98% of the medium ten blocks above the base: increasing
    // strength darkened long horizon rays while nearby surfaces stayed clear.
    // A broad height profile still fades continuously to zero at the top.
    float above=(altitude-_VoxelAerosolLayer.x)*(14/thickness);
    return step(0,above)*exp(-max(0,above)*.1)*(1-smoothstep(10,14,above));
}
float AerosolDensity(float3 p)
{
    float strength=max(0,_VoxelAerosolLayer.z);
    // Saturate the user control before optical integration. The former
    // quadratic response made high settings black out the far field while
    // leaving only the short camera-centred region visibly lit.
    float effective=6*(1-exp(-strength/6));
    return .004*effective*effective*AerosolBandShape(p.y);
}
float AerosolSunOpticalDepth(float altitude,float elevation)
{
    float bottom=max(altitude,_VoxelAerosolLayer.x),top=_VoxelAerosolLayer.y;
    float stride=max(0,top-bottom)/16,depth=0;
    [unroll] for(int index=0;index<16;index++)
        depth+=AerosolBandShape(bottom+(index+.5)*stride)*stride;
    float strength=max(0,_VoxelAerosolLayer.z);
    float effective=6*(1-exp(-strength/6));
    return .004*effective*effective*depth/elevation;
}
float VolumeSunTransmission(float3 p)
{
    if(_VoxelSunDirection.y<=0) return 0;
    float opticalDepth=AerosolSunOpticalDepth(p.y,max(_VoxelSunDirection.y,1e-4));
    return CloudSunVisibility(p)*exp(-min(20,opticalDepth));
}
float3 VolumeDirectRadiance(float3 p,float3 direction,float3 irradiance,float g)
{
    float phase=HenyeyGreensteinPhase(clamp(dot(direction,_VoxelSunDirection),-1,1),g)*.7+.02;
    // Solar-coloured broad scattering, shared by every aerosol light shaft.
    float solarFill=.12+.18*saturate(_VoxelSunDirection.y);
    // Apply once to every aerosol sample, at every distance and altitude.
    // The medium still scatters sunlight when shafts are disabled. The
    // control scales the directional lobe, not the fog's basic illumination.
    float shafts=_VoxelVolumetricLight*(_VoxelAerosolBeamStrength/8);
    return irradiance*(phase*shafts+solarFill)*VolumeSunTransmission(p);
}
#endif
