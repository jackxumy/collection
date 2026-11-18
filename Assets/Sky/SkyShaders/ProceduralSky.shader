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
            #include "SkyRadiance.hlsl"
            struct A { float4 p:POSITION; }; struct V { float4 p:SV_POSITION; float3 ray:TEXCOORD0; };
            V vert(A i) { V o; o.p=TransformObjectToHClip(i.p.xyz); o.p.z=UNITY_RAW_FAR_CLIP_VALUE*o.p.w; o.ray=TransformObjectToWorldDir(i.p.xyz,false); return o; }
            half4 frag(V i):SV_Target
            {
                // Unity draws the sky cube with a translation-free view matrix.
                // Its world direction must not subtract the camera position.
                float3 d=normalize(i.ray);
                [branch] if (OceanHorizonRay(d, _WorldSpaceCameraPos.y))
                    return half4(DistantOceanRadiance(d, _WorldSpaceCameraPos.y), 1);
                return half4(SkyRadiance(d), 1);
            }
            ENDHLSL
        }
    }
}
