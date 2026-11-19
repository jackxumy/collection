Shader "Water/Wave Seaweed"
{
    Properties
    {
        _BaseMap ("Base map", 2D) = "white" {}
        _BaseColor ("Base color", Color) = (0.66, 0.62, 0.40, 1)
        _Smoothness ("Smoothness", Range(0, 1)) = .28
        [HDR] _EmissionColor ("Emission", Color) = (.045, .04, .027, 1)
        _EmissionMap ("Emission map", 2D) = "white" {}
        _SeaweedHeight ("Blade height", Float) = .7
        _SeaweedBend ("Tip travel", Range(0, 1)) = .30
        [HideInInspector] _Surface ("Surface", Float) = 0
        [HideInInspector] _Cutoff ("Cutoff", Float) = .5
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Cull Off
        ZWrite On

        HLSLINCLUDE
        #define _EMISSION 1
        #define _ENVIRONMENTREFLECTIONS_OFF 1
        #include "Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl"
        #include "IslandShore.hlsl"

        float _SeaweedHeight;
        float _SeaweedBend;

        float3 SeaweedPosition(float3 positionOS)
        {
            float blade = saturate((positionOS.y - .015) / max(.05, _SeaweedHeight));
            float3 at = TransformObjectToWorld(float3(positionOS.x, 0, positionOS.z));
            IslandShoreSample shore = SampleIslandShore(at);
            if (shore.coverage <= 0.0 || blade <= 0.0) return positionOS;

            float depth = _IslandShoreLevels.z - at.y;
            float submerged = smoothstep(-.08, .20, depth);
            ShorePropagation wave = EvaluateShorePropagation(shore, at.xz);
            float phase = wave.phase;
            float2 travel = wave.direction;
            float2 across = float2(-travel.y, travel.x);
            float strength = submerged * shore.coverage * exp2(-max(depth, 0.0) / 7.5)
                * saturate(_CoastSwell.z * 1.7);
            float2 flow = travel * cos(phase) + across * (.24 * sin(phase + .75));
            float2 sway = flow * (strength * _SeaweedBend * blade * blade);
            return positionOS + TransformWorldToObjectDir(float3(sway.x, 0, sway.y), false);
        }
        ENDHLSL

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex SeaweedVert
            #pragma fragment LitPassFragment
            #pragma multi_compile_instancing
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile_fog
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitForwardPass.hlsl"

            Varyings SeaweedVert(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                input.positionOS.xyz = SeaweedPosition(input.positionOS.xyz);
                return LitPassVertex(input);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }
            ColorMask 0
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex SeaweedShadow
            #pragma fragment ShadowPassFragment
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #include "Packages/com.unity.render-pipelines.universal/Shaders/ShadowCasterPass.hlsl"

            Varyings SeaweedShadow(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                input.positionOS.xyz = SeaweedPosition(input.positionOS.xyz);
                return ShadowPassVertex(input);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex SeaweedDepth
            #pragma fragment DepthOnlyFragment
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/Shaders/DepthOnlyPass.hlsl"

            Varyings SeaweedDepth(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                input.position.xyz = SeaweedPosition(input.position.xyz);
                return DepthOnlyVertex(input);
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex SeaweedDepthNormals
            #pragma fragment DepthNormalsFragment
            #pragma multi_compile_instancing
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitDepthNormalsPass.hlsl"

            Varyings SeaweedDepthNormals(Attributes input)
            {
                UNITY_SETUP_INSTANCE_ID(input);
                input.positionOS.xyz = SeaweedPosition(input.positionOS.xyz);
                return DepthNormalsVertex(input);
            }
            ENDHLSL
        }
    }
}
