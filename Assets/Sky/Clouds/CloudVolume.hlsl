#ifndef SKY_CLOUD_VOLUME_INCLUDED
#define SKY_CLOUD_VOLUME_INCLUDED

#include "../SkyShaders/SkyRadiance.hlsl"
#include "../Fog/AerosolFog.hlsl"
#include "CloudShadowSampling.hlsl"
#include "CloudLighting.hlsl"

TEXTURE3D(_CloudShapeNoise); SAMPLER(sampler_CloudShapeNoise);
TEXTURE3D(_CloudErosionNoise); SAMPLER(sampler_CloudErosionNoise);
float3 _VoxelCloudLightColor, _VoxelCloudSkyColor;
float _VoxelCloudCoverage, _VoxelTime, _VoxelReflectionPass;
float _VoxelCloudSteps, _VoxelCloudDrawDistance;

float CloudDrawDistance()
{
    return _VoxelCloudDrawDistance > 0 ? _VoxelCloudDrawDistance : 6000;
}

float CloudHeight(float altitude)
{
    return (altitude - _VoxelCloudLayer.x) / max(_VoxelCloudLayer.y - _VoxelCloudLayer.x, 1.0);
}

float CloudSmoothCurve(float x) { x=saturate(x); return x*x*(3-2*x); }
float CloudTopCurve(float x) { x=saturate(x)-1; return 1-x*x; }
float RemapCloudDensity(float v,float a,float b) { return saturate((v-a)/max(b-a,1e-5)); }
float2 CloudDensities(float3 p,bool detail,float baseMip,float detailMip,float weatherMip)
{
    // NUBIS SetCloudPos / SampleDensity, adapted to the world's cloud altitude.
    // The original continuous Perlin-Worley field replaces the cell/ellipsoid mask.
    float height=(p.y-_VoxelCloudLayer.x)/max(_VoxelCloudLayer.y-_VoxelCloudLayer.x,1);
    if(height<=0 || height>=1 || _VoxelCloudsEnabled<.5) return 0;
    float scale=4.5*_VoxelCloudLayer.z;
    float3 cloudPos=p*scale+float3(30*height,0,-12*height);
    float3 wind=float3(1,_VoxelRain*.1-.05,-.4)*(_VoxelTime*.0005*_VoxelCloudLayer.w);
    float weather=SAMPLE_TEXTURE3D_LOD(_CloudShapeNoise,sampler_CloudShapeNoise,
        cloudPos*float3(8.5e-5,1e-5,8.5e-5)+wind+.68,weatherMip).r;
    float coverage=RemapCloudDensity(1-weather,_VoxelCloudCoverage*.2,_VoxelCloudCoverage);
    // The shaped base field is bounded by one. Remapping it with coverage=1
    // is identically zero; skip the base noise fetch and erosion in empty weather.
    // This changes neither integration steps nor nonempty cloud densities.
    if(coverage>=1) return 0;
    float4 baseNoise=SAMPLE_TEXTURE3D_LOD(_CloudShapeNoise,sampler_CloudShapeNoise,cloudPos*.0007+wind*10,baseMip);
    float worley=dot(baseNoise.gba,float3(.4,.4,.2));
    float baseDensity=RemapCloudDensity(baseNoise.r,worley-1,1);
    float shape=CloudTopCurve(1-height)*.5+CloudSmoothCurve(1.15-height*1.43)*.5;
    // The original profile had a hard density jump at the slab bottom. A
    // continuous boundary keeps the same cloud shape when crossing the layer.
    baseDensity*=shape*(sqrt(saturate(height*2.5))*.2+.8);
    baseDensity*=lerp(1,CloudTopCurve(height*3),_VoxelRain);
    baseDensity=RemapCloudDensity(baseDensity,coverage,1);
    baseDensity*=CloudSmoothCurve(height*1.8-.8)*2+1;
    baseDensity=saturate(baseDensity*CloudTopCurve(height*1.8));
    baseDensity*=smoothstep(0,.06,height);
    if(baseDensity<=1e-5 || !detail) return baseDensity.xx;
    float3 erosion=SAMPLE_TEXTURE3D_LOD(_CloudErosionNoise,sampler_CloudErosionNoise,cloudPos*.007+wind*140,detailMip).rgb;
    float edge=(1-dot(erosion,float3(.625,.25,.125)))*(.21-_VoxelRain*.11);
    return float2(baseDensity,RemapCloudDensity(baseDensity,edge,1));
}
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

bool CloudRayInterval(float3 origin, float3 direction, float limit, out float enter, out float exit)
{
    enter = 0;
    exit = limit;
    if (abs(direction.y) < 1e-5)
        return origin.y >= _VoxelCloudLayer.x && origin.y <= _VoxelCloudLayer.y && exit > 0;
    float bottom = (_VoxelCloudLayer.x - origin.y) / direction.y;
    float top = (_VoxelCloudLayer.y - origin.y) / direction.y;
    enter = max(0, min(bottom, top));
    exit = min(limit, max(bottom, top));
    return exit > enter;
}

float CloudLightOpticalDepth(float3 position, float3 direction, float sigmaT)
{
    float enter, exit;
    if (!CloudRayInterval(position, direction, 6000.0 * (_VoxelCloudLayer.y - _VoxelCloudLayer.x) / 3500.0, enter, exit))
        return 0;

    const float ratio = 1.55;
    const int steps = 8;
    float width = max(exit * (ratio - 1.0) / (pow(ratio, steps) - 1.0), (_VoxelCloudLayer.y - _VoxelCloudLayer.x) / 3500.0);
    float travelled = 0;
    float opticalDepth = 0;
    [loop] for (int index = 0; index < steps && travelled < exit; index++)
    {
        float stepLength = min(width, exit - travelled);
        float3 samplePosition = position + direction * (travelled + 0.5 * stepLength);
        opticalDepth += FilteredCloudDensities(samplePosition, stepLength * 0.5, false).x * stepLength;
        travelled += stepLength;
        width *= ratio;
    }
    return opticalDepth * sigmaT;
}

