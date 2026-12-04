#ifndef COLLECTION_DYNAMIC_GI_TRACE
#define COLLECTION_DYNAMIC_GI_TRACE

struct GiTriangle { float4 a, edge1, edge2, uv01, uv2; };
struct GiNode { float3 lo; int first; float3 hi; int count; };
struct GiSurface { float4 diffuse, emission, uvTransform, properties; };
struct GiLight { float4 position, direction, radiance, right, up; };
struct GiInstance
{
    float4 worldToLocal0, worldToLocal1, worldToLocal2;
    float4 localToWorld0, localToWorld1, localToWorld2;
    int nodeStart, nodeEnd, materialBase, triangleStart;
    int triangleCount, volumeExcluded, pad1, pad2;
};
struct GiHit { float distance; int tri; float2 barycentric; int instance; int material; };

// Two-level scene: BLAS triangles/nodes in mesh space (shared), instances, and a TLAS over instances.
StructuredBuffer<GiTriangle> _DynamicGITriangles;
StructuredBuffer<GiNode> _DynamicGINodes;
StructuredBuffer<GiInstance> _DynamicGIInstances;
StructuredBuffer<GiNode> _DynamicGITlas;
StructuredBuffer<int> _DynamicGIInstanceMaterials;
StructuredBuffer<GiSurface> _DynamicGISurfaces;
StructuredBuffer<GiLight> _DynamicGILights;
TEXTURE2D_ARRAY(_DynamicGIAlbedo);
SAMPLER(sampler_DynamicGIAlbedo);
TEXTURECUBE(_DynamicGISkyCube);
SAMPLER(sampler_DynamicGISkyCube);
float3 _DynamicGISky;
float4 _DynamicGISkyDecode;
float _DynamicGISkyCubeWeight;
float _GiBakedDiffuseSky;
int _DynamicGILightCount;
int _DynamicGISurfaceCount;
int _DynamicGIBounces;
int _DynamicGIRays;
int _DynamicGIFrame;
int _GiSeedOffset;

// Only RNG initialization uses this value. Sampling placement and update phases use the frame.
uint GiRandomFrame() { return (uint)_DynamicGIFrame + (uint)_GiSeedOffset; }
float _DynamicGIDistance;

// Implemented by the including file: the first-bounce tracer (screen + BVH) and an optional radiance cache
// lookup at a hit point (previous-frame screen irradiance in the gather, nothing in the surface cache kernel).
GiHit GiTraceGather(float3 origin, float3 direction);
bool GiCachedIrradiance(float3 position, float3 normal, out float3 irradiance);

#define GI_RIS_CANDIDATES 4

float2 GiTextureUv(GiTriangle tri, float2 barycentric, float4 transform)
{
    float2 uv = tri.uv01.xy * (1.0 - barycentric.x - barycentric.y) +
                tri.uv01.zw * barycentric.x + tri.uv2.xy * barycentric.y;
    return uv * transform.xy + transform.zw;
}

float4 GiSample(GiTriangle tri, float2 barycentric, int material)
{
    return SAMPLE_TEXTURE2D_ARRAY_LOD(_DynamicGIAlbedo, sampler_DynamicGIAlbedo,
        GiTextureUv(tri, barycentric, _DynamicGISurfaces[material].uvTransform), material, 0);
}

float2 GiMetallicSmoothness(GiTriangle tri, float2 barycentric, GiSurface surface)
{
    float2 values = float2(1.0 - surface.emission.a, surface.properties.x);
    if (surface.properties.y >= 0.0)
    {
        float4 mapped = SAMPLE_TEXTURE2D_ARRAY_LOD(_DynamicGIAlbedo, sampler_DynamicGIAlbedo,
            GiTextureUv(tri, barycentric, surface.uvTransform), _DynamicGISurfaceCount + (int)surface.properties.y, 0);
        values = float2(mapped.r, mapped.a * values.y);
    }
    return values;
}

