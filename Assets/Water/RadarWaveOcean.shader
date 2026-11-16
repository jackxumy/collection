Shader "Radar Wave/Ocean"
{
    Properties
    {
        [Toggle] _HorizonFade ("Blend into sky at horizon", Float) = 1
        _Roughness ("Reflection roughness", Range(0.08, 0.65)) = 0.18
        _ScatterColor ("Water scatter albedo (linear RGB)", Vector) = (0.006, 0.042, 0.075, 0)
        _Sparkle ("Sun glitter", Range(0, 1)) = 0.85
        _SubsurfaceStrength ("Crest subsurface scattering", Range(0, 12)) = 2.5
        _FoamAmount ("Whitecap foam", Range(0, 1)) = 0.8
        _FoamThreshold ("Whitecap threshold (crest compression)", Range(0.3, 1)) = 0.8
        _HazeDensity ("Marine haze extinction (1/km)", Range(0, 1)) = 0.08
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            Cull Off
            ZWrite On

            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "RadarWaveSurface.hlsl"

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

            half4 Frag(Varyings input) : SV_Target
            {
                float3 toPixel = input.positionWS - GetCameraPositionWS();
                float distanceToEye = max(length(toPixel), 1e-4);
                float3 eye = toPixel / distanceToEye;
                float2 rest = input.restXZ;
                float pixelWidth = max(length(ddx(rest)), length(ddy(rest)));

                float gust = windGust(rest);
                SeaSample sea = evaluateSeaPixel(rest, pixelWidth, gust);
                float3 light = _VoxelDaylight > 0.03 ? _VoxelSunDirection : -_VoxelSunDirection;
                float foam = whitecapCoverage(sea, rest, pixelWidth) * saturate(gust);
                float3 color = ShadeOcean(sea, sea.normal, sea.lostVariance, rest, input.positionWS,
                                          -eye, light, pixelWidth, foam);
                color = ApplyOceanHaze(color, eye, distanceToEye);

                float fade = _HorizonFade * smoothstep(_WaveSettings.w * 0.8, _WaveSettings.w, length(toPixel.xz));
                return half4(lerp(color, OceanHorizonSky(eye), fade), 1.0);
            }
            ENDHLSL
        }
    }
}
