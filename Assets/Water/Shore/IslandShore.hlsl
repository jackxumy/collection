#ifndef ISLAND_SHORE_INCLUDED
#define ISLAND_SHORE_INCLUDED

TEXTURE2D(_IslandShoreField);
SAMPLER(sampler_Island_Linear_Clamp);
TEXTURE2D(_IslandSolution);
float _IslandSolutionReady;
TEXTURE2D(_IslandCaustics);
SAMPLER(sampler_IslandCaustics);
TEXTURE2D(_IslandTerrainField);
float4 _IslandTerrainBounds;
float4 _IslandTerrainLevels; // terrain world Y, height scale, last heightmap sample
float4 _IslandShoreBounds;
float4 _IslandShoreLevels; // island base, island Y scale, sea level, atlas width
float4x4 _WorldToIslandShore;

TEXTURE2D(_IslandExposure);
float2 OceanTransmission(float2 world)
{
    if (_IslandSolutionReady < .5 || any(_IslandShoreBounds.zw <= 0)) return 1;
    float2 local = mul(_WorldToIslandShore,float4(world.x,_IslandShoreLevels.z,world.y,1)).xz;
    float2 uv = ((local-_IslandShoreBounds.xy)/_IslandShoreBounds.zw+1.5)*.25;
    float border = max(abs(uv.x-.5),abs(uv.y-.5));
    if (border>=.5) return 1;
    float2 energy = SAMPLE_TEXTURE2D_LOD(_IslandExposure,sampler_Island_Linear_Clamp,uv,.7).xy;
    return lerp(energy,1,smoothstep(.40,.5,border));
}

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

float IslandShoalWeight(IslandShoreSample shore)
{
    if (_IslandSolutionReady < .5 || shore.coverage <= 0) return 0;
    float2 border = min(shore.uv,1-shore.uv)*_IslandShoreBounds.zw;
    return smoothstep(0,.14*min(_IslandShoreBounds.z,_IslandShoreBounds.w),min(border.x,border.y));
}

float4 ShoreState(IslandShoreSample shore)
{
    return SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_Island_Linear_Clamp,shore.uv,0);
}

float ShoreWindWeight(IslandShoreSample shore)
{
    return smoothstep(.15,1.5,ShoreState(shore).y);
}

float2 ShoreWorldVelocity(float4 state)
{
    float2 x = normalize(_WorldToIslandShore[0].xz);
    float2 z = normalize(_WorldToIslandShore[2].xz);
    return state.z*x + state.w*z;
}

float IslandWaveHeight(IslandShoreSample shore)
{
    return _IslandSolutionReady > .5 ? ShoreState(shore).x : 0;
}

void ShapeIslandWave(float3 rest, IslandShoreSample shore, inout float3 position)
{
    float weight = IslandShoalWeight(shore);
    [branch] if (weight <= 0.0) return;
    position = lerp(position, rest + float3(0,IslandWaveHeight(shore),0), weight);
}

float IslandShoreHeightAt(float2 xz, float footprint)
{
    IslandShoreSample shore = SampleIslandShore(float3(xz.x, _IslandShoreLevels.z, xz.y));
    float shoal = IslandShoalWeight(shore);
    return shoal > 0.0 ? IslandWaveHeight(shore) : 0.0;
}

float3 IslandWaveNormal(float2 xz, float footprint)
{
    float stepSize = clamp(footprint * .5, .48, 2.0);
    float2 x = float2(stepSize, 0.0);
    float2 z = x.yx;
    float dx = IslandShoreHeightAt(xz + x, footprint) - IslandShoreHeightAt(xz - x, footprint);
    float dz = IslandShoreHeightAt(xz + z, footprint) - IslandShoreHeightAt(xz - z, footprint);
    return normalize(float3(-dx, 2.0 * stepSize, -dz));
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
    float bed = max(SampleTerrainBed(shore), shore.rock);
    float visibleLevel = positionWS.y;
    float weight = IslandShoalWeight(shore);
    if (weight > 0)
    {
        float4 state = ShoreState(shore);
        clip(state.y - .003);
        // A coarse triangle can bridge a dry bank even where all its vertices
        // are valid. Test the locally reconstructed level at this fragment too.
        float localLevel = _IslandShoreLevels.z + state.x;
        visibleLevel = lerp(visibleLevel, min(visibleLevel,localLevel), weight);
    }
    float depth = visibleLevel - bed;
    clip(depth - .002);
    return lerp(1.0, smoothstep(.002, .08, depth), shore.coverage);
}

