// Open water for the Universal Render Pipeline: one flat surface at sea level, coloured by how much
// water the eye looks through (the scene depth behind it), with moving ripples in the normal, the sky
// reflected at grazing angles, the sun's glint, and a pale edge where it meets the shore. No textures,
// so nothing to import or lose.
//
// Needs Depth Texture enabled on the URP asset. Without it every pixel reads as infinitely deep.
Shader "Terraform/Water"
{
    Properties
    {
        _ShallowColor ("Shallow", Color) = (0.22, 0.52, 0.50, 0.35)
        _DeepColor ("Deep", Color) = (0.02, 0.12, 0.18, 0.96)
        _DepthRange ("Depth to deep colour (m)", Float) = 8
        _ShoreFade ("Soft shore edge (m)", Float) = 0.35
        _FoamColor ("Shore foam", Color) = (0.85, 0.9, 0.9, 0.6)
        _FoamWidth ("Foam width (m)", Float) = 0.8
        _WaveStrength ("Ripple strength", Range(0, 1)) = 0.35
        _WaveScale ("Ripple size (m)", Float) = 6
        _WaveSpeed ("Ripple speed", Float) = 0.6
        _Glint ("Sun glint", Range(0, 4)) = 1.5
    }

    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent-10" "RenderType"="Transparent" "IgnoreProjector"="True" }

        Pass
        {
            Name "Water"
            Tags { "LightMode"="UniversalForward" }
            ZWrite Off
            Cull Off
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _ShallowColor, _DeepColor, _FoamColor;
                float _DepthRange, _ShoreFade, _FoamWidth, _WaveStrength, _WaveScale, _WaveSpeed, _Glint;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 world : TEXCOORD0;
                float4 screen : TEXCOORD1;
            };

            Varyings vert(Attributes input)
            {
                Varyings o;
                VertexPositionInputs p = GetVertexPositionInputs(input.positionOS.xyz);
                o.positionCS = p.positionCS;
                o.world = p.positionWS;
                o.screen = ComputeScreenPos(p.positionCS);
                return o;
            }

            // Slope of a few crossing sine waves, analytically: no texture, no tiling pattern to spot.
            float2 WaveSlope(float2 p, float t)
            {
                float2 slope = 0;
                const float2 d0 = float2(0.8, 0.6), d1 = float2(-0.5, 0.87), d2 = float2(0.2, -0.98), d3 = float2(-0.93, -0.37);
                float k = 6.2831853 / _WaveScale;
                slope += d0 * cos(dot(d0, p) * k * 1.00 + t * 1.3) * 1.00;
                slope += d1 * cos(dot(d1, p) * k * 1.73 + t * 1.7) * 0.60;
                slope += d2 * cos(dot(d2, p) * k * 2.91 + t * 2.3) * 0.35;
                slope += d3 * cos(dot(d3, p) * k * 4.37 + t * 2.9) * 0.20;
                return slope;
            }

            half4 frag(Varyings i, half facing : VFACE) : SV_Target
            {
                float3 toEye = GetCameraPositionWS() - i.world;
                float distanceToEye = length(toEye);
                float3 V = toEye / distanceToEye;

                // How much water is behind this pixel along the view.
                float2 uv = i.screen.xy / i.screen.w;
                float sceneDepth = LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams);
                float surfaceDepth = LinearEyeDepth(i.positionCS.z, _ZBufferParams);
                float column = max(0, sceneDepth - surfaceDepth);

                // Ripples fade out with distance before they can shimmer.
                float fade = saturate(1 - distanceToEye / 400);
                float2 slope = WaveSlope(i.world.xz, _TimeParameters.x * _WaveSpeed) * _WaveStrength * 0.25 * fade;
                float3 N = normalize(float3(-slope.x, 1, -slope.y));

                // From underneath: the surface is a bright, murky ceiling.
                if (facing < 0.5) return half4(_ShallowColor.rgb * 0.8, 0.85);

                Light sun = GetMainLight();
                float3 L = normalize(sun.direction);

                float depthT = saturate(column / _DepthRange);
                half3 body = lerp(_ShallowColor.rgb, _DeepColor.rgb, depthT);
                half alpha = lerp(_ShallowColor.a, _DeepColor.a, depthT);

                half3 ambient = SampleSH(float3(0, 1, 0));
                half3 lit = body * (ambient + sun.color * (0.35 + 0.65 * saturate(dot(N, L))));

                float3 R = reflect(-V, N);
                half3 sky = GlossyEnvironmentReflection(R, i.world, 0.05, 1.0, uv);
                float fresnel = 0.02 + 0.98 * pow(1 - saturate(dot(N, V)), 5);

                float3 H = normalize(L + V);
                float glint = pow(saturate(dot(N, H)), 600) * _Glint;

                half3 colour = lerp(lit, sky, fresnel * 0.85) + sun.color * glint;
                alpha = saturate(max(alpha, fresnel) + glint);

                // Foam where the water is shallow against the shore, broken up by the ripples.
                float foam = (1 - saturate(column / _FoamWidth)) * saturate(0.6 + slope.x * 8);
                colour = lerp(colour, _FoamColor.rgb, foam * _FoamColor.a);
                alpha = max(alpha, foam * _FoamColor.a);

                // No hard line where the surface meets the ground.
                alpha *= saturate(column / _ShoreFade);
                return half4(colour, alpha);
            }
            ENDHLSL
        }
    }

    FallBack "Universal Render Pipeline/Unlit"
}
