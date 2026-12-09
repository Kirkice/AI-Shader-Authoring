// NeuralMaterialURP.shader
// Real-time URP Shader for Neural Material Inference (Latent Texture + 3-Layer MLP with Rusinkiewicz Parameterization)
// Evaluates BSDF * cos(theta_i) directly for Main Light, Additional Lights, and Environment IBL approximation.

Shader "NeuralShading/URP Neural Material"
{
    Properties
    {
        _LatentTex0 ("Latent Texture 0 (Ch 0-3)", 2D) = "gray" {}
        _LatentTex1 ("Latent Texture 1 (Ch 4-7)", 2D) = "gray" {}
        _WeightTex ("MLP Weight Texture (64x32 RFloat)", 2D) = "black" {}
        _Exposure ("Exposure", Range(0.1, 4.0)) = 1.0
        _AmbientStrength ("Ambient IBL Strength", Range(0.0, 2.0)) = 0.65
        [Toggle] _DebugLatent ("Debug Show Latent 0-2", Float) = 0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }

        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile _ _ADDITIONAL_LIGHTS_VERTEX _ADDITIONAL_LIGHTS
            #pragma multi_compile_fragment _ _SHADOWS_SOFT

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            TEXTURE2D(_LatentTex0);
            SAMPLER(sampler_LatentTex0);
            TEXTURE2D(_LatentTex1);
            SAMPLER(sampler_LatentTex1);
            TEXTURE2D(_WeightTex);

            CBUFFER_START(UnityPerMaterial)
                float4 _LatentTex0_ST;
                float _Exposure;
                float _AmbientStrength;
                float _DebugLatent;
            CBUFFER_END

            static const int kNumLatents = 8;
            static const int kInputDim = 14;
            static const int kHiddenDim = 32;
            static const int kOutputDim = 3;

            static const int kW0Offset = 0;
            static const int kB0Offset = 448;
            static const int kW1Offset = 480;
            static const int kB1Offset = 1504;
            static const int kW2Offset = 1536;
            static const int kB2Offset = 1632;

            static const float kLeakySlope = 0.01;

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
                float4 tangentOS  : TANGENT;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
                float4 tangentWS  : TEXCOORD2;
                float2 uv         : TEXCOORD3;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS, input.tangentOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = NormalizeNormalPerVertex(normInputs.normalWS);
                output.tangentWS = float4(NormalizeNormalPerVertex(normInputs.tangentWS), input.tangentOS.w);
                output.uv = TRANSFORM_TEX(input.uv, _LatentTex0);
                return output;
            }

            inline float LoadWeight(int idx)
            {
                int x = idx & 63;
                int y = idx >> 6;
                return _WeightTex.Load(int3(x, y, 0)).r;
            }

            void RusinkiewiczParameterize(float3 wi, float3 wo, out float3 wh, out float3 wd)
            {
                wh = normalize(wi + wo);
                float3 v = float3(wh.y, -wh.x, 0.0);
                wd = wi * wh.z + cross(v, wi) + dot(v, wi) * v / max(1.0 + wh.z, 1e-4);
            }

            // Evaluates trained Neural Material: returns BSDF * cos(theta_i)
            float3 EvalNeuralMaterial(float4 lat0, float4 lat1, float3 wiTS, float3 woTS)
            {
                if (min(wiTS.z, woTS.z) <= 1e-4)
                    return float3(0.0, 0.0, 0.0);

                float3 wh, wd;
                RusinkiewiczParameterize(wiTS, woTS, wh, wd);

                float x0[kInputDim];
                x0[0] = lat0.x; x0[1] = lat0.y; x0[2] = lat0.z; x0[3] = lat0.w;
                x0[4] = lat1.x; x0[5] = lat1.y; x0[6] = lat1.z; x0[7] = lat1.w;
                x0[8] = wh.x;   x0[9] = wh.y;   x0[10] = wh.z;
                x0[11] = wd.x;  x0[12] = wd.y;  x0[13] = wd.z;

                float h0[kHiddenDim];
                for (int r0 = 0; r0 < kHiddenDim; ++r0)
                {
                    float s = LoadWeight(kB0Offset + r0);
                    int rowOff = kW0Offset + r0 * kInputDim;
                    [unroll]
                    for (int c = 0; c < kInputDim; ++c)
                        s += LoadWeight(rowOff + c) * x0[c];
                    h0[r0] = s > 0.0 ? s : s * kLeakySlope;
                }

                float h1[kHiddenDim];
                for (int r1 = 0; r1 < kHiddenDim; ++r1)
                {
                    float s = LoadWeight(kB1Offset + r1);
                    int rowOff = kW1Offset + r1 * kHiddenDim;
                    for (int c = 0; c < kHiddenDim; ++c)
                        s += LoadWeight(rowOff + c) * h0[c];
                    h1[r1] = s > 0.0 ? s : s * kLeakySlope;
                }

                float3 output;
                [unroll]
                for (int r2 = 0; r2 < kOutputDim; ++r2)
                {
                    float s = LoadWeight(kB2Offset + r2);
                    int rowOff = kW2Offset + r2 * kHiddenDim;
                    for (int c = 0; c < kHiddenDim; ++c)
                        s += LoadWeight(rowOff + c) * h1[c];
                    output[r2] = exp(clamp(s, -10.0, 5.0));
                }

                if (any(isnan(output)) || any(isinf(output)))
                    return float3(0.0, 0.0, 0.0);
                return max(output, float3(0.0, 0.0, 0.0));
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float4 lat0 = SAMPLE_TEXTURE2D(_LatentTex0, sampler_LatentTex0, input.uv);
                float4 lat1 = SAMPLE_TEXTURE2D(_LatentTex1, sampler_LatentTex1, input.uv);

                if (_DebugLatent > 0.5)
                {
                    return half4(saturate(lat0.rgb * 0.5 + 0.5), 1.0);
                }

                float3 N = normalize(input.normalWS);
                float3 T = normalize(input.tangentWS.xyz - N * dot(input.tangentWS.xyz, N));
                float3 B = cross(N, T) * input.tangentWS.w;
                float3x3 worldToTangent = float3x3(T, B, N);

                float3 viewDirWS = normalize(GetWorldSpaceViewDir(input.positionWS));
                float3 wiTS = normalize(mul(worldToTangent, viewDirWS));

                // 1. Main Directional Light
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light mainLight = GetMainLight(shadowCoord);
                float3 woMainTS = normalize(mul(worldToTangent, mainLight.direction));
                float3 mainReflect = EvalNeuralMaterial(lat0, lat1, wiTS, woMainTS);
                float3 color = mainReflect * mainLight.color * (mainLight.distanceAttenuation * mainLight.shadowAttenuation) * PI;

                // 2. Additional Lights (Point / Spot)
                #if defined(_ADDITIONAL_LIGHTS)
                uint lightCount = GetAdditionalLightsCount();
                for (uint li = 0u; li < lightCount; ++li)
                {
                    Light addLight = GetAdditionalLight(li, input.positionWS);
                    float3 woAddTS = normalize(mul(worldToTangent, addLight.direction));
                    float3 addReflect = EvalNeuralMaterial(lat0, lat1, wiTS, woAddTS);
                    color += addReflect * addLight.color * (addLight.distanceAttenuation * addLight.shadowAttenuation) * PI;
                }
                #endif

                // 3. Ambient / Environment IBL approximation (diffuse along normal + specular along reflection dir)
                if (_AmbientStrength > 0.001)
                {
                    float3 envDiffuse = SampleSH(N);
                    float3 diffResp = EvalNeuralMaterial(lat0, lat1, wiTS, float3(0.0, 0.0, 1.0));

                    float3 reflWS = reflect(-viewDirWS, N);
                    float3 woReflTS = normalize(mul(worldToTangent, reflWS));
                    float3 envSpec = GlossyEnvironmentReflection(reflWS, input.positionWS, 0.25, 1.0);
                    float3 specResp = EvalNeuralMaterial(lat0, lat1, wiTS, woReflTS);

                    color += (diffResp * envDiffuse + specResp * envSpec * 0.5) * _AmbientStrength;
                }

                color *= _Exposure;
                return half4(color, 1.0);
            }
            ENDHLSL
        }

        // ShadowCaster Pass so neural spheres cast proper shadows
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ZTest LEqual
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex ShadowPassVertex
            #pragma fragment ShadowPassFragment
            #include "Packages/com.unity.render-pipelines.universal/Shaders/LitInput.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/Shaders/ShadowCasterPass.hlsl"
            ENDHLSL
        }
    }
}
