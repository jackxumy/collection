#ifndef COLLECTION_GI_VOLUME
#define COLLECTION_GI_VOLUME

// Camera-centred clipmap of global scene volumes, levels stacked along Z of each 3D texture:
//   _GiSdf                 unsigned distance to the nearest surface voxel (metres), built by 3D jump flooding.
//   _GiRadianceFront/Back  outgoing radiance of both faces of each surface voxel relative to its stored normal.
//                          Reading only the face that looks at the ray keeps sunlit exterior faces from
//                          leaking through single-voxel walls.
// Rays are sphere traced through the distance field (Lumen global SDF tracing): they cannot step across a
// surface voxel. The "soft cone" is the distance field cone occlusion applied to sky light on escaping rays.
#define GI_VOLUME_MAX_LEVELS 4

float4 _GiVolumeLevels[GI_VOLUME_MAX_LEVELS]; // xyz: world-space min corner, w: voxel size
int _GiVolumeLevelCount;
int _GiVolumeResolution;
float4 _GiVolumeOrigins[GI_VOLUME_MAX_LEVELS];

#if defined(GI_PREVIOUS_RADIANCE_PLACEMENT)
float4 _GiPreviousLevels[GI_VOLUME_MAX_LEVELS];
float4 _GiPreviousOrigins[GI_VOLUME_MAX_LEVELS];
int _GiRemapPreviousRadiance;

float3 GiPreviousLocal(int level, float3 position)
{
    float4 placement = _GiPreviousLevels[level];
    return (position - placement.xyz) / placement.w;
}
#endif

uint GiPackUnorm4(float4 v)
{
    uint4 u = (uint4)round(saturate(v) * 255.0);
    return u.x | (u.y << 8) | (u.z << 16) | (u.w << 24);
}

float4 GiUnpackUnorm4(uint v)
{
    return float4(v & 255, (v >> 8) & 255, (v >> 16) & 255, v >> 24) / 255.0;
}

// Canonical orientation: both faces of a wall map to the same stored normal.
float3 GiCanonicalNormal(float3 n)
{
    float s = abs(n.x) > 1e-3 ? n.x : abs(n.y) > 1e-3 ? n.y : n.z;
    return s < 0.0 ? -n : n;
}

int3 GiAddress(int level, int3 local, int3 origin)
{
    int3 wrapped = local + origin;
    wrapped -= int3(wrapped >= _GiVolumeResolution) * _GiVolumeResolution;
    wrapped.z += level * _GiVolumeResolution;
    return wrapped;
}

int3 GiVolumeAddress(int level, int3 local)
{
    return GiAddress(level, local, (int3)_GiVolumeOrigins[level].xyz);
}

int3 GiVolumeLocal(int level, int3 physical)
{
    physical.z -= level * _GiVolumeResolution;
    int3 local = physical - (int3)_GiVolumeOrigins[level].xyz;
    return local + int3(local < 0) * _GiVolumeResolution;
}

float3 GiVoxelCenter(int level, int3 voxel)
{
    float4 l = _GiVolumeLevels[level];
    return l.xyz + (voxel + 0.5) * l.w;
}

bool GiLevelContains(int level, float3 position, float marginVoxels)
{
    float4 l = _GiVolumeLevels[level];
    float3 local = (position - l.xyz) / l.w;
    return all(local >= marginVoxels) && all(local <= _GiVolumeResolution - marginVoxels);
}

int GiFinestLevel(float3 position, float marginVoxels)
{
    [loop] for (int level = 0; level < _GiVolumeLevelCount; ++level)
        if (GiLevelContains(level, position, marginVoxels))
            return level;
    return -1;
}

float3 GiVolumeLocalPosition(int level, float3 position)
{
    float4 placement = _GiVolumeLevels[level];
    return (position - placement.xyz) / placement.w;
}

int3 GiVoxelIndex(int level, float3 position)
{
    float4 l = _GiVolumeLevels[level];
    int3 voxel = clamp((int3)floor((position - l.xyz) / l.w), 0, _GiVolumeResolution - 1);
    return GiVolumeAddress(level, voxel);
}

// Readers bind the radiance faces to sample (the compute pass binds the previous frame's pair) and define
// GI_LOAD_NORMAL to fetch the packed voxel normal from whichever resource view they own.
TEXTURE3D(_GiSdf);
TEXTURE3D(_GiRadianceFront);
TEXTURE3D(_GiRadianceBack);
SAMPLER(sampler_GiLinearRepeat);

