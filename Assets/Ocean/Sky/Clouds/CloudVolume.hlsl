#ifndef SKY_CLOUD_VOLUME_INCLUDED
#define SKY_CLOUD_VOLUME_INCLUDED

#include "../SkyShaders/SkyRadiance.hlsl"
#include "../Fog/AerosolFog.hlsl"
#include "CloudShadowSampling.hlsl"
#include "CloudLighting.hlsl"

TEXTURE3D(_CloudShapeNoise); SAMPLER(sampler_CloudShapeNoise);
TEXTURE3D(_CloudErosionNoise); SAMPLER(sampler_CloudErosionNoise);
float3 _CollectionCloudLightColor, _CollectionCloudMoonColor, _CollectionCloudSkyColor;
float _CollectionCloudCoverage, _CollectionTime, _CollectionReflectionPass;
float _CollectionCloudSteps, _CollectionCloudDrawDistance;
float4 _CloudShapeControls, _CloudLightControls, _CloudDensityControls;

float CloudExtinction()
{
    return 0.85 * _CollectionCloudLayer.z * _CloudDensityControls.x;
}

float CloudDrawDistance()
{
    return _CollectionCloudDrawDistance > 0 ? _CollectionCloudDrawDistance : 6000;
}

float CloudHeight(float altitude)
{
    return (altitude - _CollectionCloudLayer.x) / max(_CollectionCloudLayer.y - _CollectionCloudLayer.x, 1.0);
}

float CloudSmoothCurve(float x) { x=saturate(x); return x*x*(3-2*x); }
float CloudTopCurve(float x) { x=saturate(x)-1; return 1-x*x; }
float RemapCloudDensity(float v,float a,float b) { return saturate((v-a)/max(b-a,1e-5)); }
float CloudBaseDensity(float3 p, float baseMip, float weatherMip,
    out float localHeight, out float3 cloudPos, out float3 wind)
{
    float height=(p.y-_CollectionCloudLayer.x)/max(_CollectionCloudLayer.y-_CollectionCloudLayer.x,1);
    localHeight = 0;
    cloudPos = wind = 0;
    if(height<=0 || height>=1 || _CollectionCloudsEnabled<.5) return 0;
    float scale=4.5*_CollectionCloudLayer.z;
    cloudPos=p*scale+float3(30*height,0,-12*height);
    wind=float3(1,_CollectionRain*.1-.05,-.4)*(_CollectionTime*.0005*_CollectionCloudLayer.w);
    // A weather column controls both occupancy and vertical development.
    float2 weatherUV = p.xz * (scale * 8.5e-5 * _CloudDensityControls.y) + wind.xz + 0.68;
    float4 weather = SAMPLE_TEXTURE3D_LOD(_CloudShapeNoise, sampler_CloudShapeNoise,
        float3(weatherUV.x, 0.68 + wind.y, weatherUV.y), weatherMip);
    float coverage=RemapCloudDensity(1-weather.r,_CollectionCloudCoverage*.2,_CollectionCloudCoverage);
    // The shaped base field is bounded by one. Remapping it with coverage=1
    // is identically zero; skip the base noise fetch and erosion in empty weather.
    // This changes neither integration steps nor nonempty cloud densities.
    if(coverage>=1) return 0;
    float profile = _CloudShapeControls.x;
    float top = lerp(0.86, 0.99, saturate((1.0 - coverage) * 0.68 + weather.g * 0.32));
    top = lerp(top, 0.40, saturate(-profile));
    top = lerp(top, 1.0, saturate(profile));
    float baseLift = 0.11 * weather.b;
    localHeight = (height - baseLift) / (top - baseLift);
    if (localHeight <= 0.0 || localHeight >= 1.0) return 0;
    float floorFilter = 1.45 * (1.0 - smoothstep(0.035, 0.34, localHeight));
    float4 baseNoise=SAMPLE_TEXTURE3D_LOD(_CloudShapeNoise,sampler_CloudShapeNoise,
        cloudPos*.0007+wind*10,max(baseMip, floorFilter));
    float worley=dot(baseNoise.gba,float3(.4,.4,.2));
    float baseDensity=RemapCloudDensity(baseNoise.r,worley-1,1);
    float shape=CloudTopCurve(1-localHeight)*.5+CloudSmoothCurve(1.15-localHeight*1.43)*.5;
    shape *= lerp(1.0, lerp(0.78, 1.32, smoothstep(0.08, 0.60, localHeight)), saturate(profile));
    // The original profile had a hard density jump at the slab bottom. A
    // continuous boundary keeps the same cloud shape when crossing the layer.
    baseDensity*=shape*(sqrt(saturate(localHeight*2.5))*.2+.8);
    baseDensity*=lerp(1,CloudTopCurve(localHeight*3),_CollectionRain);
    baseDensity=RemapCloudDensity(baseDensity,coverage,1);
    baseDensity*=CloudSmoothCurve(localHeight*1.8-.8)*2+1;
    // Keep a coherent shelf beneath the rising lobes of developed cumulus.
    float lowerBody = lerp(CloudTopCurve(localHeight * 1.8), 1.0, saturate(profile) * 0.8);
    baseDensity = saturate(baseDensity * lowerBody);
    baseDensity*=smoothstep(0, _CloudShapeControls.y, localHeight);
    return baseDensity;
}