float GiBox(GiNode node, float3 origin, float3 inverseDirection)
{
    float3 a = (node.lo - origin) * inverseDirection;
    float3 b = (node.hi - origin) * inverseDirection;
    float3 nearPlane = min(a, b);
    float3 farPlane = max(a, b);
    float nearDistance = max(0.0, max(nearPlane.x, max(nearPlane.y, nearPlane.z)));
    return min(farPlane.x, min(farPlane.y, farPlane.z)) >= nearDistance ? nearDistance : 1e30;
}

float3 GiTransformPoint(float4 r0, float4 r1, float4 r2, float3 p)
{
    return float3(dot(r0.xyz, p) + r0.w, dot(r1.xyz, p) + r1.w, dot(r2.xyz, p) + r2.w);
}

float3 GiTransformVector(float4 r0, float4 r1, float4 r2, float3 v)
{
    return float3(dot(r0.xyz, v), dot(r1.xyz, v), dot(r2.xyz, v));
}

// Mesh-space BLAS traversal. The direction is not renormalised, so t stays in world units.
void GiTraceInstance(int instanceIndex, float3 worldOrigin, float3 worldDirection, bool anyHit,
    float diffuserDistance, float limit, inout GiHit result)
{
    GiInstance instance = _DynamicGIInstances[instanceIndex];
    float3 origin = GiTransformPoint(instance.worldToLocal0, instance.worldToLocal1, instance.worldToLocal2, worldOrigin);
    float3 direction = GiTransformVector(instance.worldToLocal0, instance.worldToLocal1, instance.worldToLocal2, worldDirection);
    float3 inverseDirection = rcp(lerp(-1.0, 1.0, step(0.0, direction)) * max(abs(direction), 1e-12));
    int nodeIndex = instance.nodeStart;
    [loop] while (nodeIndex < instance.nodeEnd)
    {
        GiNode node = _DynamicGINodes[nodeIndex];
        if (GiBox(node, origin, inverseDirection) >= result.distance)
        {
            nodeIndex = node.count < 0 ? -node.count : nodeIndex + 1;
            continue;
        }
        ++nodeIndex;
        if (node.count < 0)
            continue;
        [loop] for (int index = node.first; index < node.first + node.count; ++index)
        {
            GiTriangle tri = _DynamicGITriangles[index];
            float3 p = cross(direction, tri.edge2.xyz);
            float determinant = dot(tri.edge1.xyz, p);
            if (abs(determinant) < 1e-14)
                continue;
            float3 delta = origin - tri.a.xyz;
            float3 q = cross(delta, tri.edge1.xyz);
            float2 uv = float2(dot(delta, p), dot(direction, q)) / determinant;
            float t = dot(tri.edge2.xyz, q) / determinant;
            if (min(uv.x, uv.y) < 0.0 || uv.x + uv.y > 1.0 || t <= 0.0001 || t >= result.distance)
                continue;
            int material = _DynamicGIInstanceMaterials[instance.materialBase + (int)tri.a.w];
            if (material < 0)
                continue;
            GiSurface surface = _DynamicGISurfaces[material];
            if (surface.properties.z > 0.5 && limit - t < diffuserDistance)
                continue;
            float cutoff = surface.diffuse.a;
            if (cutoff >= 0.0 && GiSample(tri, uv, material).a < cutoff)
                continue;
            result.distance = t;
            result.tri = index;
            result.barycentric = uv;
            result.instance = instanceIndex;
            result.material = material;
            if (anyHit)
                return;
        }
    }
}

