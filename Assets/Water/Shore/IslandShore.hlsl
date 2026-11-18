#ifndef ISLAND_SHORE_INCLUDED
#define ISLAND_SHORE_INCLUDED

TEXTURE2D(_IslandShoreField);
SAMPLER(sampler_IslandShoreField);
TEXTURE2D(_IslandCaustics);
SAMPLER(sampler_IslandCaustics);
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
};

IslandShoreSample SampleIslandShore(float3 positionWS)
{
    IslandShoreSample shore = (IslandShoreSample)0;
    [branch] if (_IslandShoreBounds.z <= 0.0) return shore;
    float2 local = mul(_WorldToIslandShore, float4(positionWS, 1.0)).xz;
    float2 uv = (local - _IslandShoreBounds.xy) / _IslandShoreBounds.zw;
    [branch] if (any(uv <= 0.0) || any(uv >= 1.0)) return shore;
    float4 heights = SAMPLE_TEXTURE2D_LOD(_IslandShoreField, sampler_IslandShoreField, uv, 0);
    shore.bed = heights.x * _IslandShoreLevels.y + _IslandShoreLevels.x;
    // Use the opaque rock's actual depth where its surface is visible. This
    // sampled conservative height also rejects waves inside a solid reef.
    int2 cell = int2(uv * _IslandShoreLevels.w);
    shore.rock = LOAD_TEXTURE2D(_IslandShoreField, cell).y * _IslandShoreLevels.y + _IslandShoreLevels.x;
    shore.distanceToLand = heights.z;
    shore.distanceToRock = heights.w;
    float2 border = min(uv, 1.0 - uv) * _IslandShoreBounds.zw;
    shore.coverage = smoothstep(0.0, 6.0, min(border.x, border.y));
    return shore;
}

