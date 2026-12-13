Shader "Collection/VoxelSandbox/VoxelDeferred"
{
    Properties
    {
        _AlbedoArray ("Albedo Array", 2DArray) = "" {}
        _NormalArray ("Normal Array", 2DArray) = "" {}
        _SpecularArray ("Specular Array", 2DArray) = "" {}
        _NormalStrength ("Normal Strength", Range(0, 1.5)) = 0.85
        _AlphaCutoff ("Alpha Cutoff", Range(0.1, 0.9)) = 0.35
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        TEXTURE2D_ARRAY(_AlbedoArray);
        SAMPLER(sampler_AlbedoArray);
        TEXTURE2D_ARRAY(_NormalArray);
        SAMPLER(sampler_NormalArray);
        TEXTURE2D_ARRAY(_SpecularArray);
        SAMPLER(sampler_SpecularArray);

        CBUFFER_START(UnityPerMaterial)
            float _NormalStrength;
            float _AlphaCutoff;
        CBUFFER_END

        float4 _VoxelSelectedBlock; // xyz = selected block floor coord, w = 1 if active

        struct VoxelAttributes
        {
            float3 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float4 tangentOS  : TANGENT;
            float2 uv         : TEXCOORD0;
            float4 data       : TEXCOORD1; // x = tile index, y = modelFlags (0=solid, 1=leaf, 2=doubleSided, 4..4.25=plant wind), z = emissionScale, w = unused
            half4  color      : COLOR;     // rgb = biome/block tint, a = corner geometric AO
        };

        struct VoxelVaryings
        {
            float4 positionCS : SV_POSITION;
            float3 positionWS : TEXCOORD0;
            float3 normalWS   : TEXCOORD1;
            float4 tangentWS  : TEXCOORD2;
            float2 uv         : TEXCOORD3;
            float4 data       : TEXCOORD4;
            half4  color      : TEXCOORD5;
        };

        float3 ApplyPlantWind(float3 posWS, float modelFlag)
        {
            if (modelFlag > 4.001)
            {
                float weight = saturate((modelFlag - 4.0) * 4.0);
                float phase = _Time.y * 2.1 + posWS.x * 0.7 + posWS.z * 0.55;
                posWS.x += sin(phase) * 0.065 * weight;
                posWS.z += cos(phase * 0.85) * 0.05 * weight;
            }
            return posWS;
        }

        VoxelVaryings VoxelVert(VoxelAttributes input)
        {
            VoxelVaryings output;
            float3 posWS = TransformObjectToWorld(input.positionOS);
            posWS = ApplyPlantWind(posWS, input.data.y);
            output.positionWS = posWS;
            output.positionCS = TransformWorldToHClip(posWS);
            output.normalWS = TransformObjectToWorldNormal(input.normalOS);
            output.tangentWS = float4(TransformObjectToWorldDir(input.tangentOS.xyz), input.tangentOS.w);
            output.uv = input.uv;
            output.data = input.data;
            output.color = input.color;
            return output;
        }

        void DecodeLabPbr(
            VoxelVaryings input,
            out half3 albedo,
            out half alpha,
            out float3 normalWS,
            out half metallic,
            out half smoothness,
            out half occlusion,
            out half3 emission,
            bool highlight = true)
        {
            float tile = round(input.data.x);
            half4 baseTex = SAMPLE_TEXTURE2D_ARRAY(_AlbedoArray, sampler_AlbedoArray, input.uv, tile);
            alpha = baseTex.a;

            // Only alpha-test foliage / plants / cutout blocks.
            if (input.data.y > 0.5)
                clip(alpha - _AlphaCutoff);

            albedo = baseTex.rgb * input.color.rgb;

            // Subtle wireframe highlight on targeted block in Play mode.
            if (highlight && _VoxelSelectedBlock.w > 0.5)
            {
                float3 cell = floor(input.positionWS - normalize(input.normalWS) * 0.01);
                if (all(abs(cell - _VoxelSelectedBlock.xyz) < 0.25))
                {
                    float3 f = frac(input.positionWS);
                    float3 edge = min(f, 1.0 - f);
                    float minEdge = min(min(edge.x + edge.y, edge.y + edge.z), edge.x + edge.z);
                    if (minEdge < 0.055)
                        albedo = lerp(albedo, half3(1.0, 1.0, 1.0), 0.72);
                }
            }

            // LabPBR _n: RG = DirectX normal XY, B = material AO, A = height
            half4 nTex = SAMPLE_TEXTURE2D_ARRAY(_NormalArray, sampler_NormalArray, input.uv, tile);
            float2 nxy = (nTex.rg * 2.0 - 1.0) * _NormalStrength;
            nxy.y = -nxy.y; // DirectX Y-down -> OpenGL/Unity tangent space
            float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));

            float3 N = normalize(input.normalWS);
            float3 T = normalize(input.tangentWS.xyz);
            float3 B = normalize(cross(N, T) * input.tangentWS.w);
            normalWS = normalize(T * nxy.x + B * nxy.y + N * nz);

            // LabPBR _s: R = perceptual smoothness, G = F0 / metal (>= 230/255 = metal), A = emission (0..1)
            half4 sTex = SAMPLE_TEXTURE2D_ARRAY(_SpecularArray, sampler_SpecularArray, input.uv, tile);
            metallic = sTex.g >= (229.5 / 255.0) ? 1.0h : 0.0h;
            half rawSmooth = saturate(sTex.r);
            // Dry dielectric response retains the calibrated range of glazed and polished materials.
            smoothness = metallic > 0.5h ? rawSmooth : rawSmooth * lerp(0.65h, 1.0h, smoothstep(0.35h, 0.68h, rawSmooth));

            // Gentle screen-space normal & smoothness variance damping (Toksvig mipmaps + sub-pixel
            // microfacet roughness variance suppress both tile grout aliasing and sand-grain specular sparkle).
            float3 normalDx = ddx(normalWS);
            float3 normalDy = ddy(normalWS);
            float variance = saturate(0.50 * (dot(normalDx, normalDx) + dot(normalDy, normalDy)));
            float smoothDx = ddx(smoothness);
            float smoothDy = ddy(smoothness);
            float smoothVar = saturate(0.85 * (smoothDx * smoothDx + smoothDy * smoothDy));
            float roughness = (1.0 - smoothness) * (1.0 - smoothness);
            roughness = sqrt(saturate(roughness * roughness + min(0.65 * variance, 0.14) + min(smoothVar, 0.35)));
            smoothness = (half)(1.0 - sqrt(roughness));

            // Combine LabPBR material AO with subtle geometric vertex corner AO (WorldGI SSILVB provides full near/far occlusion).
            occlusion = saturate(nTex.b * lerp(0.82h, 1.0h, input.color.a));

            half texEmit = sTex.a;
            half blockEmit = (half)input.data.z;
            // Respect LabPBR metallic frames (sTex.g >= 0.85 with sTex.a == 0) so recessed LED light frames stay crisp metal while diffusers glow.
            half totalEmit = texEmit > 0.01h
                ? max(texEmit * 2.0h, blockEmit * texEmit)
                : (blockEmit > 0.01h && metallic < 0.5h ? blockEmit : 0.0h);
            emission = totalEmit > 0.01h ? albedo * totalEmit : half3(0, 0, 0);
        }
        ENDHLSL

        Pass
        {
            Name "WorldGiVoxelize"
            Tags { "LightMode" = "WorldGiVoxelize" }
            Cull Off
            ZWrite Off
            ZTest Always
            ColorMask 0

            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex VoxelizeVert
            #pragma fragment VoxelizeFrag
            #include "../../GI/WorldGI/FarField/Shaders/WorldGiVoxelRaster.hlsl"

            VoxelVaryings VoxelizeVert(VoxelAttributes input)
            {
                VoxelVaryings output = VoxelVert(input);
                output.positionCS = WorldGiVoxelPositionCS(output.positionWS);
                return output;
            }

            half4 VoxelizeFrag(VoxelVaryings input) : SV_Target
            {
                // Discard thin cross-quad grass/flowers (data.y >= 4.0) so they do not fill 0.25m solid voxels,
                // while keeping solid blocks, cacti, and tree canopies for physically accurate shadows and bounce.
                if (input.data.y >= 4.0)
                    discard;

                half3 albedo, emission;
                half alpha, metallic, smoothness, occlusion;
                float3 shadingNormal;
                DecodeLabPbr(input, albedo, alpha, shadingNormal, metallic, smoothness, occlusion, emission, false);

                // Share the exact same PBR diffuse/specular voxelization formula as triangle meshes.
                // Mark alpha-cutout foliage (data.y == 1) as porous so tree canopies transmit dappled sky/sunlight.
                bool porousFoliage = (input.data.y > 0.5 && input.data.y < 1.5);
                WorldGiWriteVoxelPbr(input.positionWS, normalize(input.normalWS), albedo, metallic, smoothness, emission, porousFoliage);
                return 0;
            }
            ENDHLSL
        }

        // Pass 0: URP 14 Deferred GBuffer Pass (Primary path for WorldGI!)
        Pass
        {
            Name "GBuffer"
            Tags { "LightMode" = "UniversalGBuffer" }

            ZWrite On
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma exclude_renderers gles gles3 glcore
            #pragma vertex VoxelVert
            #pragma fragment VoxelGBufferFrag

            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/UnityGBuffer.hlsl"

            FragmentOutput VoxelGBufferFrag(VoxelVaryings input, half facing : VFACE)
            {
                if (facing < 0)
                    input.normalWS = -input.normalWS;

                half3 albedo;
                half alpha;
                float3 normalWS;
                half metallic;
                half smoothness;
                half occlusion;
                half3 emission;
                DecodeLabPbr(input, albedo, alpha, normalWS, metallic, smoothness, occlusion, emission);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.alpha = 1.0h;
                surfaceData.metallic = metallic;
                surfaceData.specular = half3(0.04h, 0.04h, 0.04h);
                surfaceData.smoothness = smoothness;
                surfaceData.occlusion = occlusion;
                surfaceData.emission = emission;

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.normalWS = normalWS;
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                // SampleSH stays compatible with native URP when WorldGI is disabled (T6 isolation);
                // WorldGiSandbox sets RenderSettings.ambientIntensity = 0 so WorldGI owns 100% of indirect lighting.
                inputData.bakedGI = SampleSH(normalWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);

                BRDFData brdfData;
                InitializeBRDFData(surfaceData.albedo, surfaceData.metallic, surfaceData.specular, surfaceData.smoothness, surfaceData.alpha, brdfData);

                Light mainLight = GetMainLight(inputData.shadowCoord, inputData.positionWS, inputData.shadowMask);
                MixRealtimeAndBakedGI(mainLight, inputData.normalWS, inputData.bakedGI, inputData.shadowMask);
                half3 color = GlobalIllumination(brdfData, inputData.bakedGI, surfaceData.occlusion, inputData.positionWS, inputData.normalWS, inputData.viewDirectionWS);
                color += surfaceData.emission;

                return BRDFDataToGbuffer(brdfData, inputData, surfaceData.smoothness, color, surfaceData.occlusion);
            }
            ENDHLSL
        }

        // Pass 1: Forward fallback (Scene View / non-Deferred cameras)
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            ZWrite On
            ZTest LEqual
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VoxelVert
            #pragma fragment VoxelForwardFrag

            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            half4 VoxelForwardFrag(VoxelVaryings input, half facing : VFACE) : SV_Target
            {
                if (facing < 0)
                    input.normalWS = -input.normalWS;

                half3 albedo;
                half alpha;
                float3 normalWS;
                half metallic;
                half smoothness;
                half occlusion;
                half3 emission;
                DecodeLabPbr(input, albedo, alpha, normalWS, metallic, smoothness, occlusion, emission);

                SurfaceData surfaceData = (SurfaceData)0;
                surfaceData.albedo = albedo;
                surfaceData.alpha = 1.0h;
                surfaceData.metallic = metallic;
                surfaceData.specular = half3(0.04h, 0.04h, 0.04h);
                surfaceData.smoothness = smoothness;
                surfaceData.occlusion = occlusion;
                surfaceData.emission = emission;

                InputData inputData = (InputData)0;
                inputData.positionWS = input.positionWS;
                inputData.normalWS = normalWS;
                inputData.viewDirectionWS = GetWorldSpaceNormalizeViewDir(input.positionWS);
                inputData.shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                inputData.bakedGI = SampleSH(normalWS);
                inputData.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(input.positionCS);

                return UniversalFragmentPBR(inputData, surfaceData);
            }
            ENDHLSL
        }

        // Pass 2: ShadowCaster
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }

            ZWrite On
            ZTest LEqual
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VoxelShadowVert
            #pragma fragment VoxelShadowFrag
            #pragma multi_compile _ _CASTING_PUNCTUAL_LIGHT_SHADOW

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            float3 _LightDirection;
            float3 _LightPosition;

            VoxelVaryings VoxelShadowVert(VoxelAttributes input)
            {
                VoxelVaryings output = VoxelVert(input);
                // Solid block backfaces (interior walls/ceilings facing away from sun) keep zero normal bias
                // so 1-block-thick enclosed rooms never separate at wall-floor/wall-roof corners in the shadow map.
                float3 shadowPosWS = output.positionWS;
                float3 lightDir = _LightDirection;
                #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                    lightDir = normalize(_LightPosition - shadowPosWS);
                #endif
                if (input.data.y < 0.5 && dot(output.normalWS, lightDir) < 0.0)
                {
                    shadowPosWS += lightDir * _ShadowBias.xxx;
                }
                else
                {
                    shadowPosWS = ApplyShadowBias(shadowPosWS, output.normalWS, lightDir);
                }
                output.positionCS = TransformWorldToHClip(shadowPosWS);
                #if UNITY_REVERSED_Z
                output.positionCS.z = min(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #else
                output.positionCS.z = max(output.positionCS.z, UNITY_NEAR_CLIP_VALUE);
                #endif
                return output;
            }

            half4 VoxelShadowFrag(VoxelVaryings input) : SV_Target
            {
                #if defined(_CASTING_PUNCTUAL_LIGHT_SHADOW)
                    if (input.data.z > 0.01 && all(abs(input.positionWS - _LightPosition) <= 0.501))
                        discard;
                #endif
                if (input.data.y > 0.5)
                {
                    half alpha = SAMPLE_TEXTURE2D_ARRAY(_AlbedoArray, sampler_AlbedoArray, input.uv, round(input.data.x)).a;
                    clip(alpha - _AlphaCutoff);
                }
                return 0;
            }
            ENDHLSL
        }

        // Pass 3: DepthOnly
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            ZWrite On
            ColorMask 0
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VoxelVert
            #pragma fragment VoxelDepthFrag

            half4 VoxelDepthFrag(VoxelVaryings input) : SV_Target
            {
                if (input.data.y > 0.5)
                {
                    half alpha = SAMPLE_TEXTURE2D_ARRAY(_AlbedoArray, sampler_AlbedoArray, input.uv, round(input.data.x)).a;
                    clip(alpha - _AlphaCutoff);
                }
                return 0;
            }
            ENDHLSL
        }

        // Pass 4: DepthNormals (Used by WorldGI NearField Hi-Z SSILVB & SSR!)
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }

            ZWrite On
            Cull Off

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VoxelVert
            #pragma fragment VoxelDepthNormalsFrag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Packing.hlsl"

            half4 VoxelDepthNormalsFrag(VoxelVaryings input, half facing : VFACE) : SV_Target
            {
                if (facing < 0)
                    input.normalWS = -input.normalWS;

                if (input.data.y > 0.5)
                {
                    half alpha = SAMPLE_TEXTURE2D_ARRAY(_AlbedoArray, sampler_AlbedoArray, input.uv, round(input.data.x)).a;
                    clip(alpha - _AlphaCutoff);
                }

                float3 n = normalize(input.normalWS);
                #if defined(_GBUFFER_NORMALS_OCT)
                return half4(PackFloat2To888(saturate(PackNormalOctQuadEncode(n) * 0.5 + 0.5)), 0);
                #else
                return half4(n, 0);
                #endif
            }
            ENDHLSL
        }
    }
}
