Shader "Hidden/Sky/WorldCloudComposite"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Pass
        {
            Cull Off ZWrite Off ZTest Always
            Blend One OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 3.5
            #pragma editor_sync_compilation
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #define FOG_SCENE_SHADOWS
            #include "../Fog/OutdoorWeather.hlsl"
            #include "../Fog/FogVolume.hlsl"
            #include "../../Water/Shore/UnderwaterLight.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            float4 Vert(uint vertexID : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexID);
            }

            half4 Frag(float4 positionCS : SV_POSITION) : SV_Target
            {
                float2 uv = GetNormalizedScreenSpaceUV(positionCS);
                float rawDepth = SampleSceneDepth(uv);
                bool hasSurface = rawDepth != UNITY_RAW_FAR_CLIP_VALUE;
                #if UNITY_REVERSED_Z
                    float surfaceDepth = rawDepth;
                #else
                    float surfaceDepth = lerp(UNITY_NEAR_CLIP_VALUE, 1, rawDepth);
                #endif

                float3 origin = GetCameraPositionWS();
                // Unproject in view space so the ray does not lose precision
                // when the near plane is small or the camera is far from world zero.
                float4 viewNear = mul(UNITY_MATRIX_I_P, ComputeClipSpacePosition(uv, UNITY_NEAR_CLIP_VALUE));
                float3 viewDirection = viewNear.xyz;
                if (!IsPerspectiveProjection())
                {
                    origin = mul(UNITY_MATRIX_I_V, float4(viewNear.xyz / viewNear.w, 1)).xyz;
                    viewDirection = float3(0, 0, -1);
                }
                float3 ray = normalize(mul((float3x3)UNITY_MATRIX_I_V, viewDirection));
                float footprint = max(length(ddx(ray)), length(ddy(ray)));
                float distanceLimit = max(CloudDrawDistance(), WorldFogDistance);
                float3 surface = hasSurface ? ComputeWorldSpacePosition(uv, surfaceDepth, UNITY_MATRIX_I_VP) : origin;
                if (_OceanOpticsActive > .5 && origin.y < _OceanOptics.x + _OceanOptics.w &&
                    origin.y < CameraWaterLevel(origin.xz))
                    return OceanUnderwater(uv,origin,ray,surface,hasSurface);
                if (hasSurface)
                {
                    float distance = IsPerspectiveProjection()
                        ? LinearEyeDepth(rawDepth, _ZBufferParams) / max(1e-4, -normalize(viewDirection).z)
                        : dot(surface - origin, ray);
                    distanceLimit = min(distanceLimit, max(0, distance));
                }
                else if (OceanHorizonRay(ray, origin.y))
                {
                    // The background sea occludes fog below its plane just as the mesh does.
                    distanceLimit = min(distanceLimit, (origin.y - _OceanHorizonPlane.x) / -ray.y);
                }
                float4 volume = WorldVolume(origin, ray, distanceLimit, footprint);
                return half4(volume.rgb, 1.0 - volume.a);
            }
            ENDHLSL
        }
    }
}
