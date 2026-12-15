Shader "Hidden/Sky/ReflectionCapture"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            Name "OceanReflection"
            HLSLPROGRAM
            #pragma target 3.5
            #pragma editor_sync_compilation
            #pragma vertex ReflectionVert
            #pragma fragment ReflectionFrag
            #pragma multi_compile_local_fragment _ OCEAN_VOLUME_LOD
            #include "../Fog/OutdoorWeather.hlsl"
            #include "../Fog/FogVolume.hlsl"

            float3 _OceanReflectionOrigin;
            float3 _OceanFaceForward;
            float3 _OceanFaceRight;
            float3 _OceanFaceUp;

            struct ReflectionVaryings
            {
                float4 position : SV_POSITION;
                float3 ray : TEXCOORD0;
            };

            ReflectionVaryings ReflectionVert(uint vertexID : SV_VertexID)
            {
                ReflectionVaryings output;
                float2 face = GetFullScreenTriangleVertexPosition(vertexID).xy;
                output.position = float4(face, UNITY_RAW_FAR_CLIP_VALUE, 1);
                #if !UNITY_UV_STARTS_AT_TOP
                face.y = -face.y;
                #endif
                output.ray = _OceanFaceForward + face.x * _OceanFaceRight + face.y * _OceanFaceUp;
                return output;
            }

            half4 ReflectionFrag(ReflectionVaryings input) : SV_Target
            {
                float3 ray = normalize(input.ray);
                float pixelSpread = max(length(ddx(ray)), length(ddy(ray)));
                float4 volume = WorldVolume(_OceanReflectionOrigin, ray,
                    max(CloudHorizonRange(), WorldFogDistance), pixelSpread);
                float3 sky = SkyRadiance(ray, _OceanReflectionOrigin.y, 0.0);
                return half4(sky * volume.a + volume.rgb, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "FogCloudShadow"
            HLSLPROGRAM
            #pragma target 3.5
            #pragma editor_sync_compilation
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #include "../Fog/FogCloudShadow.hlsl"
            ENDHLSL
        }
    }
}
