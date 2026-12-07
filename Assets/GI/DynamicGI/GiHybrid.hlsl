#ifndef COLLECTION_GI_HYBRID
#define COLLECTION_GI_HYBRID

// Hybrid ray shared by the fragment gather and the screen probe compute pass (Lumen's trace chain):
// near field = exact BVH (optionally screen-assisted), hits shaded from the radiance caches; far field = global
// distance field ray into the voxel surface cache; misses = sky with distance field cone occlusion.
//
// The includer provides GiTrace.hlsl, GiVolume.hlsl (with GI_LOAD_NORMAL) and, unless GI_NO_SCREEN_TRACE is
// defined, bool GiReceiver(float2 uv, out float3 position, out float3 normal, out float eyeDepth).

#ifndef GI_CURRENT_VP
    #define GI_CURRENT_VP UNITY_MATRIX_VP
    #define GI_CURRENT_VIEW UNITY_MATRIX_V
#endif

#ifndef GI_REFERENCE
    #define GI_REFERENCE 0
#endif

TEXTURE2D(_DynamicGIHistory);
TEXTURE2D(_GiPreviousNormal);
int _GiValidateCacheNormal;
float4x4 _DynamicGIPreviousVP;
float4x4 _DynamicGIPreviousView;
float3 _DynamicGIPreviousCamera;
float _DynamicGIUseHistory;
int _DynamicGIScreenTraces;
float _DynamicGIVolumeEnabled;
float _DynamicGINearDistance;
int _DynamicGIDebugCache;

// Previous-frame resolved irradiance as a radiance cache for secondary hits that are visible on screen.
bool GiScreenIrradiance(float3 position, float3 normal, out float3 irradiance)
{
    irradiance = 0.0;
    if (_DynamicGIUseHistory < 0.5 || dot(normal, _DynamicGIPreviousCamera - position) <= 0.0)
        return false;
    float4 clip = mul(_DynamicGIPreviousVP, float4(position, 1.0));
    if (clip.w <= 0.0)
        return false;
    float2 uv = clip.xy / clip.w * 0.5 + 0.5;
    #if UNITY_UV_STARTS_AT_TOP
        uv.y = 1.0 - uv.y;
    #endif
    if (any(uv <= 0.0) || any(uv >= 1.0))
        return false;
    float4 history = SAMPLE_TEXTURE2D_LOD(_DynamicGIHistory, sampler_PointClamp, uv, 0);
    float expected = -mul(_DynamicGIPreviousView, float4(position, 1.0)).z;
    if (history.a <= 0.0 || abs(history.a - expected) > 0.03 + expected * 0.02)
        return false;
    if (_GiValidateCacheNormal != 0)
    {
        float2 encoded = SAMPLE_TEXTURE2D_LOD(_GiPreviousNormal, sampler_PointClamp, uv, 0).rg;
        float3 previousNormal = UnpackNormalOctQuadEncode(encoded * 2.0 - 1.0);
        if (dot(normal, previousNormal) < 0.9)
            return false;
    }
    irradiance = history.rgb;
    return true;
}

// Off-screen hits: one cosine ray through the voxel surface cache (Lumen voxel lighting).
bool GiVolumeIrradiance(float3 position, float3 normal, out float3 irradiance)
{
    irradiance = 0.0;
    if (_DynamicGIVolumeEnabled < 0.5)
        return false;
    int level = GiFinestLevel(position, 1.0);
    if (level < 0)
        return false;
    float voxel = _GiVolumeLevels[level].w;
    // One cosine-distributed ray per lookup; temporal accumulation integrates the hemisphere.
    uint state = GiHash(asuint(position.x) ^ GiHash(asuint(position.y) ^ GiHash(asuint(position.z) + GiRandomFrame())));
    float3 direction = GiHemisphere(normal, state);
    float visibility;
    float4 hit = GiVolumeTrace(position, direction, 1.5 * voxel, _DynamicGIDistance, 4.0, visibility);
    irradiance = hit.a > 0.5 ? hit.rgb : visibility * GiDiffuseSky(direction);
    return true;
}

bool GiCachedIrradiance(float3 position, float3 normal, out float3 irradiance)
{
    float3 cachedIrradiance = 0.0;
    bool found = false;
    #if !GI_REFERENCE
    // An explicit branch keeps disabled caches from writing the output or tracing a ray.
    [branch] if ((_DynamicGIDebugCache & 1) == 0)
        found = GiScreenIrradiance(position, normal, cachedIrradiance);
    [branch] if (!found && (_DynamicGIDebugCache & 2) == 0)
        found = GiVolumeIrradiance(position, normal, cachedIrradiance);
    #endif
    irradiance = cachedIrradiance;
    return found;
}

