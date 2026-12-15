Shader "Collection/Classroom Window Glass"
{
    Properties
    {
        _BaseColor("Glass tint and opacity", Color) = (0.95, 0.97, 1, 0.04)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Transparent" "Queue"="Transparent" }
        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            Blend One OneMinusSrcAlpha
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
            half4 _BaseColor;
            CBUFFER_END

            float _ClassroomNight;
            float _ClassroomGiOff;
            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; float3 normalWS : TEXCOORD1; };
            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionWS = TransformObjectToWorld(input.positionOS.xyz);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return output;
            }

            float _RoomView;
            half4 Frag(Varyings input) : SV_Target
            {
                if (_RoomView > .5) return half4(0,0,0,1);
                // The zero-opacity export portal has no physical glass.
                if (_BaseColor.a <= 0.0)
                    return 0;
                float3 view = GetWorldSpaceNormalizeViewDir(input.positionWS);
                float3 normal = normalize(input.normalWS);
                if (dot(normal, view) < 0.0)
                    normal = -normal;
                float edge = 1.0 - saturate(dot(normal, view));
                float reflected = _BaseColor.a + (0.22 - _BaseColor.a) * edge * edge * edge * edge * edge;
                float3 sky = GlossyEnvironmentReflection(reflect(-view, normal), input.positionWS, 0.2h, 1.0h,
                    GetNormalizedScreenSpaceUV(input.positionCS));
                sky *= 1.0 - _ClassroomGiOff;
                sky *= lerp(1.0, half3(0.035, 0.06, 0.12), _ClassroomNight);
                return half4(sky * _BaseColor.rgb * reflected, reflected);
            }
            ENDHLSL
        }
    }
}

