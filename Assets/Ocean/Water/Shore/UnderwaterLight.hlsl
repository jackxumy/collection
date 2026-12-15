#ifndef UNDERWATER_LIGHT_INCLUDED
#define UNDERWATER_LIGHT_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "IslandShore.hlsl"
#include "Interactions/ShoreInteraction.hlsl"
#include "../OceanDisplacement.hlsl"
#include "../../Sky/Clouds/CloudShadowSampling.hlsl"
#ifndef FOG_SCENE_SHADOWS
#define FOG_SCENE_SHADOWS
#endif
#include "../../Sky/Fog/FogVolume.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"

TEXTURE2D(_OceanFFTSlopes0);
TEXTURE2D(_OceanFFTSlopes1);
TEXTURE2D(_OceanFFTSlopes2);
SAMPLER(sampler_OceanFFTSlopes0);

float _OceanWaveTime;
float4 _OceanBodyColor; // rgb: linear body colour, a: suspended sediment (0 clear, 1 turbid).
static const float3 ClearWaterColor = float3(.034,.076,.109);
float _IslandOpticsSpacing;
float4 _OceanOptics; // mean level, crest strength, capillary strength, vertical bound
float _OceanOpticsActive;
// Suspended grains attenuate the visible spectrum more evenly than clear
// water. Apply the same medium on the sunlight, bottom and camera paths.
float3 WaterExtinction(float3 clear)
{
    return lerp(clear,float3(1.15,1.18,1.28),_OceanBodyColor.a);
}

float2 WaterSampleUV(float2 world)
{
    float2 local = mul(_WorldToIslandShore,float4(world.x,_OceanOptics.x,world.y,1)).xz;
    return SimulationUV((local - _IslandShoreBounds.xy) / max(.001,_IslandShoreBounds.zw));
}

float CameraWaterLevel(float2 world)
{
    float2 uv = WaterSampleUV(world);
    float height;
    if (_IslandSolutionReady > .5 && all(uv > 0) && all(uv < 1))
    {
        float4 water = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv,0);
        if (water.y <= .008) return -1e20;
        height = water.x;
    }
    else
    {
        float2 rest = world;
        [unroll] for (int i=0;i<2;i++)
            rest = world - OceanWindDisplacement(rest,.25,_OceanOptics.z).xz;
        height = OceanDisplacement(rest,.25,_OceanWaveTime,_OceanOptics.y,_OceanOptics.z).y;
    }
    return _OceanOptics.x + height + SampleShoreWater(world).x;
}

float ShoreWaterLevel(float2 world)
{
    return _OceanOptics.x + SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,
        WaterSampleUV(world),0).x + SampleShoreWater(world).x;
}

// The hydraulic grid already carries long-wave slopes. Add the FFT bands
// between the optical footprint and the hydraulic cell, without counting
// their low-frequency slope twice.
float2 SubgridSlope(TEXTURE2D_PARAM(field, fieldSampler),float2 world,float invLength,
    float footprint,float cell)
{
    float density = OCEAN_FFT_SIZE*invLength;
    float fine = max(0,log2(max(1,footprint*density)));
    float coarse = max(fine,log2(max(1,cell*density)));
    float2 uv = world*invLength;
    return SAMPLE_TEXTURE2D_LOD(field,fieldSampler,uv,fine).xy
         - SAMPLE_TEXTURE2D_LOD(field,fieldSampler,uv,coarse).xy;
}

float3 ResolvedIslandWave(float2 world)
{
    uint width,height;
    _IslandSolution.GetDimensions(width,height);
    float2 size = float2(width,height);
    float2 grid = WaterSampleUV(world)*size-.5;
    int2 baseCell = int2(floor(grid))-1;
    float2 f = frac(grid);
    float4 wx,dx,wz,dz;
    CubicWaveWeights(f.x,wx,dx);
    CubicWaveWeights(f.y,wz,dz);
    float heightWS = 0;
    float2 gradient = 0;
    int2 last = int2(width,height)-1;
    [loop] for (int z=0; z<4; ++z)
    {
        float4 row;
        [unroll] for (int x=0; x<4; ++x)
            row[x] = LOAD_TEXTURE2D(_IslandSolution,clamp(baseCell+int2(x,z),0,last)).x;
        float h = dot(row,wx);
        heightWS += wz[z]*h;
        gradient += float2(wz[z]*dot(row,dx),dz[z]*h);
    }
    gradient *= .5*size/max(.001,_IslandShoreBounds.zw);
    float2 slope = gradient.x*_WorldToIslandShore[0].xz + gradient.y*_WorldToIslandShore[2].xz;
    return float3(_OceanOptics.x+heightWS,slope);
}

