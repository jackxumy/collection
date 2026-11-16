Shader "Radar Wave/Ocean"
{
    Properties
    {
        [Toggle] _HorizonFade ("Blend into sky", Float) = 1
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
                float3 restWS : TEXCOORD1;
            };

            Varyings Vert(float3 positionOS : POSITION)
            {
                Varyings output;
                output.restWS = TransformObjectToWorld(positionOS);
                output.positionWS = seaPosition(output.restWS.xz, 4);
                output.positionWS.y += output.restWS.y;
                output.positionCS = TransformWorldToHClip(output.positionWS);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 distanceWS = input.positionWS - GetCameraPositionWS();
                float3 eye = -GetWorldSpaceNormalizeViewDir(input.positionWS);
                float epsilon = max(dot(distanceWS, distanceWS) * 0.1 / _ScaledScreenParams.x, 0.02);
                float3 normal = getNormal(input.restWS.xz, epsilon);
                float3 seaPoint = input.positionWS;
                seaPoint.y -= input.restWS.y;
                float3 light = _VoxelDaylight > 0.03 ? _VoxelSunDirection : -_VoxelSunDirection;
                float3 color = getSeaColor(seaPoint, normal, light, eye, distanceWS);
                float fade = _HorizonFade * smoothstep(_WaveSettings.w * 0.6, _WaveSettings.w * 0.95,
                                                       length(distanceWS.xz));
                float3 sky = SkyRadiance(eye);
                float pixelSpread = max(length(ddx(eye)), length(ddy(eye)));
                [branch] if (fade > 0.0)
                {
                    float4 cloud = CloudVolume(_WorldSpaceCameraPos, eye, CloudDrawDistance(), pixelSpread);
                    sky = sky * cloud.a + cloud.rgb;
                }
                return half4(lerp(color, sky, fade), 1.0);
            }
            ENDHLSL
        }
    }
}
