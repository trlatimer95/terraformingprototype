// Needles, leaves and grass cards for the built-in pipeline: alpha cut out, drawn from both sides,
// with the normal turned to face the viewer on the back so the underside of a branch is lit the same
// way as the top. The Standard shader culls back faces, which leaves a card invisible half the time.
Shader "Terraform/Foliage Cutout"
{
    Properties
    {
        _Color ("Tint", Color) = (1,1,1,1)
        _MainTex ("Albedo (A = coverage)", 2D) = "white" {}
        [Normal] _BumpMap ("Normal Map", 2D) = "bump" {}
        _Cutoff ("Alpha Cutoff", Range(0,1)) = 0.33
        _Glossiness ("Smoothness", Range(0,1)) = 0.05
    }

    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" "IgnoreProjector"="True" }
        LOD 200
        Cull Off

        CGPROGRAM
        #pragma surface surf Standard addshadow alphatest:_Cutoff vertex:vert
        #pragma target 3.0
        #pragma multi_compile_instancing

        sampler2D _MainTex;
        sampler2D _BumpMap;
        fixed4 _Color;
        half _Glossiness;

        struct Input
        {
            float2 uv_MainTex;
            fixed facing : VFACE;
        };

        void vert(inout appdata_full v) { }

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = c.rgb;
            o.Alpha = c.a;
            o.Normal = UnpackNormal(tex2D(_BumpMap, IN.uv_MainTex));
            if (IN.facing < 0.5) o.Normal.z = -o.Normal.z;
            o.Metallic = 0;
            o.Smoothness = _Glossiness;
        }
        ENDCG
    }

    FallBack "Legacy Shaders/Transparent/Cutout/Diffuse"
}