float ErodeCloudDensity(float baseDensity, float localHeight, float3 cloudPos, float3 wind, float detailMip)
{
    if (baseDensity <= 1e-5 || _CloudShapeControls.z <= 0.0) return baseDensity;
    float3 detailPosition = cloudPos * (0.007 * _CloudShapeControls.w);
    detailPosition.y *= lerp(1.65, 0.75, saturate(0.5 + _CloudShapeControls.x * 0.5));
    float3 erosion = SAMPLE_TEXTURE3D_LOD(_CloudErosionNoise, sampler_CloudErosionNoise,
        detailPosition + wind*140, detailMip).rgb;
    float erosionHeight = lerp(0.38, 1.0, smoothstep(0.08, 0.55, localHeight));
    float edge = (1-dot(erosion,float3(.625,.25,.125))) * (.21-_CollectionRain*.11) *
        _CloudShapeControls.z * erosionHeight;
    return RemapCloudDensity(baseDensity, edge, 1);
}

float2 CloudDensities(float3 p, bool detail, float baseMip, float detailMip, float weatherMip)
{
    float localHeight;
    float3 cloudPos, wind;
    float baseDensity = CloudBaseDensity(p, baseMip, weatherMip, localHeight, cloudPos, wind);
    return float2(baseDensity, detail ? ErodeCloudDensity(baseDensity, localHeight, cloudPos, wind, detailMip) : baseDensity);
}
float3 CloudFilterMips(float footprint)
{
    float scale=4.5*_CollectionCloudLayer.z;
    float baseMip=clamp(log2(max(1,footprint*scale*.0007*128)),0,7);
    float verticalDetail = lerp(1.65, 0.75, saturate(0.5 + _CloudShapeControls.x * 0.5));
    float detailMip=clamp(log2(max(1,footprint*scale*.007*32*_CloudShapeControls.w*max(1.0, verticalDetail))),0,5);
    float weatherMip=clamp(log2(max(1,footprint*scale*8.5e-5*128*_CloudDensityControls.y)),0,7);
    return float3(baseMip,detailMip,weatherMip);
}
float2 FilteredCloudDensities(float3 p,float footprint,bool detail)
{ float3 mips=CloudFilterMips(footprint);return CloudDensities(p,detail,mips.x,mips.y,mips.z); }

bool CloudRayInterval(float3 origin, float3 direction, float limit, out float enter, out float exit)
{
    enter = 0;
    exit = limit;
    if (abs(direction.y) < 1e-5)
        return origin.y >= _CollectionCloudLayer.x && origin.y <= _CollectionCloudLayer.y && exit > 0;
    float bottom = (_CollectionCloudLayer.x - origin.y) / direction.y;
    float top = (_CollectionCloudLayer.y - origin.y) / direction.y;
    enter = max(0, min(bottom, top));
    exit = min(limit, max(bottom, top));
    return exit > enter;
}

