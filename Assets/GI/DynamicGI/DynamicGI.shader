Shader "Hidden/Collection/Dynamic Global Illumination"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest Always

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/GlobalSamplers.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareNormalsTexture.hlsl"
        #include "GiTrace.hlsl"
        Texture3D<uint> _GiNormal;
        #define GI_LOAD_NORMAL(voxel) _GiNormal[voxel]
        #include "GiVolume.hlsl"

        // Probe-resolution buffers. Diffuse: rgb = irradiance / PI, a = eye depth. Specular: rgb = prefiltered radiance.
        TEXTURE2D(_DynamicGIProbe);
        TEXTURE2D(_DynamicGIProbeSpecular);
        TEXTURE2D(_DynamicGISampleOffset);
        float4 _DynamicGIJitter; // integer Halton offset in pixels, block spacing, enabled
        TEXTURE2D(_DynamicGIHistorySpecular);
        TEXTURE2D(_DynamicGIResolved);
        TEXTURE2D(_DynamicGIResolvedSpecular);
        float4 _DynamicGIProbeSize;
        float _DynamicGIStaticView;
        float _DynamicGIRoughReflections;
        TEXTURE2D(_GiPreviousMoments);
        TEXTURE2D(_GiCurrentNormal);
        TEXTURE2D(_GiCurrentMoments);
        TEXTURE2D(_GiAtrousDiffuse);
        TEXTURE2D(_GiAtrousVariance);
        int _GiAtrousStep;
        float _GiGeometryHistory;
        float _GiSpecularUpsample;
        float _GiFireflyRejection;
        float _GiTemporalFireflies, _GiMotionSpike;
        int _GiSkipStage;
        int _GiStratifiedGather;
        int _GiHistoryClampMode;
        float _GiReflectionFilter;
        float _GiHasFilteredVariance;
        TEXTURE2D(_GiObjectMotion);
        float _GiObjectMotionAvailable;
        float4x4 _GiPreviousObjectToWorld;
        // DYNAMIC_GI_REFERENCE: brute-force path traced ground truth (no caches, unbiased accumulation).
        #if defined(DYNAMIC_GI_REFERENCE)
            #define GI_REFERENCE 1
        #else
            #define GI_REFERENCE 0
        #endif

        static const float3 Luma = float3(0.2126, 0.7152, 0.0722);

        struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };
        Varyings Vert(uint id : SV_VertexID)
        {
            Varyings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(id);
            output.uv = GetFullScreenTriangleTexCoord(id);
            return output;
        }

        bool GiReceiver(float2 uv, out float3 position, out float3 normal, out float eyeDepth, out float smoothness)
        {
            float depth = SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, sampler_PointClamp, uv, 0).r;
            float4 packed = SAMPLE_TEXTURE2D_X_LOD(_CameraNormalsTexture, sampler_PointClamp, uv, 0);
            normal = packed.xyz;
            smoothness = saturate(packed.a);
            position = 0;
            eyeDepth = 0;
            if (abs(depth - UNITY_RAW_FAR_CLIP_VALUE) < 1e-6 || dot(normal, normal) < 0.25)
                return false;
            #if !UNITY_REVERSED_Z
                depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
            #endif
            position = ComputeWorldSpacePosition(uv, depth, UNITY_MATRIX_I_VP);
            eyeDepth = -mul(UNITY_MATRIX_V, float4(position, 1.0)).z;
            normal = normalize(normal);
            return true;
        }

        bool GiReceiver(float2 uv, out float3 position, out float3 normal, out float eyeDepth)
        {
            float smoothness;
            return GiReceiver(uv, position, normal, eyeDepth, smoothness);
        }

        #include "GiHybrid.hlsl"

        // Screen probes (Lumen screen probe gather), produced by GiScreenProbes.compute this frame.
        StructuredBuffer<float4> _GiProbeHeaders;
        StructuredBuffer<float4> _GiProbeSH;
        StructuredBuffer<int> _GiAdaptiveIndex;
        int _DynamicGIScreenProbes;
        #define GI_PROBE_HEADER(i) _GiProbeHeaders[i]
        #define GI_PROBE_SH(i) _GiProbeSH[i]
        #define GI_ADAPTIVE_INDEX(i) _GiAdaptiveIndex[i]
        #include "GiScreenProbeCommon.hlsl"

        #include "GiGatherLighting.hlsl"

        struct Pair { float4 diffuse : SV_Target0; float4 specular : SV_Target1; };

        float2 ResolveSampleUv(float2 probeUv)
        {
            if (GI_REFERENCE || _DynamicGIJitter.w < 0.5)
                return probeUv;
            float2 block = floor(probeUv * _DynamicGIProbeSize.xy);
            float2 offset = LOAD_TEXTURE2D(_DynamicGISampleOffset, (int2)block).xy;
            return all(offset == 0.0) ? probeUv : ProbeSampleUv(block, offset);
        }

        Pair GatherAt(Varyings input, float2 sampleUv, out float reflectionDistance)
        {
            Pair output = (Pair)0;
            reflectionDistance = 0.0;
            float3 position, normal;
            float depth, smoothness;
            if (GiReceiver(sampleUv, position, normal, depth, smoothness))
            {
                GiLightingSamples lighting = GiGatherLighting((uint2)input.positionCS.xy, sampleUv, position, normal,
                    depth, smoothness, GetWorldSpaceNormalizeViewDir(position));
                output.diffuse = lighting.diffuse;
                output.specular = lighting.specular;
                reflectionDistance = lighting.reflectionDistance;
            }
            return output;
        }

        Pair Gather(Varyings input)
        {
            float reflectionDistance;
            return GatherAt(input, input.uv, reflectionDistance);
        }

        struct JitteredGather
        {
            float4 diffuse : SV_Target0;
            float4 specular : SV_Target1;
            float4 offset : SV_Target2;
        };

        JitteredGather GatherJittered(Varyings input)
        {
            JitteredGather output;
            float2 offset;
            float2 uv = GiSelectGatherSample((uint2)input.positionCS.xy, input.uv, offset);
            float reflectionDistance;
            Pair lighting = GatherAt(input, uv, reflectionDistance);
            output.offset = float4(offset, reflectionDistance / _DynamicGIDistance, 0.0);
            output.diffuse = lighting.diffuse;
            output.specular = lighting.specular;
            return output;
        }

        // Full-resolution geometry copy that compute passes can read: world position + eye depth, normal + smoothness.
        Pair Geometry(Varyings input)
        {
            Pair output;
            output.diffuse = 0;
            output.specular = 0;
            float3 position, normal;
            float depth, smoothness;
            if (GiReceiver(input.uv, position, normal, depth, smoothness))
            {
                output.diffuse = float4(position, depth);
                output.specular = float4(normal, smoothness);
            }
            return output;
        }

        float3 ToYCoCg(float3 c) { return float3(dot(c, float3(0.25, 0.5, 0.25)), dot(c, float3(0.5, 0.0, -0.5)), dot(c, float3(-0.25, 0.5, -0.25))); }
        float3 FromYCoCg(float3 c) { return float3(c.x + c.y - c.z, c.x + c.z, c.x - c.y - c.z); }

        float3 GiClampColorSpace(float3 color)
        {
            if (_GiHistoryClampMode == 2)
                color /= 1.0 + dot(color, Luma);
            return ToYCoCg(color);
        }

        float3 GiClampHistory(float3 history, float3 low, float3 high)
        {
            if (_GiHistoryClampMode == 1)
                return history;
            float3 color = max(0.0, FromYCoCg(clamp(GiClampColorSpace(history), low, high)));
            if (_GiHistoryClampMode == 2)
                color /= max(1e-4, 1.0 - dot(color, Luma));
            return color;
        }

        float2 EncodeHistoryNormal(float3 normal)
        {
            return PackNormalOctQuadEncode(normal) * 0.5 + 0.5;
        }

        float3 DecodeHistoryNormal(float2 encoded)
        {
            return UnpackNormalOctQuadEncode(encoded * 2.0 - 1.0);
        }

        float GiVariance(float2 moments)
        {
            return max(0.0, moments.y - moments.x * moments.x);
        }

        static const float GiAtrousWeights[5] = { 0.0625, 0.25, 0.375, 0.25, 0.0625 };

        float2 GiClampProbe(float2 index)
        {
            return clamp(index, 0.0, _DynamicGIProbeSize.xy - 1.0);
        }

        float4 GiReadDiffuse(float2 index)
        {
            return LOAD_TEXTURE2D(_GiAtrousDiffuse, (int2)GiClampProbe(index));
        }

        float GiReadVariance(float2 index)
        {
            int2 tap = (int2)GiClampProbe(index);
            if (_GiAtrousStep == 1)
                return GiVariance(LOAD_TEXTURE2D(_GiCurrentMoments, tap).rg);
            return LOAD_TEXTURE2D(_GiAtrousVariance, tap).r;
        }

        int _GiInspectSupport;
        Pair Atrous(Varyings input)
        {
            float2 index = floor(input.uv * _DynamicGIProbeSize.xy);
            int2 pixel = (int2)index;
            float4 center = GiReadDiffuse(index);
            float centerVariance = GiReadVariance(index);
            Pair output;
            output.diffuse = center;
            output.specular = centerVariance.xxxx;
            float dz = max(abs(ddx(center.a)), abs(ddy(center.a)));
            float count = LOAD_TEXTURE2D(_DynamicGIResolvedSpecular, pixel).a;
            float support = 0.0;
            float strength = 1.0 - smoothstep(_GiAtrousStep == 1 ? 12.0 : 8.0, 20.0, count);
            if (_GiInspectSupport != 0)
                output.diffuse = 0.0;
            if (center.a <= 0.0 || strength <= 0.0)
                return output;

            float3 normal = DecodeHistoryNormal(LOAD_TEXTURE2D(_GiCurrentNormal, pixel).rg);
            float depthScale = min(dz, 0.03 + center.a * 0.012) * _GiAtrousStep + 0.015;
            float variance = 0.0;
            [unroll] for (int row = -1; row <= 1; ++row)
            [unroll] for (int col = -1; col <= 1; ++col)
            {
                float gaussian = (row == 0 ? 0.5 : 0.25) * (col == 0 ? 0.5 : 0.25);
                variance += gaussian * GiReadVariance(index + float2(col, row));
            }
            float lumaScale = 4.0 * sqrt(variance) + 0.001;
            float centerLuma = dot(center.rgb, Luma);
            float3 sum = 0.0;
            float sumVariance = 0.0;
            float total = 0.0;
            [unroll] for (int y = -2; y <= 2; ++y)
            [unroll] for (int x = -2; x <= 2; ++x)
            {
                float2 tap = GiClampProbe(index + float2(x, y) * _GiAtrousStep);
                float4 other = GiReadDiffuse(tap);
                if (other.a <= 0.0)
                    continue;
                float3 otherNormal = DecodeHistoryNormal(LOAD_TEXTURE2D(_GiCurrentNormal, (int2)tap).rg);
                float weight = GiAtrousWeights[x + 2] * GiAtrousWeights[y + 2]
                    * exp(-abs(other.a - center.a) / depthScale)
                    * pow(saturate(dot(normal, otherNormal)), 128.0)
                    * exp(-abs(dot(other.rgb, Luma) - centerLuma) / lumaScale);
                if (_GiInspectSupport != 0 && any(tap != index))
                    support = max(support, weight);
                sum += other.rgb * weight;
                sumVariance += GiReadVariance(tap) * weight * weight;
                total += weight;
            }
            output.diffuse = float4(lerp(center.rgb, sum / max(total, 1e-5), strength), center.a);
            if (_GiInspectSupport != 0)
                output.diffuse = float4(ResolveSampleUv(input.uv), support / 0.140625, count);
            output.specular = lerp(centerVariance, sumVariance / max(total * total, 1e-6), strength).xxxx;
            return output;
        }

        float GiLowHistoryBox(float2 uv, float3 normal, float depth, float3 current, float gamma,
            out float3 lo, out float3 hi)
        {
            float2 basePixel = floor(uv * _DynamicGIProbeSize.xy - 0.5);
            float variance = 0.0;
            float count = 0.0;
            lo = hi = GiClampColorSpace(current);
            [unroll] for (int y = 0; y <= 1; ++y)
            [unroll] for (int x = 0; x <= 1; ++x)
            {
                int2 tap = (int2)GiClampProbe(basePixel + float2(x, y));
                float4 color = LOAD_TEXTURE2D(_DynamicGIResolved, tap);
                float3 other = DecodeHistoryNormal(LOAD_TEXTURE2D(_GiCurrentNormal, tap).rg);
                if (color.a <= 0.0 || abs(color.a - depth) > 0.05 + depth * 0.02 || dot(normal, other) < 0.9)
                    continue;
                float3 ycocg = GiClampColorSpace(color.rgb);
                lo = min(lo, ycocg);
                hi = max(hi, ycocg);
                variance += _GiHasFilteredVariance > 0.5 ? LOAD_TEXTURE2D(_GiAtrousVariance, tap).r :
                    GiVariance(LOAD_TEXTURE2D(_GiCurrentMoments, tap).rg);
                count += 1.0;
            }
            float sigma = sqrt(max(0.0, variance) / max(1.0, count));
            if (_GiHistoryClampMode == 2)
                sigma /= 1.0 + dot(max(0.0, current), Luma);
            lo -= gamma * sigma;
            hi += gamma * sigma;
            return count;
        }

        struct ResolveOutput
        {
            float4 diffuse : SV_Target0;
            float4 specular : SV_Target1;
            #if defined(DYNAMIC_GI_GEOMETRY_HISTORY)
                float2 normal : SV_Target2;
                float2 moments : SV_Target3;
            #endif
        };

        bool GiReproject(float2 receiverUv, float2 historyUv, float3 position,
            out float2 previousUv, out float previousDepth)
        {
            if (_GiObjectMotionAvailable > 0.5)
            {
                float4 moved = SAMPLE_TEXTURE2D_LOD(_GiObjectMotion, sampler_PointClamp, receiverUv, 0);
                if (moved.a > 0.5)
                {
                    previousUv = moved.xy;
                    previousDepth = moved.z;
                    return previousDepth > 0.0 && all(previousUv > 0.0) && all(previousUv < 1.0);
                }
            }
            float4 previousClip = mul(_DynamicGIPreviousVP, float4(position, 1.0));
            previousUv = previousClip.xy / max(previousClip.w, 1e-6) * 0.5 + 0.5;
            #if UNITY_UV_STARTS_AT_TOP
                previousUv.y = 1.0 - previousUv.y;
            #endif
            previousUv = lerp(previousUv, historyUv, _DynamicGIStaticView);
            previousDepth = -mul(_DynamicGIPreviousView, float4(position, 1.0)).z;
            return previousClip.w > 0.0 && all(previousUv > 0.0) && all(previousUv < 1.0);
        }

        // Bilinear history fetch with per-tap depth and normal confidence.
        float4 FetchHistory(TEXTURE2D_PARAM(history, unusedSampler), float2 previousUv, float expectedDepth, float3 normal,
            out float weightSum, out float2 lumaMoments)
        {
            float depthTolerance = 0.035 + expectedDepth * 0.012;
            float2 coord = clamp(previousUv * _DynamicGIProbeSize.xy - 0.5, 0.0, _DynamicGIProbeSize.xy - 1.0);
            float2 base = floor(coord);
            float2 fraction = frac(coord);
            float4 sum = 0.0;
            lumaMoments = 0.0;
            weightSum = 0.0;
            [unroll] for (int y = 0; y <= 1; ++y)
            [unroll] for (int x = 0; x <= 1; ++x)
            {
                float2 offset = float2(x, y);
                float2 uv = (min(base + offset, _DynamicGIProbeSize.xy - 1.0) + 0.5) * _DynamicGIProbeSize.zw;
                float4 depthTap = SAMPLE_TEXTURE2D_LOD(_DynamicGIHistory, sampler_PointClamp, uv, 0);
                float4 value = SAMPLE_TEXTURE2D_LOD(history, sampler_PointClamp, uv, 0);
                float2 bilinear = lerp(1.0 - fraction, fraction, offset);
                float confidence = 1.0 - smoothstep(0.55, 1.0, abs(depthTap.a - expectedDepth) / depthTolerance);
                #if defined(DYNAMIC_GI_GEOMETRY_HISTORY)
                    float2 encoded = SAMPLE_TEXTURE2D_LOD(_GiPreviousNormal, sampler_PointClamp, uv, 0).rg;
                    if (_GiGeometryHistory > 0.5)
                        confidence *= dot(normal, DecodeHistoryNormal(encoded)) > 0.9 ? 1.0 : 0.0;
                #endif
                float weight = depthTap.a > 0.0 ? bilinear.x * bilinear.y * confidence : 0.0;
                #if defined(DYNAMIC_GI_GEOMETRY_HISTORY)
                    lumaMoments += SAMPLE_TEXTURE2D_LOD(_GiPreviousMoments, sampler_PointClamp, uv, 0).rg * weight;
                #endif
                sum += value * weight;
                weightSum += weight;
            }
            lumaMoments /= max(weightSum, 1e-4);
            return sum / max(weightSum, 1e-4);
        }

        ResolveOutput Resolve(Varyings input)
        {
            ResolveOutput output = (ResolveOutput)0;
            float4 center = SAMPLE_TEXTURE2D_LOD(_DynamicGIProbe, sampler_PointClamp, input.uv, 0);
            float4 centerSpecular = SAMPLE_TEXTURE2D_LOD(_DynamicGIProbeSpecular, sampler_PointClamp, input.uv, 0);
            float3 position, normal;
            float depth;
            float2 sampleUv = ResolveSampleUv(input.uv);
            if (center.a <= 0.0 || !GiReceiver(sampleUv, position, normal, depth))
                return output;
            #if GI_REFERENCE
            {
                // Plain running mean of independent frames (static view only).
                float4 previousDiffuse = SAMPLE_TEXTURE2D_LOD(_DynamicGIHistory, sampler_PointClamp, input.uv, 0);
                float4 previousSpecular = SAMPLE_TEXTURE2D_LOD(_DynamicGIHistorySpecular, sampler_PointClamp, input.uv, 0);
                float count = _DynamicGIUseHistory > 0.5 && _DynamicGIStaticView > 0.5 ? previousSpecular.a + 1.0 : 1.0;
                output.diffuse = float4(lerp(previousDiffuse.rgb, center.rgb, 1.0 / count), center.a);
                output.specular = float4(lerp(previousSpecular.rgb, centerSpecular.rgb, 1.0 / count), count);
                return output;
            }
            #endif

            // Edge-aware spatial filter (energy preserving) plus YCoCg moments for history clamping.
            float3 sum = center.rgb, sumSpecular = centerSpecular.rgb;
            float total = 1.0, totalSpecular = 1.0;
            float3 m1 = GiClampColorSpace(center.rgb), m2 = m1 * m1;
            float3 s1 = GiClampColorSpace(centerSpecular.rgb), s2 = s1 * s1;
            float moments = 1.0, specularMoments = 1.0;
            float centerReflectionDistance = 0.0;
            if (_GiReflectionFilter > 0.5)
                centerReflectionDistance = LOAD_TEXTURE2D(_DynamicGISampleOffset, (int2)input.positionCS.xy).z * _DynamicGIDistance;
            float centerLuma = dot(center.rgb, Luma);
            float2 lumaMoments = float2(centerLuma, centerLuma * centerLuma);
            [branch] if ((_GiSkipStage & 8) == 0)
            [unroll] for (int y = -1; y <= 1; ++y)
            [unroll] for (int x = -1; x <= 1; ++x)
            {
                if (x == 0 && y == 0)
                    continue;
                float2 uv = clamp(input.uv + float2(x, y) * _DynamicGIProbeSize.zw,
                    0.5 * _DynamicGIProbeSize.zw, 1.0 - 0.5 * _DynamicGIProbeSize.zw);
                float4 neighbor = SAMPLE_TEXTURE2D_LOD(_DynamicGIProbe, sampler_PointClamp, uv, 0);
                float4 neighborSpecular = SAMPLE_TEXTURE2D_LOD(_DynamicGIProbeSpecular, sampler_PointClamp, uv, 0);
                float3 otherPosition, otherNormal;
                float otherDepth;
                if (neighbor.a <= 0.0 || !GiReceiver(ResolveSampleUv(uv), otherPosition, otherNormal, otherDepth))
                    continue;
                float geometry = pow(saturate(dot(normal, otherNormal)), 8.0) *
                    exp(-abs(dot(otherPosition - position, normal)) / (0.015 + depth * 0.012));
                sum += neighbor.rgb * geometry;
                total += geometry;
                float lobe = geometry * exp(-abs(neighborSpecular.a - centerSpecular.a) * 8.0);
                if (centerReflectionDistance > 0.0)
                {
                    int2 neighborPixel = (int2)floor(uv * _DynamicGIProbeSize.xy);
                    float distanceToHit = LOAD_TEXTURE2D(_DynamicGISampleOffset, neighborPixel).z * _DynamicGIDistance;
                    float roughness = centerSpecular.a;
                    float bandwidth = 0.05 + 0.5 * roughness * roughness * centerReflectionDistance;
                    float radius = lerp(0.40, 1.5, saturate(roughness * centerReflectionDistance / max(depth, 0.1)));
                    float radial = dot(float2(x, y), float2(x, y));
                    lobe *= exp(-abs(distanceToHit - centerReflectionDistance) / bandwidth - radial / (2.0 * radius * radius));
                }
                sumSpecular += neighborSpecular.rgb * lobe;
                totalSpecular += lobe;
                float3 c = GiClampColorSpace(neighbor.rgb), s = GiClampColorSpace(neighborSpecular.rgb);
                m1 += c * geometry; m2 += c * c * geometry;
                float specularWeight = centerReflectionDistance > 0.0 ? lobe : geometry;
                s1 += s * specularWeight; s2 += s * s * specularWeight;
                specularMoments += specularWeight;
                moments += geometry;
                float luma = dot(neighbor.rgb, Luma);
                lumaMoments += float2(luma, luma * luma) * geometry;
            }
            float3 diffuse = sum / total;
            float3 specular = sumSpecular / totalSpecular;
            float3 mean = m1 / moments, sigma = sqrt(max(0.0, m2 / moments - mean * mean));
            float3 meanSpecular = s1 / specularMoments, sigmaSpecular = sqrt(max(0.0, s2 / specularMoments - meanSpecular * meanSpecular));
            float roughness = centerSpecular.a;
            float historyLength = 1.0;
            float2 updatedMoments = lumaMoments / moments;

            // A single bright gather sample can move the mean and the clipping box together. Estimate
            // the diffuse cap from the other samples on this surface, leaving the center out.
            if (_GiFireflyRejection > 0.5 && total >= 3.0)
            {
                float2 centerMoments = float2(centerLuma, centerLuma * centerLuma);
                float2 nearby = (lumaMoments - centerMoments) / (total - 1.0);
                float deviation = sqrt(max(0.0, nearby.y - nearby.x * nearby.x));
                float cap = max(3.0 * nearby.x, nearby.x + 4.0 * deviation + 0.015);
                float scale = min(1.0, cap / max(centerLuma, 1e-5));
                if (scale < 1.0)
                {
                    float3 bounded = center.rgb * scale;
                    diffuse = (sum - center.rgb + bounded) / total;
                    float3 original = GiClampColorSpace(center.rgb);
                    float3 replacement = GiClampColorSpace(bounded);
                    mean = (m1 - original + replacement) / moments;
                    sigma = sqrt(max(0.0, (m2 - original * original + replacement * replacement) / moments - mean * mean));
                    centerLuma *= scale;
                    lumaMoments = lumaMoments - centerMoments + float2(centerLuma, centerLuma * centerLuma);
                    updatedMoments = lumaMoments / moments;
                }
            }

            float2 previousUv;
            float expectedDepth;
            if (_DynamicGIUseHistory > 0.5 && GiReproject(sampleUv, input.uv, position, previousUv, expectedDepth))
            {
                float valid;
                float2 previousMoments, unusedMoments;
                float4 history = FetchHistory(TEXTURE2D_ARGS(_DynamicGIHistory, sampler_PointClamp),
                    previousUv, expectedDepth, normal, valid, previousMoments);
                float unused;
                float4 historySpecular = FetchHistory(TEXTURE2D_ARGS(_DynamicGIHistorySpecular, sampler_PointClamp),
                    previousUv, expectedDepth, normal, unused, unusedMoments);
                if (valid > 0.05)
                {
                    float motion = length((previousUv - input.uv) * _DynamicGIProbeSize.xy);
                    // Clamp to the local distribution: tolerant when static (long accumulation), tight while moving.
                    float gamma = _GiGeometryHistory > 0.5 ? lerp(1.25, 2.5, saturate(valid))
                        : lerp(2.5, 1.25, saturate(motion));
                    float3 clamped = GiClampHistory(history.rgb, mean - gamma * sigma, mean + gamma * sigma);
                    float3 clampedSpecular = GiClampHistory(historySpecular.rgb,
                        meanSpecular - gamma * sigmaSpecular, meanSpecular + gamma * sigmaSpecular);
                    float maximumLength = _DynamicGIStaticView > 0.5 ? 64.0 :
                        (_GiGeometryHistory > 0.5 ? 32.0 : lerp(32.0, 8.0, saturate(motion * 0.5)));
                    historyLength = min(historySpecular.a * saturate(valid) + 1.0, maximumLength);
                    float alpha = 1.0 / historyLength;
                    if (historyLength >= 4.0)
                        updatedMoments = lerp(previousMoments, float2(centerLuma, centerLuma * centerLuma), alpha);
                    // Glossy reflections move with the view: cap their history by roughness.
                    float alphaSpecular = max(alpha, lerp(0.35, 0.05, saturate(roughness * 2.0)));
                    diffuse = lerp(clamped, diffuse, alpha);
                    specular = lerp(clampedSpecular, specular, alphaSpecular);
                }
            }
            output.diffuse = float4(diffuse, center.a);
            output.specular = float4(specular, historyLength);
            #if defined(DYNAMIC_GI_GEOMETRY_HISTORY)
                output.normal = EncodeHistoryNormal(normal);
                output.moments = updatedMoments;
            #endif
            return output;
        }

        // Joint bilateral upsample to the camera resolution, consumed by the opaque materials.
        Pair Upsample(Varyings input)
        {
            Pair output;
            output.diffuse = 0;
            output.specular = 0;
            float3 position, normal;
            float depth, smoothness;
            if (!GiReceiver(input.uv, position, normal, depth, smoothness))
                return output;
            float2 coord = clamp(input.uv * _DynamicGIProbeSize.xy - 0.5, 0.0, _DynamicGIProbeSize.xy - 1.0);
            float2 base = floor(coord);
            if (_DynamicGIJitter.w > 0.5)
                base = floor(clamp(input.uv * _GiScreenSize.xy / _DynamicGIJitter.z - 0.5,
                    0.0, _DynamicGIProbeSize.xy - 1.0));
            float3 diffuse = 0.0, specular = 0.0, bestDiffuse = 0.0, bestSpecular = 0.0;
            float total = 0.0, best = -1.0;
            float specularTotal = 0.0, bestSpecularMatch = -1.0;
            [unroll] for (int y = -1; y <= 2; ++y)
            [unroll] for (int x = -1; x <= 2; ++x)
            {
                float2 tap = clamp(base + float2(x, y), 0.0, _DynamicGIProbeSize.xy - 1.0);
                float2 uv = (tap + 0.5) * _DynamicGIProbeSize.zw;
                float4 probe = SAMPLE_TEXTURE2D_LOD(_DynamicGIResolved, sampler_PointClamp, uv, 0);
                if (probe.a <= 0.0)
                    continue;
                float2 sampleUv = ResolveSampleUv(uv);
                float2 d = _DynamicGIJitter.w > 0.5 ? abs(sampleUv - input.uv) * _GiScreenSize.xy / _DynamicGIJitter.z
                    : abs(tap - coord);
                float spatial = saturate(1.5 - d.x) * saturate(1.5 - d.y);
                float3 otherPosition, otherNormal;
                float otherDepth, otherSmoothness;
                if (!GiReceiver(sampleUv, otherPosition, otherNormal, otherDepth, otherSmoothness))
                    continue;
                float3 probeSpecular = SAMPLE_TEXTURE2D_LOD(_DynamicGIResolvedSpecular, sampler_PointClamp, uv, 0).rgb;
                float geometry = pow(saturate(dot(normal, otherNormal)), 10.0) *
                    exp(-abs(dot(otherPosition - position, normal)) / (0.01 + depth * 0.006));
                float weight = spatial * geometry;
                diffuse += probe.rgb * weight;
                total += weight;
                // Glossy and rough surfaces can share a depth plane. Keep their reflection lobes separate.
                float materialWeight = _GiSpecularUpsample > 0.5
                    ? 1.0 - smoothstep(0.035, 0.18, abs(smoothness - otherSmoothness)) : 1.0;
                float specularWeight = weight * materialWeight;
                specular += probeSpecular * specularWeight;
                specularTotal += specularWeight;
                // Best geometric match (plane distance first, normal second), used where no tap matches well.
                float match = exp(-abs(dot(otherPosition - position, normal)) / (0.02 + depth * 0.02)) *
                    (0.25 + saturate(dot(normal, otherNormal))) * (0.5 + spatial);
                if (match > best)
                {
                    best = match;
                    bestDiffuse = probe.rgb;
                }
                float specularMatch = match * materialWeight;
                if (specularMatch > bestSpecularMatch)
                {
                    bestSpecularMatch = specularMatch;
                    bestSpecular = probeSpecular;
                }
            }
            // Thin features (chair legs, blinds) often have no matching low-res sample: averaging the mismatched
            // neighbourhood mixed in the surface behind them and flickered; take the single closest match instead.
            if (total > 0.02)
            {
                output.diffuse = float4(diffuse / total, 1.0);
                float3 reflection = _GiSpecularUpsample > 0.5
                    ? lerp(output.diffuse.rgb, specular / max(1e-5, specularTotal), smoothstep(0.02, 0.12, specularTotal))
                    : specular / total;
                output.specular = float4(reflection, 1.0);
            }
            else if (best >= 0.0)
            {
                output.diffuse = float4(bestDiffuse, 1.0);
                output.specular = float4(_GiSpecularUpsample > 0.5 && bestSpecularMatch < 0.001 ? bestDiffuse : bestSpecular, 1.0);
            }
            return output;
        }
        // Full-resolution temporal accumulation (Lumen resolves its screen probe gather at full resolution too): the
        // low-res resolve cannot stabilise what the upsample does at thin features, and its 3x3 clamp at 1/4
        // resolution lets low-frequency noise boil through.
        TEXTURE2D(_DynamicGIUpsampled);
        TEXTURE2D(_DynamicGIUpsampledSpecular);
        TEXTURE2D(_DynamicGIFullHistory);          // rgb diffuse, a eye depth
        TEXTURE2D(_DynamicGIFullHistorySpecular);  // rgb specular, a history length
        float _DynamicGIFullHistoryValid;

        float4 FetchFullHistory(TEXTURE2D_PARAM(history, unusedSampler), float2 previousUv, float expectedDepth, out float weightSum)
        {
            float depthTolerance = 0.03 + expectedDepth * 0.01;
            float2 coord = clamp(previousUv * _GiScreenSize.xy - 0.5, 0.0, _GiScreenSize.xy - 1.0);
            float2 base = floor(coord);
            float2 fraction = frac(coord);
            float4 sum = 0.0;
            weightSum = 0.0;
            [unroll] for (int y = 0; y <= 1; ++y)
            [unroll] for (int x = 0; x <= 1; ++x)
            {
                float2 offset = float2(x, y);
                float2 uv = (min(base + offset, _GiScreenSize.xy - 1.0) + 0.5) * _GiScreenSize.zw;
                float depthTap = SAMPLE_TEXTURE2D_LOD(_DynamicGIFullHistory, sampler_PointClamp, uv, 0).a;
                float2 bilinear = lerp(1.0 - fraction, fraction, offset);
                float confidence = 1.0 - smoothstep(0.5, 1.0, abs(depthTap - expectedDepth) / depthTolerance);
                float weight = depthTap > 0.0 ? bilinear.x * bilinear.y * confidence : 0.0;
                sum += SAMPLE_TEXTURE2D_LOD(history, sampler_PointClamp, uv, 0) * weight;
                weightSum += weight;
            }
            return sum / max(weightSum, 1e-4);
        }

        float3 GiLimitTemporalSpike(float3 radiance, float3 history)
        {
            float currentLuma = dot(radiance, Luma);
            // The bake carries stable diffuse sky, so only the smaller realtime component needs headroom.
            float limit = _GiBakedDiffuseSky != 0 ? 1.45 * dot(history, Luma) + 0.009
                : 1.75 * dot(history, Luma) + 0.015;
            return radiance * min(1.0, limit / max(1e-5, currentLuma));
        }

        int _GiInspectHistory, _GiFallbackBox;
        Pair FullTemporal(Varyings input)
        {
            Pair output;
            output.diffuse = 0;
            output.specular = 0;
            float3 position, normal;
            float depth, smoothness;
            if (!GiReceiver(input.uv, position, normal, depth, smoothness))
                return output;
            float3 diffuse = SAMPLE_TEXTURE2D_LOD(_DynamicGIUpsampled, sampler_PointClamp, input.uv, 0).rgb;
            float3 specular = SAMPLE_TEXTURE2D_LOD(_DynamicGIUpsampledSpecular, sampler_PointClamp, input.uv, 0).rgb;
            #if defined(DYNAMIC_GI_REFERENCE)
                // The reference accumulates its own unbiased mean at probe resolution.
                output.diffuse = float4(diffuse, depth);
                output.specular = float4(specular, 1.0);
                return output;
            #endif
            // 3x3 neighbourhood moments (YCoCg) for the history clamp.
            float3 m1 = 0.0, m2 = 0.0, s1 = 0.0, s2 = 0.0;
            [unroll] for (int y = -1; y <= 1; ++y)
            [unroll] for (int x = -1; x <= 1; ++x)
            {
                float2 uv = input.uv + float2(x, y) * _GiScreenSize.zw;
                float3 c = GiClampColorSpace(SAMPLE_TEXTURE2D_LOD(_DynamicGIUpsampled, sampler_PointClamp, uv, 0).rgb);
                float3 s = GiClampColorSpace(SAMPLE_TEXTURE2D_LOD(_DynamicGIUpsampledSpecular, sampler_PointClamp, uv, 0).rgb);
                m1 += c; m2 += c * c;
                s1 += s; s2 += s * s;
            }
            m1 /= 9.0; m2 /= 9.0; s1 /= 9.0; s2 /= 9.0;
            float3 sigma = sqrt(max(0.0, m2 - m1 * m1)), sigmaSpecular = sqrt(max(0.0, s2 - s1 * s1));
            float historyLength = 1.0;
            float accepted = 0.0, taps = -1.0;
            float2 previousUv;
            float expectedDepth;
            if (_DynamicGIFullHistoryValid > 0.5 && GiReproject(input.uv, input.uv, position, previousUv, expectedDepth))
            {
                float valid;
                float4 history = FetchFullHistory(TEXTURE2D_ARGS(_DynamicGIFullHistory, sampler_PointClamp), previousUv, expectedDepth, valid);
                accepted = valid;
                float unused;
                float4 historySpecular = FetchFullHistory(TEXTURE2D_ARGS(_DynamicGIFullHistorySpecular, sampler_PointClamp), previousUv, expectedDepth, unused);
                if (valid > 0.05)
                {
                    float motion = length((previousUv - input.uv) * _GiScreenSize.xy);
                    // Loose when static (the input is already filtered), tight under motion to avoid ghosting.
                    float gamma = lerp(3.0, 1.25, saturate(motion * 0.25));
                    float3 lo = m1 - gamma * sigma;
                    float3 hi = m1 + gamma * sigma;
                    if (_GiGeometryHistory > 0.5)
                    {
                        float3 probeLo, probeHi;
                        taps = GiLowHistoryBox(input.uv, normal, depth, diffuse, lerp(1.0, 2.5, saturate(valid)), probeLo, probeHi);
                        // Keep the upsampled 3x3 moments when no compatible probe survives.
                        if (taps > 0.0 || _GiFallbackBox == 0)
                        {
                            lo = probeLo;
                            hi = probeHi;
                        }
                    }
                    float3 clamped = GiClampHistory(history.rgb, lo, hi);
                    float3 clampedSpecular = GiClampHistory(historySpecular.rgb,
                        s1 - gamma * sigmaSpecular, s1 + gamma * sigmaSpecular);
                    float maximumLength = _GiGeometryHistory > 0.5 ? 32.0 :
                        (_DynamicGIStaticView > 0.5 ? 32.0 : lerp(16.0, 4.0, saturate(motion * 0.1)));
                    historyLength = min(historySpecular.a * saturate(valid) + 1.0, maximumLength);
                    float alpha = 1.0 / historyLength;
                    float alphaSpecular = max(alpha, lerp(0.25, 0.04, saturate((1.0 - smoothness) * 2.0)));
                    float3 previousDiffuse = history.rgb;
                    float3 previousSpecular = historySpecular.rgb;
                    diffuse = lerp(clamped, diffuse, alpha);
                    specular = lerp(clampedSpecular, specular, alphaSpecular);
                    // A new bright spike can shift both the incoming estimate and the current clamp box.
                    // Limit the resolved change only when the camera, scene, and receiving surface agree.
                    if (_GiTemporalFireflies > 0.5 && valid > 0.95 && historyLength >= 8.0)
                    {
                        diffuse = GiLimitTemporalSpike(diffuse, previousDiffuse);
                        specular = GiLimitTemporalSpike(specular, previousSpecular);
                    }
                    #if defined(DYNAMIC_GI_GEOMETRY_HISTORY)
                    if (_GiMotionSpike > 0.5)
                    {
                        float2 encoded = SAMPLE_TEXTURE2D_LOD(_GiPreviousNormal, sampler_PointClamp, previousUv, 0).rg;
                        float agreement = dot(normal, DecodeHistoryNormal(encoded));
                        float strength = smoothstep(0.9, 0.99, agreement) * saturate(valid) * saturate((historyLength - 1.0) / 7.0);
                        diffuse = lerp(diffuse, GiLimitTemporalSpike(diffuse, previousDiffuse), strength);
                        specular = lerp(specular, GiLimitTemporalSpike(specular, previousSpecular), strength);
                    }
                    #endif
                }
            }
            output.diffuse = float4(diffuse, depth);
            output.specular = float4(specular, historyLength);
            if (_GiInspectHistory != 0)
                output.diffuse = float4(accepted, historyLength, taps, 1.0);
            return output;
        }
        struct ObjectMotionVaryings
        {
            float4 positionCS : SV_POSITION;
            float3 previousWorld : TEXCOORD0;
            float eyeDepth : TEXCOORD1;
        };

        ObjectMotionVaryings ObjectMotionVertex(float3 position : POSITION)
        {
            ObjectMotionVaryings output;
            float3 world = TransformObjectToWorld(position);
            output.positionCS = TransformWorldToHClip(world);
            output.previousWorld = mul(_GiPreviousObjectToWorld, float4(position, 1.0)).xyz;
            output.eyeDepth = -TransformWorldToView(world).z;
            return output;
        }

        float4 ObjectMotionFragment(ObjectMotionVaryings input) : SV_Target
        {
            float2 uv = GetNormalizedScreenSpaceUV(input.positionCS);
            float eyeDepth = LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams);
            clip(0.008 + eyeDepth * 0.0008 - abs(input.eyeDepth - eyeDepth));
            float4 previousClip = mul(_DynamicGIPreviousVP, float4(input.previousWorld, 1.0));
            float2 previousUv = previousClip.xy / max(previousClip.w, 1e-6) * 0.5 + 0.5;
            #if UNITY_UV_STARTS_AT_TOP
                previousUv.y = 1.0 - previousUv.y;
            #endif
            float previousDepth = -mul(_DynamicGIPreviousView, float4(input.previousWorld, 1.0)).z;
            return float4(previousUv, previousDepth, 1.0);
        }
        ENDHLSL

        Pass
        {
            Name "Gather diffuse and specular"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Gather
            #pragma multi_compile_local_fragment _ DYNAMIC_GI_REFERENCE
            ENDHLSL
        }
        Pass
        {
            Name "Spatiotemporal resolve"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Resolve
            #pragma multi_compile_local_fragment _ DYNAMIC_GI_REFERENCE
            #pragma multi_compile_local_fragment _ DYNAMIC_GI_GEOMETRY_HISTORY
            ENDHLSL
        }
        Pass
        {
            Name "Bilateral upsample"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Upsample
            ENDHLSL
        }
        Pass
        {
            Name "Screen geometry"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Geometry
            ENDHLSL
        }
        Pass
        {
            Name "Full resolution temporal"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment FullTemporal
            #pragma multi_compile_local_fragment _ DYNAMIC_GI_GEOMETRY_HISTORY
            #pragma multi_compile_local_fragment _ DYNAMIC_GI_REFERENCE
            ENDHLSL
        }
        Pass
        {
            Name "Jittered gather diffuse and specular"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment GatherJittered
            ENDHLSL
        }
        Pass
        {
            Name "Variance guided atrous"
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Atrous
            ENDHLSL
        }
        Pass
        {
            Name "Dynamic object motion"
            Cull Back
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex ObjectMotionVertex
            #pragma fragment ObjectMotionFragment
            ENDHLSL
        }
    }
}