float3 AddOpticalDetail(float3 wave, float2 world, float footprint)
{
    float2 slope = wave.yz;
    if (_OceanFFTInvLengths.w > 0 && footprint < _IslandOpticsSpacing)
    {
        float2 detail = SubgridSlope(TEXTURE2D_ARGS(_OceanFFTSlopes0,sampler_OceanFFTSlopes0),
            world,_OceanFFTInvLengths.x,footprint,_IslandOpticsSpacing);
        detail += SubgridSlope(TEXTURE2D_ARGS(_OceanFFTSlopes1,sampler_OceanFFTSlopes0),
            world,_OceanFFTInvLengths.y,footprint,_IslandOpticsSpacing);
        detail += _OceanOptics.z * SubgridSlope(TEXTURE2D_ARGS(_OceanFFTSlopes2,sampler_OceanFFTSlopes0),
            world,_OceanFFTInvLengths.z,footprint,_IslandOpticsSpacing);
        float depth = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,WaterSampleUV(world),0).y;
        slope += detail*smoothstep(.01,.25,depth);
    }
    return float3(wave.x+SampleShoreWater(world).x,slope+ShoreRippleSlope(world,footprint));
}

float3 OpticalWave(float2 world, float footprint)
{
    return AddOpticalDetail(ResolvedIslandWave(world),world,footprint);
}

// Project one incident solar ray onto the horizontal plane at receiverY.
// Neighbouring rays on that same plane measure optical convergence.
float2 ProjectWaterRay(float2 xz, float receiverY, float3 sun, float stepSize,
    out float3 entry, out float path, out float incident)
{
    float3 wave = OpticalWave(xz,stepSize);
    float h = wave.x;
    float3 n = normalize(float3(-wave.y,1,-wave.z));
    float3 down = refract(-sun,n,1.0/1.333);
    float cosine = saturate(dot(n,sun));
    incident = cosine * (1.0 - .0204) * (1.0 - pow(1.0-cosine,5.0)) / max(.1,n.y);
    entry = float3(xz.x,h,xz.y);
    path = max(0,h-receiverY)/max(.15,-down.y);
    return xz + path*down.xz;
}

// Average along the crest before measuring curvature across it. This
// separates coherent long crests from the short, multidirectional FFT facets.
float2 CrestSection(float2 uv,float2 along)
{
    float2 c = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv,0).xy;
    float2 a = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv-along,0).xy;
    float2 b = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv+along,0).xy;
    return float2(.25*(a.x+2*c.x+b.x),min(c.y,min(a.y,b.y)));
}

float SwellCrestFocus(float2 source,float depth,float footprint)
{
    float k = length(_WaveTrain.xy);
    if (_WaveTrain.w <= 0 || k < 1e-5) return 0;
    float2 uv = WaterSampleUV(source);
    float2 direction = _WaveTrain.xy/k;
    float localDepth = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv,0).y;
    float c = min(sqrt(9.81/k),sqrt(9.81*max(0,localDepth)));
    float span = clamp(.85*c/max(.05,abs(_WaveTrain.z)),2*_IslandOpticsSpacing,12*_IslandOpticsSpacing);
    float2 across = WaterSampleUV(source+span*direction)-uv;
    float2 along = WaterSampleUV(source+span*float2(-direction.y,direction.x))-uv;
    if (any(abs(uv-.5)+abs(across)+abs(along)>=.5)) return 0;
    float2 l = CrestSection(uv-across,along), m = CrestSection(uv,along), r = CrestSection(uv+across,along);
    float bend = m.x-.5*(l.x+r.x);
    if (bend<=0) return 0;
    // Vertex of a local parabolic crest fit, in metres from the entry ray.
    float offset = .25*span*(r.x-l.x)/bend;
    float width = max(.14*span,footprint);
    float ridge = exp2(-offset*offset/(width*width));
    float curvature = 2*bend/(span*span);
    return 2.8*ridge*(1-exp(-18*depth*curvature))*smoothstep(.04,.3,min(l.y,min(m.y,r.y)));
}

