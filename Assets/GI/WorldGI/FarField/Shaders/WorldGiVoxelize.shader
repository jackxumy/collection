Shader "Hidden/Collection/WorldGI/Voxelize"
{
    Properties
    {
        _BaseMap("Albedo", 2D) = "white" {}
        _BaseColor("Color", Color) = (1, 1, 1, 1)
        [HDR] _EmissionColor("Emission", Color) = (0, 0, 0, 0)
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "Opaque" }

        Pass
        {
            Name "WorldGI Voxelize"
            Cull Off
            ZWrite Off
            ZTest Always
            ColorMask 0

            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_BaseMap);
            SAMPLER(sampler_BaseMap);

            float4 _BaseMap_ST;
            float4 _BaseColor;
            float4 _EmissionColor;

            // Clipmap target parameters
            float4 _WorldGiVoxLevelMinAndSize; // xyz = levelMinWS, w = voxelSize
            int4 _WorldGiVoxLevelOriginAndIdx; // xyz = toroidal origin, w = level index (0..2)
            float4 _WorldGiVoxDirtyMin;        // xyz = dirty region minWS
            float4 _WorldGiVoxDirtyMax;        // xyz = dirty region maxWS
            int _WorldGiVoxAxis;               // 0 = Z, 1 = X, 2 = Y

            // Bound via CommandBuffer.SetRandomWriteTarget(1..3)
            RWTexture3D<uint> _WorldGiVoxelAlbedo : register(u1);
            RWTexture3D<uint> _WorldGiVoxelEmissive : register(u2);
            RWTexture3D<uint> _WorldGiVoxelNormalMask : register(u3);

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
            };

            uint PackRgba8(float4 c)
            {
                uint4 q = (uint4)round(saturate(c) * 255.0);
                return q.r | (q.g << 8u) | (q.b << 16u) | (q.a << 24u);
            }

            // Pack HDR emissive into R10G10B10 + 2-bit shift scale (range 0..32)
            uint PackEmissiveHdr(float3 e)
            {
                float3 clamped = clamp(e, 0.0, 32.0);
                // Store sqrt-compressed [0..32] into 10 bits per channel for smooth HDR precision.
                uint3 q = (uint3)round(saturate(sqrt(clamped * (1.0 / 32.0))) * 1023.0);
                return q.r | (q.g << 10u) | (q.b << 20u);
            }

            uint EncodeNormalFaceBits(float3 n)
            {
                uint mask = 0u;
                if (n.x > 0.25)  mask |= 1u << 0u;
                if (n.x < -0.25) mask |= 1u << 1u;
                if (n.y > 0.25)  mask |= 1u << 2u;
                if (n.y < -0.25) mask |= 1u << 3u;
                if (n.z > 0.25)  mask |= 1u << 4u;
                if (n.z < -0.25) mask |= 1u << 5u;
                if (mask == 0u)  mask = 1u << 2u;
                return mask;
            }

            Varyings Vert(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS);
                output.positionWS = posWS;
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.uv = input.uv * _BaseMap_ST.xy + _BaseMap_ST.zw;

                // Map world position into normalized [0, 1]^3 clipmap grid space.
                float3 levelMin = _WorldGiVoxLevelMinAndSize.xyz;
                float voxelSize = _WorldGiVoxLevelMinAndSize.w;
                float3 gridSize = float3(64.0, 32.0, 64.0) * voxelSize;
                float3 norm = (posWS - levelMin) / gridSize; // [0..1]
                float3 ndc = norm * 2.0 - 1.0;               // [-1..1]

                // Swizzle onto orthographic projection plane for axis 0 (Z), 1 (X), or 2 (Y).
                float2 projXY;
                if (_WorldGiVoxAxis == 0)
                    projXY = ndc.xy;
                else if (_WorldGiVoxAxis == 1)
                    projXY = ndc.zy;
                else
                    projXY = ndc.xz;

                output.positionCS = float4(projXY, 0.5, 1.0);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 posWS = input.positionWS;

                // Clip fragments outside the dirty AABB so incremental updates preserve neighboring voxels.
                if (any(posWS < _WorldGiVoxDirtyMin.xyz) || any(posWS > _WorldGiVoxDirtyMax.xyz))
                    discard;

                float3 levelMin = _WorldGiVoxLevelMinAndSize.xyz;
                float voxelSize = _WorldGiVoxLevelMinAndSize.w;
                int3 logical = (int3)floor((posWS - levelMin) / voxelSize);

                if (logical.x < 0 || logical.x >= 64 ||
                    logical.y < 0 || logical.y >= 32 ||
                    logical.z < 0 || logical.z >= 64)
                    discard;

                int3 origin = _WorldGiVoxLevelOriginAndIdx.xyz;
                int level = _WorldGiVoxLevelOriginAndIdx.w;
                int3 phys;
                phys.x = (logical.x + origin.x) & 63;
                phys.y = (logical.y + origin.y) & 31;
                phys.z = ((logical.z + origin.z) & 63) + level * 64;

                float4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
                float3 albedo = saturate(tex.rgb * _BaseColor.rgb);
                uint packedAlbedo = PackRgba8(float4(albedo, 1.0));
                InterlockedMax(_WorldGiVoxelAlbedo[phys], packedAlbedo);

                float3 emissive = max(0.0, _EmissionColor.rgb);
                if (max(emissive.r, max(emissive.g, emissive.b)) > 1e-3)
                {
                    uint packedEmissive = PackEmissiveHdr(emissive);
                    InterlockedMax(_WorldGiVoxelEmissive[phys], packedEmissive);
                }

                uint faceBits = EncodeNormalFaceBits(normalize(input.normalWS));
                InterlockedOr(_WorldGiVoxelNormalMask[phys], faceBits);

                return 0;
            }
            ENDHLSL
        }
    }
}