// The XY sampler wraps within one level. Z is interpolated explicitly to avoid sampling an adjacent level's slab.
float4 GiSampleLevel(TEXTURE3D_PARAM(field, unusedSampler), int level, float3 local, float3 origin)
{
    float r = _GiVolumeResolution;
    float3 wrapped = clamp(local, 0.5, r - 0.5) + origin;
    wrapped -= step(r, wrapped) * r;
    float2 xy = wrapped.xy / r;
    float depth = r * _GiVolumeLevelCount;
    float4 result;
    if (wrapped.z >= 0.5 && wrapped.z <= r - 0.5)
    {
        result = SAMPLE_TEXTURE3D_LOD(field, sampler_GiLinearRepeat, float3(xy, (level * r + wrapped.z) / depth), 0);
    }
    else
    {
        float z = wrapped.z - 0.5;
        float lo = floor(z);
        float hi = lo + 1.0;
        lo += lo < 0.0 ? r : 0.0;
        hi -= hi >= r ? r : 0.0;
        float baseSlice = level * r + 0.5;
        float4 a = SAMPLE_TEXTURE3D_LOD(field, sampler_GiLinearRepeat, float3(xy, (baseSlice + lo) / depth), 0);
        float4 b = SAMPLE_TEXTURE3D_LOD(field, sampler_GiLinearRepeat, float3(xy, (baseSlice + hi) / depth), 0);
        result = lerp(a, b, frac(z));
    }
    return result;
}

float GiSampleSdf(float3 position, out int level)
{
    level = GiFinestLevel(position, 1.0);
    if (level < 0)
        return 1e5;
    return GiSampleLevel(TEXTURE3D_ARGS(_GiSdf, sampler_GiLinearRepeat), level, GiVolumeLocalPosition(level, position),
        _GiVolumeOrigins[level].xyz).r;
}

// Radiance leaving the surface near position toward -direction. Trilinear taps that fall in empty voxels carry
// zero coverage, so the premultiplied result is renormalised.
float3 GiSampleSurface(int level, float3 position, float3 direction)
{
    float3 local = GiVolumeLocalPosition(level, position);
    float3 origin = _GiVolumeOrigins[level].xyz;
    bool valid = true;
    #if defined(GI_PREVIOUS_RADIANCE_PLACEMENT)
    if (_GiRemapPreviousRadiance != 0)
    {
        local = GiPreviousLocal(level, position);
        valid = all(local >= 0.0) && all(local < _GiVolumeResolution);
        origin = _GiPreviousOrigins[level].xyz;
    }
    #endif
    float3 result = 0.0;
    if (valid)
    {
        float3 normal = GiUnpackUnorm4(GI_LOAD_NORMAL(GiVoxelIndex(level, position))).xyz * 2.0 - 1.0;
        float4 front = GiSampleLevel(TEXTURE3D_ARGS(_GiRadianceFront, sampler_GiLinearRepeat), level, local, origin);
        float4 back = GiSampleLevel(TEXTURE3D_ARGS(_GiRadianceBack, sampler_GiLinearRepeat), level, local, origin);
        // A ray travelling against the stored normal sees the front face.
        float4 surface = dot(normal, direction) < 0.0 ? front : back;
        if (surface.a > 0.05)
            result = surface.rgb / surface.a;
    }
    return result;
}

// Reuse the finest surface cache only when the exact hit agrees with the voxel face.
bool GiCachedSurfaceRadiance(float3 position, float3 hitNormal, out float3 radiance)
{
    radiance = 0.0;
    int level = GiFinestLevel(position, 1.0);
    if (level != 0)
        return false;
    uint packed = GI_LOAD_NORMAL(GiVoxelIndex(level, position));
    if (packed == 0u)
        return false;
    float3 voxelNormal = GiUnpackUnorm4(packed).xyz * 2.0 - 1.0;
    float agreement = dot(hitNormal, voxelNormal);
    if (abs(agreement) < 0.9)
        return false;
    float3 local = GiVolumeLocalPosition(level, position);
    float3 origin = _GiVolumeOrigins[level].xyz;
    float4 surface;
    [branch] if (agreement > 0.0)
        surface = GiSampleLevel(TEXTURE3D_ARGS(_GiRadianceFront, sampler_GiLinearRepeat), level, local, origin);
    else
        surface = GiSampleLevel(TEXTURE3D_ARGS(_GiRadianceBack, sampler_GiLinearRepeat), level, local, origin);
    if (surface.a < 0.5)
        return false;
    radiance = surface.rgb / surface.a;
    return true;
}

