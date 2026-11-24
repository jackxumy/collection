#ifndef ISLAND_SHORE_INCLUDED
#define ISLAND_SHORE_INCLUDED

TEXTURE2D(_IslandShoreField);
SAMPLER(sampler_IslandShoreField);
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
float4 _CoastSwell; // angular frequency, seed phase, sea height scale
float4 _CoastSwellVector; // wave vector and unit travel direction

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
            float4 heights = SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv, 0);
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

float2 ShoreInwardNormal(float2 uv)
{
    float2 stepUV = 2.0 / _IslandShoreBounds.zw;
    float2 x = float2(stepUV.x, 0.0);
    float2 z = float2(0.0, stepUV.y);
    float2 gradient = float2(
        SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv + x, 0).z -
        SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv - x, 0).z,
        SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv + z, 0).z -
        SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv - z, 0).z);
    float2 worldGradient = mul(float3(gradient.x, 0.0, gradient.y), (float3x3)_WorldToIslandShore).xz;
    return dot(worldGradient, worldGradient) > 1e-6 ? -normalize(worldGradient) : _CoastSwellVector.zw;
}

struct ShorePropagation
{
    float phase;
    float2 direction;
    float waveNumber;
    float shoaling;
    float swashPhase;
    float2 shoreline;
};

ShorePropagation EvaluateShorePropagation(IslandShoreSample shore, float2 xz)
{
    const float gravity = 9.81;
    float2 offshore = _CoastSwellVector.xy;
    float kDeep = length(offshore);
    ShorePropagation wave;
    wave.phase = dot(offshore, xz) - _CoastSwell.x * _Time.y + _CoastSwell.y;
    wave.direction = _CoastSwellVector.zw;
    wave.waveNumber = max(.001, kDeep);
    wave.shoaling = 1.0;
    wave.swashPhase = wave.phase;
    wave.shoreline = xz;
    if (shore.coverage <= 0.0 || kDeep <= .001) return wave;

    // Linear shallow water gives c = sqrt(g*h). Integrate the shore-normal
    // slowness over a regularized shelf profile in signed-distance space.
    // This phase is single-valued across headlands and bathymetry steps:
    // the local slope and locally normalized direction never enter its value.
    float range = clamp(.95 / kDeep, 6.0, 18.0);
    float distance = clamp(shore.distanceToLand, 0.0, range);
    const float shelfSlope = .16;
    const float depthFloorDistance = 1.0;
    float scale = sqrt(kDeep / shelfSlope);
    float root = sqrt(distance + depthFloorDistance);
    float edge = sqrt(range + depthFloorDistance);
    // Equivalent to integrating a sqrt(g*h) shelf with a zero-slope
    // phase correction at the offshore boundary.
    float2 inward = ShoreInwardNormal(shore.uv);
    wave.shoreline += inward * clamp(shore.distanceToLand, -3.0, 3.0);
    wave.swashPhase += dot(offshore, wave.shoreline - xz) + scale * (edge - 1.0) * (edge - 1.0) / edge;
    wave.phase += scale * (edge - root) * (edge - root) / edge;
    float correction = scale * (rcp(root) - rcp(edge));
    float2 waveVector = offshore + inward * correction;
    wave.waveNumber = max(kDeep, length(waveVector));
    wave.direction = waveVector * rsqrt(max(dot(waveVector, waveVector), 1e-6));

    // Actual bathymetry controls shoaling and breaking. A depth floor keeps
    // the linear solution bounded at the wet/dry boundary.
    float depth = max(.16, _IslandShoreLevels.z - shore.bed);
    float shallowBlend = 1.0 - smoothstep(.4, clamp(1.0 / kDeep, .8, 12.0), depth);
    float shallowSpeed = sqrt(gravity * depth);
    float offshoreGroupSpeed = .5 * sqrt(gravity / kDeep);
    wave.shoaling = lerp(1.0, clamp(sqrt(offshoreGroupSpeed / shallowSpeed), .8, 1.55), shallowBlend);
    return wave;
}

