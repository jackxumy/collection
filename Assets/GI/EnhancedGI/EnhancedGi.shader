Shader "Hidden/Collection/EnhancedGI"
{
    Properties { [HideInInspector] _EnhancedGiLitStencil("Lit Stencil Test", Int) = 3 }
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"

        float4 _EnhancedGiParams;
        float4x4 _EnhancedGiPreviousVP, _EnhancedGiPreviousInvVP;
        float _EnhancedGiHistoryValid, _EnhancedGiShowBounceCoverage, _EnhancedGiUseLtc;
        TEXTURE2D(_EnhancedGiLtcDiffuse);
        TEXTURE2D(_EnhancedGiLtcRadiance);
        TEXTURE2D(_EnhancedGiHistory);
        SAMPLER(sampler_EnhancedGi_point_clamp);

        struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

        Varyings Vert(uint id : SV_VertexID)
        {
            Varyings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(id);
            output.uv = GetFullScreenTriangleTexCoord(id);
            return output;
        }

        bool ReadSurface(float2 uv, out float3 position, out float depth)
        {
            depth = SampleSceneDepth(uv);
            #if UNITY_REVERSED_Z
                bool valid = depth > 0.000001;
            #else
                bool valid = depth < 0.999999;
                depth = lerp(UNITY_NEAR_CLIP_VALUE, 1, depth);
            #endif
            position = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
            return valid;
        }

        float2 ScreenRadius(float3 position)
        {
            float eye = max(0.05, -TransformWorldToView(position).z);
            float radius = 0.5 * _EnhancedGiParams.x * abs(_EnhancedGiParams.w);
            if (_EnhancedGiParams.w > 0) radius /= eye;
            return min(0.25, radius) * float2(_ScaledScreenParams.y / _ScaledScreenParams.x, 1);
        }

        uint Coverage(float cosine, float distance)
        {
            float lower = max(0, cosine - min(0.06, 0.15 * _EnhancedGiParams.x) / distance);
            uint end = (uint)min(32, ceil(32 * cosine * cosine));
            uint start = (uint)min(31, floor(32 * lower * lower));
            uint endMask = end == 32 ? 0xffffffffu : (1u << end) - 1u;
            return endMask & ~((1u << start) - 1u);
        }
        ENDHLSL

        Pass
        {
            Name "Visibility"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            float4 Frag(Varyings input) : SV_Target
            {
                float3 position;
                float depth;
                if (!ReadSurface(input.uv, position, depth)) return float4(1, depth, 0, 0);
                float3 normal = normalize(SampleSceneNormals(input.uv));
                float2 radius = ScreenRadius(position);
                float obscurance = 0;
                [unroll] for (int slice = 0; slice < 2; slice++)
                {
                    float angle = 0.39269908 + slice * 1.57079633;
                    float2 axis = float2(cos(angle), sin(angle)) * radius;
                    [unroll] for (int side = -1; side <= 1; side += 2)
                    {
                        uint covered = 0;
                        [unroll] for (int step = 1; step <= 2; step++)
                        {
                            float2 uv = input.uv + axis * (side * step / 2.0);
                            float3 other;
                            float otherDepth;
                            if (any(uv <= 0) || any(uv >= 1) || !ReadSurface(uv, other, otherDepth)) continue;
                            float3 delta = other - position;
                            float distance = length(delta);
                            if (distance < 0.02 || distance > _EnhancedGiParams.x) continue;
                            float cosine = saturate((dot(delta, normal) - 0.015) / distance);
                            if (cosine > 0) covered |= Coverage(cosine, distance);
                        }
                        obscurance += countbits(covered) / 128.0;
                    }
                }
                float visibility = 1 - _EnhancedGiParams.y * saturate(obscurance);
                if (_EnhancedGiHistoryValid > 0.5)
                {
                    float4 clip = mul(_EnhancedGiPreviousVP, float4(position, 1));
                    float2 uv = clip.xy / max(0.0001, clip.w);
                    #if UNITY_UV_STARTS_AT_TOP
                        uv.y = -uv.y;
                    #endif
                    uv = uv * 0.5 + 0.5;
                    if (clip.w > 0 && all(uv > 0) && all(uv < 1))
                    {
                        float4 previous = SAMPLE_TEXTURE2D_LOD(_EnhancedGiHistory, sampler_EnhancedGi_point_clamp, uv, 0);
                        float3 previousPosition = ComputeWorldSpacePosition(uv, previous.g, _EnhancedGiPreviousInvVP);
                        float3 previousNormal = UnpackNormalOctQuadEncode(previous.ba);
                        if (distance(position, previousPosition) < 0.035 && dot(normal, previousNormal) > 0.94)
                            visibility = lerp(visibility, clamp(previous.r, visibility - 0.035, visibility + 0.035), 0.75);
                    }
                }
                return float4(visibility, depth, PackNormalOctQuadEncode(normal));
            }
            ENDHLSL
        }

        Pass
        {
            Name "Gather Diffuse Bounce"

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/UnityGBuffer.hlsl"

            TEXTURE2D_X(_GBuffer0);
            TEXTURE2D_X(_GBuffer1);
            TEXTURE2D_X(_GBuffer2);

            half3 DiffuseColor(float2 uv)
            {
                half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_EnhancedGi_point_clamp, uv, 0);
                half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_EnhancedGi_point_clamp, uv, 0);
                half4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_EnhancedGi_point_clamp, uv, 0);
                return BRDFDataFromGbuffer(g0, g1, g2).diffuse;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 position;
                float depth;
                if (!ReadSurface(input.uv, position, depth)) return 0;
                float3 normal = normalize(SampleSceneNormals(input.uv));
                float2 radius = ScreenRadius(position);
                if (_EnhancedGiUseLtc > 0.5 &&
                    SAMPLE_TEXTURE2D_LOD(_EnhancedGiLtcDiffuse, sampler_EnhancedGi_point_clamp, input.uv, 0).a < 0.5)
                    return 0;
                half3 gathered = 0;
                [unroll] for (int i = 0; i < 8; ++i)
                {
                    float angle = i * 0.78539816;
                    float2 uv = input.uv + float2(cos(angle), sin(angle)) * radius * (i % 2 == 0 ? 0.35 : 0.7);
                    float3 source;
                    float sourceDepth;
                    if (any(uv <= 0) || any(uv >= 1) || !ReadSurface(uv, source, sourceDepth)) continue;
                    float3 delta = source - position;
                    float d = length(delta);
                    if (d < 0.04 || d > _EnhancedGiParams.x) continue;
                    float3 direction = delta / d;
                    float3 sourceNormal = normalize(SampleSceneNormals(uv));
                    half weight = saturate(dot(normal, direction)) * saturate(-dot(sourceNormal, direction));
                    weight *= saturate(1 - d / _EnhancedGiParams.x);
                    if (weight <= 0) continue;
                    float3 midpoint;
                    float midpointDepth;
                    if (ReadSurface((uv + input.uv) * 0.5, midpoint, midpointDepth) &&
                        TransformWorldToView(midpoint).z > TransformWorldToView((source + position) * 0.5).z + 0.08)
                        continue;
                    if (_EnhancedGiUseLtc > 0.5)
                    {
                        half3 outgoing = SAMPLE_TEXTURE2D_LOD(_EnhancedGiLtcRadiance,
                            sampler_EnhancedGi_point_clamp, uv, 0).rgb;
                        gathered += weight * outgoing;
                        continue;
                    }
                    float4 shadow = TransformWorldToShadowCoord(source);
                    #if defined(_MAIN_LIGHT_SHADOWS_SCREEN)
                        shadow = float4(uv, 0, 1);
                    #endif
                    Light light = GetMainLight(shadow);
                    // The fullscreen draw has no per-object unity_LightData. A directional light has unit falloff.
                    half3 incident = light.color * (saturate(dot(sourceNormal, light.direction)) *
                        light.shadowAttenuation);
                    gathered += weight * DiffuseColor(uv) * min(incident, 8.0);
                }
                return half4(gathered * (_EnhancedGiParams.z / 8), 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "Visibility Debug"
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            TEXTURE2D(_ScreenSpaceOcclusionTexture);

            half4 Frag(Varyings input) : SV_Target
            {
                half visibility = SAMPLE_TEXTURE2D_LOD(_ScreenSpaceOcclusionTexture,
                    sampler_EnhancedGi_point_clamp, input.uv, 0).r;
                return half4(visibility.xxx, 1);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Resolve Diffuse Bounce"
            Blend One One
            ColorMask RGB
            Stencil { Ref 32 ReadMask 96 Comp [_EnhancedGiLitStencil] Pass Keep }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/UnityGBuffer.hlsl"
            TEXTURE2D(_EnhancedGiIrradiance);
            TEXTURE2D_X(_GBuffer0);
            TEXTURE2D_X(_GBuffer1);
            TEXTURE2D_X(_GBuffer2);

            half4 Frag(Varyings input) : SV_Target
            {
                half4 ltcDiffuse = 0;
                if (_EnhancedGiUseLtc > 0.5)
                {
                    ltcDiffuse = SAMPLE_TEXTURE2D_LOD(_EnhancedGiLtcDiffuse, sampler_EnhancedGi_point_clamp, input.uv, 0);
                    if (ltcDiffuse.a < 0.5) return 0;
                }
                if (_EnhancedGiShowBounceCoverage > 0.5) return half4(0, 0.25, 0, 0);
                float3 position;
                float depth;
                if (!ReadSurface(input.uv, position, depth)) return 0;
                float3 normal = normalize(SampleSceneNormals(input.uv));
                uint width, height;
                _EnhancedGiIrradiance.GetDimensions(width, height);
                float2 extent = float2(width, height);
                float2 pixel = input.uv * extent - 0.5;
                float2 basePixel = floor(pixel);
                float2 fraction = frac(pixel);
                float3 sum = 0;
                float weights = 0;
                [unroll] for (uint i = 0; i < 4; ++i)
                {
                    float2 offset = float2(i & 1u, i >> 1u);
                    float2 uv = (basePixel + offset + 0.5) / extent;
                    float3 samplePosition;
                    float sampleDepth;
                    if (any(uv <= 0) || any(uv >= 1) || !ReadSurface(uv, samplePosition, sampleDepth)) continue;
                    float planeError = abs(dot(samplePosition - position, normal));
                    float normalMatch = dot(normal, normalize(SampleSceneNormals(uv)));
                    float2 spatialWeight = lerp(1 - fraction, fraction, offset);
                    float weight = spatialWeight.x * spatialWeight.y *
                        saturate(1 - planeError * 40) * saturate((normalMatch - 0.85) * 6.6667);
                    float4 sample = SAMPLE_TEXTURE2D_LOD(_EnhancedGiIrradiance, sampler_EnhancedGi_point_clamp, uv, 0);
                    sum += sample.rgb * weight;
                    weights += weight * sample.a;
                }
                if (_EnhancedGiUseLtc > 0.5)
                    return half4(ltcDiffuse.rgb * sum / max(weights, 0.25), 0);
                half4 g0 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer0, sampler_EnhancedGi_point_clamp, input.uv, 0);
                half4 g1 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer1, sampler_EnhancedGi_point_clamp, input.uv, 0);
                half4 g2 = SAMPLE_TEXTURE2D_X_LOD(_GBuffer2, sampler_EnhancedGi_point_clamp, input.uv, 0);
                return half4(BRDFDataFromGbuffer(g0, g1, g2).diffuse * sum / max(weights, 0.25), 0);
            }
            ENDHLSL
        }

    }
}
