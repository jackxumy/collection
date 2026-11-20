#ifndef COLLECTION_SKY_SOLAR_OPTICS_INCLUDED
#define COLLECTION_SKY_SOLAR_OPTICS_INCLUDED

static const float SkySunAngularRadius = 0.004712389; // 0.27 degrees, atmospheric scattering
// Match the apparent radius of the original moon in the rendered sky.
static const float SkyDiscAngularRadius = 0.027;

// Adapted from demo/Assets/cloud/PhysicalProceduralSkybox.shader. Use the
// apparent direction for the solar disc and halo, while the LUT keeps its geometric sun.
float3 SkyApparentSunDirection(float3 sunDirection, float altitude)
{
    float elevation = asin(clamp(sunDirection.y, -1.0, 1.0));
    float degreesElevation = degrees(elevation);
    if (degreesElevation <= -1.0 || degreesElevation >= 89.0)
        return sunDirection;

    float argument = max(degreesElevation, -0.9) + 10.3 / (degreesElevation + 5.11);
    float correction = 1.02 / (60.0 * max(tan(radians(argument)), 0.02));
    correction *= exp(-max(altitude, 0.0) / 8000.0)
        * smoothstep(-1.0, -0.8, degreesElevation)
        * (1.0 - smoothstep(85.0, 89.0, degreesElevation));

    float sine, cosine;
    sincos(elevation + radians(correction), sine, cosine);
    float2 horizontal = normalize(sunDirection.xz) * cosine;
    return float3(horizontal.x, sine, horizontal.y);
}

// Borrow the demo's directional twilight tint and match the existing
// luminance so the LUT remains the source of diffuse sky energy.
float3 SkyTwilightTint(float3 sky, float3 view, float3 sunDirection)
{
    float sunElevation = degrees(asin(clamp(sunDirection.y, -1.0, 1.0)));
    float lowSun = smoothstep(-9.0, -1.0, sunElevation)
        * (1.0 - smoothstep(1.0, 12.0, sunElevation));
    float3 viewHorizontal = SafeNormalize(float3(view.x, 0.0, view.z));
    float3 sunHorizontal = SafeNormalize(float3(sunDirection.x, 0.0, sunDirection.z));
    float facing = saturate(dot(viewHorizontal, sunHorizontal));
    float mask = lowSun * (1.0 - smoothstep(0.0, 0.17, abs(view.y))) * facing * facing;
    const float3 luminanceWeights = float3(0.2126, 0.7152, 0.0722);
    const float3 tint = float3(1.0, 0.54, 0.30);
    return lerp(sky, tint * (dot(sky, luminanceWeights) / dot(tint, luminanceWeights)), 0.40 * mask);
}

#endif
