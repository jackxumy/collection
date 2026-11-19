Shader "Water"
{
    Properties
    {
        [Toggle] _HorizonFade ("Blend into sky at horizon", Float) = 1
        _Roughness ("Reflection roughness", Range(0.08, 0.65)) = 0.18
        _ScatterColor ("Water scatter albedo (linear RGB)", Vector) = (0.034, 0.076, 0.109, 0)
        _CapillaryStrength ("Capillary ripples (smallest waves)", Range(0, 1)) = 0.45
        _SharpCrestStrength ("Sharp crest strength (selected waves)", Range(0, 2)) = 1.65
        _SubsurfaceStrength ("Crest subsurface scattering", Range(0, 12)) = 0.85
        _HazeDensity ("Marine haze extinction (1/km)", Range(0, 1)) = 0.035
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Cull Off
        ZWrite On

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Shore/IslandShore.hlsl"
        #include "Shore/Interactions/ShoreInteraction.hlsl"
        #include "WaterSurface.hlsl"

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 positionWS : TEXCOORD0;
            float2 restXZ : TEXCOORD1;
            float2 skirtXZ : TEXCOORD2;
            float shoreSpacing : TEXCOORD3;
        };

        Varyings Vert(float3 positionOS : POSITION, float2 gridSample : TEXCOORD0)
        {
            Varyings output;
            float3 rest = TransformObjectToWorld(positionOS);
            float2 center = TransformObjectToWorld(float3(0, 0, 0)).xz;
            // Displacement (Gerstner swell + FFT wind sea) fades out before the grid edge so the
            // grid joins the flat far skirt without cracks. Far waves are still shaded per pixel.
            float halfSize = _WaveSettings.z;
            float weight = 1.0 - smoothstep(halfSize * 0.6, halfSize * 0.95, distance(rest.xz, center));
            float shoreSpacing = gridSample.x > 0.0 ? gridSample.x : halfSize;
            float3 position = rest;
            [branch] if (weight > 0.0)
            {
                float3 displaced = rest;
                displaceSea(displaced, max(gridSample.x, 0.01));
                position = lerp(rest, displaced, weight);
            }
            ShapeIslandWave(rest, SampleIslandShore(rest), shoreSpacing, position);
            position.y += SampleShoreWater(position.xz).x * (1.0 - smoothstep(.15, .42, shoreSpacing));
            output.positionWS = position;
            output.restXZ = rest.xz;
            output.skirtXZ = positionOS.xz;
            output.shoreSpacing = shoreSpacing;
            output.positionCS = TransformWorldToHClip(position);
            return output;
        }
        ENDHLSL

        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag

            half4 Frag(Varyings input) : SV_Target
            {
                float3 cameraPosition = GetCameraPositionWS();
                float3 toPixel = input.positionWS - cameraPosition;
                float distanceToEye = max(length(toPixel), 1e-4);
                float3 eye = toPixel / distanceToEye;
                float2 rest = input.restXZ;
                float pixelWidth = max(length(ddx(rest)), length(ddy(rest)));
                float2 foamDx = ddx(input.positionWS.xz);
                float2 foamDy = ddy(input.positionWS.xz);
                IslandShoreSample shore = SampleIslandShore(input.positionWS);
                ClipIslandWater(input.positionWS, shore);

                bool joinSky = OceanHorizonRay(eye, cameraPosition.y);
                float fade = 0.0;
                if (joinSky)
                {
                    // Radial distances reach the shared background before either
                    // boundary without tracing the square skirt into the image.
                    float skirtExtent = length(input.skirtXZ) / _WaveSettings.w;
                    float clipExtent = distanceToEye * _ProjectionParams.w;
                    // Keep the final join when the optional broad fade is off.
                    float start = lerp(0.85, 0.65, _HorizonFade);
                    fade = smoothstep(start, 0.95, max(skirtExtent, clipExtent));
                    [branch] if (fade >= 1.0)
                        return half4(DistantOceanRadiance(eye, cameraPosition.y), 1.0);
                }

                SeaSample sea = evaluateSeaPixel(rest, eye, pixelWidth);
                float shoaling = IslandShoalWeight(shore);
                [branch] if (shoaling > 0.0)
                {
                    float3 shapedNormal = IslandWaveNormal(rest, max(input.shoreSpacing, pixelWidth));
                    sea.normal = SafeNormalize(lerp(sea.normal, shapedNormal, shoaling * .85));
                    sea.reflectionNormal = SafeNormalize(lerp(sea.reflectionNormal, shapedNormal, shoaling * .65));
                }
                float interactionFoam = SampleShoreWater(input.positionWS.xz).y;
                float2 rippleSlope = 0.0;
                float2 interactionUV = (input.positionWS.xz - _ShoreInteractionBounds.xy) * _ShoreInteractionBounds.zw;
                bool interacts = _ShoreInteractionBounds.z > 0.0 && all(abs(interactionUV - .5) < .5);
                [branch] if (interacts)
                {
                    rippleSlope = ShoreRippleSlope(input.positionWS.xz, pixelWidth);
                    float3 rippleNormal = float3(rippleSlope.x, 0.0, rippleSlope.y) * 1.55;
                    sea.normal = SafeNormalize(sea.normal - rippleNormal);
                    sea.reflectionNormal = SafeNormalize(sea.reflectionNormal - rippleNormal);
                }
                float3 light = _VoxelDaylight > 0.03
                    ? SkyApparentSunDirection(_VoxelSunDirection, GetCameraPositionWS().y)
                    : -_VoxelSunDirection;
                float3 color = ShadeOcean(sea, input.positionWS, -eye, light, pixelWidth, shore, rippleSlope);
                float3 shoreFoamColor = ShadeIslandFoam(color, input.positionWS, foamDx, foamDy, -eye, _VoxelDaylight, shore);
                // Keep the normal-driven ripples readable through the broad
                // breaker foam around the actor, with a smooth spatial return.
                float clearWater = interacts ? .72 * (1.0 - smoothstep(2.8, 5.6, length(input.skirtXZ))) : 0.0;
                float3 glintDirection = SafeNormalize(light - eye * .45);
                float opticalContrast = clamp(dot(rippleSlope, glintDirection.xz) * 2.8, -.30, .34);
                color = lerp(shoreFoamColor, color * (1.0 + opticalContrast), clearWater);
                color = lerp(color, float3(.68, .81, .79) * (.25 + .75 * _VoxelDaylight), interactionFoam);
                float3 horizon = OceanHorizonSky(eye, input.positionWS.y);
                color = ApplyOceanHaze(color, horizon, distanceToEye);

                [branch] if (fade > 0.0)
                    color = lerp(color, DistantOceanRadiance(eye, cameraPosition.y), fade);
                else if (!joinSky)
                    color = lerp(color, horizon, 0.35 * _HorizonFade *
                        smoothstep(_WaveSettings.w * 0.8, _WaveSettings.w, length(toPixel.xz)));

                return half4(color, 1.0);
            }
            ENDHLSL
        }

        // URP may use a depth prepass when SSAO requests normals or when the
        // platform cannot copy opaque depth. Use the displaced surface in both passes.
        Pass
        {
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DepthFrag
            float DepthFrag(Varyings input) : SV_Target
            {
                ClipIslandWater(input.positionWS, SampleIslandShore(input.positionWS));
                return input.positionCS.z;
            }
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="DepthNormalsOnly" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            half4 DepthNormalsFrag(Varyings input) : SV_Target
            {
                float3 normal = SafeNormalize(cross(ddx(input.positionWS), ddy(input.positionWS)));
                float pixelWidth = max(length(ddx(input.restXZ)), length(ddy(input.restXZ)));
                IslandShoreSample shore = SampleIslandShore(input.positionWS);
                ClipIslandWater(input.positionWS, shore);
                normal *= normal.y < 0.0 ? -1.0 : 1.0;
                float shoaling = IslandShoalWeight(shore);
                [branch] if (shoaling > 0.0)
                    normal = SafeNormalize(lerp(normal, IslandWaveNormal(input.restXZ, max(input.shoreSpacing, pixelWidth)), shoaling));
                #if defined(_GBUFFER_NORMALS_OCT)
                    float2 octNormal = PackNormalOctQuadEncode(normal);
                    return half4(PackFloat2To888(saturate(octNormal * 0.5 + 0.5)), 0.0);
                #else
                    return half4(normal, 0.0);
                #endif
            }
            ENDHLSL
        }
    }
}
