#ifndef COLLECTION_GI_GATHER_LIGHTING
#define COLLECTION_GI_GATHER_LIGHTING

#if GI_REFERENCE
// Ground-truth glossy sample: GGX direction, then full multi-bounce path tracing from the hit.
float3 GiReferenceSpecular(float3 position, float3 normal, float3 view, float roughness, inout uint state)
{
    float3 direction = GiSampleGgx(normal, view, roughness, state);
    float3 origin = position + normal * 0.004;
    GiHit hit = GiTraceGather(origin, direction);
    if (hit.tri < 0)
        return GiSkyLod(direction, 0.0);
    float3 hitPosition, hitNormal, reflectance;
    bool cached;
    float3 radiance = GiHitRadiance(hit, origin, direction, state, hitPosition, hitNormal, reflectance, cached);
    return radiance + reflectance * GiIntegrate(hitPosition, hitNormal, state);
}
#endif

float2 ProbeSampleUv(float2 block, float2 offset)
{
    float2 pixel = min(block * _DynamicGIJitter.z + offset * _DynamicGIJitter.z, _GiScreenSize.xy - 0.5);
    return pixel * _GiScreenSize.zw;
}

float2 GiSelectGatherSample(uint2 block, float2 centerUv, out float2 offset)
{
    uint hash = GiHash(block.x + block.y * 65537u);
    float2 rotation = float2(hash & 65535u, hash >> 16) / 65536.0;
    float2 phase = frac(_DynamicGIJitter.xy / _DynamicGIJitter.z + rotation);
    float2 offsetPixels = floor(phase * 2.0) + floor(_DynamicGIJitter.z * 0.5) - 0.5;
    offset = offsetPixels / _DynamicGIJitter.z;
    float2 uv = ProbeSampleUv(block, offset);
    float3 centerPosition, centerNormal, samplePosition, sampleNormal;
    float centerDepth, sampleDepth, centerSmoothness, sampleSmoothness;
    bool hasCenter = GiReceiver(centerUv, centerPosition, centerNormal, centerDepth, centerSmoothness);
    bool hasSample = GiReceiver(uv, samplePosition, sampleNormal, sampleDepth, sampleSmoothness);
    // Do not move a probe to another receiver or perturb mirror-like directions at thin edges.
    if (!hasCenter || !hasSample || dot(centerNormal, sampleNormal) < 0.995 ||
        abs(dot(samplePosition - centerPosition, centerNormal)) > 0.008 + centerDepth * 0.002 ||
        abs(centerSmoothness - sampleSmoothness) > 0.05 || centerSmoothness > 0.75)
    {
        uv = centerUv;
        offset = 0.0;
    }
    return uv;
}

struct GiLightingSamples
{
    float4 diffuse;
    float4 specular;
    float reflectionDistance;
};

float3 GiTraceReflection(float3 origin, float3 direction, float roughness, inout uint state, out float distanceToHit)
{
    float alpha = roughness * roughness;
    return GiHybridRay(origin, direction, max(0.03, 0.6 * alpha), roughness * 6.0, alpha < 0.05, state, distanceToHit, true);
}

float3 GiGatherHemisphere(float3 normal, inout uint state, int ray, float2 rotation)
{
    if (_GiStratifiedGather != 0)
    {
        // Stratify the azimuth and decorrelate its pairing with the radial coordinate.
        float u = frac(rotation.x + ray * 0.61803399);
        float phi = frac(rotation.y + (ray + GiRandom(state)) / _DynamicGIRays) * TWO_PI;
        float3x3 basis = GiBasis(normal);
        return sqrt(u) * (basis[0] * cos(phi) + basis[1] * sin(phi)) + sqrt(1.0 - u) * normal;
    }
    #if defined(GI_GATHER_DIRECTION_BUCKETS)
    if (_GiGatherBuckets != 0)
    {
        // Adjacent lanes trace the same azimuth quadrant in each ray iteration. Rotate the first bin across frames.
        uint bin = ((uint)ray + (uint)_DynamicGIFrame) & 3u;
        float u = GiRandom(state);
        float phi = (bin + GiRandom(state)) * (TWO_PI / 4.0);
        float3x3 basis = GiBasis(normal);
        return sqrt(u) * (basis[0] * cos(phi) + basis[1] * sin(phi)) + sqrt(1.0 - u) * normal;
    }
    #endif
    return GiHemisphere(normal, state);
}

