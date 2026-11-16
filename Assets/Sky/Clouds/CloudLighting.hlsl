#ifndef SKY_CLOUD_LIGHTING_INCLUDED
#define SKY_CLOUD_LIGHTING_INCLUDED

#include "../SkyShaders/AtmosphericScattering.hlsl"

// NUBIS.glsl CloudLighting direct + broad scattering. Optical depth comes
// from the original five geometrically expanding light-march samples.
float3 CloudScatteringPhase(float nu,float rain)
{
    float hg=HenyeyGreensteinPhase(nu,.65);
    return float3((hg+.02)*(1-rain*.8),HenyeyGreensteinPhase(nu,.2)+.1,hg*2+1);
}
float EvaluateCloudScattering(float3 phase,float opticalDepth,float layer,float density)
{
    float direct=exp2(-opticalDepth*(layer*.15+.05))*phase.x;
    direct+=phase.y/(opticalDepth*.2+1);
    direct*=phase.z;
    direct*=lerp(.15,.005+pow(max(density,0),1.3),smoothstep(.1,.4,layer));
    return direct*pow(max(layer,.05),.75);
}
float EvaluateCloudScattering(float nu,float opticalDepth,float layer,float density,float rain)
{ return EvaluateCloudScattering(CloudScatteringPhase(nu,rain),opticalDepth,layer,density); }
#endif
