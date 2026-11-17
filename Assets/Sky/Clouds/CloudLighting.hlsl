#ifndef SKY_CLOUD_LIGHTING_INCLUDED
#define SKY_CLOUD_LIGHTING_INCLUDED

#include "../SkyShaders/AtmosphericScattering.hlsl"

// VolumetricCumulus scattering from the demo cloud composite.
float CloudPhase(float cosine, float g)
{
    float denominator = max(1.0 + g * g - 2.0 * g * cosine, 0.001);
    return (1.0 - g * g) / (4.0 * PI * denominator * sqrt(denominator));
}

float CloudPhaseTerm(float cosine)
{
    float phase = CloudPhase(cosine, 0.731) * 0.86 + CloudPhase(cosine, -0.471) * 0.14;
    return lerp(1.0, phase * 2.29, 0.616);
}

float CloudPhiFwd(float opticalDepth, float height)
{
    float depth = saturate(height + 0.089);
    float sourceConfidence = 1.0 - exp(-depth * 0.74 * 3.0);
    float multipleScatterBuild = 1.0 - exp(-opticalDepth * 0.9);
    float diffuseField = (1.0 - exp(-opticalDepth * 0.22)) * multipleScatterBuild;
    float value = diffuseField * sourceConfidence * 0.82;
    return (1.0 - exp(-value * 1.2)) / 1.2;
}

float3 CloudSource(float3 sun, float3 sky, float opticalDepth, float height, float density,
    float sunElevation, float cosine, float phase, float verticalOpticalDepth)
{
    float visibility = exp(-opticalDepth * lerp(0.72, 1.22, sunElevation));
    float powderEdge = saturate((1.0 - exp(-density * 6.0)) * 2.0);
    float backLit = 1.0 - smoothstep(-0.15, 0.55, cosine);
    float powder = lerp(1.0, powderEdge, backLit * 0.387);
    float3 direct = sun * visibility * phase * powder;

    float multiEnergy = dot(exp(-opticalDepth * float3(0.34, 0.12, 0.045)), float3(0.55, 0.30, 0.15));
    const float bottomAmbient = 0.24;
    float ambientFactor = lerp(bottomAmbient, 1.0, smoothstep(0.05, 0.75, height));
    float topBoundary = smoothstep(0.52, 0.96, height);
    float topHighlight = topBoundary * (0.20 + 0.80 * sunElevation) * (0.35 + 0.65 * visibility);
    float3 phiLight = sun * CloudPhiFwd(opticalDepth, height) * (0.35 + 0.65 * ambientFactor);
    float3 topBounce = sun * (multiEnergy + 0.286 * topHighlight) * phase * ambientFactor + phiLight;

    float bottomBoundary = 1.0 - smoothstep(0.04, 0.58, height);
    float bottomVisibility = exp(-density * verticalOpticalDepth * height * 0.18);
    float bottomFill = bottomAmbient * bottomVisibility * (0.22 + 0.78 * bottomBoundary);
    float3 ambient = sky * (ambientFactor * visibility * 0.474 + bottomFill * 0.343);
    return (direct + topBounce + ambient) * 0.939;
}
#endif