GiHit GiTrace(float3 origin, float3 direction, float limit, bool anyHit, float diffuserDistance = 0.0, bool volumeSurfacesOnly = false)
{
    GiHit result;
    result.distance = limit;
    result.tri = -1;
    result.barycentric = 0.0;
    result.instance = -1;
    result.material = -1;
    float3 inverseDirection = rcp(lerp(-1.0, 1.0, step(0.0, direction)) * max(abs(direction), 1e-8));
    int end = max(1, -_DynamicGITlas[0].count);
    int nodeIndex = 0;
    [loop] while (nodeIndex < end)
    {
        GiNode node = _DynamicGITlas[nodeIndex];
        if (GiBox(node, origin, inverseDirection) >= result.distance)
        {
            nodeIndex = node.count < 0 ? -node.count : nodeIndex + 1;
            continue;
        }
        ++nodeIndex;
        if (node.count < 0)
            continue;
        [loop] for (int instance = node.first; instance < node.first + node.count; ++instance)
        {
            if (volumeSurfacesOnly && _DynamicGIInstances[instance].volumeExcluded != 0)
                continue;
            GiTraceInstance(instance, origin, direction, anyHit, diffuserDistance, limit, result);
            if (anyHit && result.tri >= 0)
                return result;
        }
    }
    return result;
}

uint GiHash(uint value)
{
    value ^= value >> 16;
    value *= 0x7feb352du;
    value ^= value >> 15;
    value *= 0x846ca68bu;
    return value ^ (value >> 16);
}

float GiRandom(inout uint state)
{
    state = GiHash(state + 0x9e3779b9u);
    return (state >> 8) * (1.0 / 16777216.0);
}

float3x3 GiBasis(float3 normal)
{
    float3 x = normalize(cross(abs(normal.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0), normal));
    return float3x3(x, cross(normal, x), normal);
}

float3 GiHemisphere(float3 normal, inout uint state)
{
    float u = GiRandom(state);
    float phi = GiRandom(state) * TWO_PI;
    float r = sqrt(u);
    float3x3 basis = GiBasis(normal);
    return basis[0] * (r * cos(phi)) + basis[1] * (r * sin(phi)) + normal * sqrt(1.0 - u);
}

// World-space geometric normal of a hit, facing against the ray.
float3 GiHitNormal(GiHit hit, float3 direction)
{
    GiTriangle tri = _DynamicGITriangles[hit.tri];
    GiInstance instance = _DynamicGIInstances[hit.instance];
    float3 e1 = GiTransformVector(instance.localToWorld0, instance.localToWorld1, instance.localToWorld2, tri.edge1.xyz);
    float3 e2 = GiTransformVector(instance.localToWorld0, instance.localToWorld1, instance.localToWorld2, tri.edge2.xyz);
    float3 normal = normalize(cross(e1, e2));
    return dot(normal, direction) < 0.0 ? normal : -normal;
}

float3 GiReflectance(GiTriangle tri, float2 uv, int material)
{
    GiSurface surface = _DynamicGISurfaces[material];
    float metallic = GiMetallicSmoothness(tri, uv, surface).x;
    return min(0.95, GiSample(tri, uv, material).rgb * surface.diffuse.rgb * (1.0 - metallic));
}

float3 GiSkyLod(float3 direction, float mip)
{
    float3 sky = _DynamicGISky * lerp(0.18, 0.8, saturate(direction.y));
    if (_DynamicGISkyCubeWeight > 0.0)
    {
        float4 sampleColor = SAMPLE_TEXTURECUBE_LOD(_DynamicGISkyCube, sampler_DynamicGISkyCube, direction, mip);
        sky = sampleColor.rgb * (_DynamicGISkyDecode.x *
            PositivePow(max(0.0, _DynamicGISkyDecode.w * (sampleColor.a - 1.0) + 1.0), _DynamicGISkyDecode.y)) *
            _DynamicGISkyCubeWeight;
    }
    return sky;
}

float3 GiSky(float3 direction) { return GiSkyLod(direction, 1.0); }

float3 GiDiffuseSky(float3 direction)
{
    return _GiBakedDiffuseSky >= 1.0 ? 0.0 : GiSky(direction) * (1.0 - _GiBakedDiffuseSky);
}

