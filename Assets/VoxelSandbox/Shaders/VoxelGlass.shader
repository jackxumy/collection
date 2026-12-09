Shader "Collection/VoxelSandbox/VoxelGlass"
{
    Properties
    {
        _AlbedoArray ("Albedo Array", 2DArray) = "" {}
        _NormalArray ("Normal Array", 2DArray) = "" {}
        _SpecularArray ("Specular Array", 2DArray) = "" {}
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
            Name "VoxelGlassForward"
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

            TEXTURE2D_ARRAY(_AlbedoArray);
            SAMPLER(sampler_AlbedoArray);

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float2 uv         : TEXCOORD0;
                float4 data       : TEXCOORD1;
                half4  color      : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float2 uv         : TEXCOORD2;
                float  tile       : TEXCOORD3;
                half4  color      : TEXCOORD4;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(input.positionOS);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.uv = input.uv;
                o.tile = input.data.x;
                o.color = input.color;
                return o;
            }

            half4 Frag(Varyings input, half facing : VFACE) : SV_Target
            {
                float3 N = normalize(facing < 0 ? -input.normalWS : input.normalWS);
                float3 V = GetWorldSpaceNormalizeViewDir(input.positionWS);
                half4 tex = SAMPLE_TEXTURE2D_ARRAY(_AlbedoArray, sampler_AlbedoArray, input.uv, round(input.tile));
                // URP transparent surfaces use the world-space shadow atlas even in screen-space mode.
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);
                half3 sun = mainLight.color * (mainLight.shadowAttenuation * mainLight.distanceAttenuation);
                half3 ambient = max(0.0h, SampleSH(N));
                float3 H = normalize(mainLight.direction + V);
                float spec = pow(saturate(dot(N, H)), 64.0) * 0.85;
                float fresnel = pow(1.0 - saturate(dot(N, V)), 4.0);
                half3 reflection = max(0.0h, SampleSH(reflect(-V, N)));
                half3 col = tex.rgb * input.color.rgb * (ambient + sun * saturate(dot(N, mainLight.direction)))
                    + sun * spec + reflection * (fresnel * 0.35);
                half alpha = saturate(max(tex.a, 0.22 + fresnel * 0.45));
                return half4(col, alpha);
            }
            ENDHLSL
        }
    }
}
