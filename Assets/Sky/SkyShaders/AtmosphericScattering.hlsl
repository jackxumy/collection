#ifndef SKY_ATMOSPHERIC_SCATTERING_INCLUDED
#define SKY_ATMOSPHERIC_SCATTERING_INCLUDED
// HLSL adaptation of IterationRP 0.6.2 Lib/Utilities.glsl phase functions
// and Lib/BasicFunctions/PrecomputedAtmosphere.glsl scattering coefficients.
// See ThirdParty/IterationRP/INTEGRATION.md. Distances below are kilometres.
float RayleighScatteringPhase(float nu) { return .059683104*(nu*nu+1); }
float MieScatteringPhase(float g,float nu)
{
    float gg=g*g;
    return .1193662*(1-gg)/(2+gg)*(1+nu*nu)*pow(max(.001,1+gg-2*g*nu),-1.5);
}
float HenyeyGreensteinPhase(float nu,float g)
{
    float inverse=rsqrt(max(.001,1+g*g-2*g*nu));
    return (1-g*g)*inverse*inverse*inverse*(.25/PI);
}
// Analytic single scattering for the far horizon, independent of ray-march length.
// This replaces the Minecraft LUT dependency with a bounded height approximation.
float3 ApproximateAerialPerspective(float3 color,float distanceToEye,float3 direction,float altitude,float3 sunDirection,float day,float rain)
{
    float heightDensity=exp(-max(0,altitude-24)*.012);
    float opticalLength=distanceToEye*.001*heightDensity;
    float3 betaR=float3(.008396,.014590,.033100);
    float3 betaM=.003996*(1+rain*3);
    float3 extinction=betaR+betaM*1.111;
    float3 transmission=exp(-extinction*opticalLength);
    float nu=clamp(dot(direction,sunDirection),-1,1);
    float3 scattering=(betaR*RayleighScatteringPhase(nu)+betaM*MieScatteringPhase(.6-rain*.2,nu))/extinction;
    float3 solar=float3(1.68194,1.85149,1.91198);
    return color*transmission+scattering*(1-transmission)*solar*day*4;
}
#endif
