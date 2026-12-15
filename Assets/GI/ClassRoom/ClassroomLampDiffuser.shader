Shader "Collection/Classroom Lamp Diffuser"
{
    Properties
    {
        _BaseMap("Base Map", 2D) = "white" {}
        _BaseColor("Base Color", Color) = (0.84, 0.83, 0.79, 1)
        [HDR] _EmissionColor("Emission", Color) = (0, 0, 0, 1)
        _EmissionMap("Emission Map", 2D) = "white" {}
        _Smoothness("Smoothness", Range(0, 1)) = 0.28
        _Metallic("Metallic", Range(0, 1)) = 0
        _OcclusionStrength("Occlusion Strength", Range(0, 1)) = 1
        [HideInInspector] _Cull("Cull", Float) = 2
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
            #pragma fragment LitPassFragment
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile _ _FORWARD_PLUS
            #pragma multi_compile_fog

            // The value comes from the fixture per renderer. It must exist even when the
            // shared material is black so material import cannot strip the runtime glow.
            #define _EMISSION 1
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            float _ClassroomNight;
            float _ClassroomGiOff;
            float _RoomView;
            half4 ShadeLighting(InputData inputData, SurfaceData surfaceData)
            {
                if (_RoomView > .5) return half4(0,0,0,1);
                inputData.bakedGI *= lerp(1.0, half3(0.018, 0.032, 0.076), _ClassroomNight);
                surfaceData.occlusion *= lerp(1.0, 0.16, _ClassroomNight);
                surfaceData.occlusion *= 1.0 - _ClassroomGiOff;
                inputData.bakedGI *= 1.0 - _ClassroomGiOff;
                return UniversalFragmentPBR(inputData, surfaceData);
            }
            #define UniversalFragmentPBR ShadeLighting
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitForwardPass.hlsl"
            #undef UniversalFragmentPBR
            ENDHLSL
        }

        // The translucent shade receives light and participates in camera depth.
        // It does not cast an opaque shadow around the bulb.
        UsePass "Universal Render Pipeline/Lit/DepthOnly"
        UsePass "Universal Render Pipeline/Lit/DepthNormals"
    }
}

