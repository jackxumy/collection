#ifndef ISLAND_SHORE_INCLUDED
#define ISLAND_SHORE_INCLUDED

TEXTURE2D(_IslandShoreField);
SAMPLER(sampler_Island_Linear_Clamp);
TEXTURE2D(_IslandSolution);
TEXTURE2D(_IslandWaveCorrection);
TEXTURE2D(_IslandWetness);
TEXTURE2D(_IslandFoam); // xy: total and fresh foam, zw: world-space texture offset
float _IslandSolutionReady;
float4 _OceanFoamSettings; // x: enabled, y: lifetime (s), z: shore gain
TEXTURE2D(_IslandCaustics);
SAMPLER(sampler_IslandCaustics);
TEXTURE2D(_IslandTerrainField);
float4 _IslandTerrainBounds;
float4 _IslandTerrainLevels; // terrain world Y, height scale, last heightmap sample
float4 _IslandShoreBounds;
float4 _IslandShoreLevels; // island base, island Y scale, sea level, atlas width
float4x4 _WorldToIslandShore;

struct IslandShoreSample
{
    float bed;
    float rock;
    float distanceToLand;
    float distanceToRock;
    float coverage;
    float2 uv;
};

IslandShoreSample SampleIslandShore(float3 positionWS)
{
    IslandShoreSample shore = (IslandShoreSample)0;
    [branch] if (all(_IslandShoreBounds.zw > 0.0))
    {
        float2 local = mul(_WorldToIslandShore, float4(positionWS, 1.0)).xz;
        float2 uv = (local - _IslandShoreBounds.xy) / _IslandShoreBounds.zw;
        [branch] if (all(uv > 0.0) && all(uv < 1.0))
        {
            float4 heights = SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_Island_Linear_Clamp, uv, 0);
            shore.bed = heights.x * _IslandShoreLevels.y + _IslandShoreLevels.x;
            // Retain the reef height for underwater caustic detection.
            int2 cell = int2(uv * _IslandShoreLevels.w);
            shore.rock = LOAD_TEXTURE2D(_IslandShoreField, cell).y * _IslandShoreLevels.y + _IslandShoreLevels.x;
            shore.distanceToLand = heights.z;
            shore.distanceToRock = heights.w;
            float2 border = min(uv, 1.0 - uv) * _IslandShoreBounds.zw;
            shore.coverage = smoothstep(0.0, 6.0, min(border.x, border.y));
            shore.uv = uv;
        }
    }
    return shore;
}

// The solver extends half a terrain width beyond each edge.
float2 SimulationUV(float2 terrainUV) { return (terrainUV + .5) * .5; }

float2 IslandSimulationUV(float2 world)
{
    float2 local=mul(_WorldToIslandShore,float4(world.x,_IslandShoreLevels.z,world.y,1)).xz;
    return SimulationUV((local-_IslandShoreBounds.xy)/max(.001,_IslandShoreBounds.zw));
}

// Share the same cubic B-spline between displaced vertices and optical slopes.
void CubicWaveWeights(float t,out float4 w,out float4 dw)
{
    float u = 1-t, t2 = t*t, u2 = u*u;
    w = float4(u2*u,4-6*t2+3*t2*t,4-6*u2+3*u2*u,t2*t)/6;
    dw = float4(-.5*u2,-2*t+1.5*t2,2*u-1.5*u2,.5*t2);
}

float IslandWaveHeight(float2 uv)
{
    uint width, height;
    _IslandSolution.GetDimensions(width,height);
    float2 size = float2(width,height);
    float2 grid = uv*size-.5;
    float4 x, z, unused;
    CubicWaveWeights(frac(grid.x),x,unused);
    CubicWaveWeights(frac(grid.y),z,unused);
    // Pair adjacent weights so four bilinear fetches cover the 4x4 stencil.
    float2 low = float2(x.x+x.y,z.x+z.y);
    float2 high = float2(x.z+x.w,z.z+z.w);
    float2 a = (floor(grid)-.5+float2(x.y,z.y)/low)/size;
    float2 b = (floor(grid)+1.5+float2(x.w,z.w)/high)/size;
    float h00 = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,a,0).x;
    float h10 = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,float2(b.x,a.y),0).x;
    float h01 = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,float2(a.x,b.y),0).x;
    float h11 = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,b,0).x;
    return lerp(lerp(h00,h10,high.x),lerp(h01,h11,high.x),high.y);
}

float IslandSurfaceHeight(float2 world, float oceanHeight)
{
    if (_IslandSolutionReady < .5) return oceanHeight;
    float2 uv = IslandSimulationUV(world);
    float radius = length(uv - .5);
    if (radius >= .49) return oceanHeight;
    float height = IslandWaveHeight(uv);
    float weight = 1 - smoothstep(.43,.49,radius);
    return lerp(oceanHeight, _IslandShoreLevels.z + height, weight);
}

float IslandWetness(float2 world)
{
    if (_IslandSolutionReady < .5) return 0;
    float2 uv = IslandSimulationUV(world);
    if (any(abs(uv - .5) > .25)) return 0;
    return SAMPLE_TEXTURE2D_LOD(_IslandWetness,sampler_Island_Linear_Clamp,uv,0).r;
}

float4 ShoreState(IslandShoreSample shore)
{
    return SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,SimulationUV(shore.uv),0);
}

#include "IslandTerrainHeight.hlsl"

float SampleTerrainBed(IslandShoreSample shore)
{
    float fallback = shore.bed;
    if (_IslandTerrainBounds.z <= 0.0) return fallback;
    float2 local = shore.uv * _IslandShoreBounds.zw + _IslandShoreBounds.xy;
    float2 uv = (local - _IslandTerrainBounds.xy) / _IslandTerrainBounds.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return fallback;

    return TerrainTriangleHeight(uv);
}

float ClipIslandWater(float3 positionWS, IslandShoreSample shore)
{
    if (shore.coverage <= 0.0) return 1.0;
    // The depth buffer resolves actual rock silhouettes at pixel resolution.
    float depth = positionWS.y - SampleTerrainBed(shore);
    if (_IslandSolutionReady > .5) depth = min(depth, ShoreState(shore).y);
    clip(depth - .008);
    return lerp(1.0, smoothstep(.008, .065, depth), shore.coverage);
}

#endif
