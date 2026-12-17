Shader "Terrain/Interactive Beach"
{
    Properties
    {
        [ToggleUI] _EnableHeightBlend("Height Blend", Float) = 0
        _HeightTransition("Height Transition", Range(0, 1)) = 0
        [HideInInspector] _NumLayersCount("Layers", Float) = 4
        [HideInInspector] _Control("Control", 2D) = "red" {}
        [HideInInspector] _Splat0("Layer 0", 2D) = "gray" {}
        [HideInInspector] _Splat1("Layer 1", 2D) = "gray" {}
        [HideInInspector] _Splat2("Layer 2", 2D) = "gray" {}
        [HideInInspector] _Splat3("Layer 3", 2D) = "gray" {}
        [HideInInspector] _Normal0("Normal 0", 2D) = "bump" {}
        [HideInInspector] _Normal1("Normal 1", 2D) = "bump" {}
        [HideInInspector] _Normal2("Normal 2", 2D) = "bump" {}
        [HideInInspector] _Normal3("Normal 3", 2D) = "bump" {}
        [HideInInspector] _Mask0("Mask 0", 2D) = "gray" {}
        [HideInInspector] _Mask1("Mask 1", 2D) = "gray" {}
        [HideInInspector] _Mask2("Mask 2", 2D) = "gray" {}
        [HideInInspector] _Mask3("Mask 3", 2D) = "gray" {}
        [HideInInspector] _Metallic0("Metallic 0", Float) = 0
        [HideInInspector] _Metallic1("Metallic 1", Float) = 0
        [HideInInspector] _Metallic2("Metallic 2", Float) = 0
        [HideInInspector] _Metallic3("Metallic 3", Float) = 0
        [HideInInspector] _Smoothness0("Smoothness 0", Float) = .5
        [HideInInspector] _Smoothness1("Smoothness 1", Float) = .5
        [HideInInspector] _Smoothness2("Smoothness 2", Float) = .5
        [HideInInspector] _Smoothness3("Smoothness 3", Float) = .5
        [HideInInspector] _BeachSandLayer("Sand layer weights", Vector) = (1,0,0,0)
        [HideInInspector] _MainTex("Base Map", 2D) = "gray" {}
        [HideInInspector] _BaseColor("Base Color", Color) = (1,1,1,1)
        [HideInInspector] _TerrainHolesTexture("Holes", 2D) = "white" {}
        [ToggleUI] _EnableInstancedPerPixelNormal("Per-pixel normal", Float) = 1
    }
    SubShader
    {
        Tags { "Queue"="Geometry-100" "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" "TerrainCompatible"="True" }
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex SplatmapVert
            #pragma fragment BeachFragment
            #pragma multi_compile_fragment __ _ALPHATEST_ON
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _ADDITIONAL_LIGHT_SHADOWS
            #pragma multi_compile_fragment _ _SCREEN_SPACE_OCCLUSION
            #pragma multi_compile _ LIGHTMAP_ON
            #pragma multi_compile _ DIRLIGHTMAP_COMBINED
            #pragma multi_compile _ LIGHTMAP_SHADOW_MIXING
            #pragma multi_compile _ SHADOWS_SHADOWMASK
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #pragma instancing_options assumeuniformscaling nomatrices nolightprobe nolightmap
            #pragma shader_feature_local_fragment _TERRAIN_BLEND_HEIGHT
            #pragma shader_feature_local_fragment _MASKMAP
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _TERRAIN_INSTANCED_PERPIXEL_NORMAL
            #define _METALLICSPECGLOSSMAP 1
            #define _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A 1
            #include "Packages/com.unity.render-pipelines.universal/Shaders/Terrain/TerrainLitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/Terrain/TerrainLitPasses.hlsl"
            #include "../ShoreInteraction.hlsl"
            #include "../../IslandShore.hlsl"
            float4 _BeachSandLayer;

            half4 BeachFragment(Varyings input) : SV_Target
            {
                half4 color;
                SplatmapFragment(input, color);
                float2 xz = input.positionWS.xz;
                float2 layers = ReadShoreInteraction(xz).rg;
                float rim = max(0.0, ReadShoreInteraction(xz + float2(.037, -.027)).g - layers.g);
                float2 splatUV = (input.uvMainAndLM.xy * (_Control_TexelSize.zw - 1.0) + .5) *
                    _Control_TexelSize.xy;
                float sand = saturate(dot(_BeachSandLayer, SAMPLE_TEXTURE2D(_Control, sampler_Control, splatUV)));
                float wetness = max(layers.r, IslandWetness(xz));
                color.rgb *= 1.0 - sand * (.53 * wetness + .40 * layers.g - .19 * rim);
                if (_IslandSolutionReady > .5)
                {
                    float film = SAMPLE_TEXTURE2D_LOD(_IslandWaveCorrection,sampler_Island_Linear_Clamp,
                        IslandSimulationUV(xz),0).g;
                    float3 view = GetWorldSpaceNormalizeViewDir(input.positionWS);
                    float fresnel = .02 + .98*pow(1-saturate(view.y),5);
                    float cover = sand*smoothstep(.0005,.006,film);
                    color.rgb = lerp(color.rgb, SampleSH(float3(0,1,0)), cover*(.10 + .90*fresnel));
                }
                return color;
            }
            ENDHLSL
        }
        UsePass "Universal Render Pipeline/Terrain/Lit/ShadowCaster"
        UsePass "Universal Render Pipeline/Terrain/Lit/DepthOnly"
        UsePass "Universal Render Pipeline/Terrain/Lit/DepthNormals"
        UsePass "Universal Render Pipeline/Terrain/Lit/Meta"
        UsePass "Hidden/Nature/Terrain/Utilities/PICKING"
    }
    Dependency "AddPassShader" = "Hidden/Universal Render Pipeline/Terrain/Lit (Add Pass)"
    Dependency "BaseMapShader" = "Hidden/Universal Render Pipeline/Terrain/Lit (Base Pass)"
    Dependency "BaseMapGenShader" = "Hidden/Universal Render Pipeline/Terrain/Lit (Basemap Gen)"
    // Terrain passes and dependencies above are selected explicitly for URP.
    Fallback Off
}
