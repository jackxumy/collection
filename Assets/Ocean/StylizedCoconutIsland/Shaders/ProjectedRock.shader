Shader "Stylized Coconut Island/Projected Rock"
{
    Properties
    {
        _BaseMap ("Projected rock colour", 2D) = "white" {}
        _BaseColor ("Tint", Color) = (1, 1, 1, 1)
        [Normal] _BumpMap ("Authored mesh normal", 2D) = "bump" {}
        _BumpScale ("Normal strength", Range(0, 1)) = 0.7
        _Smoothness ("Smoothness", Range(0, 1)) = 0.12
        _Metallic ("Metallic", Range(0, 1)) = 0
        _SpecColor ("Specular", Color) = (0.04, 0.04, 0.04, 1)
        _ProjectionSize ("World metres per tile", Float) = 20
        _ProjectionSharpness ("Projection blend", Range(1, 8)) = 3
        _TopMask ("Authored top-layer mask", 2D) = "black" {}
        _TopTint ("Moss tint", Color) = (0.42, 0.58, 0.21, 1)
        _TopAmount ("Moss coverage", Range(0, 1)) = 0
        _MossWorldScale ("World metres per moss tile (0 uses mesh UV)", Float) = 0
        [HideInInspector] _Cull ("Cull", Float) = 2
        [HideInInspector] _Surface ("Surface", Float) = 0
        [HideInInspector] _Cutoff ("Cutoff", Float) = 0.5
        [HideInInspector] _ZWrite ("Depth write", Float) = 1
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForwardOnly" }
            Cull [_Cull]
            ZWrite On
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex LitPassVertex
            #pragma fragment RockFragment
            #pragma shader_feature_local _NORMALMAP
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #define REQUIRES_WORLD_SPACE_POS_INTERPOLATOR
            #define _SPECULAR_SETUP 1
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitForwardPass.hlsl"

            TEXTURE2D(_TopMask);
            SAMPLER(sampler_TopMask);
            float _ProjectionSize, _MossWorldScale;
            half _ProjectionSharpness, _TopAmount;
            half4 _TopTint;

            half4 RockFragment(Varyings input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                float3 normal = NormalizeNormalPerPixel(input.normalWS);
                float3 weights = pow(abs(normal), _ProjectionSharpness);
                weights /= max(dot(weights, 1.0), 1e-4);
                float3 p = input.positionWS / max(_ProjectionSize, 0.01);
                half3 rock =
                    SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.zy).rgb * weights.x +
                    SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.xz).rgb * weights.y +
                    SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, p.xy).rgb * weights.z;
                float2 mossUV = _MossWorldScale > 0
                    ? input.positionWS.xz / _MossWorldScale
                    : input.uv;
                half moss = SAMPLE_TEXTURE2D(_TopMask, sampler_TopMask, mossUV).r * _TopAmount;
                moss *= smoothstep(0.25h, 0.8h, normal.y);
                SurfaceData surface = (SurfaceData)0;
                surface.albedo = lerp(rock * _BaseColor.rgb, rock * _TopTint.rgb, moss);
                surface.specular = _SpecColor.rgb;
                surface.smoothness = _Smoothness;
                surface.normalTS = SampleNormal(input.uv, TEXTURE2D_ARGS(_BumpMap, sampler_BumpMap), _BumpScale);
                surface.occlusion = 1;
                surface.alpha = 1;
                InputData data;
                InitializeInputData(input, surface.normalTS, data);
                half4 color = UniversalFragmentPBR(data, surface);
                color.rgb = MixFog(color.rgb, data.fogCoord);
                return color;
            }
            ENDHLSL
        }
        UsePass "Universal Render Pipeline/Lit/ShadowCaster"
        UsePass "Universal Render Pipeline/Lit/DepthOnly"
        UsePass "Universal Render Pipeline/Lit/DepthNormals"
    }
}
