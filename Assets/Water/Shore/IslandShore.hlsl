#ifndef ISLAND_SHORE_INCLUDED
#define ISLAND_SHORE_INCLUDED

TEXTURE2D(_IslandShoreField);
SAMPLER(sampler_Island_Linear_Clamp);
TEXTURE2D(_IslandSolution);
TEXTURE2D(_IslandWaveCorrection);
TEXTURE2D(_IslandWetness);
float _IslandSolutionReady;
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

float WaveCorrection(float2 world)
{
    if (_IslandSolutionReady < .5) return 0;
    float2 uv=IslandSimulationUV(world);
    if (any(abs(uv-.5)>=.5)) return 0;
    return SAMPLE_TEXTURE2D_LOD(_IslandWaveCorrection,sampler_Island_Linear_Clamp,uv,0).r;
}

float IslandSurfaceHeight(float2 world, float oceanHeight)
{
    if (_IslandSolutionReady < .5) return oceanHeight;
    float2 uv = IslandSimulationUV(world);
    float radius = length(uv - .5);
    if (radius >= .49) return oceanHeight;
    float height = SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,uv,0).x;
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

float3 ShadeIslandFoam(float3 color, float3 position, float2 dx, float2 dy, float3 view,
    float daylight, IslandShoreSample shore)
{
    // Convert screen derivatives of reef distance to its outward world-XZ
    // gradient. A passing or receding flow should not paint the whole rim.
    float2 dr = float2(ddx(shore.distanceToRock),ddy(shore.distanceToRock));
    float det = dx.x*dy.y-dx.y*dy.x;
    float2 reefOut = sign(det)*float2(dr.x*dy.y-dr.y*dx.y,dr.y*dx.x-dr.x*dy.x);
    [branch] if (shore.coverage <= 0 || _IslandSolutionReady < .5) return color;
    float4 state = ShoreState(shore);
    // The reef crest atlas contains discrete hit heights and a no-hit sentinel.
    // Use the continuous sand surface for swash and the reef distance field for impacts.
    float sandDepth = max(0, position.y - shore.bed);
    float depth = max(.001, state.y);
    float2 velocity = state.zw;
    float speed = length(velocity);
    float activity = smoothstep(.12, .85, speed / sqrt(9.81 * max(.035, depth)));
    float crest = smoothstep(.10, .40, state.x / max(.15, state.y));
    float closingSpeed = -dot(velocity,reefOut)/max(length(reefOut),1e-7);
    float impact = (1 - smoothstep(.12, 1.1, shore.distanceToRock))
        * smoothstep(.12,.7,closingSpeed);

    // Two independently wrapped samples carry the open cells with the local
    // current. Each sample has zero weight at its own phase reset.
    float phase = frac(_Time.y * .56);
    float2 drift = velocity * (.80 / (1 + .45 * speed));
    float2 uv = position.xz * .31;
    float laceA = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        uv - (phase - .5) * drift * .31, dx * .31, dy * .31).r;
    float laceB = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        uv + float2(.31,.67) - (frac(phase + .5) - .5) * drift * .31, dx * .31, dy * .31).r;
    float lace = lerp(smoothstep(.12,.39,laceB), smoothstep(.12,.39,laceA), 1 - abs(phase * 2 - 1));
    float patch = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .075 - drift * .018, dx * .075, dy * .075).r;

    // A shallow ribbon in physical water depth, independent of screen-quad
    // derivatives and the stepped reef top. Break the ribbon into streaks.
    float rimDepth = .025 + .065 * patch;
    float rim = 1 - smoothstep(.008, .055, abs(sandDepth - rimDepth));
    float swash = rim * lace * (.34 + .46 * activity);
    float spray = lace * smoothstep(.045,.25,patch) * activity
        * max(.44 * crest * (1 - smoothstep(.4,2.2,depth)), .55 * impact);
    float coverage = max(swash,spray) * smoothstep(.003,.015,state.y)
        * shore.coverage * smoothstep(-.12,.20,view.y);
    float3 foamColor = float3(.82,.89,.88) * (.20 + .80 * daylight);
    return lerp(color, foamColor, coverage);
}

#endif
