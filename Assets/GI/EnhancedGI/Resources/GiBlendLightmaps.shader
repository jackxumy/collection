Shader "Hidden/Collection/GI/Blend Lightmaps"
{
    Properties { _MainTex("Lightmap", 2D) = "black" {} }
    SubShader
    {
        Cull Off ZTest Always ZWrite Off
        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex;
        float3 _GroupWeight;
        float4 Copy(v2f_img input) : SV_Target { return tex2D(_MainTex, input.uv); }
        float4 Add(v2f_img input) : SV_Target { return float4(tex2D(_MainTex, input.uv).rgb * _GroupWeight, 0); }
        ENDCG
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Copy
            ENDCG
        }
        Pass
        {
            Blend One One
            ColorMask RGB
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Add
            ENDCG
        }
    }
}