float3 WaveSunlight(float3 receiver, float receiverShadow, out float3 towardsEntry)
{
    towardsEntry = float3(0,1,0);
    if (_IslandSolutionReady < .5 || _VoxelSunDirection.y <= 0 || _VoxelDaylight <= .03) return 0;
    float2 uv = WaterSampleUV(receiver.xz);
    if (any(uv <= 0) || any(uv >= 1)) return 0;
    float depth = ShoreWaterLevel(receiver.xz)-receiver.y;
    if (depth <= .01 || depth >= 24) return 0;
    float3 sun = SkyApparentSunDirection(_VoxelSunDirection, _OceanOptics.x);
    float3 flatRay = refract(-sun,float3(0,1,0),1.0/1.333);
    float2 swellEntry = receiver.xz - flatRay.xz * depth / max(.15,-flatRay.y);
    float2 source = swellEntry;
    // Resolve optical ripples independently of the hydraulic grid. Widen
    // the footprint for distant receivers and the finite solar disc.
    float stepSize = max(.08,max(depth*.0093, max(length(ddx(receiver)),length(ddy(receiver)))));
    float3 entry;
    float path, incident;
    [unroll] for (int i=0;i<2;i++)
        source += receiver.xz - ProjectWaterRay(source,receiver.y,sun,stepSize,entry,path,incident);
    float2 sourceUV = WaterSampleUV(source);
    if (any(sourceUV <= 0) || any(sourceUV >= 1)) return 0;
    float2 hit = ProjectWaterRay(source,receiver.y,sun,stepSize,entry,path,incident);
    towardsEntry = normalize(entry - float3(hit.x,receiver.y,hit.y) + float3(0,1e-5,0));
    float4 wet = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,sourceUV,0);
    float3 unusedEntry;
    float unusedPath, unusedIncident;
    float2 dx = (ProjectWaterRay(source+float2(stepSize,0),receiver.y,sun,stepSize,
        unusedEntry,unusedPath,unusedIncident)-hit)/stepSize;
    float2 dz = (ProjectWaterRay(source+float2(0,stepSize),receiver.y,sun,stepSize,
        unusedEntry,unusedPath,unusedIncident)-hit)/stepSize;
    float area = abs(dx.x*dz.y-dx.y*dz.x);
    // A flat surface has unit area and produces no caustic highlight.
    // Bound the single-ray estimate at folds and fade unresolved inverse hits.
    float focus = rcp(max(.25,area));
    float confidence = saturate(1-length(hit-receiver.xz)/(2*stepSize));
    // A missed inverse ray is not an occluder. Retain a diffuse fraction
    // of the unfocused beam, still subject to shadow and absorption below.
    focus = lerp(.32,focus,confidence) + SwellCrestFocus(swellEntry,depth,stepSize);
    // Floating foam scatters the entering sunlight diffusely, so the bed
    // beneath a foam patch loses its focused caustic and is dimmed.
    float foam = 0.0;
    [branch] if (_OceanFoamSettings.x > 0.5)
        foam = SAMPLE_TEXTURE2D_LOD(_IslandFoam,sampler_Island_Linear_Clamp,sourceUV,0).x;
    float visibility = CloudSunVisibility(entry) * min(receiverShadow,FogSceneSunVisibility(entry,true))
        * (1 - .7*smoothstep(.05,.9,foam));
    if (_WorldFogLayer.z > 0)
        visibility *= exp(-min(20.0,FogSunOpticalDepth(entry.y,_VoxelSunDirection.y)));
    return _VoxelSunColor * (focus*incident*visibility*smoothstep(0,.12,wet.y)
        * (1-smoothstep(16,24,depth))) * exp(-path*WaterExtinction(float3(.28,.12,.075)));
}

bool SceneReceiver(float2 uv, out float3 world)
{
    float depth = SampleSceneDepth(uv);
    bool valid = depth != UNITY_RAW_FAR_CLIP_VALUE && all(uv > 0) && all(uv < 1);
#if !UNITY_REVERSED_Z
    depth = lerp(UNITY_NEAR_CLIP_VALUE,1,depth);
#endif
    world = ComputeWorldSpacePosition(uv,depth,UNITY_MATRIX_I_VP);
    return valid;
}

// Use the opaque receiver's interpolated shading normal at the same UV as
// its colour. Differentiating a refracted depth hit produces flat triangle
// normals and unstable directions wherever adjacent rays hit different objects.
float3 ReceiverNormal(float2 uv)
{
    float3 n = SampleSceneNormals(uv);
    return dot(n,n) > .25 ? normalize(n) : float3(0,1,0);
}

