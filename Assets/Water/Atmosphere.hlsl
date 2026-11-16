#ifndef WORLDENGINE_ATMOSPHERE
#define WORLDENGINE_ATMOSPHERE
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "IterationAtmosphere.hlsl"
#include "IterationSkyLUT.hlsl"
TEXTURE3D(_IterationCloudBase); SAMPLER(sampler_IterationCloudBase);
TEXTURE3D(_IterationCloudDetail); SAMPLER(sampler_IterationCloudDetail);
#include "CloudShadow.hlsl"
float3 _VoxelSunColor,_VoxelSkyAmbient,_VoxelCloudLightColor,_VoxelCloudSkyColor;
float _VoxelDaylight,_VoxelRain,_VoxelCloudCoverage,_VoxelTime,_VoxelReflectionPass;
float _VoxelCloudSteps,_VoxelCloudDrawDistance;
float _OceanSunStrength;
float CloudDrawDistance() { return _VoxelCloudDrawDistance>0 ? _VoxelCloudDrawDistance:6000; }

float PlanetLocalSkyWeight(float altitude)
{
    float scale=max(50,_PlanetAtmosphere.y);
    return _PlanetAtmosphere.z>0 ? 1-smoothstep(scale,3*scale,max(0,altitude)) : 0;
}

float3 SkyRadiance(float3 d, float altitude, float discWeight)
{
    float3 transmission;
    float3 sky=IterationAtmosphereRadiance(altitude,d,_VoxelSunDirection,_VoxelRain,transmission);
    // Sky_Overworld_FS: celestial bodies are attenuated by the same atmosphere;
    // cloud transmittance is applied later when composing the cloud volume.
    float mu=dot(d,_VoxelSunDirection);
    // A luminous photosphere, independent of the atmosphere's altitude-dependent
    // Mie halo. Filter only the rim; a broad radial fade makes the sun look dull.
    // The sun has an angular radius of about 0.27 degrees.
    const float sunAngle=1.08e-5; // 1 - cos(0.27 degrees)
    float sunEdge=1-sunAngle;
    float sunFilter=max(fwidth(mu),1e-7);
    float sun=smoothstep(sunEdge-sunFilter,sunEdge+sunFilter,mu);
    float sunRadius2=saturate((1-mu)/sunAngle);
    float photosphere=lerp(.65,1,sqrt(1-sunRadius2));
    float moon=saturate((-mu-(1-4.5e-4))*(1e5/9)); moon=moon*moon*(3-2*moon); moon*=moon;
    float3 celestial=float3(1.1114,.9756,.9133)*sun*photosphere*(160*max(1,_OceanSunStrength));
    celestial+=float3(.8886,1.0019,1.3095)*moon*IterationMoonStrength*36;
    celestial*=discWeight;
    float night=1-smoothstep(-.18,.04,_VoxelSunDirection.y);
    sky=lerp(sky,max(sky*2,float3(.012,.022,.045)*lerp(.65,1,saturate(d.y))),night);
    float2 starUV=float2(atan2(d.z,d.x),asin(clamp(d.y,-1,1)))*150;
    float2 cell=floor(starUV); float random=frac(sin(dot(cell,float2(127.1,311.7)))*43758.5453);
    float2 starCenter=.25+.5*frac(random*float2(97,237));
    float starDistance=length(frac(starUV)-starCenter);
    // Filter the discs so small stars survive at normal screen resolutions.
    float starFilter=max(fwidth(starDistance),.015);
    float starRadius=max(lerp(.10,.20,frac(random*53)),starFilter*.65);
    float star=step(.994,random)*(1-smoothstep(starRadius-starFilter,starRadius+starFilter,starDistance));
    celestial+=star*night*smoothstep(-.02,.12,d.y)*lerp(float3(.7,.8,1),float3(1,.8,.65),frac(random*97))*lerp(.6,1.8,frac(random*137));
    float3 result=max(0,sky+celestial*transmission*lerp(1,.45,_VoxelRain));
    if(_PlanetModeEnabled>.5){
        // Preserve the local sky under the clouds before transitioning to space.
        float spaceStar=step(.994,random)*(1-smoothstep(starRadius-starFilter,starRadius+starFilter,starDistance));
        float3 space=celestial+spaceStar*float3(.7,.8,1)*(1-night);
        result=lerp(space,result,PlanetLocalSkyWeight(altitude));
    }
    return result;
}
float3 SkyRadiance(float3 d) { return SkyRadiance(d, _WorldSpaceCameraPos.y, 1.0); }
float IterationCurve(float x) { x=saturate(x); return x*x*(3-2*x); }
float IterationCurveTop(float x) { x=saturate(x)-1; return 1-x*x; }
float IterationRemap(float v,float a,float b) { return saturate((v-a)/max(b-a,1e-5)); }
float2 CloudDensities(float3 p,bool detail,float baseMip,float detailMip,float weatherMip)
{
    // NUBIS SetCloudPos / SampleDensity, adapted to the world's cloud altitude.
    // The original continuous Perlin-Worley field replaces the cell/ellipsoid mask.
    float height=(p.y-_VoxelCloudLayer.x)/max(_VoxelCloudLayer.y-_VoxelCloudLayer.x,1);
    if(height<=0 || height>=1 || _VoxelCloudsEnabled<.5) return 0;
    float scale=4.5*_VoxelCloudLayer.z;
    float3 cloudPos=p*scale+float3(30*height,0,-12*height);
    float3 wind=float3(1,_VoxelRain*.1-.05,-.4)*(_VoxelTime*.0005*_VoxelCloudLayer.w);
    float weather=SAMPLE_TEXTURE3D_LOD(_IterationCloudBase,sampler_IterationCloudBase,
        cloudPos*float3(8.5e-5,1e-5,8.5e-5)+wind+.68,weatherMip).r;
    float coverage=IterationRemap(1-weather,_VoxelCloudCoverage*.2,_VoxelCloudCoverage);
    // The shaped base field is bounded by one. Remapping it with coverage=1
    // is identically zero; skip the base noise fetch and erosion in empty weather.
    // This changes neither integration steps nor nonempty cloud densities.
    if(coverage>=1) return 0;
    float4 baseNoise=SAMPLE_TEXTURE3D_LOD(_IterationCloudBase,sampler_IterationCloudBase,cloudPos*.0007+wind*10,baseMip);
    float worley=dot(baseNoise.gba,float3(.4,.4,.2));
    float baseDensity=IterationRemap(baseNoise.r,worley-1,1);
    float shape=IterationCurveTop(1-height)*.5+IterationCurve(1.15-height*1.43)*.5;
    // The original profile had a hard density jump at the slab bottom. A
    // continuous boundary keeps the same cloud shape when crossing the layer.
    baseDensity*=shape*(sqrt(saturate(height*2.5))*.2+.8);
    baseDensity*=lerp(1,IterationCurveTop(height*3),_VoxelRain);
    baseDensity=IterationRemap(baseDensity,coverage,1);
    baseDensity*=IterationCurve(height*1.8-.8)*2+1;
    baseDensity=saturate(baseDensity*IterationCurveTop(height*1.8));
    baseDensity*=smoothstep(0,.06,height);
    if(baseDensity<=1e-5 || !detail) return baseDensity.xx;
    float3 erosion=SAMPLE_TEXTURE3D_LOD(_IterationCloudDetail,sampler_IterationCloudDetail,cloudPos*.007+wind*140,detailMip).rgb;
    float edge=(1-dot(erosion,float3(.625,.25,.125)))*(.21-_VoxelRain*.11);
    return float2(baseDensity,IterationRemap(baseDensity,edge,1));
}
// Visible clouds keep their original weather detail; volume shadows filter it.
float2 CloudDensities(float3 p,bool detail,float baseMip,float detailMip) { return CloudDensities(p,detail,baseMip,detailMip,0); }
float2 CloudDensities(float3 p,bool detail) { return CloudDensities(p,detail,0,0); }
float CloudDensity(float3 p) { return CloudDensities(p,true).y; }
float3 CloudFilterMips(float footprint)
{
    float scale=4.5*_VoxelCloudLayer.z;
    float baseMip=clamp(log2(max(1,footprint*scale*.0007*128)),0,7);
    float detailMip=clamp(log2(max(1,footprint*scale*.007*32)),0,5);
    float weatherMip=clamp(log2(max(1,footprint*scale*8.5e-5*128)),0,7);
    return float3(baseMip,detailMip,weatherMip);
}
float2 FilteredCloudDensities(float3 p,float footprint,bool detail)
{ float3 mips=CloudFilterMips(footprint);return CloudDensities(p,detail,mips.x,mips.y,mips.z); }
// One extinction law for visible cumulus and sunlight passing through it.
float CloudExtinction(float density) { return density*4.5*_VoxelCloudLayer.z*.6*.69314718; }
#include "VolumetricMedia.hlsl"
float4 CloudVolume(float3 origin,float3 direction,float maximumDistance,float pixelSpread)
{
    if(_VoxelCloudsEnabled<.5) return float4(0,0,0,1);
    // Cumulus keeps its own bounds and sample budget, independent of aerosol.
    float bottom=_VoxelCloudLayer.x,top=_VoxelCloudLayer.y;
    float enter=0,layerExit=CloudDrawDistance();
    if(abs(direction.y)<1e-5)
    {
        if(origin.y<bottom || origin.y>top) return float4(0,0,0,1);
    }
    else
    {
        float a=(bottom-origin.y)/direction.y,b=(top-origin.y)/direction.y;
        enter=max(0,min(a,b)); layerExit=min(layerExit,max(a,b));
    }
    float exit=min(maximumDistance,layerExit);
    if(exit<=enter) return float4(0,0,0,1);
    // UI budgets remain 8-64; larger values support offline convergence renders.
    int budget=_VoxelReflectionPass>.5 ? 12 : (int)clamp(_VoxelCloudSteps,8,512);
    float qualityScale=32.0/budget;
    float fineStep=max(.125,.75*qualityScale/max(.4,_VoxelCloudLayer.z));
    float emptyStep=max(fineStep,12*qualityScale/max(.4,_VoxelCloudLayer.z));
    int steps=min(4096,budget*24);
    float marchDistance=enter;
    float transmission=1,hitDistance=0,hitWeight=0;
    float referenceScale=4.5*_VoxelCloudLayer.z;
    float3 lightDirection=_VoxelDaylight>.03 ? _VoxelSunDirection : -_VoxelSunDirection;
    float nu=clamp(dot(direction,lightDirection),-1,1);
    float3 phase=IterationCloudPhase(nu,_VoxelRain);
    // Water droplets are almost neutral reflectors. Skylight supplies energy
    // without painting the entire cloud blue; preserve warm low-sun lighting.
    float twilight=1-smoothstep(.08,.35,_VoxelSunDirection.y);
    float3 cloudSun=lerp(IterationLuminance(_VoxelCloudLightColor).xxx,_VoxelCloudLightColor,lerp(.35,1,twilight));
    float3 cloudAmbient=lerp(IterationLuminance(_VoxelCloudSkyColor).xxx,_VoxelCloudSkyColor,.08);
    float clearDay=_VoxelDaylight*(1-_VoxelRain)*(1-smoothstep(.45,.8,_VoxelCloudCoverage));
    float3 scattered=0;
    [loop] for(int i=0;i<steps;i++)
    {
        float segmentStart=marchDistance;
        if(segmentStart>=exit) break;
        // Probe the uneroded shape conservatively, then shorten the step
        // continuously at cloud edges. Empty air can still be traversed quickly.
        float cone=max(fineStep,pixelSpread*(segmentStart+fineStep*.5));
        float shape=FilteredCloudDensities(origin+direction*(segmentStart+fineStep*.5),cone,false).x;
        float resolvedStep=max(fineStep,cone*.5);
        float marchStep=lerp(max(emptyStep,resolvedStep),resolvedStep,smoothstep(0,.06,shape));
        float segmentEnd=min(exit,segmentStart+marchStep);
        marchDistance=segmentEnd;
        float stepSize=segmentEnd-segmentStart;
        // Three-point Gaussian integration resolves thin edges instead of
        // turning each opaque midpoint into a visible horizontal slice.
        float sampleDistance=(segmentStart+segmentEnd)*.5;
        float offset=stepSize*.3872983346;
        float footprint=max(pixelSpread*sampleDistance,stepSize/3);
        float3 mips=CloudFilterMips(footprint);
        float2 front=CloudDensities(origin+direction*(sampleDistance-offset),true,mips.x,mips.y,mips.z);
        float2 middle=CloudDensities(origin+direction*sampleDistance,true,mips.x,mips.y,mips.z);
        float2 rear=CloudDensities(origin+direction*(sampleDistance+offset),true,mips.x,mips.y,mips.z);
        float2 density=(front+rear)*(5.0/18)+middle*(8.0/18);
        if(density.y<=1e-5) continue;
        // Shade at the density centroid, which moves smoothly through the cell.
        sampleDistance+=offset*(rear.y-front.y)*(5.0/18)/density.y;
        float3 p=origin+direction*sampleDistance;
        float baseMip=mips.x;
        float opticalDepth=0,lightStep=28/referenceScale;
        if(density.y>1e-5)
        {
            float3 lightPoint=p;
            [unroll] for(int l=0;l<4;l++)
            {
                // Clip the segment continuously at the layer boundary; dropping
                // a whole light sample caused abrupt lighting changes in motion.
                float available=lightDirection.y>1e-5 ? (_VoxelCloudLayer.y-lightPoint.y)/lightDirection.y
                    : lightDirection.y< -1e-5 ? (_VoxelCloudLayer.x-lightPoint.y)/lightDirection.y : lightStep;
                float lengthInCloud=min(lightStep,max(0,available));
                if(lengthInCloud<=0) break;
                float3 samplePoint=lightPoint+lightDirection*lengthInCloud*.5;
                opticalDepth+=CloudDensities(samplePoint,false,baseMip,0).y*lengthInCloud*referenceScale;
                lightPoint+=lightDirection*lightStep; lightStep*=1.5;
            }
        }
        float height=saturate((p.y-_VoxelCloudLayer.x)/max(_VoxelCloudLayer.y-_VoxelCloudLayer.x,1));
        float direct=IterationCloudScattering(phase,opticalDepth,height,density.y);
        // Bright water-droplet albedo and diffuse sky fill keep dense cloud
        // undersides readable while preserving directional self-shadowing.
        float cloudAlbedo=lerp(.95,.98,clearDay);
        float ambient=lerp(.28,1,sqrt(height))*lerp(.5,1,1-density.x);
        // Clear-weather multiple-scattering fill and cream-white sunlit crowns.
        // Visibility still comes from the light march, preserving self-shadow.
        float sunVisibility=exp2(-opticalDepth*.08);
        float crown=smoothstep(.14,.5,height);
        float3 creamBounce=cloudSun*float3(1.035,1.015,.985)*sunVisibility*(.18+.65*crown)*clearDay;
        float3 source=cloudSun*(direct*lerp(8,12,clearDay)*lerp(1,.4,_VoxelRain))+creamBounce;
        source+=cloudAmbient*(ambient*lerp(.65,1.35,clearDay)*lerp(1,.8,_VoxelRain));
        source*=cloudAlbedo*lerp(1.5,1.9,clearDay);
        // NUBIS absorption converted to actual travelled world distance so the
        // opacity is independent of the view budget and the viewing angle.
        float stepTransmission=exp(-CloudExtinction(density.y)*stepSize);
        float weight=transmission*(1-stepTransmission);
        scattered+=source*weight; hitDistance+=sampleDistance*weight; hitWeight+=weight;
        transmission*=stepTransmission;
        if(transmission<.003) break;
    }
    if(hitWeight>1e-5)
    {
        // NUBIS aerial perspective: attenuate cloud light and add intervening
        // atmospheric radiance, instead of tinting clouds with a fixed colour.
        float3 airTransmission;
        float3 aerial=IterationAtmosphereToPoint(origin,direction,hitDistance/hitWeight,_VoxelSunDirection,_VoxelRain,airTransmission);
        aerial=lerp(IterationLuminance(aerial).xxx,aerial,lerp(.35,1,twilight));
        scattered=scattered*airTransmission+aerial*(1-transmission);
    }
    return float4(max(0,scattered),saturate(transmission));
}
float4 CloudVolume(float3 origin,float3 direction,float maximumDistance) { return CloudVolume(origin,direction,maximumDistance,0); }
float4 CloudVolume(float3 origin,float3 direction) { return CloudVolume(origin,direction,6000); }
float3 CloudSky(float3 origin,float3 direction)
{
    float4 cloud=CloudVolume(origin,direction);
    return SkyRadiance(direction)*cloud.a+cloud.rgb;
}
#endif
