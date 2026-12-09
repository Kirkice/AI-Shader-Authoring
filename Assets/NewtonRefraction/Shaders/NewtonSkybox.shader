Shader "NewtonRefraction/Skybox"
{
    Properties
    {
        _SkyboxCube ("Skybox Cubemap", Cube) = "" {}
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Background"
            "RenderType" = "Background"
            "PreviewType" = "Skybox"
        }

        Pass
        {
            Name "NewtonSkybox"
            Cull Off
            ZWrite Off

            HLSLPROGRAM
            #pragma vertex VertSkybox
            #pragma fragment FragSkybox

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURECUBE(_SkyboxCube);
            SAMPLER(sampler_SkyboxCube);

            struct Attributes
            {
                float4 positionOS : POSITION;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 dirWS      : TEXCOORD0;
            };

            Varyings VertSkybox(Attributes input)
            {
                Varyings output;
                output.dirWS = input.positionOS.xyz;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return output;
            }

            half4 FragSkybox(Varyings input) : SV_Target
            {
                float3 dir = normalize(input.dirWS);
                half3 col = SAMPLE_TEXTURECUBE(_SkyboxCube, sampler_SkyboxCube, dir).rgb;
                return half4(col, 1.0);
            }
            ENDHLSL
        }
    }
}
