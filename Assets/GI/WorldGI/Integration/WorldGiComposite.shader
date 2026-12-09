Shader "Hidden/Collection/WorldGI/Composite"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "../FarField/Shaders/WorldGiFarTraceSampling.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/UnityGBuffer.hlsl"

        TEXTURE2D(_WorldGiResolvedBounce);
        TEXTURE2D(_WorldGiBentNormalRaw);
        TEXTURE2D(_WorldGiResolvedGeo);
        TEXTURE2D(_WorldGiPrevRadiance);
        TEXTURE2D(_WorldGiFarIrradianceHalf);
        TEXTURE2D_X(_GBuffer0);
        TEXTURE2D_X(_GBuffer1);
        TEXTURE2D_X(_GBuffer2);
        TEXTURE2D(_WorldGiForwardAlbedo);
        TEXTURE2D(_WorldGiCaptureSource);
        TEXTURE2D(_WorldGiSpecularFiltered);
        SAMPLER(sampler_WorldGi_point_clamp);
        SAMPLER(sampler_WorldGi_linear_clamp);

        float4 _WorldGiStylizeParams; // x = bounceSaturation, y = shadowTintStrength, z = isDeferred, w = hasForwardAlbedo
        float4 _WorldGiShadowTint;    // rgb = stylized dark tint
        float4 _WorldGiFarParams;     // x = enableFarField, y = farFieldStrength, z = farOcclusionFloor, w = specularWeight
        float _WorldGiMaxBounceRadiance;
        int _WorldGiDebugMode;

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings Vert(uint id : SV_VertexID)
        {
            Varyings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(id);
            output.uv = GetFullScreenTriangleTexCoord(id);
            return output;
        }

        float3 SampleFarIrradiance(int2 pixel, float depth)
        {
            if (_WorldGiFarParams.x < 0.5)
                return 0.0;

            int2 halfPixel = pixel / 2;
            if (all(WorldGiFarSourcePixel(halfPixel) == pixel))
                return LOAD_TEXTURE2D_LOD(_WorldGiFarIrradianceHalf, halfPixel, 0).rgb * _WorldGiFarParams.y;

            float3 posWS = WorldGiFarWorldPosition(pixel, depth);
            float3 normalWS = WorldGiFarGeometryNormal(pixel);
            int2 halfSize = ((int2)_WorldGiFarScreenSize.xy + 1) / 2;
            int2 basePixel = (pixel - 1) >> 1;
            float3 weightedIrradiance = 0.0;
            float weightSum = 0.0;
            float nearestDistSq = 1e20;
            float3 nearest = 0.0;

            [unroll]
            for (int y = 0; y < 2; ++y)
            {
                [unroll]
                for (int x = 0; x < 2; ++x)
                {
                    int2 samplePixel = basePixel + int2(x, y);
                    if (any(samplePixel < 0) || any(samplePixel >= halfSize))
                        continue;

                    float4 sampleGI = LOAD_TEXTURE2D_LOD(_WorldGiFarIrradianceHalf, samplePixel, 0);
                    if (sampleGI.a < 0.5)
                        continue;

                    int2 sourcePixel = WorldGiFarSourcePixel(samplePixel);
                    float3 sampleNormal = WorldGiFarGeometryNormal(sourcePixel);
                    float normalAgreement = dot(normalWS, sampleNormal);
                    if (normalAgreement < 0.8)
                        continue;

                    float sampleDepth = LOAD_TEXTURE2D_LOD(_WorldGiHiZDepth, sourcePixel, 0).r;
                    float3 delta = WorldGiFarWorldPosition(sourcePixel, sampleDepth) - posWS;
                    float planeDist = max(abs(dot(delta, normalWS)), abs(dot(delta, sampleNormal)));
                    // Reject disconnected surfaces before accumulating the bilateral weights.
                    if (planeDist > 0.08)
                        continue;

                    float2 sampleOffset = abs(pixel - sourcePixel);
                    float2 spatial = max(0.125, 1.0 - sampleOffset * 0.5);
                    float agreementSq = normalAgreement * normalAgreement;
                    float agreementFourth = agreementSq * agreementSq;
                    float w = exp(-planeDist * 16.0) * agreementFourth * agreementFourth * spatial.x * spatial.y;
                    weightedIrradiance += sampleGI.rgb * w;
                    weightSum += w;
                    float distSq = dot(delta, delta);
                    if (distSq < nearestDistSq)
                    {
                        nearestDistSq = distSq;
                        nearest = sampleGI.rgb;
                    }
                }
            }

            return (weightSum > 1e-5 ? weightedIrradiance / weightSum : nearest) * _WorldGiFarParams.y;
        }
        ENDHLSL

        // Pass 0: Additive Near-Field Bounce & Stylized Tint Composite
        Pass
        {
            Name "WorldGI Composite Bounce"
            Blend One One
            ColorMask RGB

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragComposite
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            half4 FragComposite(Varyings input) : SV_Target
            {
                int2 pixel = (int2)input.positionCS.xy;
                float depth = LOAD_TEXTURE2D_LOD(_WorldGiHiZDepth, pixel, 0).r;
                if (!WorldGiIsValidDepth(depth))
                    return 0;

                float4 resolved = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedBounce, sampler_WorldGi_linear_clamp, input.uv, 0);
                float visibility = saturate(resolved.a);
                half3 diffuseAlbedo = half3(0.5, 0.5, 0.5);
                bool gotAlbedo = false;

                if (_WorldGiStylizeParams.w > 0.5)
                {
                    half4 fwdAlbedo = SAMPLE_TEXTURE2D_LOD(_WorldGiForwardAlbedo, sampler_WorldGi_point_clamp, input.uv, 0);
                    if (fwdAlbedo.a > 0.5)
                    {
                        diffuseAlbedo = fwdAlbedo.rgb;
                        gotAlbedo = true;
                    }
                }

                if (_WorldGiStylizeParams.z > 0.5 && !gotAlbedo)
                {
                    half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_WorldGi_point_clamp, input.uv, 0);
                    diffuseAlbedo = BRDFDataFromGbuffer(g0, g1, g2).diffuse;
                }

                float farVis = lerp(_WorldGiFarParams.z, 1.0, visibility);
                float3 combinedDiffuse = resolved.rgb + farVis * SampleFarIrradiance(pixel, depth);
                float3 bounce = WorldGiStylizeBounce(combinedDiffuse, _WorldGiStylizeParams.x);
                float3 tint = _WorldGiShadowTint.rgb * ((1.0 - visibility) * _WorldGiStylizeParams.y);
                return half4(diffuseAlbedo * (bounce + tint), 0);
            }
            ENDHLSL
        }

        // Pass 1: Soft-Clamped Opaque Radiance Capture for Next-Frame Multi-Bounce
        Pass
        {
            Name "WorldGI Capture Radiance"

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragCapture

            half4 FragCapture(Varyings input) : SV_Target
            {
                float3 color = SAMPLE_TEXTURE2D_LOD(_WorldGiCaptureSource, sampler_WorldGi_point_clamp, input.uv, 0).rgb;
                color = max(0.0, color);
                // NaN/Inf guard before soft clamping.
                if (any(isnan(color)) || any(isinf(color)))
                    color = 0.0;
                float3 clamped = WorldGiSoftClampRadiance(color, max(0.5, _WorldGiMaxBounceRadiance));
                return half4(clamped, 1.0);
            }
            ENDHLSL
        }

        // Pass 2: Debug Visualization
        Pass
        {
            Name "WorldGI Debug View"

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragDebug
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            half4 FragDebug(Varyings input) : SV_Target
            {
                if (_WorldGiDebugMode == 1) // Visibility
                {
                    float v = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedBounce, sampler_WorldGi_point_clamp, input.uv, 0).a;
                    return half4(v.xxx, 1.0);
                }
                if (_WorldGiDebugMode == 2) // BentNormal
                {
                    float3 bn = SAMPLE_TEXTURE2D_LOD(_WorldGiBentNormalRaw, sampler_WorldGi_point_clamp, input.uv, 0).xyz;
                    return half4(bn * 0.5 + 0.5, 1.0);
                }
                if (_WorldGiDebugMode == 3) // NearBounce
                {
                    float3 b = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedBounce, sampler_WorldGi_point_clamp, input.uv, 0).rgb;
                    return half4(b, 1.0);
                }
                if (_WorldGiDebugMode == 4) // DiffuseCapture
                {
                    float3 r = SAMPLE_TEXTURE2D_LOD(_WorldGiPrevRadiance, sampler_WorldGi_point_clamp, input.uv, 0).rgb;
                    return half4(r, 1.0);
                }
                if (_WorldGiDebugMode == 5) // HiZDepth (Mip 2 preview)
                {
                    float d = SAMPLE_TEXTURE2D_LOD(_WorldGiHiZDepth, sampler_WorldGi_point_clamp, input.uv, 2).r;
                    float lin = Linear01Depth(d, _ZBufferParams);
                    return half4(lin.xxx, 1.0);
                }
                if (_WorldGiDebugMode == 6) // Confidence / History Length
                {
                    float len = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedGeo, sampler_WorldGi_point_clamp, input.uv, 0).a;
                    float normLen = saturate(len / 24.0);
                    return half4(normLen, 1.0 - normLen, 0.2, 1.0);
                }
                if (_WorldGiDebugMode == 7) // FarField Voxel Cone Irradiance
                {
                    int2 pixel = (int2)input.positionCS.xy;
                    float depth = LOAD_TEXTURE2D_LOD(_WorldGiHiZDepth, pixel, 0).r;
                    float3 farGI = WorldGiIsValidDepth(depth) ? SampleFarIrradiance(pixel, depth) : 0.0;
                    return half4(farGI, 1.0);
                }
                if (_WorldGiDebugMode == 8) // Specular GI (Hi-Z SSR + Voxel Fallback)
                {
                    float4 spec = SAMPLE_TEXTURE2D_LOD(_WorldGiSpecularFiltered, sampler_WorldGi_linear_clamp, input.uv, 0);
                    return half4(spec.rgb, 1.0);
                }
                return half4(1, 0, 1, 1);
            }
            ENDHLSL
        }

        // Pass 3: Add specular after capturing the next frame's diffuse source.
        Pass
        {
            Name "WorldGI Composite Specular"
            Blend One One
            ColorMask RGB

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment FragSpecular
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            half4 FragSpecular(Varyings input) : SV_Target
            {
                float4 spec = SAMPLE_TEXTURE2D_LOD(_WorldGiSpecularFiltered, sampler_WorldGi_linear_clamp, input.uv, 0);
                float smoothness = saturate(spec.a);
                if (smoothness <= WORLDGI_MIN_SPECULAR_SMOOTHNESS)
                    return 0;

                float depth = SampleSceneDepth(input.uv);
                if (!WorldGiIsValidDepth(depth))
                    return 0;

                float3 posWS = WorldGiReconstructWorldPos(input.uv, depth, _WorldGiInvVP);
                half3 specularF0 = half3(0.04, 0.04, 0.04);
                float3 normalWS = WorldGiFarGeometryNormal((int2)input.positionCS.xy);
                if (_WorldGiStylizeParams.z > 0.5)
                {
                    half4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_WorldGi_point_clamp, input.uv, 0);
                    if (g2.a <= WORLDGI_MIN_SPECULAR_SMOOTHNESS)
                        return 0;
                    half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_WorldGi_point_clamp, input.uv, 0);
                    normalWS = normalize(UnpackNormal(g2.xyz));
                    specularF0 = BRDFDataFromGbuffer(g0, g1, g2).specular;
                }

                float3 viewWS = normalize(_WorldSpaceCameraPos - posWS);
                float nDotV = saturate(dot(normalWS, viewWS));
                float visibility = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedBounce, sampler_WorldGi_linear_clamp, input.uv, 0).a;
                float roughness = max(0.04, (1.0 - smoothness) * (1.0 - smoothness));
                float3 fresnel = specularF0 + (max(smoothness.xxx, specularF0) - specularF0) * pow(1.0 - nDotV, 5.0);
                float specOcc = WorldGiSpecularOcclusion(nDotV, visibility, roughness);
                float roughEnergy = smoothstep(WORLDGI_MIN_SPECULAR_SMOOTHNESS, 0.78, smoothness) * smoothness;
                return half4(spec.rgb * fresnel * (specOcc * roughEnergy * _WorldGiFarParams.w), 0);
            }
            ENDHLSL
        }
    }
}
