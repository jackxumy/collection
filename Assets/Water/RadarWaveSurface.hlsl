#ifndef RADAR_WAVE_SURFACE_INCLUDED
#define RADAR_WAVE_SURFACE_INCLUDED

#include "Atmosphere.hlsl"
#include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

#define RADAR_SWELL_COUNT 32
#define RADAR_WIND_COUNT 12
static const float RADAR_PI = 3.141592;
static const int ITER_FRAGMENT = 5;
static const float SEA_CHOPPY = 4.0;
static const float2x2 OCTAVE_M = float2x2(1.6, -1.2, 1.2, 1.6);

CBUFFER_START(UnityPerMaterial)
    float4 _SwellWaves[RADAR_SWELL_COUNT];
    float4 _SwellDirections[RADAR_SWELL_COUNT];
    float4 _WindWaves[RADAR_WIND_COUNT];
    float4 _WindDirections[RADAR_WIND_COUNT];
    float4 _WaveSettings; // swell amplitude, propagation XZ, mesh half-size
    float4 _ChopSettings; // amplitude, mean, frequency, speed
    float _HorizonFade;
CBUFFER_END

// Sine-free hash (Dave Hoskins): frac(sin(x)·43758) loses precision at the large coordinates of the
// fine octaves and degenerates into regular stripes/tiles, which read as a repeating texture.
float waveHash(float2 p) {
  float3 p3 = frac(float3(p.xyx) * 0.1031);
  p3 += dot(p3, p3.yzx + 33.33);
  return frac((p3.x + p3.y) * p3.z);
}

float waveNoise(float2 p) {
  float2 i = floor(p);
  float2 f = frac(p);
  float2 u2 = f * f * (3.0 - 2.0 * f);
  float n00 = waveHash(i + float2(0.0, 0.0));
  float n10 = waveHash(i + float2(1.0, 0.0));
  float n01 = waveHash(i + float2(0.0, 1.0));
  float n11 = waveHash(i + float2(1.0, 1.0));
  return -1.0 + 2.0 * lerp(lerp(n00, n10, u2.x), lerp(n01, n11, u2.x), u2.y);
}


float seaOctave(float2 uv, float choppy) {
  uv += waveNoise(uv);
  float2 wv = 1.0 - abs(sin(uv));
  float2 swv = abs(cos(uv));
  wv = lerp(wv, swv, wv);
  return pow(saturate(1.0 - pow(saturate(wv.x * wv.y), 0.65)), choppy);
}

// Gerstner swell at the undisplaced (rest) position: returns (dx, eta, dz) in displayed metres.
// Water particles move on circles: each component shifts the point horizontally by Q·a·cos θ along its
// direction while lifting it by a·sin θ, which bunches points under the crests (sharp trochoid crests,
// broad troughs). Q is chosen so Σ Q·k·a = STEEPNESS < 1, i.e. the surface never loops over itself.
float3 swellGerstner(float2 base) {
  float3 g = 0.0;
  [loop]
  for (int i = 0; i < RADAR_SWELL_COUNT; i++) {
    float4 w = _SwellWaves[i];
    float2 d = _SwellDirections[i].xy;
    float theta = w.y * dot(d, base) - w.z * _Time.y + w.w;
    float q = min(0.55 / (w.y * w.x * RADAR_SWELL_COUNT + 1e-4), 1.0);
    float c = cos(theta);
    g.x += q * w.x * d.x * c;
    g.z += q * w.x * d.y * c;
    g.y += w.x * sin(theta);
  }
  return g;
}

// Short wind-sea Gerstner waves. Unlike the swell, the horizontal orbit radius b = WIND_STEEPNESS/(N·k)
// is set independently of the height, so the particles bunch under each crest into a real cusp while
// the waves stay low — sharpness without simply raising frequency and amplitude.
float3 windGerstner(float2 base) {
  float3 g = 0.0;
  [loop]
  for (int i = 0; i < RADAR_WIND_COUNT; i++) {
    float4 w = _WindWaves[i];
    float2 d = _WindDirections[i].xy;
    float theta = w.y * dot(d, base) - w.z * _Time.y + w.w;
    float b = 0.7 / (RADAR_WIND_COUNT * w.y);
    float c = cos(theta);
    g.x += b * d.x * c;
    g.z += b * d.y * c;
    g.y += w.x * sin(theta);
  }
  return g;
}

// World xz -> wave frame: y along propagation, x across (compressed 0.75 like the original, long crests).
float2 waveFrame(float2 xz) {
  float2 side = float2(_WaveSettings.z, -_WaveSettings.y);
  return float2(dot(xz, side) * 0.75, dot(xz, _WaveSettings.yz));
}

// Second train rotated 23° and scaled 1.31 (irrational-ish ratio), so the two trains never share a
// period along the propagation axis — a shared period is what printed regular stripes in that direction.
static const float2x2 TRAIN_M = float2x2(0.9205, -0.3907, 0.3907, 0.9205) * 1.31;

// Seascape octave pair: two short-crested trains off the mean heading, both advancing.
float octavePair(float2 uv, float freq, float choppy) {
  float s = _ChopSettings.w * _Time.y;
  return seaOctave((uv - float2(0.3, 0.95) * s) * freq, choppy)
       + seaOctave(mul(TRAIN_M, uv - float2(-0.3, 0.95) * s * 0.87) * freq + float2(3.1, 7.7), choppy);
}

