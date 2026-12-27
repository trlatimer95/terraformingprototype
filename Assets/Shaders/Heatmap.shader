// Vertex-coloured markers drawn over everything, so ore can be seen through the ground. Development only.
Shader "Terraform/Heatmap"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Overlay" "RenderType"="Transparent" "IgnoreProjector"="True" }

        Pass
        {
            Name "Heatmap"
            Tags { "LightMode"="UniversalForward" }
            ZTest Always
            ZWrite Off
            Cull Back
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes { float4 positionOS : POSITION; half4 colour : COLOR; };
            struct Varyings { float4 positionCS : SV_POSITION; half4 colour : COLOR; };

            Varyings vert(Attributes input)
            {
                Varyings o;
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.colour = input.colour;
                return o;
            }

            half4 frag(Varyings input) : SV_Target { return input.colour; }
            ENDHLSL
        }
    }
}