float IslandCausticPattern(float3 p, float3 light)
{
    float3 transmitted = refract(-light, float3(0, 1, 0), .7519);
    float2 projected = p.xz - (p.y - _IslandShoreLevels.z) * transmitted.xz / min(-.1, transmitted.y);
    float2 drift = float2(.057, -.041) * _Time.y;
    float2 uv = projected * .21;
    float a = SAMPLE_TEXTURE2D(_IslandCaustics, sampler_IslandCaustics, uv + drift).r;
    float b = SAMPLE_TEXTURE2D(_IslandCaustics, sampler_IslandCaustics,
        mul(float2x2(.54, -.71, .71, .54), uv) - drift.yx).r;
    return pow(saturate(min(a, b) * 3.8), 2.0);
}

float3 IslandWaterBody(float3 openBody, float3 position, float3 view, float3 sun,
    float3 downwelling, IslandShoreSample shore, float2 rippleSlope)
{
    [branch] if (shore.coverage <= 0.0 || view.y <= 0.0) return openBody;
    float depth = max(0.0, position.y - shore.bed);
    float bottomWeight = exp(-depth * (.22 + .16 / max(view.y, .21))) * shore.coverage;
    float3 shelf = lerp(float3(.06, .25, .25), float3(.31, .42, .30), exp(-depth * .52));
    float2 floorXZ = position.xz - rippleSlope * min(depth, 1.2) * .52;
    float caustic = IslandCausticPattern(float3(floorXZ.x, shore.bed, floorXZ.y), sun);
    shelf += float3(.20, .24, .12) * caustic * exp(-depth * .34) * saturate(sun.y);
    return lerp(openBody, shelf * downwelling, bottomWeight);
}

float3 ShadeIslandFoam(float3 color, float3 position, float2 dx, float2 dy, float3 view,
    float daylight, IslandShoreSample shore)
{
    [branch] if (shore.coverage <= 0 || _IslandSolutionReady < .5) return color;
    float4 state = ShoreState(shore);
    // The reef crest atlas contains discrete hit heights and a no-hit sentinel.
    // Use the continuous sand surface for swash and the reef distance field for impacts.
    float sandDepth = max(0, position.y - shore.bed);
    float depth = max(.001, state.y);
    float2 velocity = ShoreWorldVelocity(state);
    float speed = length(velocity);
    float activity = smoothstep(.12, .85, speed / sqrt(9.81 * max(.035, depth)));
    float crest = smoothstep(.10, .40, state.x / max(.15, state.y));
    float impact = 1 - smoothstep(.12, 1.1, shore.distanceToRock);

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

half4 IslandUnderwater(float3 origin, float3 ray, float3 surface, bool hasSurface,
    float3 sun, float daylight, float directVisibility)
{
    IslandShoreSample eye = SampleIslandShore(origin);
    float level = _IslandShoreLevels.z;
    float distanceToSurface = hasSurface ? distance(origin, surface) : 75.0;
    float underwaterPath = ray.y > .001 ? min(distanceToSurface, (level - origin.y) / ray.y) : distanceToSurface;
    float opacity = (1.0 - exp(-max(0.0, underwaterPath) * .093)) * eye.coverage;
    float light = .22 + .78 * daylight;
    float3 scattering = float3(.015, .125, .158) * light;
    float depth = level - surface.y;
    IslandShoreSample bottom = SampleIslandShore(surface);
    float solid = min(abs(surface.y - bottom.bed), abs(surface.y - bottom.rock));
    float caustic = 0.0;
    [branch] if (hasSurface && depth > .10 && depth < 17.0 && solid < 1.2 && bottom.coverage > 0.0 && sun.y > .03)
    {
        caustic = IslandCausticPattern(surface, sun) * exp(-depth * .26 - underwaterPath * .072)
            * smoothstep(.1, .6, depth) * (1.0 - smoothstep(.55, 1.2, solid))
            * sun.y * directVisibility * bottom.coverage;
    }
    return half4(scattering * opacity + caustic * float3(.42, .65, .49) * eye.coverage * daylight, opacity);
}

#endif
