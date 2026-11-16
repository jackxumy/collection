#ifndef WORLDENGINE_ITERATION_ATMOSPHERE
#define WORLDENGINE_ITERATION_ATMOSPHERE
// HLSL adaptation of IterationRP 0.6.2 Lib/Utilities.glsl phase functions
// and Lib/BasicFunctions/PrecomputedAtmosphere.glsl scattering coefficients.
// See ThirdParty/IterationRP/INTEGRATION.md. Distances below are kilometres.
float IterationRayleighPhase(float nu) { return .059683104*(nu*nu+1); }
float IterationMiePhase(float g,float nu)
{
    float gg=g*g;
    return .1193662*(1-gg)/(2+gg)*(1+nu*nu)*pow(max(.001,1+gg-2*g*nu),-1.5);
}
float IterationHG(float nu,float g)
{
    float inverse=rsqrt(max(.001,1+g*g-2*g*nu));
    return (1-g*g)*inverse*inverse*inverse*(.25/PI);
}
// NUBIS.glsl CloudLighting direct + broad scattering. Optical depth comes
// from the original five geometrically expanding light-march samples.
float3 IterationCloudPhase(float nu,float rain)
{
    float hg=IterationHG(nu,.65);
    return float3((hg+.02)*(1-rain*.8),IterationHG(nu,.2)+.1,hg*2+1);
}
float IterationCloudScattering(float3 phase,float opticalDepth,float layer,float density)
{
    float direct=exp2(-opticalDepth*(layer*.15+.05))*phase.x;
    direct+=phase.y/(opticalDepth*.2+1);
    direct*=phase.z;
    direct*=lerp(.15,.005+pow(max(density,0),1.3),smoothstep(.1,.4,layer));
    return direct*pow(max(layer,.05),.75);
}
float IterationCloudScattering(float nu,float opticalDepth,float layer,float density,float rain)
{ return IterationCloudScattering(IterationCloudPhase(nu,rain),opticalDepth,layer,density); }
// Analytic single scattering for the far horizon, independent of ray-march length.
// This replaces the Minecraft LUT dependency with a bounded height approximation.
float3 IterationAerialPerspective(float3 color,float distanceToEye,float3 direction,float altitude,float3 sunDirection,float day,float rain)
{
    float heightDensity=exp(-max(0,altitude-24)*.012);
    float opticalLength=distanceToEye*.001*heightDensity;
    float3 betaR=float3(.008396,.014590,.033100);
    float3 betaM=.003996*(1+rain*3);
    float3 extinction=betaR+betaM*1.111;
    float3 transmission=exp(-extinction*opticalLength);
    float nu=clamp(dot(direction,sunDirection),-1,1);
    float3 scattering=(betaR*IterationRayleighPhase(nu)+betaM*IterationMiePhase(.6-rain*.2,nu))/extinction;
    float3 solar=float3(1.68194,1.85149,1.91198);
    return color*transmission+scattering*(1-transmission)*solar*day*4;
}
#endif