float3 ApplyCloudAerialPerspective(float3 radiance, float opacity, float3 origin, float3 ray, float distance)
{
    float2 density = 0;
    [unroll] for (int sample = 0; sample < 4; sample++)
    {
        float heightKm = max(0.0, origin.y + ray.y * distance * ((sample + 0.5) * 0.25)) * 0.001;
        density += exp(-heightKm / float2(8.0, 1.2));
    }
    float2 column = density * (distance * 0.00025);
    float3 extinction = column.x * float3(0.0058, 0.0136, 0.0331) + column.y * 0.00444;
    float3 air = exp(-extinction);
    return radiance * air + _VoxelCloudSkyColor * (1.0 - air) * (opacity * 0.35);
}

float4 CloudVolume(float3 origin, float3 direction, float maximumDistance, float pixelSpread,
    out float visibleDistance)
{
    visibleDistance = maximumDistance;
    float enter, exit;
    if (_VoxelCloudsEnabled < 0.5 || _VoxelCloudCoverage <= 0 ||
        !CloudRayInterval(origin, direction, min(CloudDrawDistance(), maximumDistance), enter, exit))
        return float4(0, 0, 0, 1);

    // The original field has lower densities than the demo actor. Calibrate
    // its extinction in inverse world metres before integrating sun or view rays.
    float sigmaT = 0.85 * _VoxelCloudLayer.z;
    float verticalOpticalDepth = sigmaT * (_VoxelCloudLayer.y - _VoxelCloudLayer.x);
    float3 lightDirection = _VoxelDaylight > 0.03 ? _VoxelSunDirection : -_VoxelSunDirection;
    float sunElevation = saturate(lightDirection.y);
    float cosine = clamp(dot(-direction, lightDirection), -1.0, 1.0);
    float phase = CloudPhaseTerm(cosine);
    float twilight = 1.0 - smoothstep(0.025, 0.2, _VoxelSunDirection.y);
    float3 sun = lerp(SkyLuminance(_VoxelCloudLightColor).xxx, _VoxelCloudLightColor, lerp(0.12, 1.0, twilight));
    float3 sky = lerp(SkyLuminance(_VoxelCloudSkyColor).xxx, _VoxelCloudSkyColor, 0.24) * 1.15;

    int steps = (int)clamp(_VoxelCloudSteps, 8, 512);
    if (_VoxelReflectionPass > 0.5)
        steps = min(steps, 64);
    float segmentStep = (exit - enter) / steps;
    float nearStep = min(segmentStep, max(0.5, (_VoxelCloudLayer.y - _VoxelCloudLayer.x) / steps));
    float distance = enter;
    float transmission = 1.0;
    float3 scattered = 0;
    float weightedDistance = 0;
    float accumulatedWeight = 0;
    [loop] for (int i = 0; i < 4096 && distance < exit && transmission > 0.003; i++)
    {
        float footprint = pixelSpread * (distance + 0.5 * nearStep);
        float farStep = min(segmentStep, max(nearStep, max(footprint * 0.5, distance / 256.0)));
        float width = min(farStep, exit - distance);
        float center = distance + 0.5 * width;
        float3 mips = CloudFilterMips(max(footprint, width / 3.0));
        float3 p = origin + direction * center;
        // The uneroded field bounds the detailed density.
        float probe = CloudDensities(p, false, mips.x, mips.y, mips.z).x;
        if (probe <= 0.0001)
        {
            distance += min(1.75 * width, exit - distance);
            continue;
        }

        distance += width;
        float offset = width * 0.3872983346;
        float front = CloudDensities(p - direction * offset, true, mips.x, mips.y, mips.z).y;
        float middle = CloudDensities(p, true, mips.x, mips.y, mips.z).y;
        float rear = CloudDensities(p + direction * offset, true, mips.x, mips.y, mips.z).y;
        float density = (front + rear) * (5.0 / 18.0) + middle * (8.0 / 18.0);
        if (density <= 0.0001)
            continue;

        center += offset * (rear - front) * (5.0 / 18.0) / density;
        p = origin + direction * center;
        float opticalDepth = CloudLightOpticalDepth(p, lightDirection, sigmaT);
        float sunlight = 1.0;
        if (_WorldFogLayer.z > 0.0 && p.y < _WorldFogLayer.y && _VoxelSunDirection.y > 0.0)
            sunlight = exp(-min(20.0, FogSunOpticalDepth(p.y, _VoxelSunDirection.y)));
        float3 source = CloudSource(sun * sunlight, sky, opticalDepth, saturate(CloudHeight(p.y)),
            density, sunElevation, cosine, phase, verticalOpticalDepth);
        float stepTransmission = exp(-density * sigmaT * width);
        float weight = transmission * (1.0 - stepTransmission);
        scattered += source * weight;
        weightedDistance += center * weight;
        accumulatedWeight += weight;
        transmission *= stepTransmission;
    }

    if (accumulatedWeight > 1e-5)
    {
        visibleDistance = weightedDistance / accumulatedWeight;
        scattered = ApplyCloudAerialPerspective(scattered, 1.0 - transmission, origin, direction,
            visibleDistance);
    }
    return float4(max(0, scattered), saturate(transmission));
}
#endif
