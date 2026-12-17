Shader "Water"
{
    Properties
    {
        [Toggle] _HorizonFade ("Blend into sky at horizon", Float) = 1
        _Roughness ("Reflection roughness", Range(0.08, 0.65)) = 0.18
        _ScatterColor ("Water scatter albedo (linear RGB)", Vector) = (0.034, 0.076, 0.109, 0)
        _CapillaryStrength ("Capillary ripples (smallest waves)", Range(0, 1)) = 0.45
        _SharpCrestStrength ("Sharp crest strength (selected waves)", Range(0, 2)) = 1.65
        _SubsurfaceStrength ("Crest subsurface scattering", Range(0, 12)) = 0.85
        _HazeDensity ("Marine haze extinction (1/km)", Range(0, 1)) = 0.035
    }

    SubShader
    {
        // Read the opaque colour and depth before writing the displaced interface.
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Transparent-100" }
        Cull Off
        ZWrite On

        HLSLINCLUDE
        #include "WaterVertex.hlsl"
        ENDHLSL

        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            Blend SrcAlpha OneMinusSrcAlpha, One OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            half4 Frag(Varyings input) : SV_Target
            {
                float3 cameraPosition = GetCameraPositionWS();
                float3 toPixel = input.positionWS - cameraPosition;
                float distanceToEye = max(length(toPixel), 1e-4);
                float3 eye = toPixel / distanceToEye;
                float2 rest = input.restXZ;
                float pixelWidth;
                float2 waterDx, waterDy;
                IslandShoreSample shore = SampleIslandShore(input.positionWS);
                float shoreOpacity = ClipIslandWater(input.positionWS, shore);

                bool joinSky = OceanHorizonRay(eye, cameraPosition.y);
                float fade = 0.0;
                if (joinSky)
                {
                    // Radial distances reach the shared background before either
                    // boundary without tracing the square skirt into the image.
                    float skirtExtent = length(input.skirtXZ) / _WaveSettings.w;
                    float clipExtent = distanceToEye * _ProjectionParams.w;
                    // Keep the final join when the optional broad fade is off.
                    float start = lerp(0.85, 0.65, _HorizonFade);
                    fade = smoothstep(start, 0.95, max(skirtExtent, clipExtent));
                    // The background already includes atmospheric scattering.
                    // Leave it visible instead of overwriting distant clouds.
                    [branch] if (fade >= 1.0) return 0;
                }

                SeaSample sea = evaluateSeaPixel(rest, input.positionWS, eye, distanceToEye, pixelWidth, waterDx, waterDy);
                float2 rippleSlope = 0.0;
                float2 interactionUV = (input.positionWS.xz - _ShoreInteractionBounds.xy) * _ShoreInteractionBounds.zw;
                bool interacts = _ShoreInteractionBounds.z > 0.0 && all(abs(interactionUV - .5) < .5);
                [branch] if (interacts)
                {
                    float outside = _IslandSolutionReady > .5 ?
                        smoothstep(.43,.49,length(IslandSimulationUV(input.positionWS.xz)-.5)) : 1;
                    rippleSlope = outside*ShoreRippleSlope(input.positionWS.xz, pixelWidth);
                    float3 rippleNormal = float3(rippleSlope.x, 0.0, rippleSlope.y);
                    sea.normal = SafeNormalize(sea.normal - rippleNormal);
                    sea.reflectionNormal = SafeNormalize(sea.reflectionNormal - rippleNormal);
                }
                // The underside transmits sky only inside the water-to-air Snell window.
                float3 face = cross(ddx(input.positionWS),ddy(input.positionWS));
                if (dot(eye,face) * sign(face.y) > 0)
                {
                    float3 n = sea.normal;
                    float3 skyRay = refract(eye,-n,1.333);
                    float3 inner = _OceanBodyColor.rgb * OceanSkyAmbient(input.positionWS.y);
                    if (dot(skyRay,skyRay) < .5) return half4(WaterPathColor(inner,cameraPosition,eye,distanceToEye),shoreOpacity);
                    float cosWater = saturate(dot(eye,n));
                    float cosAir = saturate(dot(skyRay,n));
                    float2 a = float2(1.333*cosWater,cosWater);
                    float2 b = float2(cosAir,1.333*cosAir);
                    float2 r = (a-b)/max(a+b,1e-4);
                    float3 sky = SampleOceanSky(skyRay,0,input.positionWS.y);
                    float sunRadius;
                    float disc = SkyDiscCoverage(skyRay,SkyApparentSunDirection(_CollectionSunDirection,input.positionWS.y),sunRadius);
                    sky += disc * _CollectionSunColor * CloudSunVisibility(input.positionWS) * 32 * _CollectionDaylight;
                    return half4(WaterPathColor(lerp(sky,inner,saturate(.5*dot(r,r))),cameraPosition,eye,distanceToEye),shoreOpacity);
                }
                float3 light = _CollectionDaylight > 0.03
                    ? SkyApparentSunDirection(_CollectionSunDirection, GetCameraPositionWS().y)
                    : -_CollectionSunDirection;
                OceanFoam foam = EvaluateOceanFoam(input.positionWS, -eye, sea.normal, shore, waterDx, waterDy);
                float3 color = ShadeOcean(sea, input.positionWS, -eye, light, pixelWidth, shore,
                    GetNormalizedScreenSpaceUV(input.positionCS), foam);
                float3 horizon = OceanHorizonSky(eye, input.positionWS.y);
                color = ApplyOceanHaze(color, horizon, distanceToEye);

                [branch] if (fade > 0.0)
                    color = lerp(color, DistantOceanRadiance(eye, cameraPosition.y), fade);
                else if (!joinSky)
                    color = lerp(color, horizon, 0.35 * _HorizonFade *
                        smoothstep(_WaveSettings.w * 0.8, _WaveSettings.w, length(toPixel.xz)));

                float spread = max(length(ddx(eye)),length(ddy(eye)));
                float4 air = WorldVolume(cameraPosition,eye,distanceToEye,spread);
                return half4(air.rgb + air.a*color, shoreOpacity);
            }
            ENDHLSL
        }

        // URP may use a depth prepass when SSAO requests normals or when the
        // platform cannot copy opaque depth. Use the displaced surface in both passes.
        Pass
        {
            Name "WaterDepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DepthFrag
            float DepthFrag(Varyings input) : SV_Target
            {
                ClipIslandWater(input.positionWS, SampleIslandShore(input.positionWS));
                return input.positionCS.z;
            }
            ENDHLSL
        }

        Pass
        {
            Name "WaterDepthNormals"
            Tags { "LightMode"="DepthNormalsOnly" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment DepthNormalsFrag
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT

            half4 DepthNormalsFrag(Varyings input) : SV_Target
            {
                float3 normal = SafeNormalize(cross(ddx(input.positionWS), ddy(input.positionWS)));
                float pixelWidth = max(length(ddx(input.restXZ)),length(ddy(input.restXZ)));
                IslandShoreSample shore = SampleIslandShore(input.positionWS);
                ClipIslandWater(input.positionWS, shore);
                normal *= normal.y < 0.0 ? -1.0 : 1.0;
                // Match the forward pass on steep breakers instead of exposing each triangle.
                if (_IslandSolutionReady > .5)
                {
                    float2 world = input.positionWS.xz;
                    float weight = 1-smoothstep(.43,.49,length(IslandSimulationUV(world)-.5));
                    [branch] if (weight > 0)
                    {
                        float2 slope = OpticalWave(world,max(.08,pixelWidth)).yz;
                        normal = SafeNormalize(lerp(normal,SafeNormalize(float3(-slope.x,1,-slope.y)),weight));
                    }
                }
                #if defined(_GBUFFER_NORMALS_OCT)
                    float2 octNormal = PackNormalOctQuadEncode(normal);
                    return half4(PackFloat2To888(saturate(octNormal * 0.5 + 0.5)), 0.0);
                #else
                    return half4(normal, 0.0);
                #endif
            }
            ENDHLSL
        }
    }
}