GiHit GiTraceScreenBvh(float3 origin, float3 direction, float limit)
{
    GiHit result = (GiHit)0;
    result.tri = -1;
    #ifndef GI_NO_SCREEN_TRACE
    if (_DynamicGIScreenTraces != 0)
    {
        bool leftScreen = false;
        float distance = 0.04;
        [loop] for (int i = 0; i < 8; ++i)
        {
            float3 rayPoint = origin + distance * direction;
            float4 clip = mul(GI_CURRENT_VP, float4(rayPoint, 1.0));
            if (clip.w <= 0.0)
            {
                leftScreen = true;
                break;
            }
            float2 uv = ComputeNormalizedDeviceCoordinates(rayPoint, GI_CURRENT_VP);
            if (any(uv <= 0.0) || any(uv >= 1.0))
            {
                leftScreen = true;
                break;
            }
            float3 visiblePoint, visibleNormal;
            float sceneDepth;
            if (GiReceiver(uv, visiblePoint, visibleNormal, sceneDepth))
            {
                float gap = -mul(GI_CURRENT_VIEW, float4(rayPoint, 1.0)).z - sceneDepth;
                if (gap >= 0.0 && gap < distance * 0.6 + 0.05)
                {
                    // Short BVH segment around the screen-space crossing recovers the hit material.
                    result = GiTrace(origin, direction, min(limit, distance * 1.2 + 0.03), false);
                    break;
                }
            }
            distance *= 1.9;
            if (distance >= limit)
                break;
        }
        GI_TRACE_EVENT(result.tri >= 0 ? 7u : leftScreen ? 9u : 8u);
    }
    #endif
    if (result.tri < 0)
        result = GiTrace(origin, direction, limit, false);
    if (result.tri >= 0)
    {
        GI_TRACE_EVENT(0);
    }
    return result;
}

GiHit GiTraceGather(float3 origin, float3 direction) { return GiTraceScreenBvh(origin, direction, _DynamicGIDistance); }

// Lumen-style hybrid ray: exact screen/BVH trace in the near field, distance-field soft cone beyond it.
// exact: trace the BVH over the full range (reflections) instead of switching to the distance field.
// hitDistance: distance to the surface that supplied the radiance (the trace range on a sky miss).
float3 GiHybridSample(float3 origin, float3 direction, float tanHalfAngle, float skyMip, bool exact, inout uint state,
    out float hitDistance, out float3 surfaceNormal, bool reflection = false)
{
    float near = exact ? _DynamicGIDistance : _DynamicGINearDistance;
    GiHit hit = GiTraceScreenBvh(origin, direction, near);
    hitDistance = _DynamicGIDistance;
    surfaceNormal = 0.0;
    float3 radiance;
    if (hit.tri >= 0)
    {
        hitDistance = hit.distance;
        bool reusedSurface = false;
        radiance = 0.0;
        // Keep specular and reference rays on the exact shading path.
        #if !GI_REFERENCE
        if ((_DynamicGIDebugCache & 4) != 0 && !exact && skyMip == 1.0 && tanHalfAngle >= 0.3
            && hit.distance >= 0.45 && _DynamicGIVolumeEnabled > 0.5)
        {
            // Small props are intentionally absent from the volume. A nearby coplanar voxel can
            // belong to a different object (for example, the floor underneath a sheet of paper).
            if (_DynamicGIInstances[hit.instance].volumeExcluded == 0)
            {
                surfaceNormal = GiHitNormal(hit, direction);
                reusedSurface = GiCachedSurfaceRadiance(origin + direction * hit.distance, surfaceNormal, radiance);
            }
        }
        #endif
        if (!reusedSurface)
        {
            float3 hitPosition, reflectance;
            bool cached;
            radiance = GiHitRadiance(hit, origin, direction, state, hitPosition, surfaceNormal, reflectance, cached);
        }
    }
    else if (exact)
    {
        GI_TRACE_EVENT(10);
        radiance = GiSkyLod(direction, skyMip);
    }
    else
    {
        // The far-field cone aperture only softens sky occlusion.
        float visibility;
        float4 farHit = GiVolumeTrace(origin, direction, near, _DynamicGIDistance,
            1.0 / max(tanHalfAngle, 0.05), visibility, hitDistance);
        if (farHit.a > 0.5)
        {
            float3 position = origin + hitDistance * direction;
            int level = GiFinestLevel(position, 1.0);
            surfaceNormal = -direction;
            if (level >= 0)
            {
                float3 packed = GiUnpackUnorm4(GI_LOAD_NORMAL(GiVoxelIndex(level, position))).xyz * 2.0 - 1.0;
                if (dot(packed, packed) > 0.25)
                    surfaceNormal = normalize(packed) * (dot(packed, direction) < 0.0 ? 1.0 : -1.0);
            }
            radiance = farHit.rgb;
        }
        else
        {
            radiance = visibility * (reflection ? GiSkyLod(direction, skyMip) : GiDiffuseSky(direction));
        }
    }
    return radiance;
}

float3 GiHybridRay(float3 origin, float3 direction, float tanHalfAngle, float skyMip, bool exact, inout uint state,
    out float hitDistance, bool reflection = false)
{
    float3 surfaceNormal;
    return GiHybridSample(origin, direction, tanHalfAngle, skyMip, exact, state, hitDistance, surfaceNormal, reflection);
}

float3 GiHybridRay(float3 origin, float3 direction, float tanHalfAngle, float skyMip, bool exact, inout uint state)
{
    float hitDistance;
    return GiHybridRay(origin, direction, tanHalfAngle, skyMip, exact, state, hitDistance);
}
#endif