// Unshadowed contribution of one light; returns the shadow ray through direction/limit.
float3 GiLightContribution(GiLight light, float3 position, float3 normal, inout uint state,
    out float3 direction, out float limit)
{
    direction = 0.0;
    limit = 0.0;
    bool area = light.right.w > 0.5;
    float3 toLight = light.position.xyz - position;
    float rangeDistanceSquared = dot(toLight, toLight);
    if (area)
        toLight += light.right.xyz * (2.0 * GiRandom(state) - 1.0) + light.up.xyz * (2.0 * GiRandom(state) - 1.0);
    bool directional = light.position.w <= 0.0;
    float distanceSquared = dot(toLight, toLight);
    float distanceToLight = sqrt(distanceSquared);
    direction = directional ? -light.direction.xyz : toLight / max(0.001, distanceToLight);
    float cosine = max(0.0, dot(normal, direction));
    if (cosine <= 0.0 || (!directional && rangeDistanceSquared >= light.position.w * light.position.w))
        return 0.0;
    float attenuation = 1.0;
    if (!directional)
    {
        float fade = saturate(1.0 - rangeDistanceSquared / (light.position.w * light.position.w));
        attenuation = fade * fade / max(0.015, distanceSquared);
        float facing = dot(-direction, light.direction.xyz);
        if (area)
            attenuation *= max(0.0, facing) * 4.0 * length(cross(light.right.xyz, light.up.xyz));
        else if (light.direction.w > -0.99)
            attenuation *= smoothstep(light.direction.w, max(light.direction.w + 0.001, light.radiance.w), facing);
    }
    limit = directional ? _DynamicGIDistance : max(0.0, distanceToLight - 0.015);
    return light.radiance.rgb * (attenuation * cosine * INV_PI);
}

// Direct lighting by resampled importance sampling (Talbot 2005): draw candidates uniformly, keep one in
// proportion to its unshadowed contribution, and trace a single shadow ray for the survivor.
float3 GiDirect(float3 position, float3 normal, inout uint state)
{
    if (_DynamicGILightCount == 0)
        return 0.0;
    float3 chosen = 0.0, chosenDirection = 0.0;
    float chosenLimit = 0.0, chosenTarget = 0.0, weightSum = 0.0;
    int chosenIndex = -1;
    [loop] for (int candidate = 0; candidate < GI_RIS_CANDIDATES; ++candidate)
    {
        int index = min(_DynamicGILightCount - 1, (int)(GiRandom(state) * _DynamicGILightCount));
        float3 direction;
        float limit;
        float3 contribution = GiLightContribution(_DynamicGILights[index], position, normal, state, direction, limit);
        float target = dot(contribution, float3(0.2126, 0.7152, 0.0722));
        // Source pdf is uniform 1/N, so the RIS weight is target * N.
        float weight = target * _DynamicGILightCount;
        weightSum += weight;
        if (weight > 0.0 && GiRandom(state) * weightSum <= weight)
        {
            chosen = contribution;
            chosenDirection = direction;
            chosenLimit = limit;
            chosenTarget = target;
            chosenIndex = index;
        }
    }
    if (chosenIndex < 0 || chosenTarget <= 0.0)
        return 0.0;
    GiLight light = _DynamicGILights[chosenIndex];
    // Allow a ceiling point light through its nearby shade, while retaining opaque blockers.
    if (GiTrace(position + normal * 0.004, chosenDirection, chosenLimit, true, light.right.w < -0.5 ? 0.55 : 0.0).tri >= 0)
        return 0.0;
    return chosen * (weightSum / (GI_RIS_CANDIDATES * chosenTarget));
}

// Radiance leaving a traced hit toward the ray origin, excluding further path segments.
float3 GiHitRadiance(GiHit hit, float3 origin, float3 direction, inout uint state, out float3 hitPosition,
    out float3 hitNormal, out float3 reflectance, out bool cached)
{
    GiTriangle tri = _DynamicGITriangles[hit.tri];
    GiSurface surface = _DynamicGISurfaces[hit.material];
    hitPosition = origin + direction * hit.distance;
    hitNormal = GiHitNormal(hit, direction);
    reflectance = GiReflectance(tri, hit.barycentric, hit.material);
    float3 direct = GiDirect(hitPosition, hitNormal, state);
    float3 irradiance;
    cached = GiCachedIrradiance(hitPosition, hitNormal, irradiance);
    return surface.emission.rgb + reflectance * (direct + (cached ? irradiance : 0.0));
}