float ShoreIncomingHeight(float2 xz)
{
    // Use the same transverse group phase as the offshore Gerstner swell.
    float2 k = _CoastSwellVector.xy;
    float2 across = float2(-k.y, k.x);
    float group = sin(dot(across * .65 + k * .10, xz) + _CoastSwell.y * 2.37 - _CoastSwell.x * _Time.y * .05);
    group = .5 + .5 * group;
    return max(0.0, 2.0 * _CoastSwell.z - .002) * lerp(.55, 1.34, group * group);
}

float IslandSwashHeight(IslandShoreSample shore, ShorePropagation wave)
{
    // Wet and dry points on a shore-normal transect share one signed
    // driving level, so the bank drops with the water below it.
    if (_IslandSolutionReady > .5)
    {
        // Extend the last wet wave up the bank for the sub-grid swash strip.
        float2 inward = ShoreInwardNormal(shore.uv);
        float2 offset = inward * min(0.0, shore.distanceToLand - 2.0);
        float2 localOffset = mul((float3x3)_WorldToIslandShore,float3(offset.x,0,offset.y)).xz;
        return clamp(SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_IslandShoreField,
            shore.uv + localOffset / _IslandShoreBounds.zw,0).r,-.45,.45)
            * smoothstep(-3.0,-.25,shore.distanceToLand);
    }
    float amplitude = min(.45, .18 * ShoreIncomingHeight(wave.shoreline));
    return amplitude * sin(wave.swashPhase) * smoothstep(-3.0, -.25, shore.distanceToLand);
}

struct ShoreBreaker
{
    float phase;
    float waveNumber;
    float amplitude;
    float breaking;
    float swash;
};

ShoreBreaker EvaluateShoreBreaker(IslandShoreSample shore, float2 xz)
{
    float depth = max(.16, _IslandShoreLevels.z - shore.bed);
    ShorePropagation propagation = EvaluateShorePropagation(shore, xz);
    float incoming = ShoreIncomingHeight(xz);
    float height = incoming * propagation.shoaling;
    float limit = .78 * depth;
    ShoreBreaker wave;
    wave.phase = propagation.phase;
    wave.waveNumber = propagation.waveNumber;
    wave.amplitude = .5 * min(height, limit);
    wave.breaking = smoothstep(.72, 1.22, height / limit) * smoothstep(.15, .7, incoming) *
        smoothstep(.12, .5, depth) * (1.0 - smoothstep(2.0, 5.0, depth));
    wave.swash = IslandSwashHeight(shore, propagation);
    return wave;
}

float ShoreWaveResolution(float waveNumber, float footprint)
{
    return 1.0 - smoothstep(.8, 2.6, waveNumber * footprint);
}

float IslandShoalWeight(IslandShoreSample shore)
{
    float depth = _IslandShoreLevels.z - shore.bed;
    return shore.coverage * smoothstep(.001, .12, _CoastSwell.z) * (1.0 - smoothstep(.8, 12.0, depth)) *
        smoothstep(-7.0, -1.0, shore.distanceToLand);
}

float IslandWaveHeight(IslandShoreSample shore, float2 xz, float footprint)
{
    float depth = _IslandShoreLevels.z - shore.bed;
    if (_IslandSolutionReady > .5 && depth >= .20)
        return SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_IslandShoreField,shore.uv,0).r;
    ShoreBreaker wave = EvaluateShoreBreaker(shore, xz);
    float resolved = ShoreWaveResolution(wave.waveNumber, footprint);
    // The rising bed itself limits runup. A steep bank naturally wets
    // over a much shorter distance than a gently sloping beach.
    if (_IslandSolutionReady > .5 && depth > .0)
        return lerp(wave.swash,SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_IslandShoreField,shore.uv,0).r,
            smoothstep(0,.20,depth));
    return lerp(wave.swash, wave.amplitude * sin(wave.phase), smoothstep(.15, .85, depth)) * resolved;
}

void ShapeIslandWave(float3 rest, IslandShoreSample shore, float footprint, inout float3 position)
{
    float shoal = IslandShoalWeight(shore);
    [branch] if (shoal <= 0.0) return;
    float depth = max(0.0, _IslandShoreLevels.z - shore.bed);
    float offshoreDetail = clamp(position.y - rest.y, -.28 * depth, .28 * depth) *
        (.27 * smoothstep(.2, .8, depth));
    float height = IslandWaveHeight(shore, rest.xz, footprint) + offshoreDetail;
    // A single-valued heightfield near shore avoids crossing triangles as
    // the wave direction changes across headlands or steep bed features.
    position.xz = lerp(position.xz, rest.xz, shoal);
    position.y = lerp(position.y, rest.y + height, shoal);
}

