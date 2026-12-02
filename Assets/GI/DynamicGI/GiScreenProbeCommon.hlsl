#ifndef COLLECTION_GI_SCREEN_PROBE_COMMON
#define COLLECTION_GI_SCREEN_PROBE_COMMON

// Lumen-style screen probes. A uniform probe sits on a jittered pixel of every tile x tile screen tile; tiles whose
// pixels the uniform probes cannot represent (depth/normal discontinuities) get adaptive probes on half-size
// sub-tiles. Each probe stores 8x8 octahedral radiance (world-space full sphere) and its cosine-convolved
// irradiance as L2 SH.
//
// The includer defines GI_PROBE_HEADER(i), GI_PROBE_SH(i) and GI_ADAPTIVE_INDEX(i) accessors.
//   header[2p]     xyz world position of the probe's surface point, w eye depth (<= 0: no probe)
//   header[2p + 1] xyz surface normal, w asfloat(origin pixel x | y << 16)
//   sh[9p + k]     rgb SH coefficient k with the cosine lobe and 1/PI folded in (evaluates to irradiance / PI)

#define GI_PROBE_OCT 8
#define GI_PROBE_TEXELS 64
#define GI_PROBE_SH_COUNT 9

float4 _GiProbeGrid;      // x, y: uniform probe grid, z: tile size in pixels, w: uniform probe count
float4 _GiProbeAdaptive;  // x, y: sub-tile grid (2x the probe grid), z: adaptive capacity, w: unused
float4 _GiScreenSize;   // width, height, 1/width, 1/height

int4 GiGrid() { return (int4)_GiProbeGrid; }
int4 GiAdaptiveGrid() { return (int4)_GiProbeAdaptive; }

float2 GiSignNotZero(float2 v) { return float2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0); }

float2 GiOctEncode(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 p = n.z >= 0.0 ? n.xy : (1.0 - abs(n.yx)) * GiSignNotZero(n.xy);
    return p * 0.5 + 0.5;
}

float3 GiOctDecode(float2 uv)
{
    float2 p = uv * 2.0 - 1.0;
    float3 n = float3(p, 1.0 - abs(p.x) - abs(p.y));
    if (n.z < 0.0)
        n.xy = (1.0 - abs(p.yx)) * GiSignNotZero(p);
    return normalize(n);
}

float3 GiProbeCellDirection(int cell)
{
    uint c = (uint)cell;
    return GiOctDecode((float2(c % GI_PROBE_OCT, c / GI_PROBE_OCT) + 0.5) / GI_PROBE_OCT);
}

// How well a probe represents a receiver: the probe must lie on (near) the receiver's plane and face the same
// way. Lumen projects the probe onto the pixel's plane and rejects it past a depth-relative distance.
float GiProbeWeight(float4 header, float3 probeNormal, float3 position, float3 normal, float eyeDepth)
{
    if (header.w <= 0.0)
        return 0.0;
    float plane = abs(dot(header.xyz - position, normal));
    float tolerance = 0.02 + eyeDepth * 0.03;
    // Loose normal test: probes store the full sphere, and normal-mapped prepass normals vary per pixel.
    return saturate(1.0 - plane / tolerance) * smoothstep(0.25, 0.7, dot(probeNormal, normal));
}

float GiProbeWeight(int probe, float3 position, float3 normal, float eyeDepth)
{
    return GiProbeWeight(GI_PROBE_HEADER(probe * 2), GI_PROBE_HEADER(probe * 2 + 1).xyz, position, normal, eyeDepth);
}

// Bilinear weights over the four surrounding uniform probes times their plane/normal agreement.
float GiUniformProbeWeights(float2 pixel, float3 position, float3 normal, float eyeDepth, out int4 probes, out float4 weights)
{
    float2 grid = pixel / GiGrid().z - 0.5;
    float2 base = floor(grid);
    float2 f = grid - base;
    float total = 0.0;
    [unroll] for (int i = 0; i < 4; ++i)
    {
        int2 offset = int2(i & 1, i >> 1);
        int2 cell = clamp((int2)base + offset, 0, GiGrid().xy - 1);
        float2 bilinear = lerp(1.0 - f, f, (float2)offset);
        probes[i] = cell.y * GiGrid().x + cell.x;
        weights[i] = bilinear.x * bilinear.y * GiProbeWeight(probes[i], position, normal, eyeDepth);
        total += weights[i];
    }
    return total;
}

void GiShBasis(float3 n, out float basis[GI_PROBE_SH_COUNT])
{
    basis[0] = 0.282095;
    basis[1] = 0.488603 * n.y;
    basis[2] = 0.488603 * n.z;
    basis[3] = 0.488603 * n.x;
    basis[4] = 1.092548 * n.x * n.y;
    basis[5] = 1.092548 * n.y * n.z;
    basis[6] = 0.315392 * (3.0 * n.z * n.z - 1.0);
    basis[7] = 1.092548 * n.x * n.z;
    basis[8] = 0.546274 * (n.x * n.x - n.y * n.y);
}

// Cosine lobe convolution / PI per band (A0 = PI, A1 = 2PI/3, A2 = PI/4).
static const float GiShCosine[GI_PROBE_SH_COUNT] = { 1.0, 2.0 / 3.0, 2.0 / 3.0, 2.0 / 3.0, 0.25, 0.25, 0.25, 0.25, 0.25 };

#ifdef GI_PROBE_SH
float3 GiProbeIrradiance(int probe, float3 normal)
{
    float basis[GI_PROBE_SH_COUNT];
    GiShBasis(normal, basis);
    float3 result = 0.0;
    [unroll] for (int k = 0; k < GI_PROBE_SH_COUNT; ++k)
        result += GI_PROBE_SH(probe * GI_PROBE_SH_COUNT + k).rgb * basis[k];
    return max(0.0, result);
}

// Irradiance / PI at a receiver from the surrounding uniform probes plus the adaptive probe of its sub-tile.
// Returns false when no probe represents the receiver (the caller traces its own rays).
bool GiScreenProbeIrradiance(float2 pixel, float3 position, float3 normal, float eyeDepth, out float3 irradiance)
{
    irradiance = 0.0;
    int4 probes;
    float4 weights;
    float total = GiUniformProbeWeights(pixel, position, normal, eyeDepth, probes, weights);
    float3 sum = 0.0;
    [unroll] for (int i = 0; i < 4; ++i)
        if (weights[i] > 0.0)
            sum += GiProbeIrradiance(probes[i], normal) * weights[i];
    int2 sub = min((int2)(pixel / (float)max(1u, (uint)GiGrid().z >> 1)), GiAdaptiveGrid().xy - 1);
    int adaptive = GI_ADAPTIVE_INDEX(sub.y * GiAdaptiveGrid().x + sub.x);
    if (adaptive >= 0)
    {
        float w = GiProbeWeight(adaptive, position, normal, eyeDepth);
        // Adaptive probes exist exactly where the uniform ones failed: let them dominate there.
        w *= 2.0;
        sum += GiProbeIrradiance(adaptive, normal) * w;
        total += w;
    }
    if (total < 0.05)
        return false;
    irradiance = sum / total;
    return true;
}
#endif
#endif
