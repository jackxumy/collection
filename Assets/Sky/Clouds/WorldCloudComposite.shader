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
            #pragma vertex Vert
            #pragma fragment Frag
            #include "../Fog/FogVolume.hlsl"
            #include "../../Water/Shore/IslandShore.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            float4 Vert(uint vertexID : SV_VertexID) : SV_POSITION
            {
                return GetFullScreenTriangleVertexPosition(vertexID);
            }

            half4 Frag(float4 positionCS : SV_POSITION) : SV_Target
            {
                float2 uv = GetNormalizedScreenSpaceUV(positionCS);
                float rawDepth = SampleSceneDepth(uv);
                #if UNITY_REVERSED_Z
                    bool hasSurface = rawDepth > 0;
                    float surfaceDepth = rawDepth;
                    const float middleDepth = 0.5;
                #else
                    bool hasSurface = rawDepth < 1;
                    float surfaceDepth = lerp(UNITY_NEAR_CLIP_VALUE, 1, rawDepth);
                    const float middleDepth = (UNITY_NEAR_CLIP_VALUE + 1) * 0.5;
                #endif

                float3 origin = GetCameraPositionWS();
                float3 middle = ComputeWorldSpacePosition(uv, middleDepth, UNITY_MATRIX_I_VP);
                float3 ray = SafeNormalize(middle - origin);
                if (!IsPerspectiveProjection())
                {
                    origin = ComputeWorldSpacePosition(uv, UNITY_NEAR_CLIP_VALUE, UNITY_MATRIX_I_VP);
                    ray = SafeNormalize(middle - origin);
                }
                float footprint = max(length(ddx(ray)), length(ddy(ray)));
                float distanceLimit = max(CloudDrawDistance(), WorldFogDistance);
                float3 surface = hasSurface ? ComputeWorldSpacePosition(uv, surfaceDepth, UNITY_MATRIX_I_VP) : origin;
                if (origin.y < _IslandShoreLevels.z && SampleIslandShore(origin).coverage > 0.0)
                {
                    return IslandUnderwater(origin, ray, surface, hasSurface, _VoxelSunDirection,
                        _VoxelDaylight, hasSurface ? CloudSunVisibility(surface) : 0.0);
                }
                if (hasSurface)
                {
                    distanceLimit = min(distanceLimit, max(0, dot(surface - origin, ray)));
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