// Recover the material colour from the opaque scene, retaining its texture,
// ambient lighting and shadow detail. Replace the estimated direct diffuse
// component with light arriving from the refracted direction.
float3 SubmergedObjectLight(float3 opaque, float3 receiver, float3 normal)
{
    float4 water = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,WaterSampleUV(receiver.xz),0);
    float depth = min(water.y,_OceanOptics.x+water.x+SampleShoreWater(receiver.xz).x-receiver.y);
    float wet = smoothstep(0,max(.035,fwidth(depth)),depth);
    if (wet <= 0) return opaque;
    float3 direction;
    float shadow = FogSceneSunVisibility(receiver + normal*.035,true);
    float3 direct = WaveSunlight(receiver,shadow,direction);
    float3 airSun = _VoxelSunColor * saturate(dot(normal,_VoxelSunDirection)) * shadow;
    float3 ambient = max(.045, float3(unity_SHAr.w,unity_SHAg.w,unity_SHAb.w));
    // Diffuse skylight survives in the reef shadow. The incident beam is
    // already shadowed at entry, so don't multiply two penumbras together.
    float3 skyFill = float3(.052,.115,.14)*_VoxelDaylight*(.65+.35*saturate(normal.y));
    float3 underwater = (ambient + skyFill) * exp(-max(0,depth)*WaterExtinction(float3(.16,.075,.04)))
        + direct * saturate(dot(normal,direction)) / max(.15,direction.y);
    float3 ratio = min(4,underwater/max(.02,ambient+airSun));
    return opaque * lerp(1,ratio,wet);
}

// The screen depth jumps from the top of a bank to open water at its
// silhouette. Estimate the descending bed beyond the hit in world space.
// Use elevation minus column depth so moving waves don't change the bank.
float BankVisibility(float3 receiver, float3 view, float path)
{
    float grazing = (1-smoothstep(.55,.96,view.y))*smoothstep(.4,2.5,path);
    if (grazing <= 0) return 1;
    float2 uv = WaterSampleUV(receiver.xz);
    float2 stepUV = mul(_WorldToIslandShore,float4(-view.x,0,-view.z,0)).xz
        * .5/max(.001,_IslandShoreBounds.zw);
    float2 here = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv,0).xy;
    float bed = here.x-here.y;
    // Preserve isolated rocks and props projecting above the terrain.
    float ground = 1-smoothstep(.6,2.5,receiver.y-_OceanOptics.x-bed);
    float fall = 0;
    [unroll] for (int i=1; i<=3; ++i)
    {
        float d = i*(.75+.55*i);
        float2 next = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv+stepUV*d,0).xy;
        fall += smoothstep(.18,.85,(bed-next.x+next.y)/d);
    }
    return 1-.29*grazing*ground*fall;
}

// Use the opaque depth behind the interface to estimate the refracted
// receiver. Fall back to the undistorted pixel at silhouettes or screen edges.
float3 IslandWaterBody(float3 openBody, float3 position, float3 view, float3 normal,
    IslandShoreSample shore, float2 uv)
{
    if (shore.coverage <= 0 || view.y <= 0 || _IslandSolutionReady < .5) return openBody;
    float3 receiver;
    if (!SceneReceiver(uv,receiver)) return openBody;
    float depth = position.y-receiver.y;
    if (depth <= 0 || depth > 40) return openBody;
    float3 ray = refract(-view,normal,1.0/1.333);
    // Distort by the wave slope relative to a flat interface. The opaque
    // buffer has no hidden background behind a foreground silhouette.
    float3 flatRay = refract(-view,float3(0,1,0),1.0/1.333);
    float2 bend = ray.xz / max(.15,-ray.y) - flatRay.xz / max(.15,-flatRay.y);
    float3 estimate = receiver + float3(bend.x,0,bend.y) * min(depth,1.25);
    float4 projected = ComputeScreenPos(TransformWorldToHClip(estimate));
    float2 refractedUV = projected.xy / max(.001,projected.w);
    float3 hit;
    // A refracted lookup is valid only on the same receiving surface. A
    // foreground trunk/leg sampled from another depth otherwise appears twice.
    float3 baseNormal = ReceiverNormal(uv);
    float pixelWorld = max(.015, distance(position,GetCameraPositionWS())/_ScaledScreenParams.y);
    if (SceneReceiver(refractedUV,hit) && dot(hit-position,-view) > 0 &&
        ShoreWaterLevel(hit.xz) > hit.y && dot(baseNormal,ReceiverNormal(refractedUV)) > .65 &&
        abs(dot(hit-receiver,baseNormal)) < 3*pixelWorld + .04*min(depth,2.0))
    {
        receiver = hit;
        uv = refractedUV;
    }
    float path = distance(position,receiver);
    float visibility = shore.coverage * (1-smoothstep(6,26,path));
    if (visibility <= 0) return openBody;
    visibility *= BankVisibility(receiver,view,path);
    float3 n = ReceiverNormal(uv);
    float3 lit = SubmergedObjectLight(SampleSceneColor(uv),receiver,n);
    float3 transmission = exp(-path*WaterExtinction(float3(.24,.105,.065))
        - (1-exp(-4*path))*lerp(float3(.17,.095,.07),.12,_OceanBodyColor.a));
    return lerp(openBody,lit,transmission*visibility);
}

