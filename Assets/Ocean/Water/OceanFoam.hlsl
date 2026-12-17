#ifndef OCEAN_FOAM_INCLUDED
#define OCEAN_FOAM_INCLUDED

TEXTURE2D(_OceanFoamTexture);
SAMPLER(sampler_OceanFoamTexture); // repeat, trilinear, anisotropic
float4 _OceanWindDirection;

#define OCEAN_FOAM_TEXELS 512.0

struct OceanFoam
{
    float coverage;  // opaque surface foam
    float thickness; // 0 thin lace .. 1 thick fresh white water
    float3 normal;   // relief of the foam mat
    float bubbles;   // bubble rims that catch the sun
    float aeration;  // bubble cloud just under the surface
};

struct FoamDetailSample
{
    float density;
    float2 gradient; // relief slope per metre of density
    float bubbles;
    float footprint; // texels of the finer layer covered by one pixel
};

FoamDetailSample SampleFoamDetail(float2 p, float2 dpdx, float2 dpdy, float blur)
{
    // Coarse layer stretched downwind: aged foam is drawn out into streaks.
    float2 wind = dot(_OceanWindDirection.xy, _OceanWindDirection.xy) > 1e-4
        ? normalize(_OceanWindDirection.xy) : float2(0.0, 1.0);
    float2x2 frameA = float2x2(wind.x, wind.y, -wind.y, wind.x);
    float2 scaleA = float2(1.0 / 9.5, 1.0 / 5.2);
    float2x2 frameB = float2x2(-0.4226, -0.9063, 0.9063, -0.4226);
    float scaleB = 1.0 / 2.15;

    float2 uvA = mul(frameA, p) * scaleA;
    float2 uvB = mul(frameB, p) * scaleB + float2(0.37, 0.71);
    float4 a = SAMPLE_TEXTURE2D_GRAD(_OceanFoamTexture, sampler_OceanFoamTexture, uvA,
        mul(frameA, dpdx) * scaleA * blur, mul(frameA, dpdy) * scaleA * blur);
    float4 b = SAMPLE_TEXTURE2D_GRAD(_OceanFoamTexture, sampler_OceanFoamTexture, uvB,
        mul(frameB, dpdx) * scaleB * blur, mul(frameB, dpdy) * scaleB * blur);

    FoamDetailSample detail;
    // Large clumps carry finer bubble webs between them.
    detail.density = 0.56 * a.r + 0.44 * b.r;
    float2 gradientA = mul(transpose(frameA), a.ba * scaleA) * OCEAN_FOAM_TEXELS;
    float2 gradientB = mul(transpose(frameB), b.ba * scaleB) * OCEAN_FOAM_TEXELS;
    detail.gradient = 0.56 * gradientA + 0.44 * gradientB;
    detail.bubbles = b.g;
    detail.footprint = max(length(dpdx), length(dpdy)) * scaleB * OCEAN_FOAM_TEXELS * blur;
    return detail;
}

// Coverage of a foam amount over the detail texture. Beyond the resolved
// detail the coverage approaches its statistical mean.
float FoamCoverage(float density, float amount, float footprint)
{
    // Even the densest white water keeps a few holes, so a saturated
    // surf zone never turns into a flat sheet. The curve follows the
    // measured density histogram: amounts 0.05/0.2/0.5/1 cover about
    // 5/15/45/95 percent of the surface.
    float shaped = pow(saturate(amount), 0.7);
    float threshold = lerp(0.95, 0.12, shaped);
    // A wide, asymmetric edge: the mat thins into translucent wisps instead
    // of ending in a cut-out outline.
    float feather = 0.05 + 0.20 * saturate(footprint / 32.0);
    float detail = smoothstep(threshold - feather, threshold + 2.5 * feather, density);
    detail *= detail * (3.0 - 2.0 * detail);
    // Thin remnants contain isolated bubbles. Don't turn their unresolved
    // texture into a continuous bright veil when switching to the mean.
    float mean = 0.95 * pow(saturate(amount), 0.85) * smoothstep(.015,.26,amount);
    // Mipmapping keeps the large clumps (about 70 texels across) long after the
    // single bubbles are averaged away. Fall back to the mean only beyond them.
    return lerp(detail, mean, smoothstep(10.0, 46.0, footprint));
}