float2 TraceCloudLighting(float3 position, float3 direction, float sigmaT, float twilight, float lod)
{
    float enter, exit;
    float thickness = _CollectionCloudLayer.y - _CollectionCloudLayer.x;
    float reach = min(CloudDrawDistance(), thickness * lerp(6000.0 / 3500.0, 18.0, twilight));
    if (!CloudRayInterval(position, direction, reach, enter, exit))
        return 0;

    int steps = (int)clamp(_CloudLightControls.w, 4, 20);
#if defined(OCEAN_VOLUME_LOD)
    steps = min(steps, _CollectionReflectionPass > 0.5 ? 5 : 9);
    // Keep the lighting quadrature continuous as the camera crosses LOD rings.
    if (_CollectionReflectionPass > 0.5)
        steps = (int)round(lerp(steps, 3, lod));
#else
    if (_CollectionReflectionPass > 0.5)
        steps = min(steps, 10);
#endif
    // Keep the first lighting samples close to the droplet, even when a
    // grazing sun ray can travel through several neighboring clouds.
    float span = exit - enter;
    float nearScale = max(0.5, thickness * 0.015);
    float growth = pow(max(1.0, 1.0 + span / nearScale), 1.0 / steps);
    float width = max(span / steps * 1e-4, nearScale * (growth - 1.0));
    float travelled = enter;
    float opticalDepth = 0;
    float diffuse = 0;
    float diffuseTransmission = 1.0;
    [loop] for (int index = 0; index < steps && travelled < exit && opticalDepth < 30.0; index++)
    {
        float stepLength = index == steps - 1 ? exit - travelled : min(width, exit - travelled);
        float3 samplePosition = position + direction * (travelled + 0.5 * stepLength);
        // Filter the lighting cone separately from the view ray. The latter
        // retains small billows, while the cone only resolves their broad shadows.
        float lightFootprint = max(7.5 / _CollectionCloudLayer.z, stepLength * 0.65);
        float sampleDensity = FilteredCloudDensities(samplePosition, lightFootprint, false).x;
        float depthStep = sampleDensity * sigmaT * stepLength;
        // Integrate a slowly attenuated, isotropic source along the cone.
        // Optical-depth weighting keeps its strength independent of step count.
        if (_CloudLightControls.y > 0.0)
        {
            float nextTransmission = diffuseTransmission * exp(-0.12 * depthStep);
            float build = 1.0 - exp(-0.75 * (opticalDepth + 0.5 * depthStep));
            float falloff = nearScale / (nearScale + travelled + 0.5 * stepLength);
            diffuse += (diffuseTransmission - nextTransmission) * build * sqrt(falloff);
            diffuseTransmission = nextTransmission;
        }
        opticalDepth += depthStep;
        travelled += stepLength;
        width *= growth;
    }
    return float2(opticalDepth, diffuse * 1.15);
}

float3 CloudSkyRadiance(float3 direction, float altitude)
{
    float3 unusedTransmission;
    float3 apparent = SkyApparentSunDirection(_CollectionSunDirection, altitude);
    float3 sky = SampleAtmosphereRadiance(altitude, direction, _CollectionSunDirection, apparent, _CollectionRain, unusedTransmission);
    return SkyTwilightTint(sky, direction, _CollectionSunDirection);
}

float3 CloudTwilightSun(float3 p)
{
    // The local zenith tilts along the curved atmosphere. A cloud farther
    // sunward or higher up can stay illuminated after the nearby base is dark.
    float altitude = max(p.y, 1.0);
    float r = min(AtmosphereGroundRadius + altitude * 0.001, AtmosphereOuterRadius - 0.001);
    float localElevation = clamp(_CollectionSunDirection.y +
        dot(p.xz, _CollectionSunDirection.xz) * (0.001 / r), -1.0, 1.0);
    float3 transmission = AtmosphereSunTransmission(r, localElevation);
    return AtmosphereLmsToRgb(transmission * float3(1.68194, 1.85149, 1.91198)) * _OceanSunStrength;
}

float3 ApplyCloudAerialPerspective(float3 radiance, float opacity, float3 origin, float3 ray, float distance,
    float twilight)
{
    float2 density = 0;
    [unroll] for (int sample = 0; sample < 4; sample++)
    {
        float heightKm = max(0.0, origin.y + ray.y * distance * ((sample + 0.5) * 0.25)) * 0.001;
        density += exp(-heightKm / float2(8.0, 1.2));
    }
    float2 column = density * (distance * 0.00025);
    float3 extinction = column.x * float3(0.0058, 0.0136, 0.0331) +
        column.y * (0.00444 + 0.040 * twilight + 0.025 * _CollectionRain);
    float3 air = exp(-extinction);
    float3 sky = _CollectionCloudSkyColor * 0.35;
    if (twilight > 0.0)
    {
        // Use the sky radiance along the sightline; below the horizontal use
        // the visible horizon as the source of diffuse airlight over the sea.
        float3 airDirection = SafeNormalize(float3(ray.x, max(0.015, ray.y), ray.z));
        sky = lerp(sky, CloudSkyRadiance(airDirection, origin.y) * 0.65, twilight);
    }
    return radiance * air + sky * (1.0 - air) * opacity;
}