GiLightingSamples GiGatherLighting(uint2 pixel, float2 sampleUv, float3 position, float3 normal, float depth,
    float smoothness, float3 view)
{
    GiLightingSamples output = (GiLightingSamples)0;
    float3 irradiance = 0.0;
    // Screen probes: interpolate the neighbouring probes' irradiance SH with this pixel's normal.
    // HLSL && does not short-circuit: guard the call with an if, or its output parameter overwrites the
    // irradiance with stale probe data while screen probes are off (and in reference mode).
    bool probed = false;
    #if !defined(GI_GATHER_NO_SCREEN_PROBES)
    if (!GI_REFERENCE && _DynamicGIScreenProbes != 0)
        probed = GiScreenProbeIrradiance(sampleUv * _GiScreenSize.xy, position, normal, depth, irradiance);
    #endif
    if (!probed)
        irradiance = 0.0;
    // Lift the depth-reconstructed point off its surface; reconstruction error grows with distance.
    position += normal * (0.002 + depth * 0.0015);
    uint state = GiHash(pixel.x + pixel.y * 65537u + GiRandomFrame() * 14243u);
    float roughness = 1.0 - smoothness;
    float3 specular;
    if (!GI_REFERENCE && _DynamicGIVolumeEnabled > 0.5)
    {
        float3 origin = position + normal * 0.004;
        if (!probed && (_GiSkipStage & 2) == 0)
        {
            // Per-pixel fallback: each cosine-distributed cone covers 1/N of the hemisphere.
            float tanHalfAngle = clamp(1.3 * rsqrt((float)_DynamicGIRays), 0.3, 0.9);
            float2 rotation = 0.0;
            if (_GiStratifiedGather != 0)
                rotation = float2(GiRandom(state), GiRandom(state));
            [loop] for (int i = 0; i < _DynamicGIRays; ++i)
                irradiance += GiHybridRay(origin, GiGatherHemisphere(normal, state, i, rotation), tanHalfAngle, 1.0, false, state);
            irradiance /= _DynamicGIRays;
        }
        specular = irradiance;
        if (roughness < 0.85 && _DynamicGIRoughReflections > 0.0 && (_GiSkipStage & 4) == 0)
        {
            float3 direction = GiSampleGgx(normal, view, roughness, state);
            // Mirror-like lobes trace the exact scene; glossy ones switch to the distance field in the far field.
            float3 traced = GiTraceReflection(origin, direction, roughness, state, output.reflectionDistance);
            specular = lerp(irradiance, traced, _DynamicGIRoughReflections);
        }
    }
    else
    {
        if ((_GiSkipStage & 2) == 0)
        {
            [loop] for (int i = 0; i < _DynamicGIRays; ++i)
                irradiance += GiIntegrate(position, normal, state);
            irradiance /= _DynamicGIRays;
        }
        // Very rough lobes converge to the irradiance; skip their traces.
        specular = irradiance;
        if (roughness < 0.85 && _DynamicGIRoughReflections > 0.0 && (_GiSkipStage & 4) == 0)
        {
            #if GI_REFERENCE
            float3 traced = GiReferenceSpecular(position, normal, view, roughness, state);
            #else
            float3 traced = GiSpecular(position, normal, view, roughness, state);
            #endif
            specular = lerp(irradiance, traced, _DynamicGIRoughReflections);
        }
    }
    output.diffuse = float4(min(64.0, irradiance), depth);
    output.specular = float4(min(64.0, specular), roughness);
    return output;
}
#endif