// Surf-zone foam amount and the texture offset transported with it.
float4 SampleSurfFoam(float2 world)
{
    if (_IslandSolutionReady < 0.5) return 0;
    float2 uv = IslandSimulationUV(world);
    float radius = length(uv - 0.5);
    if (radius >= 0.49) return 0;
    float4 foam = SAMPLE_TEXTURE2D_LOD(_IslandFoam, sampler_Island_Linear_Clamp, uv, 0);
    return foam * (1.0 - smoothstep(0.43, 0.49, radius));
}

OceanFoam EvaluateOceanFoam(float3 position, float3 view, float3 surfaceNormal, IslandShoreSample shore,
    float2 waterDx, float2 waterDy)
{
    OceanFoam foam = (OceanFoam)0;
    foam.normal = surfaceNormal;
    [branch] if (_OceanFoamSettings.x >= 0.5)
    {
        float4 surf = SampleSurfFoam(position.xz);
        float interactionFoam = SampleShoreWater(position.xz).y;
        float2 amount = (surf.xy + interactionFoam * float2(1.6, 1.0)) * shore.coverage;
        float2 uv = position.xz + surf.zw;
        [branch] if (max(amount.x, amount.y) > 0.01)
        {
            // Advect the pattern, not the coverage filter. The offset field has
            // discontinuous derivatives at the boundaries of the simulation cells.
            FoamDetailSample detail = SampleFoamDetail(uv, waterDx, waterDy, 1.0);
            // Fresh foam is already part of the total. Keep the impact bright
            // without counting it twice and filling every gap between bubbles.
            float load = max(amount.x,amount.y);
            float coverageAmount = 1.08*load / (1.0 + .55*load);
            foam.coverage = FoamCoverage(detail.density, coverageAmount, detail.footprint);
            foam.bubbles = detail.bubbles;
            foam.thickness = saturate(0.9 * amount.y);
            float relief = lerp(0.010, 0.022, foam.thickness) * (1.0 - smoothstep(8.0, 40.0, detail.footprint));
            foam.normal = SafeNormalize(surfaceNormal - float3(detail.gradient.x, 0.0, detail.gradient.y) * relief);

            float2 below = view.xz / max(view.y, 0.25) * 0.22;
            FoamDetailSample cloud = SampleFoamDetail(uv - below, waterDx, waterDy, 6.0);
            foam.aeration = foam.thickness * smoothstep(0.15, 0.75, cloud.density + 0.25 * foam.thickness);
        }
    }
    return foam;
}

// Foam is a dense cluster of bubbles: light scatters many times inside it, so it
// shades like a bright, soft, slightly translucent volume rather than a mirror.
float3 ShadeFoam(OceanFoam foam, float3 view, float3 light, float3 sunIrradiance, float3 skyAmbient,
    float3 waterTint)
{
    float3 albedo = float3(0.86, 0.90, 0.90);
    float nDotL = dot(foam.normal, light);
    // Multiple scattering wraps sunlight around each clump.
    float wrap = saturate((nDotL + 0.5) / 1.5);
    // Thin lace transmits sunlight from behind; thick white water does not.
    float through = pow(saturate(dot(-view, light)), 3.0) * (1.0 - 0.65 * foam.thickness);
    // Crevices between the clumps receive less sky.
    float occlusion = lerp(0.78, 1.0, saturate(foam.normal.y * 1.2 - 0.1)) * lerp(1.0, 0.9, foam.thickness);
    // Same convention as URP's Lambert on the neighbouring sand (no 1/pi),
    // so the foam reads as the brightest diffuse surface in the scene.
    float3 sun = sunIrradiance * (wrap * lerp(1.0, 0.88, foam.thickness) + 0.55 * through);
    float3 radiance = albedo * (skyAmbient * occlusion + sun);
    // The thinnest film takes on the colour of the water beneath it.
    float body = max(foam.coverage * foam.coverage, foam.thickness);
    radiance *= lerp(waterTint * 0.8, 1.0, 0.35 + 0.65 * body);
    // Tiny bubble caps reflect the sun as sparkles.
    float3 mirror = reflect(-view, foam.normal);
    float sparkle = pow(saturate(dot(mirror, light)), 220.0) * foam.bubbles * 6.0;
    return radiance + sunIrradiance * sparkle;
}

#endif