float IslandShoreHeightAt(float2 xz, float footprint)
{
    IslandShoreSample shore = SampleIslandShore(float3(xz.x, _IslandShoreLevels.z, xz.y));
    float shoal = IslandShoalWeight(shore);
    return shoal > 0.0 ? IslandWaveHeight(shore, xz, footprint) * shoal : 0.0;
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

float2 SampleTerrainBoundary(IslandShoreSample shore)
{
    float2 fallback = shore.bed.xx;
    if (_IslandTerrainBounds.z <= 0.0) return fallback;
    float2 local = shore.uv * _IslandShoreBounds.zw + _IslandShoreBounds.xy;
    float2 uv = (local - _IslandTerrainBounds.xy) / _IslandTerrainBounds.zw;
    if (any(uv < 0.0) || any(uv > 1.0)) return fallback;

    int last = (int)_IslandTerrainLevels.z;
    float2 grid = uv * last;
    int2 cell = min(int2(grid), last - 1);
    float2 f = grid - cell;
    float2 a = LOAD_TEXTURE2D(_IslandTerrainField, cell).rg;
    float2 b = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(1, 0)).rg;
    float2 c = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(0, 1)).rg;
    float2 d = LOAD_TEXTURE2D(_IslandTerrainField, cell + int2(1, 1)).rg;
    float2 plane = a + f.x * (b - a) + f.y * (c - a);
    float2 twist = d - b - c + a;
    // The conservative envelope covers either terrain triangle diagonal.
    float2 height = plane + max(min(f.x, f.y) * twist, max(0.0, f.x + f.y - 1.0) * twist);
    return height * _IslandTerrainLevels.y + _IslandTerrainLevels.x;
}

float ShoreVisibleLevel(float surface, float2 xz, IslandShoreSample shore, float spill)
{
    float seaLevel = _IslandShoreLevels.z;
    float swashWeight = smoothstep(seaLevel - .25, seaLevel - .03, spill);
    float visibleLevel = surface;
    [branch] if (swashWeight > 0.0)
    {
        ShorePropagation wave = EvaluateShorePropagation(shore, xz);
        float swashLevel = seaLevel + IslandSwashHeight(shore, wave);
        visibleLevel = lerp(surface, min(surface, swashLevel), swashWeight);
    }
    return visibleLevel;
}

void ClipIslandWater(float3 positionWS, IslandShoreSample shore)
{
    if (shore.coverage > 0.0)
    {
        float2 boundary = SampleTerrainBoundary(shore);
        float waterLevel = ShoreVisibleLevel(positionWS.y, positionWS.xz, shore, boundary.y);
        // Require a continuous route to the sea at the current surface height.
        // Opaque reef geometry still supplies its own depth.
        clip(waterLevel - max(boundary.x, boundary.y) - .025);
    }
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
    ShoreBreaker wave = EvaluateShoreBreaker(shore, position.xz);
    float footprint = max(length(dx), length(dy));
    float crestWeight = ShoreWaveResolution(wave.waveNumber * 2.0, footprint);
    float crest = pow(saturate(.5 + .5 * sin(wave.phase + .27)), 3.0);
    if (_IslandSolutionReady > .5 && depth > .15)
        crest = smoothstep(0, max(.025,wave.amplitude*.85), SAMPLE_TEXTURE2D_LOD(_IslandSolution,sampler_IslandShoreField,shore.uv,0).r);
    crest = lerp(.3125, crest, crestWeight);
    float noise = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .30 + float2(_Time.y * .11, -_Time.y * .066), dx * .30, dy * .30).r;
    float patches = SAMPLE_TEXTURE2D_GRAD(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .095 + float2(-_Time.y * .022, _Time.y * .038), dx * .095, dy * .095).r;
    float trailing = smoothstep(.44, .92, crest + noise * .38) * lerp(.32, 1.0, smoothstep(.06, .36, patches));
    float breaker = trailing * wave.breaking
        * smoothstep(-3.1, -.5, shore.distanceToLand);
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
