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
        TEXTURE2D(_WorldGiFarIrradiance);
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

        float3 LoadFarCleanNormal(int2 pixel)
        {
            float4 geo = LOAD_TEXTURE2D_LOD(_WorldGiResolvedGeo, pixel, 0);
            if (WorldGiIsValidDepth(geo.b))
            {
                float3 n = UnpackNormalOctQuadEncode(geo.rg);
                float lenSq = dot(n, n);
                if (lenSq > 0.25)
                    return n * rsqrt(lenSq);
            }
            return WorldGiFarGeometryNormal(pixel);
        }

        float3 SampleFarIrradiance(int2 pixel, float depth)
        {
            if (_WorldGiFarParams.x < 0.5)
                return 0.0;

            float inverseStride = rcp(_WorldGiFarGrid.z);
            float3 posWS = WorldGiFarWorldPosition(pixel, depth);
            float3 normalWS = LoadFarCleanNormal(pixel);
            float4 receiverPlane = mul(float4(normalWS, -dot(normalWS, posWS)), _WorldGiInvVP);
            int2 gridSize = (int2)_WorldGiFarGrid.xy;
            int2 basePixel = (int2)floor((pixel - _WorldGiFarGrid.w) * inverseStride);
            float3 weightedIrradiance = 0.0;
            float weightSum = 0.0;
            float bestPlaneDist = 1e10;
            float3 nearestIrradiance = 0.0;
            float bestRelaxedDist = 1e10;
            float3 relaxedIrradiance = 0.0;

            [unroll]
            for (int y = 0; y < 2; ++y)
            {
                [unroll]
                for (int x = 0; x < 2; ++x)
                {
                    int2 samplePixel = basePixel + int2(x, y);
                    if (any(samplePixel < 0) || any(samplePixel >= gridSize))
                        continue;

                    float4 sampleGI = LOAD_TEXTURE2D_LOD(_WorldGiFarIrradiance, samplePixel, 0);
                    if (!WorldGiIsValidDepth(sampleGI.a))
                        continue;

                    int2 sourcePixel = WorldGiFarSourcePixel(samplePixel);
                    float2 sourceNdc = (sourcePixel + 0.5) * _WorldGiFarScreenSize.zw * 2.0 - 1.0;
#if UNITY_UV_STARTS_AT_TOP
                    sourceNdc.y = -sourceNdc.y;
#endif
                    float4 sourceClip = float4(sourceNdc, WorldGiReconstructClipDepth(sampleGI.a), 1.0);
                    float planeDist = abs(dot(receiverPlane, sourceClip))
                        / max(1e-6, abs(dot(_WorldGiInvVP[3], sourceClip)));

                    float normalAgreement = dot(normalWS, LoadFarCleanNormal(sourcePixel));

                    if (planeDist < 0.22 && planeDist < bestPlaneDist && normalAgreement > 0.65)
                    {
                        bestPlaneDist = planeDist;
                        nearestIrradiance = sampleGI.rgb;
                    }
                    if (planeDist < bestRelaxedDist && normalAgreement > 0.20)
                    {
                        bestRelaxedDist = planeDist;
                        relaxedIrradiance = sampleGI.rgb;
                    }

                    if (planeDist > 0.095 || normalAgreement < 0.75)
                        continue;

                    float2 spatial = max(0.10, 1.0 - abs(pixel - sourcePixel) * inverseStride);
                    float normalWeight = normalAgreement * normalAgreement;
                    float w = exp2(-24.0 * planeDist) * normalWeight * normalWeight * spatial.x * spatial.y;
                    weightedIrradiance += sampleGI.rgb * w;
                    weightSum += w;
                }
            }

            float3 fallbackIrr = bestPlaneDist < 1e9 ? nearestIrradiance : relaxedIrradiance;
            float3 resolvedIrradiance = weightSum > 1e-5 ? (weightedIrradiance / weightSum) : fallbackIrr;
            return resolvedIrradiance * _WorldGiFarParams.y;
        }
        float4 SampleSpecularSurface(float2 uv, int2 pixel)
        {
            if (_WorldGiStylizeParams.z > 0.5)
            {
                float4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_WorldGi_point_clamp, uv, 0);
                return float4(normalize(UnpackNormal(g2.xyz)), g2.a);
            }
            return float4(WorldGiFarGeometryNormal(pixel), SAMPLE_TEXTURE2D_X_LOD(
                _CameraNormalsTexture, sampler_WorldGi_point_clamp, uv, 0).a);
        }

        float3 SampleSpecular(float2 uv, float3 positionWS, float3 normalWS, float smoothness)
        {
            uint width, height;
            _WorldGiSpecularFiltered.GetDimensions(width, height);
            float2 halfSize = float2(width, height);
            float2 halfPixel = (uv * _ScaledScreenParams.xy - 1.5) * 0.5;
            int2 basePixel = (int2)floor(halfPixel);
            float2 fraction = frac(halfPixel);
            float3 sum = 0.0;
            float weightSum = 0.0;
            float bestPlaneDistance = 1e10;
            float3 nearest = 0.0;
            int2 screenSize = (int2)_ScaledScreenParams.xy;

            [unroll]
            for (int y = 0; y < 2; y++)
            {
                [unroll]
                for (int x = 0; x < 2; x++)
                {
                    int2 tap = clamp(basePixel + int2(x, y), 0, (int2)halfSize - 1);
                    float4 reflectionSample = LOAD_TEXTURE2D_LOD(_WorldGiSpecularFiltered, tap, 0);
                    int2 sourcePixel = WorldGiHalfSourcePixel(tap, screenSize);
                    float2 tapUv = (sourcePixel + 0.5) / screenSize;
                    float tapDepth = LOAD_TEXTURE2D_LOD(_WorldGiHiZDepth, sourcePixel, 0).r;
                    if (!WorldGiIsValidDepth(tapDepth))
                        continue;

                    float3 tapPosition = WorldGiReconstructWorldPos(tapUv, tapDepth, _WorldGiInvVP);
                    float4 tapSurface = SampleSpecularSurface(tapUv, sourcePixel);
                    float agreement = saturate(dot(tapSurface.xyz, normalWS));
                    float planeDistance = abs(dot(tapPosition - positionWS, normalWS));
                    if (planeDistance < bestPlaneDistance && agreement > 0.25)
                    {
                        bestPlaneDistance = planeDistance;
                        nearest = reflectionSample.rgb;
                    }
                    if (planeDistance > 0.14)
                        continue;

                    // Soft Gaussian weights prevent hard 2x2 block dropouts along
                    // narrow 1-2px tile grout seams where normal and smoothness vary sharply.
                    float2 spatial = lerp(1.0 - fraction, fraction, float2(x, y));
                    float smoothDiff = abs(smoothness - tapSurface.w);
                    float wPlane = exp2(-28.0 * planeDistance);
                    float wNormal = exp2(-10.0 * (1.0 - agreement));
                    float wSmooth = exp2(-6.0 * smoothDiff);
                    float weight = max(1e-4, spatial.x * spatial.y) * wPlane * wNormal * wSmooth;
                    sum += reflectionSample.rgb * weight;
                    weightSum += weight;
                }
            }
            return weightSum > 1e-5 ? sum / weightSum : nearest;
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

                float4 resolved = LOAD_TEXTURE2D_LOD(_WorldGiResolvedBounce, pixel, 0);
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
                return half4(clamped, 1.0h);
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

        // Pass 3: Add specular before capturing the shared next-frame source.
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
                int2 pixel = (int2)input.positionCS.xy;
                float4 surface = SampleSpecularSurface(input.uv, pixel);
                float smoothness = saturate(surface.a);
                float specFade = WorldGiSpecularFade(smoothness);
                if (specFade <= 1e-4)
                    return half4(0, 0, 0, 0);

                float depth = LOAD_TEXTURE2D_LOD(_WorldGiHiZDepth, pixel, 0).r;
                if (!WorldGiIsValidDepth(depth))
                    return half4(0, 0, 0, 0);

                float3 positionWS = WorldGiReconstructWorldPos(input.uv, depth, _WorldGiInvVP);
                float3 normalWS = surface.xyz;
                BRDFData brdf = (BRDFData)0;
                if (_WorldGiStylizeParams.z > 0.5)
                {
                    half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g2 = half4(surface.xyz, smoothness);
                    brdf = BRDFDataFromGbuffer(g0, g1, g2);
                }
                else
                {
                    brdf.specular = 0.04;
                    brdf.grazingTerm = saturate(smoothness + 0.04);
                    brdf.roughness = max(HALF_MIN_SQRT, (1.0 - smoothness) * (1.0 - smoothness));
                    brdf.roughness2 = brdf.roughness * brdf.roughness;
                }

                // Standard physically-based Fresnel / BRDF (F0 = 0.04 for dielectrics, BaseColor for metals)
                // shared identically by voxel tiles and triangle meshes.
                float3 viewWS = normalize(_WorldSpaceCameraPos - positionWS);
                float nDotV = saturate(dot(normalWS, viewWS));
                float visibility = LOAD_TEXTURE2D_LOD(_WorldGiResolvedBounce, pixel, 0).a;
                float specOcc = WorldGiSpecularOcclusion(nDotV, visibility, brdf.roughness);
                // A narrow reflected ray has already tested visibility along
                // its actual path. Diffuse AO would darken that path a second
                // time at grazing angles. Retain AO for the wide rough lobe.
                float mirrorWeight = smoothstep(0.54, 0.74, smoothness);
                specOcc = max(specOcc, 0.78 * mirrorWeight);
                float conductor = smoothstep(0.28, 0.62, brdf.reflectivity);
                float narrowLobe = 1.0 - smoothstep(0.08, 0.30, brdf.roughness);
                specOcc = lerp(specOcc, 1.0, conductor * narrowLobe);
                float3 environmentBrdf = EnvironmentBRDFSpecular(brdf, Pow4(1.0 - nDotV));
                float3 specular = SampleSpecular(input.uv, positionWS, normalWS, smoothness);
                return half4(specular * environmentBrdf * (specOcc * specFade * _WorldGiFarParams.w), 0);
            }
            ENDHLSL
        }

    }
}
