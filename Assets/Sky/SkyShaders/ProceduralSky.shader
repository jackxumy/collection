Shader "Sky/Procedural"
{
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" "RenderPipeline"="UniversalPipeline" }
        Cull Off ZWrite Off ZTest LEqual
        Pass
        {
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #include "../Clouds/CloudVolume.hlsl"
            struct A { float4 p:POSITION; }; struct V { float4 p:SV_POSITION; float3 ray:TEXCOORD0; };
            V vert(A i) { V o; o.p=TransformObjectToHClip(i.p.xyz); o.p.z=UNITY_RAW_FAR_CLIP_VALUE*o.p.w; o.ray=TransformObjectToWorldDir(i.p.xyz,false); return o; }
            half4 frag(V i):SV_Target
            {
                // Unity draws the sky cube with a translation-free view matrix.
                // Its world direction must not subtract the camera position.
                float3 d=normalize(i.ray);
                float pixelSpread = max(length(ddx(d)), length(ddy(d)));
                float4 cloud = CloudVolume(_WorldSpaceCameraPos, d, CloudDrawDistance(), pixelSpread);
                return half4(SkyRadiance(d) * cloud.a + cloud.rgb, 1);
            }
            ENDHLSL
        }
    }
}
