Shader "Hidden/Water/Triangle Wireframe"
{
    Properties
    {
        _CapillaryStrength("Capillary strength", Float) = .45
        _SharpCrestStrength("Sharp crest strength", Float) = 1.65
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Transparent-100" }
        Cull Off
        ZWrite On
        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }
            HLSLPROGRAM
            #pragma target 4.0
            #pragma vertex Vert
            #pragma geometry WireTriangle
            #pragma fragment WireFragment
            #include "../WaterVertex.hlsl"

            struct WireVaryings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                noperspective float3 corners : TEXCOORD1;
            };

            [maxvertexcount(3)]
            void WireTriangle(triangle Varyings vertices[3], inout TriangleStream<WireVaryings> stream)
            {
                [unroll] for (int i = 0; i < 3; i++)
                {
                    WireVaryings output;
                    output.positionCS = vertices[i].positionCS;
                    output.positionWS = vertices[i].positionWS;
                    output.corners = float3(i == 0, i == 1, i == 2);
                    stream.Append(output);
                }
            }

            half4 WireFragment(WireVaryings input) : SV_Target
            {
                ClipIslandWater(input.positionWS, SampleIslandShore(input.positionWS));
                float3 footprint = max(fwidth(input.corners), .0001);
                float3 distanceToEdge = input.corners / footprint;
                float edge = min(distanceToEdge.x, min(distanceToEdge.y, distanceToEdge.z));
                float edgeOpacity = (1.0 - smoothstep(.35, 1.20, edge)) *
                    (1.0 - smoothstep(.25, .8, max(footprint.x, max(footprint.y, footprint.z))));
                return half4(lerp(float3(.013, .034, .048), float3(.21, .75, .91), edgeOpacity), 1);
            }
            ENDHLSL
        }
        UsePass "Water/WaterDepthOnly"
        UsePass "Water/WaterDepthNormals"
    }
}