// The far field is a projected cloud bank. Use the same wind and weather
// as the volume, but sample filtered heights instead of tracing light.
#if defined(OCEAN_VOLUME_LOD)
float CloudHorizonRange() { return max(32000.0, CloudDrawDistance()); }
#else
float CloudHorizonRange() { return CloudDrawDistance(); }
#endif
float4 CloudVolume(float3 origin, float3 direction, float maximumDistance, float pixelSpread,
    out float visibleDistance)
{
    visibleDistance = maximumDistance;
    float enter, exit;
    float drawDistance = CloudHorizonRange();
    if (_CollectionCloudsEnabled < 0.5 || _CollectionCloudCoverage <= 0 ||
        !CloudRayInterval(origin, direction, drawDistance, enter, exit) || maximumDistance <= enter)
        return float4(0, 0, 0, 1);

    float sigmaT = CloudExtinction();
    float verticalOpticalDepth = sigmaT * (_CollectionCloudLayer.y - _CollectionCloudLayer.x);
    float elevation = _CollectionSunDirection.y;
    float twilight = (1.0 - smoothstep(0.015, 0.22, elevation)) * smoothstep(-0.16, -0.025, elevation);
    float moonWeight = 1.0 - smoothstep(-0.05, -0.02, elevation);
    float3 lightDirection = moonWeight < 0.5 ? _CollectionSunDirection : -_CollectionSunDirection;
    float sunElevation = saturate(lightDirection.y);
    float cosine = clamp(dot(direction, lightDirection), -1.0, 1.0);
    float forward = _CloudLightControls.x;
    float3 phase = float3(CloudPhaseTerm(cosine, forward),
        CloudPhaseTerm(cosine, forward * 0.6), CloudPhaseTerm(cosine, forward * 0.32));
    float daylightTint = lerp(0.18, 0.48, 1.0 - smoothstep(0.18, 0.65, elevation));
    float3 sun = lerp(SkyLuminance(_CollectionCloudLightColor).xxx, _CollectionCloudLightColor, daylightTint);
    const float3 clearSkyTint = float3(0.57, 0.73, 1.0);
    float3 sky = lerp(SkyLuminance(_CollectionCloudSkyColor) * clearSkyTint / SkyLuminance(clearSkyTint),
        _CollectionCloudSkyColor, 0.28 + 0.50 * _CollectionRain) * 1.15;
    if (twilight > 0.0)
    {
        float3 zenith = CloudSkyRadiance(float3(0, 1, 0), (_CollectionCloudLayer.x + _CollectionCloudLayer.y) * 0.5);
        float3 diffuse = max(zenith * 1.5, _CollectionCloudSkyColor * float3(0.30, 0.45, 0.72));
        sky = lerp(sky, diffuse, twilight);
    }

    sky *= _CloudLightControls.z;
#if defined(OCEAN_VOLUME_LOD)
    float volumeEnd = CloudDrawDistance();
    float bankStart = volumeEnd*.65;
    float bankEnd = min(exit,maximumDistance);
    exit = min(exit,volumeEnd);
    int steps = (int)clamp(_CollectionCloudSteps, 8, 512);
    if (_CollectionReflectionPass > 0.5)
        steps = min(steps, 44);
    exit = min(exit, maximumDistance);
    // Anchor the sampling planes to the island along each ray. Moving along
    // the view direction then leaves samples at the same world positions.
    // Limit the offset smoothly offshore to bound work for distant cameras.
    float thickness = _CollectionCloudLayer.y - _CollectionCloudLayer.x;
    float nearStep = max(.5, 1.25 * thickness / steps);
    float growth = clamp(1.3 / steps, .006, .04);
    float radius = nearStep / growth;
    float projection = dot(origin, direction);
    float excess = max(0, abs(projection) - radius);
    float anchor = projection - sign(projection) * excess * excess / (radius + excess);
    float q = enter + anchor;
    // A linear grid behind the origin joins a geometric grid in front.
    float plane = q < 0 ? nearStep * floor(q / nearStep) :
        radius * (pow(1 + growth, floor(log(1 + max(q,0) / radius) / log(1 + growth))) - 1);
    float distance = plane - anchor;
    // In optically thick clouds the visible skin can be much thinner than a
    // distant grid cell. Resolve the skin independently of the grid LOD.
    float refine = smoothstep(.25, .85, _CloudDensityControls.x);
    float skinStep = 2.5 / max(.001, sigmaT);
    float cellEnd = distance;
    float cellStep = nearStep;
    float cellFilter = nearStep;
#else
    int steps = (int)clamp(_CollectionCloudSteps, 8, 512);
    if (_CollectionReflectionPass > 0.5)
        steps = min(steps, 64);
    float segmentStep = (exit - enter) / steps;
    exit = min(exit, maximumDistance);
    float nearStep = min(segmentStep, max(0.5, (_CollectionCloudLayer.y - _CollectionCloudLayer.x) / steps));
    float distance = enter;
#endif
    float transmission = 1.0;
    float3 scattered = 0;
    float weightedDistance = 0;
    float accumulatedWeight = 0;
#if defined(OCEAN_VOLUME_LOD)
    [loop] for (int i = 0; i < 8192 && distance < exit && transmission > 0.006; i++)
#else
    [loop] for (int i = 0; i < 4096 && distance < exit && transmission > 0.003; i++)
#endif
    {
        float footprint = pixelSpread * (distance + 0.5 * nearStep);
#if defined(OCEAN_VOLUME_LOD)
        float lod = smoothstep(350,1900,distance);
        if (distance >= cellEnd)
        {
            float interval = nearStep + growth * max(0, distance + anchor);
            cellEnd = min(distance + interval, exit);
            float cellStart = max(distance, enter);
            cellFilter = max(footprint, interval * .42);
            // Keep the same noise bandwidth through a cell. Changing the
            // mip at the refinement boundary would itself draw a contour.
            float target = max(interval / 32.0, skinStep);
            cellStep = lerp(interval, min(interval, target), refine);
            if (cellStep < interval)
            {
                // Probe both halves before paying for fine steps.
                // Erosion only removes material, so empty weather is cheap.
                float3 cm = CloudFilterMips(cellFilter);
                float3 baseP, baseWind;
                float baseH;
                float span = cellEnd - cellStart;
                float occupied = 0;
                [unroll] for (int j = 0; j < 2; ++j)
                {
                    float t = cellStart + (.25 + j * .5) * span;
                    occupied += CloudBaseDensity(origin + direction*t, cm.x, cm.z, baseH, baseP, baseWind);
                }
                if (occupied <= 0)
                {
                    distance = cellEnd;
                    continue;
                }
            }
        }
        float start = max(distance, enter);
        distance = min(start + cellStep, cellEnd);
        float width = distance - start;
        if (width <= 0) continue;
        float center = start + 0.5 * width;
        float3 mips = CloudFilterMips(cellFilter);
#else
        float lod = 0;
        float farStep = min(segmentStep, max(nearStep, max(footprint * 0.5, distance / 256.0)));
        float width = min(farStep, exit - distance);
        float center = distance + 0.5 * width;
        float3 mips = CloudFilterMips(max(0.72 * footprint, width * 0.28));
#endif
        float3 p = origin + direction * center;
#if defined(OCEAN_VOLUME_LOD)
        // Integrate opacity at two subintervals, then light once at the
        // absorption centroid. A dense front attenuates the rear sample.
        float offset = .25 * width;
        float front = CloudDensities(p - direction * offset, true, mips.x, mips.y, mips.z).y;
        float rear = CloudDensities(p + direction * offset, true, mips.x, mips.y, mips.z).y;
        float fade = 1.0 - smoothstep(bankStart, volumeEnd, center);
        float density = .5 * (front + rear) * fade;
        if (density <= 0.0001) continue;
        float halfDepth = .5 * width * sigmaT * fade;
        float frontT = exp(-front * halfDepth);
        float rearWeight = frontT * (1 - exp(-rear * halfDepth));
        float frontWeight = 1 - frontT;
        center += offset * (rearWeight - frontWeight) / max(1e-6, rearWeight + frontWeight);
        p = origin + direction * center;
#else
        // The uneroded field bounds the detailed density.
        float localHeight;
        float3 cloudPos, wind;
        float probe = CloudBaseDensity(p, mips.x, mips.z, localHeight, cloudPos, wind);
        if (probe <= 0.0001)
        {
            distance += min(1.75 * width, exit - distance);
            continue;
        }

        distance += width;
        float offset = width * 0.3872983346;
        float front = CloudDensities(p - direction * offset, true, mips.x, mips.y, mips.z).y;
        float middle = ErodeCloudDensity(probe, localHeight, cloudPos, wind, mips.y);
        float rear = CloudDensities(p + direction * offset, true, mips.x, mips.y, mips.z).y;
        float density = (front + rear) * (5.0 / 18.0) + middle * (8.0 / 18.0);
        if (density <= 0.0001)
            continue;

        center += offset * (rear - front) * (5.0 / 18.0) / density;
        p = origin + direction * center;
        density *= 1.0 - smoothstep(drawDistance * .94, drawDistance, center);
#endif
        if (density <= 0.0001) continue;
        float3 directLight = 0.0;
        if (moonWeight < 0.5)
        {
            directLight = sun;
            if (twilight > 0.0)
                directLight = lerp(sun, CloudTwilightSun(p), twilight);
            directLight *= 1.0 - smoothstep(0.0, 0.5, moonWeight);
        }
        else
            directLight = _CollectionCloudMoonColor * smoothstep(0.5, 1.0, moonWeight);

        float2 light = 0.0;
        if (SkyLuminance(directLight) > 1e-5)
            light = TraceCloudLighting(p, lightDirection, sigmaT, twilight, lod);
        float sunlight = 1.0;
        if (_WorldFogLayer.z > 0.0 && p.y < _WorldFogLayer.y && _CollectionSunDirection.y > 0.0)
            sunlight = exp(-min(20.0, FogSunOpticalDepth(p.y, _CollectionSunDirection.y)));
        float3 source = CloudSource(directLight * sunlight, sky, light, saturate(CloudHeight(p.y)),
            density, sunElevation, phase, verticalOpticalDepth, twilight, _CloudLightControls.y);
        float stepTransmission = exp(-density * sigmaT * width);
        float weight = transmission * (1.0 - stepTransmission);
        scattered += source * weight;
        weightedDistance += center * weight;
        accumulatedWeight += weight;
        transmission *= stepTransmission;
    }

#if defined(OCEAN_VOLUME_LOD)
    float first = max(enter,bankStart);
    [branch] if (bankEnd > first && transmission > .006)
    {
        // Integrate the distant bank, retaining the depth test for mountains
        // and the ocean. Aerial perspective hides the final sub-pixel band.
        float span = bankEnd-first;
        float column = 0;
        // Fixed logarithmic radii make the projected horizon continuous
        // when tilting the camera. Only layers in the visible slab are read.
        float r = bankStart;
        [loop] for (int k=0;k<80 && r<bankEnd;k++)
        {
            float a = max(first,r);
            r *= 1.055;
            float b = min(bankEnd,r);
            if (b <= a) continue;
            float d = .5*(a+b);
            float shape = FilteredCloudDensities(origin+direction*d,clamp(d*.009,24,85),false).x;
            column += max(0,shape-.045)*smoothstep(bankStart,volumeEnd,d)*(b-a);
        }
        float d = first+.5*span;
        float opacity = (1-exp(-column*sigmaT*min(1,1200/max(1,span)))) *
            (1-smoothstep(6500,drawDistance,first));
        float3 bank = sky*.48 + lerp(sun,_CollectionCloudMoonColor,moonWeight)*(.25+.12*phase.z);
        float weight = transmission*opacity;
        scattered += bank*weight;
        weightedDistance += weight*d;
        accumulatedWeight += weight;
        transmission *= 1-opacity;
    }
#endif
    if (accumulatedWeight > 1e-5)
    {
        visibleDistance = weightedDistance / accumulatedWeight;
        scattered = ApplyCloudAerialPerspective(scattered, 1.0 - transmission, origin, direction,
            visibleDistance, twilight);
    }
    return float4(max(0, scattered), saturate(transmission));
}
#endif
