#ifndef PROCEDURAL_SKY_RADIANCE_INCLUDED
#define PROCEDURAL_SKY_RADIANCE_INCLUDED
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "AtmosphericScattering.hlsl"
#include "SkySolarOptics.hlsl"
#include "AtmosphereScatteringLut.hlsl"
float3 _VoxelSunDirection, _VoxelSunColor;
float _VoxelDaylight, _VoxelRain, _OceanSunStrength;

float PlanetLocalSkyWeight(float altitude)
{
    float scale=max(50,_PlanetAtmosphere.y);
    return _PlanetAtmosphere.z>0 ? 1-smoothstep(scale,3*scale,max(0,altitude)) : 0;
}

float SkyDiscCoverage(float3 view, float3 center, out float radiusSquared)
{
    const float radius = 2.0 * sin(0.5 * SkyDiscAngularRadius);
    float3 offset = view - center;
    float distanceToCenter = length(offset);
    float3 radial = offset / max(distanceToCenter, 1e-6);
    float2 footprint = float2(dot(radial, ddx(view)), dot(radial, ddy(view)));
    radiusSquared = saturate(dot(offset, offset) / (radius * radius));
    return saturate(0.5 + (radius - distanceToCenter) / max(1e-6, length(footprint)));
}

float3 SkyRadiance(float3 d, float altitude, float discWeight)
{
    float3 transmission;
    float3 apparentSun=SkyApparentSunDirection(_VoxelSunDirection,altitude);
    float3 sky=SampleAtmosphereRadiance(altitude,d,_VoxelSunDirection,apparentSun,_VoxelRain,transmission);
    sky=SkyTwilightTint(sky,d,_VoxelSunDirection);
    // Sky_Overworld_FS: celestial bodies are attenuated by the same atmosphere;
    // cloud transmittance is applied later when composing the cloud volume.
    float sunRadius2, moonRadius2;
    float sunCoverage = SkyDiscCoverage(d, apparentSun, sunRadius2);
    float photosphere = lerp(.65, 1, sqrt(1 - sunRadius2));
    float solarRadiance = photosphere * (160 * max(1, _OceanSunStrength));
    // Keep the partially covered rim below the HDR core so tone mapping does
    // not turn every touched pixel into a fully lit square. Preserve the core
    // luminance for bloom and keep attenuation unmodified for a dim sun.
    float rimRadiance = min(solarRadiance, 2.0 / max(SkyLuminance(transmission), 1e-4));
    float sun = rimRadiance * sunCoverage
        + (solarRadiance - rimRadiance) * smoothstep(0.75, 1.0, sunCoverage);
    float moon = SkyDiscCoverage(d, -_VoxelSunDirection, moonRadius2);
    float3 celestial=float3(1.1114,.9756,.9133)*sun;
    celestial+=float3(.8886,1.0019,1.3095)*moon*AtmosphereMoonStrength*36;
    celestial*=discWeight;
    float night=1-smoothstep(-.18,.04,_VoxelSunDirection.y);
    sky=lerp(sky,max(sky*2,float3(.012,.022,.045)*lerp(.65,1,saturate(d.y))),night);
    // Longitude is undefined at the zenith and nadir.
    float longitudeX = all(d.xz == 0) ? 1.0 : d.x;
    float2 starUV=float2(atan2(d.z,longitudeX),asin(clamp(d.y,-1,1)))*150;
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

float4 _OceanHorizonPlane; // sea level, enabled, opaque water mesh reach

bool OceanHorizonRay(float3 ray, float altitude)
{
    return _OceanHorizonPlane.y > 0.5 && altitude > _OceanHorizonPlane.x && ray.y < 0.0;
}

float3 DistantOceanRadiance(float3 ray, float altitude)
{
    // Shade the continuation by distance to the sea plane, including beyond
    // the mesh and camera far plane. Haze converges to the sky at the horizon.
    float3 horizontal = dot(ray.xz, ray.xz) > 1e-8
        ? normalize(float3(ray.x, 0.0, ray.z))
        : float3(0.0, 0.0, 1.0);
    float3 horizon = SkyRadiance(horizontal, altitude, 0.0);
    float distanceKm = max(0.0, altitude - _OceanHorizonPlane.x) * 0.001 / max(-ray.y, 1e-6);
    float transmission = exp(-0.045 * (1.0 + 3.0 * _VoxelRain) * distanceKm);
    // Only the broad water tint remains here. Resolved waves and specular
    // reflections belong to the mesh, where the surface normals are known.
    return horizon * lerp(1.0, float3(0.32, 0.43, 0.54), transmission);
}
#endif
