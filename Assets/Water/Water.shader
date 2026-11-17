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
        #include "WaterSurface.hlsl"

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 positionWS : TEXCOORD0;
            float2 restXZ : TEXCOORD1;
        };

        Varyings Vert(float3 positionOS : POSITION)
        {
            Varyings output;
            float3 rest = TransformObjectToWorld(positionOS);
            float2 center = TransformObjectToWorld(float3(0, 0, 0)).xz;
            // Displacement (Gerstner swell + FFT wind sea) fades out before the grid edge so the
            // grid joins the flat far skirt without cracks. Far waves are still shaded per pixel.
            float halfSize = _WaveSettings.z;
            float weight = 1.0 - smoothstep(halfSize * 0.6, halfSize * 0.95, distance(rest.xz, center));
            float3 position = rest;
            [branch] if (weight > 0.0)
            {
                float3 displaced = rest;
                displaceSea(displaced);
                position = lerp(rest, displaced, weight);
            }
            output.positionWS = position;
            output.restXZ = rest.xz;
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

                SeaSample sea = evaluateSeaPixel(rest, eye, pixelWidth);
                float3 light = _VoxelDaylight > 0.03
                    ? SkyApparentSunDirection(_VoxelSunDirection, GetCameraPositionWS().y)
                    : -_VoxelSunDirection;
                float3 color = ShadeOcean(sea, input.positionWS, -eye, light, pixelWidth);
                float3 horizon = OceanHorizonSky(eye, input.positionWS.y);
                color = ApplyOceanHaze(color, horizon, distanceToEye);

                float fade = _HorizonFade * smoothstep(_WaveSettings.w * 0.8, _WaveSettings.w, length(toPixel.xz));
                // Leave a water contribution at the horizon. The marine haze
                // already attenuates the wave contrast along the sightline.
                color = lerp(color, horizon, fade * 0.35);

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
            float DepthFrag(Varyings input) : SV_Target { return input.positionCS.z; }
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
                normal *= normal.y < 0.0 ? -1.0 : 1.0;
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
