Shader "Hidden/NeuralShading/BakeNormal"
{
    Properties
    {
        _MainTex ("Normal Map", 2D) = "bump" {}
        _BumpScale ("Bump Scale", Float) = 1.0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            float _BumpScale;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                o.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                o.uv = input.uv;
                return o;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float4 packed = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv);
                float3 n = UnpackNormalScale(packed, _BumpScale);
                n = normalize(n);
                return float4(n * 0.5 + 0.5, 1.0);
            }
            ENDHLSL
        }
    }
}