// Estimates irradiance / PI at a receiver (demodulated: the receiver's albedo is applied by the material).
float3 GiIntegrate(float3 position, float3 normal, inout uint state)
{
    float3 radiance = 0.0;
    float3 throughput = 1.0;
    float3 direction = GiHemisphere(normal, state);
    [loop] for (int bounce = 0; bounce < _DynamicGIBounces; ++bounce)
    {
        float3 origin = position + normal * 0.004;
        GiHit hit;
        if (bounce == 0)
            hit = GiTraceGather(origin, direction);
        else
            hit = GiTrace(origin, direction, _DynamicGIDistance, false);
        if (hit.tri < 0)
        {
            radiance += throughput * GiDiffuseSky(direction);
            break;
        }
        float3 reflectance;
        bool cached;
        radiance += throughput * GiHitRadiance(hit, origin, direction, state, position, normal, reflectance, cached);
        // A cache hit already carries the remaining bounces (infinite bounce through frame feedback).
        if (cached)
            break;
        throughput *= reflectance;
        direction = GiHemisphere(normal, state);
    }
    return radiance;
}

#ifndef DYNAMIC_GI_CACHE_UPDATE
// One GGX sample of the incident radiance around the reflection direction (visible-normal sampling, Heitz 2018).
// The material applies the split-sum environment BRDF, so this returns prefiltered radiance only.
float3 GiSampleGgx(float3 normal, float3 view, float perceptualRoughness, inout uint state)
{
    float alpha = max(0.002, perceptualRoughness * perceptualRoughness);
    float3x3 basis = GiBasis(normal);
    float3 localView = mul(basis, view);
    localView.z = max(localView.z, 0.02);
    localView = normalize(localView);
    float3 stretched = normalize(float3(alpha * localView.xy, localView.z));
    float3 t1 = stretched.z < 0.9999 ? normalize(cross(stretched, float3(0, 0, 1))) : float3(1, 0, 0);
    float3 t2 = cross(t1, stretched);
    float u1 = GiRandom(state), u2 = GiRandom(state);
    float a = 1.0 / (1.0 + stretched.z);
    float r = sqrt(u1);
    float phi = u2 < a ? u2 / a * PI : PI + (u2 - a) / (1.0 - a) * PI;
    float p1 = r * cos(phi);
    float p2 = r * sin(phi) * (u2 < a ? 1.0 : stretched.z);
    float3 localHalf = p1 * t1 + p2 * t2 + sqrt(max(0.0, 1.0 - p1 * p1 - p2 * p2)) * stretched;
    localHalf = normalize(float3(alpha * localHalf.xy, max(0.0, localHalf.z)));
    float3 halfDirection = mul(localHalf, basis);
    float3 direction = reflect(-view, halfDirection);
    if (dot(direction, normal) <= 0.0)
        direction = reflect(-view, normal);
    return direction;
}

float3 GiSpecular(float3 position, float3 normal, float3 view, float perceptualRoughness, inout uint state)
{
    float3 direction = GiSampleGgx(normal, view, perceptualRoughness, state);

    float3 origin = position + normal * 0.004;
    GiHit hit = GiTraceGather(origin, direction);
    float3 radiance;
    if (hit.tri >= 0)
    {
        float3 hitPosition, hitNormal, reflectance;
        bool cached;
        radiance = GiHitRadiance(hit, origin, direction, state, hitPosition, hitNormal, reflectance, cached);
    }
    else
    {
        radiance = GiSkyLod(direction, perceptualRoughness * 6.0);
    }
    return radiance;
}
#endif
#endif