float ShoreBreakerPhase(IslandShoreSample shore, float2 pos)
{
    float distance = max(0.0, shore.distanceToLand);
    // Continue the selected offshore Gerstner phase. Its shoreward phase
    // advance compresses the crests in shallow water and vanishes offshore.
    float compression = 4.6 * exp(-distance * .14);
    return dot(_CoastSwellVector.xy, pos) - _CoastSwell.x * _Time.y + _CoastSwell.y + compression;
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

struct ShoreBreaker
{
    float phase;
    float amplitude;
    float orbit;
    float lean;
    float breaking;
};

ShoreBreaker EvaluateShoreBreaker(IslandShoreSample shore, float2 xz)
{
    float depth = max(.14, _IslandShoreLevels.z - shore.bed);
    float kDeep = max(.016, length(_CoastSwellVector.xy));
    // Approximate the dispersion relation in finite depth. It approaches
    // omega/sqrt(g*h) in shallow water and the offshore k in deep water.
    float k = kDeep / sqrt(max(.025, tanh(kDeep * depth)));
    float kh = min(8.0, k * depth);
    float groupRatio = (kDeep / k) * (1.0 + 2.0 * kh / max(.01, sinh(2.0 * kh)));
    float incoming = ShoreIncomingHeight(xz);
    float height = incoming * clamp(rsqrt(max(.08, groupRatio)), .9, 1.65);
    float limit = .78 * depth;
    float amplitude = .5 * min(height, limit);
    float orbit = amplitude / max(.055, tanh(kh));
    float excess = height / limit;
    // As the crest's orbital speed approaches crest speed (k * orbit),
    // the face steepens. Limit the orbit before the surface folds.
    float nonlinear = smoothstep(.52, 1.14, excess) * smoothstep(.20, .95, height);
    orbit *= 1.0 + nonlinear * 1.22;
    float phaseRate = max(k, kDeep + .70 * exp(-max(0.0, shore.distanceToLand) * .14));
    ShoreBreaker wave;
    wave.phase = ShoreBreakerPhase(shore, xz);
    wave.amplitude = amplitude;
    wave.orbit = min(orbit, .75 / phaseRate);
    wave.lean = min(amplitude * .58, .16 / phaseRate) * nonlinear;
    wave.breaking = smoothstep(.83, 1.18, excess) * smoothstep(.25, .85, incoming) *
        smoothstep(.15, .65, depth) * smoothstep(.32, .71, k * orbit);
    return wave;
}

float IslandShoalWeight(IslandShoreSample shore)
{
    float depth = _IslandShoreLevels.z - shore.bed;
    return shore.coverage * smoothstep(.001, .12, _CoastSwell.z) * (1.0 - smoothstep(.8, 12.0, depth)) *
        smoothstep(-7.0, -1.0, shore.distanceToLand);
}

float ShoreRunup(IslandShoreSample shore, float2 xz)
{
    float crest = smoothstep(-.2, 1.0, sin(ShoreBreakerPhase(shore, xz)));
    return min(.7, .24 * ShoreIncomingHeight(xz)) * crest -
        .077 * max(0.0, -shore.distanceToLand);
}

float2 ShoreTravelDirection(IslandShoreSample shore, float2 xz)
{
    float3 at = float3(xz.x, _IslandShoreLevels.z, xz.y);
    float2 samples = float2(
        SampleIslandShore(at + float3(.62, 0.0, 0.0)).distanceToLand,
        SampleIslandShore(at + float3(0.0, 0.0, .62)).distanceToLand);
    float2 outward = (samples - shore.distanceToLand) / .62;
    // Advance the phase along the downhill distance field and use that
    // phase gradient for the horizontal component of the bent orbit.
    float advance = .644 * exp(-max(0.0, shore.distanceToLand) * .14);
    float2 gradient = _CoastSwellVector.xy - outward * advance;
    return dot(gradient, gradient) > 1e-6 ? normalize(gradient) : _CoastSwellVector.zw;
}

float3 IslandWaveOffset(IslandShoreSample shore, float2 xz, float displacementWeight)
{
    float depth = _IslandShoreLevels.z - shore.bed;
    ShoreBreaker wave = EvaluateShoreBreaker(shore, xz);
    float sine, cosine;
    sincos(wave.phase, sine, cosine);
    float crest = saturate(sine);
    float orbit = wave.orbit * cosine + wave.lean * crest * crest;
    float wet = smoothstep(.05, .82, depth);
    float2 direction = _CoastSwellVector.zw;
    if (wet > 0.0 && shore.coverage > .1)
        direction = ShoreTravelDirection(shore, xz);
    float2 horizontal = direction * orbit * wet;
    float vertical = lerp(ShoreRunup(shore, xz), wave.amplitude * sine, wet);
    return float3(horizontal.x, vertical, horizontal.y) * lerp(.72, 1.0, displacementWeight);
}

void ShapeIslandWave(float3 rest, float displacementWeight, inout float3 position)
{
    IslandShoreSample shore = SampleIslandShore(rest);
    float shoal = IslandShoalWeight(shore);
    [branch] if (shoal <= 0.0) return;
    position = lerp(position, rest + IslandWaveOffset(shore, rest.xz, displacementWeight), shoal);
}

float3 IslandWavePoint(float2 xz, float displacementWeight)
{
    float3 at = float3(xz.x, _IslandShoreLevels.z, xz.y);
    return at + IslandWaveOffset(SampleIslandShore(at), xz, displacementWeight);
}

float3 IslandWaveNormal(float2 xz, float displacementWeight, float pixelWidth)
{
    // Re-evaluate the continuous height at the fragment. Derivatives of the
    // mesh positions only describe each rasterized triangle's flat plane.
    float stepSize = clamp(pixelWidth * .5, .38, 1.1);
    float2 x = float2(stepSize, 0.0);
    float2 z = x.yx;
    float3 dx = IslandWavePoint(xz + x, displacementWeight) - IslandWavePoint(xz - x, displacementWeight);
    float3 dz = IslandWavePoint(xz + z, displacementWeight) - IslandWavePoint(xz - z, displacementWeight);
    float3 normal = SafeNormalize(cross(dz, dx));
    return normal.y < 0.0 ? -normal : normal;
}

void ClipIslandWater(float3 positionWS, IslandShoreSample shore)
{
    [branch] if (shore.coverage > 0.0)
    {
        clip(positionWS.y - max(shore.bed + .008, shore.rock + .025));
        if (shore.bed >= _IslandShoreLevels.z)
        {
            float runup = ShoreRunup(shore, positionWS.xz);
            clip(_IslandShoreLevels.z + runup - shore.bed - .008);
        }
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
    float3 downwelling, IslandShoreSample shore)
{
    [branch] if (shore.coverage <= 0.0 || view.y <= 0.0) return openBody;
    float depth = max(0.0, position.y - shore.bed);
    float bottomWeight = exp(-depth * (.22 + .16 / max(view.y, .21))) * shore.coverage;
    float3 shelf = lerp(float3(.06, .25, .25), float3(.31, .42, .30), exp(-depth * .52));
    float caustic = IslandCausticPattern(float3(position.x, shore.bed, position.z), sun);
    shelf += float3(.20, .24, .12) * caustic * exp(-depth * .34) * saturate(sun.y);
    return lerp(openBody, shelf * downwelling, bottomWeight);
}

float3 ShadeIslandFoam(float3 color, float3 position, float2 rest, float3 view, float daylight, IslandShoreSample shore)
{
    [branch] if (shore.coverage <= 0.0) return color;
    float depth = max(0.0, position.y - shore.bed);
    ShoreBreaker wave = EvaluateShoreBreaker(SampleIslandShore(float3(rest.x, _IslandShoreLevels.z, rest.y)), rest);
    float crest = pow(saturate(.5 + .5 * sin(wave.phase + .27)), 3.0);
    float noise = SAMPLE_TEXTURE2D(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .38 + float2(_Time.y * .11, -_Time.y * .066)).r;
    float patches = SAMPLE_TEXTURE2D(_IslandCaustics, sampler_IslandCaustics,
        position.xz * .095 + float2(-_Time.y * .022, _Time.y * .038)).r;
    float trailing = smoothstep(.44, .92, crest + noise * .38) * lerp(.32, 1.0, smoothstep(.06, .36, patches));
    float breaker = trailing * wave.breaking
        * smoothstep(-3.1, -.5, shore.distanceToLand);
    float swash = (1.0 - smoothstep(.03, .30, depth)) * smoothstep(.61, .92, crest + noise * .34);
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
