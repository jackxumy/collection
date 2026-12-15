Shader "Classroom/Afternoon glazing"
{
    Properties
    {
        [HDR] _Horizon ("Horizon radiance", Color) = (1.1, 1.09, 1.04, 1)
        [HDR] _Zenith ("Sky radiance", Color) = (0.52, 0.77, 1, 1)
        _Haze ("Haze", Range(0, 1)) = 0.64
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-10" "RenderType"="Transparent" }
        Pass
        {
            Cull Off ZWrite Off
            Blend One OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            CBUFFER_START(UnityPerMaterial)
                half4 _Horizon, _Zenith;
                half _Haze;
            CBUFFER_END
            float _ClassroomNight;
            float _ClassroomGiOff;
            struct Varyings { float4 clip : SV_POSITION; float3 world : TEXCOORD0; };
            Varyings Vert(float3 positionOS : POSITION)
            {
                Varyings o;
                o.world = TransformObjectToWorld(positionOS);
                o.clip = TransformWorldToHClip(o.world);
                return o;
            }
            float _RoomView;
            half4 Frag(Varyings i) : SV_Target
            {
                if (_RoomView > .5) return half4(0,0,0,1);
                float3 ray = normalize(i.world - GetCameraPositionWS());
                float3 sky = lerp(_Horizon.rgb, _Zenith.rgb, smoothstep(-0.13, 0.42, ray.y));
                sky *= lerp(0.31, 1.0, smoothstep(-0.32, 0.05, ray.y));
                Light sun = GetMainLight();
                sky += 0.36 * sun.color * pow(saturate(dot(ray, sun.direction)), 12.0);
                float f = 0.04 + 0.6 * pow(1 - saturate(abs(ray.x)), 5.0);
                float3 reflection = GlossyEnvironmentReflection(reflect(ray, float3(1,0,0)),
                    i.world, 0.18h, 1.0h, GetNormalizedScreenSpaceUV(i.clip));
                reflection *= 1.0 - _ClassroomGiOff;
                half4 day = half4(lerp(_Haze * sky, reflection, f), lerp(_Haze, 1.0, f));
                float3 night = lerp(float3(0.024,0.046,0.095), float3(0.004,0.009,0.032), smoothstep(-0.18,0.5,ray.y));
                return lerp(day, half4(night + reflection * f * 0.12, 1), _ClassroomNight);
            }
            ENDHLSL
        }
    }
}