float _UnderwaterBeams;

// Single scattering along the submerged segment. Project each sample back
// to the mean interface along the refracted sun, independently of the camera.
float3 WaterBeams(float3 origin,float3 ray,float path,float3 extinction)
{
    if (_UnderwaterBeams <= 0 || _VoxelSunDirection.y <= 0 || path <= .001) return 0;
    float3 sun = SkyApparentSunDirection(_VoxelSunDirection,_OceanOptics.x);
    float3 light = -refract(-sun,float3(0,1,0),1.0/1.333);
    float phase = .75 * pow(max(.25,1.25-dot(ray,light)),-1.5);
    float limit = min(path, min(32.0,5.0/extinction.b));
    float3 sum = 0;
    float start = 0;
    [loop] for (int i=0;i<20;i++)
    {
        float end = min(limit,start+.43+.125*start);
        float t = .5*(start+end);
        float3 p = origin+ray*t;
        float travel = max(0,_OceanOptics.x-p.y)/max(.5,light.y);
        float3 entry = p+light*travel;
        float visibility = CloudSunVisibility(entry)*FogSceneSunVisibility(entry);
        // Horizontal FFT compression approximates broad convergence at crests.
        // Filter short waves over the march interval to avoid thin alias bands.
        float gain = 1;
        if (_OceanFFTInvLengths.w > 0)
        {
            float2 strain = SAMPLE_TEXTURE2D_LOD(_OceanFFTSlopes0,sampler_OceanFFTSlopes0,
                entry.xz*_OceanFFTInvLengths.x,0).zw;
            strain += SAMPLE_TEXTURE2D_LOD(_OceanFFTSlopes1,sampler_OceanFFTSlopes0,
                entry.xz*_OceanFFTInvLengths.y,log2(2+3*(end-start))).zw;
            float focus = saturate(.15-4*(strain.x+strain.y));
            gain = lerp(1,.12+5*focus*focus,smoothstep(0,2,travel));
        }
        sum += (end-start)*visibility*gain*exp(-t*extinction
            -travel*WaterExtinction(float3(.28,.12,.075)));
        start = end;
        if (end >= limit) break;
    }
    float3 scattering = lerp(float3(.002,.0045,.0055),float3(.06,.055,.045),_OceanBodyColor.a);
    return sum*scattering*_VoxelSunColor*(_UnderwaterBeams*phase*saturate(sun.y*3));
}

float3 WaterPathColor(float3 background,float3 origin,float3 ray,float path)
{
    float3 extinction = WaterExtinction(float3(.19,.095,.065));
    float3 transmission = exp(-path*extinction);
    // Retain the original submerged daylight response of the clear-water preset.
    float3 water = _OceanBodyColor.rgb;
    float3 scatter = (water + (1-_OceanBodyColor.a)*saturate(water/ClearWaterColor)*(float3(.015,.125,.158)-ClearWaterColor))
        * (.22+.78*_VoxelDaylight);
    return lerp(scatter,background,transmission)+WaterBeams(origin,ray,path,extinction);
}

half4 OceanUnderwater(float2 uv,float3 origin,float3 ray,float3 surface,bool hasSurface)
{
    float path = hasSurface ? distance(origin,surface) : 75.0;
    float3 background = SampleSceneColor(uv);
    if (hasSurface && _IslandSolutionReady > .5 && SampleIslandShore(surface).coverage > 0)
    {
        float3 n = ReceiverNormal(uv);
        background = SubmergedObjectLight(background,surface,n);
    }
    return half4(WaterPathColor(background,origin,ray,path),1);
}
#endif
