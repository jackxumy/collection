Shader "Hidden/Collection/WorldGI/Composite"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "../Core/Shaders/WorldGiCommon.hlsl"
        #include "../FarField/Shaders/WorldGiConeTrace.hlsl"

        TEXTURE2D(_WorldGiResolvedBounce);
        TEXTURE2D(_WorldGiBentNormalRaw);
        TEXTURE2D(_WorldGiResolvedGeo);
        TEXTURE2D(_WorldGiPrevRadiance);
        TEXTURE2D(_WorldGiHiZDepth);
        TEXTURE2D(_WorldGiForwardAlbedo);
        TEXTURE2D(_WorldGiCaptureSource);
        TEXTURE2D(_WorldGiSpecularFiltered);
        SAMPLER(sampler_WorldGi_point_clamp);
        SAMPLER(sampler_WorldGi_linear_clamp);

        float4 _WorldGiStylizeParams; // x = bounceSaturation, y = shadowTintStrength, z = isDeferred, w = hasForwardAlbedo
        float4 _WorldGiShadowTint;    // rgb = stylized dark tint
        float4 _WorldGiFarParams;     // x = enableFarField, y = farFieldStrength, z = farSkyStrength, w = specularWeight
        float4 _WorldGiSkyColor;      // rgb = linear sky irradiance
        float4x4 _WorldGiInvVP;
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
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/UnityGBuffer.hlsl"

            TEXTURE2D_X(_GBuffer0);
            TEXTURE2D_X(_GBuffer1);
            TEXTURE2D_X(_GBuffer2);

            half4 FragComposite(Varyings input) : SV_Target
            {
                float depth = SampleSceneDepth(input.uv);
                if (!WorldGiIsValidDepth(depth))
                    return 0;

                float4 resolved = SAMPLE_TEXTURE2D_LOD(_WorldGiResolvedBounce, sampler_WorldGi_linear_clamp, input.uv, 0);
                float3 nearBounce = resolved.rgb;
                float visibility = saturate(resolved.a);
                float3 posWS = WorldGiReconstructWorldPos(input.uv, depth, _WorldGiInvVP);
                float3 bentNormalWS = normalize(SAMPLE_TEXTURE2D_LOD(_WorldGiBentNormalRaw, sampler_WorldGi_point_clamp, input.uv, 0).xyz);

                // Far-field dynamic voxel cone tracing: G_diffuse = ΔG_near + V * G_far(N_bent)
                float3 farIrradiance = 0.0;
                if (_WorldGiFarParams.x > 0.5 && _WorldGiFarParams.y > 1e-4)
                {
                    float3 sky = _WorldGiSkyColor.rgb * _WorldGiFarParams.z;
                    farIrradiance = WorldGiTraceFarFieldDiffuse(posWS, bentNormalWS, bentNormalWS, sky) * _WorldGiFarParams.y;
                }

                float3 combinedDiffuse = nearBounce + visibility * farIrradiance;
                float3 stylizedBounce = WorldGiStylizeBounce(combinedDiffuse, _WorldGiStylizeParams.x);

                // Optional stylized dark-corner tint (0 by default = physically neutral PBR).
                float3 stylizedTint = _WorldGiShadowTint.rgb * ((1.0 - visibility) * _WorldGiStylizeParams.y);
                float3 irradiance = stylizedBounce + stylizedTint;

                half3 diffuseAlbedo = half3(0.5, 0.5, 0.5);
                half3 specularF0 = half3(0.04, 0.04, 0.04);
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

                if (!gotAlbedo && _WorldGiStylizeParams.z > 0.5)
                {
                    half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_WorldGi_point_clamp, input.uv, 0);
                    half4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_WorldGi_point_clamp, input.uv, 0);
                    BRDFData brdf = BRDFDataFromGbuffer(g0, g1, g2);
                    diffuseAlbedo = brdf.diffuse;
                    specularF0 = brdf.specular;
                }

                float3 outColor = diffuseAlbedo * irradiance;

                // Indirect Specular GI (Hi-Z SSR + Voxel Fallback) modulated by Schlick Fresnel & Lagarde Specular Occlusion.
                if (_WorldGiFarParams.w > 1e-4)
                {
                    float4 specSample = SAMPLE_TEXTURE2D_LOD(_WorldGiSpecularFiltered, sampler_WorldGi_linear_clamp, input.uv, 0);
                    float smoothness = saturate(specSample.a);
                    if (smoothness > 0.05)
                    {
                        float perceptualRoughness = 1.0 - smoothness;
                        float roughness = max(0.04, perceptualRoughness * perceptualRoughness);
                        float3 viewDirWS = normalize(_WorldSpaceCameraPos - posWS);
                        float nDotV = saturate(dot(bentNormalWS, viewDirWS));

                        // Grazing Fresnel with roughness attenuation (Sébastien Lagarde)
                        float3 fresnel = specularF0 + (max(smoothness.xxx, specularF0) - specularF0) * pow(1.0 - nDotV, 5.0);
                        float specOcc = WorldGiSpecularOcclusion(nDotV, visibility, roughness);
                        outColor += specSample.rgb * fresnel * (specOcc * _WorldGiFarParams.w);
                    }
                }

                return half4(outColor, 0);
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
                    float depth = SampleSceneDepth(input.uv);
                    if (!WorldGiIsValidDepth(depth))
                        return half4(0, 0, 0, 1);
                    float3 posWS = WorldGiReconstructWorldPos(input.uv, depth, _WorldGiInvVP);
                    float3 bentNormalWS = normalize(SAMPLE_TEXTURE2D_LOD(_WorldGiBentNormalRaw, sampler_WorldGi_point_clamp, input.uv, 0).xyz);
                    float3 sky = _WorldGiSkyColor.rgb * _WorldGiFarParams.z;
                    float3 farG = WorldGiTraceFarFieldDiffuse(posWS, bentNormalWS, bentNormalWS, sky) * _WorldGiFarParams.y;
                    return half4(farG, 1.0);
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
    }
}
