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
float4 _CoastSwell; // angular frequency, seed phase, sea height scale, train mode
float4 _CoastSwellVector; // wave vector and unit travel direction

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

float SampleTerrainBed(IslandShoreSample shore)
{
    float fallback = shore.bed;
    if (_IslandTerrainBounds.z <= 0.0) return fallback;
    float2 local = shore.uv * _IslandShoreBounds.zw + _IslandShoreBounds.xy;
    float2 uv = (local - _IslandTerrainBounds.xy) / _IslandTerrainBounds.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return fallback;

    int last = (int)_IslandTerrainLevels.z;
    float2 grid = uv * last;
    int2 cell = min(int2(grid), last - 1);
    float2 f = grid - cell;
    float a = LOAD_TEXTURE2D(_IslandTerrainField, cell).r;
    float b = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(1, 0)).r;
    float c = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(0, 1)).r;
    float d = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(1, 1)).r;
    float plane = a + f.x * (b - a) + f.y * (c - a);
    float twist = d - b - c + a;
    // The conservative envelope covers either terrain triangle diagonal.
    float height = plane + max(min(f.x, f.y) * twist, max(0.0, f.x + f.y - 1.0) * twist);
    return height * _IslandTerrainLevels.y + _IslandTerrainLevels.x;
}

void ClipIslandWater(float3 positionWS, IslandShoreSample shore)
{
    if (shore.coverage <= 0.0) return;
    if (_IslandSolutionReady > .5)
        clip(ShoreState(shore).y - .003);
    clip(positionWS.y - SampleTerrainBed(shore) - .002);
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
    [branch] if (shore.coverage <= 0.0) return color;
    float depth = max(0.0, position.y - shore.bed);
    if (_IslandSolutionReady < .5) return color;
    float4 state = ShoreState(shore);
    float footprint = max(length(dx), length(dy));
    float crest = smoothstep(.02,.30,state.x/max(.10,state.y));
    float noise = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .30 + float2(_Time.y * .11, -_Time.y * .066), dx * .30, dy * .30).r;
    float patches = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .095 + float2(-_Time.y * .022, _Time.y * .038), dx * .095, dy * .095).r;
    float trailing = smoothstep(.44, .92, crest + noise * .38) * lerp(.32, 1.0, smoothstep(.06, .36, patches));
    float breaker = trailing * crest * (1-smoothstep(2,5,depth));
    float edge = max(.23, .18 * footprint);
    float swash = (1.0 - smoothstep(.04, .12 + edge, depth)) * smoothstep(.50, .93, crest + noise * .28);
    float impact = (1.0 - smoothstep(.36, 2.5, shore.distanceToRock))
        * smoothstep(.26, .72, noise + .30 * crest);
    float foam = saturate(max(max(breaker * .66, swash * .72), impact * .84)) * shore.coverage
        * saturate(_CoastSwell.z * 2.3)
        * smoothstep(-.17, .17, view.y);
    float3 foamColor = float3(.79, .88, .83) * (.21 + .79 * daylight);
    return lerp(color, foamColor, foam);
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
