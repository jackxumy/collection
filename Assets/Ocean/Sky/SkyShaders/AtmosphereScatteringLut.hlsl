#ifndef SKY_ATMOSPHERE_SCATTERING_LUT_INCLUDED
#define SKY_ATMOSPHERE_SCATTERING_LUT_INCLUDED
// Distances in this file are kilometres; world coordinates are metres.
TEXTURE3D(_AtmosphereScatteringLut); SAMPLER(sampler_AtmosphereScatteringLut);
static const float AtmosphereGroundRadius=6360.0;
static const float AtmosphereOuterRadius=6420.0;
static const float AtmosphereMoonStrength=.025;
static const float AtmosphereRadianceGain=3.0;

float AtmosphereSafeSqrt(float v) { return sqrt(max(0,v)); }
float SkyLuminance(float3 v) { return dot(v,float3(.2126,.7152,.0722)); }
float3 AtmosphereLmsToRgb(float3 v)
{
    // GLSL's vector * column-major mat3, expanded to avoid a matrix transpose.
    return max(0,float3(dot(v,float3(1.6858,-.4624,-.0069)),
                        dot(v,float3(-.0374,1.0598,-.0742)),
                        dot(v,float3(-.0283,-.1119,1.0491))));
}
float LutUnitCoordinate(float x,float size) { return .5/size+saturate(x)*(1-1/size); }
float LutPackedCoordinate(float x,float originalSize,float combinedSize)
{
    return .5/combinedSize+saturate(x)*(originalSize-1)/combinedSize;
}
float DistanceToAtmosphereBoundary(float r,float mu)
{
    // Factor the radii difference rather than subtracting their large squares.
    return max(0,-r*mu+AtmosphereSafeSqrt(r*r*mu*mu+(AtmosphereOuterRadius-r)*(AtmosphereOuterRadius+r)));
}
bool AtmosphereRayHitsGround(float r,float mu)
{
    return mu<0 && r*r*mu*mu-(r-AtmosphereGroundRadius)*(r+AtmosphereGroundRadius)>=0;
}
float3 AtmosphereBoundaryTransmission(float r,float mu)
{
    float H=AtmosphereSafeSqrt((AtmosphereOuterRadius-AtmosphereGroundRadius)*(AtmosphereOuterRadius+AtmosphereGroundRadius));
    float rho=AtmosphereSafeSqrt((r-AtmosphereGroundRadius)*(r+AtmosphereGroundRadius));
    float dMin=AtmosphereOuterRadius-r,dMax=rho+H;
    float2 uv=float2(LutPackedCoordinate((DistanceToAtmosphereBoundary(r,mu)-dMin)/max(dMax-dMin,1e-5),256,512),
                     LutPackedCoordinate(rho/H,64,128));
    return saturate(SAMPLE_TEXTURE3D_LOD(_AtmosphereScatteringLut,sampler_AtmosphereScatteringLut,float3(uv,32.5/33.0),0).rgb);
}
float3 AtmosphereSunTransmission(float r,float mu)
{
    float sine=AtmosphereGroundRadius/r;
    float horizon=-AtmosphereSafeSqrt(1-sine*sine);
    return AtmosphereBoundaryTransmission(r,mu)*smoothstep(-sine*.005,sine*.005,mu-horizon);
}
float4 ScatteringLutCoordinate(float r,float mu,float muSun,float nu,bool ground)
{
    float H=AtmosphereSafeSqrt((AtmosphereOuterRadius-AtmosphereGroundRadius)*(AtmosphereOuterRadius+AtmosphereGroundRadius));
    float rho=AtmosphereSafeSqrt((r-AtmosphereGroundRadius)*(r+AtmosphereGroundRadius));
    float rMu=r*mu,discriminant=rMu*rMu-(r-AtmosphereGroundRadius)*(r+AtmosphereGroundRadius);
    float d,dMin,dMax,uMu;
    if(ground)
    {
        d=-rMu-AtmosphereSafeSqrt(discriminant); dMin=r-AtmosphereGroundRadius; dMax=rho;
        uMu=.5-.5*LutUnitCoordinate((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    else
    {
        d=-rMu+AtmosphereSafeSqrt(discriminant+H*H); dMin=AtmosphereOuterRadius-r; dMax=rho+H;
        uMu=.5+.5*LutUnitCoordinate((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    float a=(DistanceToAtmosphereBoundary(AtmosphereGroundRadius,muSun)-60)/(H-60);
    float A=(DistanceToAtmosphereBoundary(AtmosphereGroundRadius,-.5)-60)/(H-60);
    return float4(saturate(nu*.5+.5),LutUnitCoordinate(max(1-a/A,0)/(1+a),32),uMu,
                  LutPackedCoordinate(rho/H,32,33));
}
float3 SampleCombinedScattering(float r,float mu,float muSun,float nu,bool ground,out float3 mie)
{
    float4 c=ScatteringLutCoordinate(r,mu,muSun,nu,ground);
    float slice=c.x*15,index=floor(slice),blend=frac(slice);
    // Clamp the last angular slice; an extra slice would bleed into irradiance.
    float3 uv0=float3((index+c.y)/16,c.z,c.w),uv1=float3((min(index+1,15)+c.y)/16,c.z,c.w);
    float4 combined=lerp(SAMPLE_TEXTURE3D_LOD(_AtmosphereScatteringLut,sampler_AtmosphereScatteringLut,uv0,0),
                         SAMPLE_TEXTURE3D_LOD(_AtmosphereScatteringLut,sampler_AtmosphereScatteringLut,uv1,0),blend);
    mie=combined.r>1e-6 ? combined.rgb*combined.a/combined.r*(.008396/float3(.008396,.014590,.033100)) : 0;
    return combined.rgb;
}
float3 SampleAtmosphereRadiance(float altitude,float3 direction,float3 sunDirection,
    float3 apparentSunDirection,float rain,out float3 transmission)
{
    float r=clamp(AtmosphereGroundRadius+max(altitude,1)*.001,AtmosphereGroundRadius+.001,AtmosphereOuterRadius-.001);
    float mu=clamp(direction.y,-1,1),muSun=clamp(sunDirection.y,-1,1),nu=clamp(dot(direction,sunDirection),-1,1);
    bool ground=AtmosphereRayHitsGround(r,mu);
    transmission=ground ? 0 : AtmosphereBoundaryTransmission(r,mu);
    float3 sunMie,moonMie;
    // Extend sky below the horizon while occluding the sun and moon.
    float3 sun=SampleCombinedScattering(r,mu,muSun,nu,false,sunMie);
    float3 moon=SampleCombinedScattering(r,mu,-muSun,-nu,false,moonMie);
    float3 rayleigh=sun*RayleighScatteringPhase(nu)+moon*RayleighScatteringPhase(-nu)*AtmosphereMoonStrength;
    // Recenter only the near-horizon solar aureole. This replaces its phase
    // term instead of adding another scattering lobe on top of the LUT.
    float lowSun=1.0-smoothstep(0.03,0.19,abs(muSun));
    float forwardHalo=lowSun*smoothstep(0.95,0.998,nu);
    float apparentMu=clamp(dot(direction,apparentSunDirection),-1.0,1.0);
    const float discRmsRadius=SkySunAngularRadius*0.70710678;
    float center=apparentMu*cos(discRmsRadius);
    float offset=sqrt(saturate(1.0-apparentMu*apparentMu))*sin(discRmsRadius);
    float finitePhase=(MieScatteringPhase(.8,center+offset)+2.0*MieScatteringPhase(.8,center)
        +MieScatteringPhase(.8,center-offset))*0.25;
    float solarPhase=lerp(MieScatteringPhase(.8,nu),finitePhase,forwardHalo);
    float3 mie=sunMie*solarPhase+moonMie*MieScatteringPhase(.8,-nu)*AtmosphereMoonStrength;
    rayleigh=lerp(rayleigh,SkyLuminance(rayleigh)*float3(1.68194,1.85149,1.91198),rain*.5);
    return AtmosphereLmsToRgb((rayleigh+mie)*(1-rain*.4))*AtmosphereRadianceGain;
}
#endif
