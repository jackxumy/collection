#ifndef SKY_ATMOSPHERE_SCATTERING_LUT_INCLUDED
#define SKY_ATMOSPHERE_SCATTERING_LUT_INCLUDED
// HLSL port of IterationRP 0.6.2 PrecomputedAtmosphere.glsl.
// Uses its original 512 x 128 x 33 RGBA16F combined atmosphere table.
// Distances in this file are kilometres; voxel coordinates are metres.
TEXTURE3D(_AtmosphereScatteringLut); SAMPLER(sampler_AtmosphereScatteringLut);
static const float AtmospherePlanetRadius=6360.0;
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
    return mu<0 && r*r*mu*mu-(r-AtmospherePlanetRadius)*(r+AtmospherePlanetRadius)>=0;
}
float3 AtmosphereBoundaryTransmission(float r,float mu)
{
    float H=AtmosphereSafeSqrt((AtmosphereOuterRadius-AtmospherePlanetRadius)*(AtmosphereOuterRadius+AtmospherePlanetRadius));
    float rho=AtmosphereSafeSqrt((r-AtmospherePlanetRadius)*(r+AtmospherePlanetRadius));
    float dMin=AtmosphereOuterRadius-r,dMax=rho+H;
    float2 uv=float2(LutPackedCoordinate((DistanceToAtmosphereBoundary(r,mu)-dMin)/max(dMax-dMin,1e-5),256,512),
                     LutPackedCoordinate(rho/H,64,128));
    return saturate(SAMPLE_TEXTURE3D_LOD(_AtmosphereScatteringLut,sampler_AtmosphereScatteringLut,float3(uv,32.5/33.0),0).rgb);
}
float3 AtmosphereSunTransmission(float r,float mu)
{
    float sine=AtmospherePlanetRadius/r;
    float horizon=-AtmosphereSafeSqrt(1-sine*sine);
    return AtmosphereBoundaryTransmission(r,mu)*smoothstep(-sine*.005,sine*.005,mu-horizon);
}
float3 SampleSkyIrradiance(float r,float mu)
{
    float2 uv=float2(LutPackedCoordinate(mu*.5+.5,64,512),
                     LutPackedCoordinate((r-AtmospherePlanetRadius)/60,16,128)+.5);
    return AtmosphereLmsToRgb(SAMPLE_TEXTURE3D_LOD(_AtmosphereScatteringLut,sampler_AtmosphereScatteringLut,float3(uv,32.5/33.0),0).rgb);
}
float4 ScatteringLutCoordinate(float r,float mu,float muSun,float nu,bool ground)
{
    float H=AtmosphereSafeSqrt((AtmosphereOuterRadius-AtmospherePlanetRadius)*(AtmosphereOuterRadius+AtmospherePlanetRadius));
    float rho=AtmosphereSafeSqrt((r-AtmospherePlanetRadius)*(r+AtmospherePlanetRadius));
    float rMu=r*mu,discriminant=rMu*rMu-(r-AtmospherePlanetRadius)*(r+AtmospherePlanetRadius);
    float d,dMin,dMax,uMu;
    if(ground)
    {
        d=-rMu-AtmosphereSafeSqrt(discriminant); dMin=r-AtmospherePlanetRadius; dMax=rho;
        uMu=.5-.5*LutUnitCoordinate((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    else
    {
        d=-rMu+AtmosphereSafeSqrt(discriminant+H*H); dMin=AtmosphereOuterRadius-r; dMax=rho+H;
        uMu=.5+.5*LutUnitCoordinate((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    float a=(DistanceToAtmosphereBoundary(AtmospherePlanetRadius,muSun)-60)/(H-60);
    float A=(DistanceToAtmosphereBoundary(AtmospherePlanetRadius,-.5)-60)/(H-60);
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
float _VoxelAltitudeOffset;
float _PlanetModeEnabled;float4 _PlanetAtmosphere;
float3 SampleAtmosphereRadiance(float altitude,float3 direction,float3 sunDirection,
    float3 apparentSunDirection,float rain,out float3 transmission)
{
    float r=clamp(AtmospherePlanetRadius+max(altitude+_VoxelAltitudeOffset,1)*.001,AtmospherePlanetRadius+.001,AtmosphereOuterRadius-.001);
    float mu=clamp(direction.y,-1,1),muSun=clamp(sunDirection.y,-1,1),nu=clamp(dot(direction,sunDirection),-1,1);
    bool ground=AtmosphereRayHitsGround(r,mu);
    transmission=ground ? 0 : AtmosphereBoundaryTransmission(r,mu);
    float3 sunMie,moonMie;
    // IterationRP GetSkyRadiance separates planet intersection from its
    // optional ATMO_HORIZON branch. This voxel world has its own terrain:
    // continue the sky below the horizon instead of treating the skybox as
    // an unlit solid planet. Keep planet occlusion for celestial transmission.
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
float3 AtmosphereSegmentTransmission(float r,float mu,float distance,bool ground)
{
    if(_VoxelAltitudeOffset>0 || _PlanetModeEnabled>.5)
    {
        // Near the planetary tangent the packed LUT's two ray branches can
        // disagree at the segment endpoint. Dividing their almost-zero values
        // creates a narrow coloured extinction band in high-altitude clouds.
        // Integrate this finite alpine segment directly; no tangent branch or
        // cancellation of two large planetary radii is needed.
        float3 opticalDepth=0;
        float stride=max(0,distance)/8;
        [unroll] for(int sample=0;sample<8;sample++)
        {
            float t=(sample+.5)*stride;
            float delta=t*(2*r*mu+t);
            float height=max(0,(r-AtmospherePlanetRadius)+delta/(AtmosphereSafeSqrt(r*r+delta)+r));
            opticalDepth+=(float3(.008396,.014590,.033100)*exp(-height/8)
                          +.003996*1.111*exp(-height/1.2))*stride;
        }
        return exp(-opticalDepth);
    }
    float endR=clamp(AtmosphereSafeSqrt(r*r+distance*(distance+2*r*mu)),AtmospherePlanetRadius+.001,AtmosphereOuterRadius-.001);
    float endMu=clamp((r*mu+distance)/endR,-1,1);
    float3 numerator=ground ? AtmosphereBoundaryTransmission(endR,-endMu) : AtmosphereBoundaryTransmission(r,mu);
    float3 denominator=ground ? AtmosphereBoundaryTransmission(r,-mu) : AtmosphereBoundaryTransmission(endR,endMu);
    return saturate(numerator/max(denominator,1e-5));
}
float3 SampleAerialPerspective(float3 origin,float3 direction,float distance,float3 sunDirection,float rain,out float3 transmission)
{
    float r=clamp(AtmospherePlanetRadius+max(origin.y+_VoxelAltitudeOffset,1)*.001,AtmospherePlanetRadius+.001,AtmosphereOuterRadius-.001);
    float mu=clamp(direction.y,-1,1),muSun=clamp(sunDirection.y,-1,1),nu=clamp(dot(direction,sunDirection),-1,1);
    // Finite-depth integration for generated planets. Never subtract two
    // packed LUT branches across the tangent: that produced the blue stripe
    // on foreground mountains despite correct skybox/depth ordering.
    if(_PlanetModeEnabled>.5){
        float span=max(0,distance)*.001;
        float3 throughput=1,scatter=0;
        float previous=0;
        [unroll] for(int sample=0;sample<16;sample++){
            float end=span*pow((sample+1)/16.0,2);
            float step=end-previous,t=(end+previous)*.5;previous=end;
            float height=max(0,origin.y*.001+t*mu+t*t*(1-mu*mu)/(2*max(1,_PlanetAtmosphere.x*.001)));
            float3 betaR=float3(.008396,.014590,.033100)*exp(-height/8);
            float3 betaM=.003996*exp(-height/1.2);
            float3 extinction=betaR+betaM*1.111;
            float3 segment=exp(-extinction*step);
            float sunGate=smoothstep(-.06,.06,muSun);
            float3 solar=AtmosphereBoundaryTransmission(r,muSun)*sunGate;
            float3 source=(betaR*RayleighScatteringPhase(nu)+betaM*MieScatteringPhase(.8,nu))*solar;
            source+=betaR*.025;
            scatter+=throughput*source/max(extinction,1e-8)*(1-segment);
            throughput*=segment;
        }
        transmission=saturate(throughput);
        return AtmosphereLmsToRgb(scatter)*AtmosphereRadianceGain;
    }
    float d=max(distance,0)*.001;
    bool ground=AtmosphereRayHitsGround(r,mu);
    transmission=AtmosphereSegmentTransmission(r,mu,d,ground);
    float endR=clamp(AtmosphereSafeSqrt(r*r+d*(d+2*r*mu)),AtmospherePlanetRadius+.001,AtmosphereOuterRadius-.001);
    float endMu=clamp((r*mu+d)/endR,-1,1),endMuSun=clamp((r*muSun+d*nu)/endR,-1,1);
    float3 sunMie,moonMie,sunMieEnd,moonMieEnd;
    float3 sun=SampleCombinedScattering(r,mu,muSun,nu,ground,sunMie);
    float3 moon=SampleCombinedScattering(r,mu,-muSun,-nu,ground,moonMie);
    float3 sunEnd=SampleCombinedScattering(endR,endMu,endMuSun,nu,ground,sunMieEnd);
    float3 moonEnd=SampleCombinedScattering(endR,endMu,-endMuSun,-nu,ground,moonMieEnd);
    sun=max(0,sun-transmission*sunEnd); moon=max(0,moon-transmission*moonEnd);
    sunMie=max(0,sunMie-transmission*sunMieEnd)*smoothstep(0,.01,muSun);
    moonMie=max(0,moonMie-transmission*moonMieEnd)*smoothstep(0,.01,-muSun);
    float3 rayleigh=sun*RayleighScatteringPhase(nu)+moon*RayleighScatteringPhase(-nu)*AtmosphereMoonStrength;
    float3 mie=sunMie*MieScatteringPhase(.8,nu)+moonMie*MieScatteringPhase(.8,-nu)*AtmosphereMoonStrength;
    rayleigh=lerp(rayleigh,SkyLuminance(rayleigh)*float3(1.68194,1.85149,1.91198),rain*.5);
    return AtmosphereLmsToRgb((rayleigh+mie)*(1-rain*.4))*AtmosphereRadianceGain;
}
#endif
