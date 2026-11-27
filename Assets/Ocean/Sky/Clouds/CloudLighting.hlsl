#ifndef SKY_CLOUD_LIGHTING_INCLUDED
#define SKY_CLOUD_LIGHTING_INCLUDED

#include "../SkyShaders/AtmosphericScattering.hlsl"

// Shared phase function for cloud droplets and aerosol lighting.
float CloudPhase(float cosine, float g)
{
    float denominator = max(1.0 + g * g - 2.0 * g * cosine, 0.001);
    return (1.0 - g * g) / (4.0 * PI * denominator * sqrt(denominator));
}

float CloudPhaseTerm(float cosine, float forward)
{
    float phase = CloudPhase(cosine, forward) * 0.86 + CloudPhase(cosine, -0.471) * 0.14;
    return lerp(1.0, phase * 2.29, 0.616);
}

float3 CloudSource(float3 sun, float3 sky, float2 light, float height, float density,
    float sunElevation, float3 phase, float verticalOpticalDepth, float twilight, float diffusion)
{
    // Higher scattering orders lose directionality and survive greater optical
    // depths. The diffuse term comes from the actual samples along the cone.
    float3 transmission = exp(-light.x * float3(1.0, 0.42, 0.16));
    float visibility = transmission.x;
    float3 direct = sun * visibility * phase.x;
    float tissue = smoothstep(0.005, 0.18, density);
    float boundary = lerp(0.35, 1.0, smoothstep(0.02, 0.7, height));
    float scattered = dot(transmission.yz * phase.yz, float2(0.36, 0.12));
    float bounced = (scattered * boundary + light.y * tissue * boundary * diffusion) *
        lerp(1.0, lerp(0.22, 0.80, sqrt(visibility)), twilight);

    float upperVisibility = exp(-light.x * sunElevation * 0.25);
    float lowerVisibility = exp(-density * verticalOpticalDepth * height * 0.07);
    // The hazy lower hemisphere is softer than the unobstructed blue sky.
    float3 ambient = sky * (0.49 * boundary * upperVisibility + 0.20 * lowerVisibility);
    ambient += sky * twilight * lerp(0.28, 0.58, height) * (1.0 - 0.35 * visibility);
    return (direct + sun * bounced + ambient) * 0.939;
}
#endif
