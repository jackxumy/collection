Shader "Collection/VoxelSandbox/VoxelWater"
{
    Properties
    {
        _ShallowColor ("Shallow Color", Color) = (0.12, 0.52, 0.66, 0.72)
        _DeepColor ("Deep Color", Color) = (0.04, 0.18, 0.36, 0.90)
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
        }

        Pass
        {
            Name "VoxelWaterForward"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT

            #define _SURFACE_TYPE_TRANSPARENT 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _ShallowColor;
                half4 _DeepColor;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                half4  color      : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                half4  color      : TEXCOORD2;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                float3 posWS = TransformObjectToWorld(input.positionOS);
                float t = _Time.y;
                float wave = sin(posWS.x * 1.4 + t * 1.8) * 0.04 + cos(posWS.z * 1.2 - t * 1.5) * 0.04;
                posWS.y += wave - 0.08;
                o.positionWS = posWS;
                o.positionCS = TransformWorldToHClip(posWS);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.color = input.color;
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 p = input.positionWS;
                float t = _Time.y;
                float dx = cos(p.x * 2.3 + t * 2.2) * 0.06 + sin((p.x + p.z) * 3.7 - t * 2.8) * 0.03;
                float dz = sin(p.z * 2.1 - t * 1.9) * 0.06 + cos((p.x - p.z) * 3.1 + t * 2.5) * 0.03;
                float3 N = normalize(float3(-dx, 1.0, -dz));
                float3 V = GetWorldSpaceNormalizeViewDir(p);

                float2 screenUV = GetNormalizedScreenSpaceUV(input.positionCS);
                float rawDepth = SampleSceneDepth(screenUV);
                float sceneEye = LinearEyeDepth(rawDepth, _ZBufferParams);
                float surfEye = LinearEyeDepth(input.positionCS.z, _ZBufferParams);
                float waterDepth = max(0.0, sceneEye - surfEye);
                float depthFactor = saturate(1.0 - exp(-waterDepth * 0.35));

                half3 baseCol = lerp(_ShallowColor.rgb, _DeepColor.rgb, depthFactor) * lerp(half3(1, 1, 1), input.color.rgb * 1.35h, 0.45h);
                // URP transparent surfaces use the world-space shadow atlas even in screen-space mode.
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);
                half3 sun = mainLight.color * (mainLight.shadowAttenuation * mainLight.distanceAttenuation);
                half3 ambient = max(0.0h, SampleSH(N));
                float ndl = saturate(dot(N, mainLight.direction));
                float3 H = normalize(mainLight.direction + V);
                float spec = pow(saturate(dot(N, H)), 128.0) * 1.4;
                float fresnel = pow(1.0 - saturate(dot(N, V)), 4.0);
                half3 skyRefl = max(0.0h, SampleSH(reflect(-V, N)));

                half3 illumination = ambient + sun * ndl;
                half3 col = baseCol * illumination + skyRefl * (fresnel * 0.65) + sun * spec;
                // Subtle shore foam
                float foam = saturate(1.0 - waterDepth * 3.0) * 0.28;
                col = lerp(col, half3(0.85, 0.92, 0.95) * illumination, foam);

                half alpha = lerp(_ShallowColor.a, _DeepColor.a, depthFactor);
                alpha = saturate(alpha + fresnel * 0.22);
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