// Sphere trace through the distance field. Returns radiance of the hit in rgb and 1 in a on a hit; on a miss
// a = 0 and skyVisibility holds the soft cone occlusion (UE distance field AO style, k = cone softness).
#if defined(GI_INSPECT_SDF)
RWStructuredBuffer<uint> _GiHitCounts;
#endif
#if defined(GI_TRACE_COVERAGE)
// A gather texel can see several paths, including secondary lighting queries.
// Keep an event mask per thread and a separate event histogram per dispatch.
RWStructuredBuffer<uint> _GiTraceCoverage;
static uint giTraceEvents;
void GiRecordTrace(uint eventIndex)
{
    giTraceEvents |= 1u << eventIndex;
    InterlockedAdd(_GiTraceCoverage[eventIndex], 1u);
}
#define GI_TRACE_EVENT(index) GiRecordTrace(index)
#else
#define GI_TRACE_EVENT(index)
#endif
float4 GiVolumeTrace(float3 origin, float3 direction, float startDistance, float maxDistance, float softness,
    out float skyVisibility, out float hitDistance)
{
    skyVisibility = 1.0;
    hitDistance = maxDistance;
    float t = startDistance;
    int lastLevel = -1;
    float3 p = origin;
    [loop] for (int i = 0; i < 96; ++i)
    {
        if (t >= maxDistance)
        {
            GI_TRACE_EVENT(6);
            skyVisibility = saturate(skyVisibility);
            return 0.0; // left the trace range: the caller adds the sky
        }
        p = origin + direction * t;
        int level;
        float distanceToSurface = GiSampleSdf(p, level);
        if (level < 0)
        {
            GI_TRACE_EVENT(5);
            skyVisibility = saturate(skyVisibility);
            return 0.0; // left the clipmap
        }
        lastLevel = level;
        float voxel = _GiVolumeLevels[level].w;
        if (distanceToSurface < 0.3 * voxel)
        {
            // A ray sliding along a surface (grazing glossy reflections, its own floor or wall) is not a hit:
            // only surfaces the ray actually enters count. Keep marching past grazing contacts.
            float3 surfaceNormal = GiUnpackUnorm4(GI_LOAD_NORMAL(GiVoxelIndex(level, p))).xyz * 2.0 - 1.0;
            if (abs(dot(surfaceNormal, direction)) > 0.25)
            {
                GI_TRACE_EVENT(GI_LOAD_NORMAL(GiVoxelIndex(level, p)) == 0u ? 2u : 1u);
                #if defined(GI_INSPECT_SDF)
                    InterlockedAdd(_GiHitCounts[0], 1u);
                    if (GI_LOAD_NORMAL(GiVoxelIndex(level, p)) == 0u)
                        InterlockedAdd(_GiHitCounts[1], 1u);
                #endif
                hitDistance = t;
                return float4(GiSampleSurface(level, p, direction), 1.0);
            }
            t += 0.5 * voxel;
            continue;
        }
        skyVisibility = min(skyVisibility, softness * distanceToSurface / max(t, voxel));
        t += distanceToSurface;
    }
    // Step budget exhausted (grazing rays along walls or down corridors): the ray is still inside the scene,
    // so it must not see the sky. Use the nearest surface it was creeping along.
    skyVisibility = 0.0;
    GI_TRACE_EVENT(GI_LOAD_NORMAL(GiVoxelIndex(lastLevel, p)) == 0u ? 4u : 3u);
    #if defined(GI_INSPECT_SDF)
        InterlockedAdd(_GiHitCounts[2], 1u);
    #endif
    hitDistance = t;
    return float4(GiSampleSurface(lastLevel, p, direction), 1.0);
}

float4 GiVolumeTrace(float3 origin, float3 direction, float startDistance, float maxDistance, float softness,
    out float skyVisibility)
{
    float hitDistance;
    return GiVolumeTrace(origin, direction, startDistance, maxDistance, softness, skyVisibility, hitDistance);
}
#endif
