#ifndef WORLDENGINE_ITERATION_SKY_LUT
#define WORLDENGINE_ITERATION_SKY_LUT
// HLSL port of IterationRP 0.6.2 PrecomputedAtmosphere.glsl.
// Uses its original 512 x 128 x 33 RGBA16F combined atmosphere table.
// Distances in this file are kilometres; voxel coordinates are metres.
TEXTURE3D(_IterationAtmosphereLUT); SAMPLER(sampler_IterationAtmosphereLUT);
static const float IterationPlanetRadius=6360.0;
static const float IterationAtmosphereRadius=6420.0;
static const float IterationMoonStrength=.025;
static const float IterationSkyGain=3.0;

float IterationSafeSqrt(float v) { return sqrt(max(0,v)); }
float IterationLuminance(float3 v) { return dot(v,float3(.2126,.7152,.0722)); }
float3 IterationLMS(float3 v)
{
    // GLSL's vector * column-major mat3, expanded to avoid a matrix transpose.
    return max(0,float3(dot(v,float3(1.6858,-.4624,-.0069)),
                        dot(v,float3(-.0374,1.0598,-.0742)),
                        dot(v,float3(-.0283,-.1119,1.0491))));
}
float IterationUnitCoord(float x,float size) { return .5/size+saturate(x)*(1-1/size); }
float IterationCombinedCoord(float x,float originalSize,float combinedSize)
{
    return .5/combinedSize+saturate(x)*(originalSize-1)/combinedSize;
}
float IterationTopDistance(float r,float mu)
{
    // Factor the radii difference rather than subtracting their large squares.
    return max(0,-r*mu+IterationSafeSqrt(r*r*mu*mu+(IterationAtmosphereRadius-r)*(IterationAtmosphereRadius+r)));
}
bool IterationGroundIntersection(float r,float mu)
{
    return mu<0 && r*r*mu*mu-(r-IterationPlanetRadius)*(r+IterationPlanetRadius)>=0;
}
float3 IterationTopTransmission(float r,float mu)
{
    float H=IterationSafeSqrt((IterationAtmosphereRadius-IterationPlanetRadius)*(IterationAtmosphereRadius+IterationPlanetRadius));
    float rho=IterationSafeSqrt((r-IterationPlanetRadius)*(r+IterationPlanetRadius));
    float dMin=IterationAtmosphereRadius-r,dMax=rho+H;
    float2 uv=float2(IterationCombinedCoord((IterationTopDistance(r,mu)-dMin)/max(dMax-dMin,1e-5),256,512),
                     IterationCombinedCoord(rho/H,64,128));
    return saturate(SAMPLE_TEXTURE3D_LOD(_IterationAtmosphereLUT,sampler_IterationAtmosphereLUT,float3(uv,32.5/33.0),0).rgb);
}
float3 IterationSunTransmission(float r,float mu)
{
    float sine=IterationPlanetRadius/r;
    float horizon=-IterationSafeSqrt(1-sine*sine);
    return IterationTopTransmission(r,mu)*smoothstep(-sine*.005,sine*.005,mu-horizon);
}
float3 IterationSkyIrradiance(float r,float mu)
{
    float2 uv=float2(IterationCombinedCoord(mu*.5+.5,64,512),
                     IterationCombinedCoord((r-IterationPlanetRadius)/60,16,128)+.5);
    return IterationLMS(SAMPLE_TEXTURE3D_LOD(_IterationAtmosphereLUT,sampler_IterationAtmosphereLUT,float3(uv,32.5/33.0),0).rgb);
}
float4 IterationScatteringCoord(float r,float mu,float muSun,float nu,bool ground)
{
    float H=IterationSafeSqrt((IterationAtmosphereRadius-IterationPlanetRadius)*(IterationAtmosphereRadius+IterationPlanetRadius));
    float rho=IterationSafeSqrt((r-IterationPlanetRadius)*(r+IterationPlanetRadius));
    float rMu=r*mu,discriminant=rMu*rMu-(r-IterationPlanetRadius)*(r+IterationPlanetRadius);
    float d,dMin,dMax,uMu;
    if(ground)
    {
        d=-rMu-IterationSafeSqrt(discriminant); dMin=r-IterationPlanetRadius; dMax=rho;
        uMu=.5-.5*IterationUnitCoord((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    else
    {
        d=-rMu+IterationSafeSqrt(discriminant+H*H); dMin=IterationAtmosphereRadius-r; dMax=rho+H;
        uMu=.5+.5*IterationUnitCoord((d-dMin)/max(dMax-dMin,1e-5),64);
    }
    float a=(IterationTopDistance(IterationPlanetRadius,muSun)-60)/(H-60);
    float A=(IterationTopDistance(IterationPlanetRadius,-.5)-60)/(H-60);
    return float4(saturate(nu*.5+.5),IterationUnitCoord(max(1-a/A,0)/(1+a),32),uMu,
                  IterationCombinedCoord(rho/H,32,33));
}
float3 IterationCombinedScattering(float r,float mu,float muSun,float nu,bool ground,out float3 mie)
{
    float4 c=IterationScatteringCoord(r,mu,muSun,nu,ground);
    float slice=c.x*15,index=floor(slice),blend=frac(slice);
    // Clamp the last angular slice; an extra slice would bleed into irradiance.
    float3 uv0=float3((index+c.y)/16,c.z,c.w),uv1=float3((min(index+1,15)+c.y)/16,c.z,c.w);
    float4 combined=lerp(SAMPLE_TEXTURE3D_LOD(_IterationAtmosphereLUT,sampler_IterationAtmosphereLUT,uv0,0),
                         SAMPLE_TEXTURE3D_LOD(_IterationAtmosphereLUT,sampler_IterationAtmosphereLUT,uv1,0),blend);
    mie=combined.r>1e-6 ? combined.rgb*combined.a/combined.r*(.008396/float3(.008396,.014590,.033100)) : 0;
    return combined.rgb;
}
float _VoxelAltitudeOffset;
float _PlanetModeEnabled;float4 _PlanetAtmosphere;
float3 IterationAtmosphereRadiance(float altitude,float3 direction,float3 sunDirection,float rain,out float3 transmission)
{
    float r=clamp(IterationPlanetRadius+max(altitude+_VoxelAltitudeOffset,1)*.001,IterationPlanetRadius+.001,IterationAtmosphereRadius-.001);
    float mu=clamp(direction.y,-1,1),muSun=clamp(sunDirection.y,-1,1),nu=clamp(dot(direction,sunDirection),-1,1);
    bool ground=IterationGroundIntersection(r,mu);
    transmission=ground ? 0 : IterationTopTransmission(r,mu);
    float3 sunMie,moonMie;
    // IterationRP GetSkyRadiance separates planet intersection from its
    // optional ATMO_HORIZON branch. This voxel world has its own terrain:
    // continue the sky below the horizon instead of treating the skybox as
    // an unlit solid planet. Keep planet occlusion for celestial transmission.
    float3 sun=IterationCombinedScattering(r,mu,muSun,nu,false,sunMie);
    float3 moon=IterationCombinedScattering(r,mu,-muSun,-nu,false,moonMie);
    float3 rayleigh=sun*IterationRayleighPhase(nu)+moon*IterationRayleighPhase(-nu)*IterationMoonStrength;
    float3 mie=sunMie*IterationMiePhase(.8,nu)+moonMie*IterationMiePhase(.8,-nu)*IterationMoonStrength;
    rayleigh=lerp(rayleigh,IterationLuminance(rayleigh)*float3(1.68194,1.85149,1.91198),rain*.5);
    return IterationLMS((rayleigh+mie)*(1-rain*.4))*IterationSkyGain;
}
float3 IterationSegmentTransmission(float r,float mu,float distance,bool ground)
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
            float height=max(0,(r-IterationPlanetRadius)+delta/(IterationSafeSqrt(r*r+delta)+r));
            opticalDepth+=(float3(.008396,.014590,.033100)*exp(-height/8)
                          +.003996*1.111*exp(-height/1.2))*stride;
        }
        return exp(-opticalDepth);
    }
    float endR=clamp(IterationSafeSqrt(r*r+distance*(distance+2*r*mu)),IterationPlanetRadius+.001,IterationAtmosphereRadius-.001);
    float endMu=clamp((r*mu+distance)/endR,-1,1);
    float3 numerator=ground ? IterationTopTransmission(endR,-endMu) : IterationTopTransmission(r,mu);
    float3 denominator=ground ? IterationTopTransmission(r,-mu) : IterationTopTransmission(endR,endMu);
    return saturate(numerator/max(denominator,1e-5));
}
float3 IterationAtmosphereToPoint(float3 origin,float3 direction,float distance,float3 sunDirection,float rain,out float3 transmission)
{
    float r=clamp(IterationPlanetRadius+max(origin.y+_VoxelAltitudeOffset,1)*.001,IterationPlanetRadius+.001,IterationAtmosphereRadius-.001);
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
            float3 solar=IterationTopTransmission(r,muSun)*sunGate;
            float3 source=(betaR*IterationRayleighPhase(nu)+betaM*IterationMiePhase(.8,nu))*solar;
            source+=betaR*.025;
            scatter+=throughput*source/max(extinction,1e-8)*(1-segment);
            throughput*=segment;
        }
        transmission=saturate(throughput);
        return IterationLMS(scatter)*IterationSkyGain;
    }
    float d=max(distance,0)*.001;
    bool ground=IterationGroundIntersection(r,mu);
    transmission=IterationSegmentTransmission(r,mu,d,ground);
    float endR=clamp(IterationSafeSqrt(r*r+d*(d+2*r*mu)),IterationPlanetRadius+.001,IterationAtmosphereRadius-.001);
    float endMu=clamp((r*mu+d)/endR,-1,1),endMuSun=clamp((r*muSun+d*nu)/endR,-1,1);
    float3 sunMie,moonMie,sunMieEnd,moonMieEnd;
    float3 sun=IterationCombinedScattering(r,mu,muSun,nu,ground,sunMie);
    float3 moon=IterationCombinedScattering(r,mu,-muSun,-nu,ground,moonMie);
    float3 sunEnd=IterationCombinedScattering(endR,endMu,endMuSun,nu,ground,sunMieEnd);
    float3 moonEnd=IterationCombinedScattering(endR,endMu,-endMuSun,-nu,ground,moonMieEnd);
    sun=max(0,sun-transmission*sunEnd); moon=max(0,moon-transmission*moonEnd);
    sunMie=max(0,sunMie-transmission*sunMieEnd)*smoothstep(0,.01,muSun);
    moonMie=max(0,moonMie-transmission*moonMieEnd)*smoothstep(0,.01,-muSun);
    float3 rayleigh=sun*IterationRayleighPhase(nu)+moon*IterationRayleighPhase(-nu)*IterationMoonStrength;
    float3 mie=sunMie*IterationMiePhase(.8,nu)+moonMie*IterationMiePhase(.8,-nu)*IterationMoonStrength;
    rayleigh=lerp(rayleigh,IterationLuminance(rayleigh)*float3(1.68194,1.85149,1.91198),rain*.5);
    return IterationLMS((rayleigh+mie)*(1-rain*.4))*IterationSkyGain;
}
#endif