// Wave frame plus a smooth non-periodic warp of ~0.8 chop wavelengths that bends the Seascape lattice.
float2 chopFrame(float2 xz) {
  float2 uv = waveFrame(xz);
  // The warp field itself drifts and evolves, so chop grows and decays instead of sliding rigidly.
  float2 q = uv * _ChopSettings.z * 0.17 + _Time.y * float2(0.03, -0.018);
  return uv + float2(waveNoise(q + 7.3), waveNoise(q - 11.9)) * (1.4 / _ChopSettings.z);
}

// Low-frequency patchiness: chop is stronger in some areas than others, as in a real wind sea.
float chopPatch(float2 uv) { return 0.75 + 0.35 * waveNoise(uv * _ChopSettings.z * 0.07 + 3.1 + _Time.y * 0.03); }

// Seascape chop with the original octave ratios, zero-mean.
float chop(float2 xz, int iterations) {
  float freq = _ChopSettings.z;
  float amp = _ChopSettings.x;
  float choppy = SEA_CHOPPY;
  float2 uv = chopFrame(xz);
  float patchiness = chopPatch(uv);
  float h = 0.0;
  [loop]
  for (int i = 0; i < ITER_FRAGMENT; i++) {
    if (i >= iterations) break;
    // Each octave gets its own warp and offset, so octaves are no longer scaled copies of one pattern.
    float2 w = uv * freq * 0.21 + (float)i * float2(17.1, -9.7);
    float2 warped = uv + float2(waveNoise(w), waveNoise(w + float2(41.3, 23.9))) * (0.9 / freq);
    h += octavePair(warped, freq, choppy) * amp;
    uv = mul(OCTAVE_M, uv) + float2(13.7, -4.1) / freq;
    freq *= 1.9;
    amp *= 0.22;
    choppy = lerp(choppy, 1.0, 0.2);
  }
  return (h - _ChopSettings.y) * patchiness;
}

// Chop rides the swell: steeper and higher on its crests, calmer in its troughs.
float chopOnSwell(float swellHeight) { return lerp(0.6, 1.3, smoothstep(-0.8, 1.0, swellHeight / _WaveSettings.x)); }

// Displaced surface point for a rest position: Gerstner swell plus chop riding on it.
float3 seaPosition(float2 base, int iterations) {
  float3 g = swellGerstner(base);
  float3 w = windGerstner(base);
  float ride = chopOnSwell(g.y);
  float h = g.y + (w.y + chop(base, iterations)) * ride;
  return float3(base.x + g.x + w.x, h, base.y + g.z + w.z);
}

static const float3 SEA_DEEP = float3(0.0, 0.035, 0.085);
static const float3 SEA_SCATTER = float3(0.02, 0.16, 0.19);

/**
 * Water shading. The original's large Fresnel floor, wide 600/dist specular and global yellow-green
 * tint made the surface look oily; here: Schlick Fresnel with water F0 = 0.02, deep-blue body colour,
 * blue-green light only through backlit swell crests, and a tight sun glint that widens with distance.
 */
float3 getSeaColor(float3 p, float3 n, float3 l, float3 eye, float3 dist) {
  float cosTheta = saturate(dot(n, -eye));
  float fresnel = min(0.02 + 0.98 * pow(1.0 - cosTheta, 5.0), 0.7);
  float3 transmission;
  float3 reflected = IterationAtmosphereRadiance(_WorldSpaceCameraPos.y,
      reflect(eye, n), _VoxelSunDirection, _VoxelRain, transmission) * 0.8;
  float crest = clamp(p.y / _WaveSettings.x * 0.5 + 0.5, 0.0, 1.0);
  // Body colour: deep blue, lifted a little where the surface faces the sun.
  float3 refracted = SEA_DEEP + SEA_SCATTER * (0.25 + 0.35 * max(dot(n, l), 0.0)) * (0.4 + 0.6 * crest);
  // Subsurface glow through thin crests when looking towards the sun.
  float3 lh = SafeNormalize(float3(l.x, 0.0, l.z) + float3(0.0, 1e-4, 0.0));
  float back = pow(max(dot(SafeNormalize(float3(eye.x, 0.0, eye.z)), lh), 0.0), 3.0);
  refracted += SEA_SCATTER * 1.4 * back * crest * crest * (1.0 - n.y * 0.5);
  // Convert the source water body from display color to the linear HDR scene.
  float3 color = lerp(SRGBToLinear(pow(saturate(refracted), 0.65)), max(0, reflected), fresnel);
  // Sun glint: Blinn-Phong, tight up close and broader/dimmer far away to avoid shimmer.
  float range = length(dist);
  float shininess = lerp(2000.0, 300.0, smoothstep(0.0, _WaveSettings.w * 0.8, range));
  float3 h = SafeNormalize(l - eye);
  float glint = pow(max(dot(n, h), 0.0), shininess) * (shininess + 8.0) / (RADAR_PI * 8.0) * 0.008;
  color += _VoxelSunColor * glint * (0.3 + 0.7 * fresnel / 0.7);
  return color;
}

// Normal from three displaced points around the rest position (horizontal Gerstner motion included).
float3 getNormal(float2 base, float eps) {
  float3 p = seaPosition(base, ITER_FRAGMENT);
  float3 px = seaPosition(base + float2(eps, 0.0), ITER_FRAGMENT);
  float3 pz = seaPosition(base + float2(0.0, eps), ITER_FRAGMENT);
  float3 normal = SafeNormalize(cross(pz - p, px - p));
  return normal * (normal.y < 0.0 ? -1.0 : 1.0);
}

#endif
