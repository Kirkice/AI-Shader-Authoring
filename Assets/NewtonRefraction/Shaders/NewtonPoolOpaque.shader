Shader "NewtonRefraction/PoolOpaque"
{
    Properties
    {
        _BaseMap ("Checkerboard Texture", 2D) = "white" {}
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
        }

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;
        CBUFFER_END

        TEXTURE2D(_BaseMap);
        SAMPLER(sampler_BaseMap);

        TEXTURE2D(_NewtonShadowDepthTex);
        SAMPLER(sampler_NewtonShadowDepthTex);

        TEXTURE2D(_NewtonCausticsTex);
        SAMPLER(sampler_NewtonCausticsTex);

        float4x4 _NewtonShadowVP;
        float4x4 _NewtonCamVP;
        float4 _NewtonLightDir;      // xyz = normalized light direction (pointing towards sun: normalize(0.5, 1, -0.5))
        float4 _NewtonParams;        // x = enableCaustics (1/0), y = shadowMapRes (2048), z = waterLevel (0), w = unused

        struct Attributes
        {
            float4 positionOS : POSITION;
            float3 normalOS   : NORMAL;
            float2 uv         : TEXCOORD0;
        };

        struct Varyings
        {
            float4 positionCS : SV_POSITION;
            float3 positionWS : TEXCOORD0;
            float3 normalWS   : TEXCOORD1;
            float2 uv         : TEXCOORD2;
        };

        Varyings VertCommon(Attributes input)
        {
            Varyings output;
            VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
            VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS);

            output.positionCS = posInputs.positionCS;
            output.positionWS = posInputs.positionWS;
            output.normalWS = NormalizeNormalPerVertex(normInputs.normalWS);
            output.uv = TRANSFORM_TEX(input.uv, _BaseMap);
            return output;
        }
        ENDHLSL

        // Pass 0: Main Opaque Forward Lighting (Phong + 26-tap Poisson Soft Shadows + Caustics)
        Pass
        {
            Name "UniversalForward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex VertCommon
            #pragma fragment FragForward

            static const int NUM_POINTS = 26;
            static const float2 poissonPoints[26] = {
                float2(-0.012632, -0.269696),
                float2(-0.279386,  0.245075),
                float2( 0.420386, -0.541629),
                float2( 0.077266, -0.625248),
                float2( 0.096925,  0.229906),
                float2(-0.314555, -0.304275),
                float2( 0.296059, -0.072712),
                float2(-0.365344, -0.614714),
                float2( 0.545623, -0.260981),
                float2( 0.537109,  0.232799),
                float2( 0.862865, -0.011350),
                float2( 0.731267, -0.525061),
                float2(-0.190754,  0.656683),
                float2(-0.562010, -0.008233),
                float2(-0.581734,  0.672348),
                float2(-0.765561,  0.431987),
                float2( 0.250228,  0.574817),
                float2(-0.046062,  0.976276),
                float2(-0.845756, -0.409495),
                float2(-0.892432, -0.014966),
                float2(-0.153369, -0.907165),
                float2( 0.845113,  0.464476),
                float2( 0.624097,  0.761748),
                float2( 0.283350,  0.948915),
                float2( 0.221667, -0.908964),
                float2(-0.659854, -0.716601)
            };

            float Hash21(float2 p)
            {
                return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453);
            }

            float RandomAngle(float2 seed)
            {
                return Hash21(seed) * 6.2831853;
            }

            float2 Rotate2D(float2 pt, float angle)
            {
                float s = sin(angle);
                float c = cos(angle);
                return float2(pt.x * c - pt.y * s, pt.x * s + pt.y * c);
            }

            float ComputeShadow(float3 fragPos, float3 normal, float2 fragTexCoord, float3 l)
            {
                float normalOffsetScale = 0.2;
                float cosTheta = dot(normal, l);
                float normalOffsetFactor = sqrt(max(0.0, 1.0 - cosTheta * cosTheta));
                float3 offsetPos = fragPos + normal * (normalOffsetScale * normalOffsetFactor);

                float4 shadowCoord = mul(_NewtonShadowVP, float4(offsetPos, 1.0));
                shadowCoord.xyz /= shadowCoord.w;
                shadowCoord.xyz = shadowCoord.xyz * 0.5 + 0.5;

                if (shadowCoord.x < 0.0 || shadowCoord.x > 1.0 || shadowCoord.y < 0.0 || shadowCoord.y > 1.0)
                    return 0.0;

                float shadowSum = 0.0;
                float angle = RandomAngle(fragTexCoord);
                const float radius = 5.0;
                float invRes = 1.0 / max(_NewtonParams.y, 1.0);

                [unroll]
                for (int i = 0; i < NUM_POINTS; i++)
                {
                    float2 poisson = Rotate2D(poissonPoints[i], angle) * radius;
                    float2 sampleUV = shadowCoord.xy + floor(poisson) * invRes;
                    float shadowDepth = SAMPLE_TEXTURE2D_LOD(_NewtonShadowDepthTex, sampler_NewtonShadowDepthTex, sampleUV, 0).r;
                    float additionalBias = 0.0001 * length(poisson);

                    if (shadowCoord.z - additionalBias > shadowDepth)
                    {
                        shadowSum += 1.0;
                    }
                }
                return shadowSum / float(NUM_POINTS);
            }

            float GetCausticFactor(float3 fragPos, float2 shadowCoord)
            {
                if (_NewtonParams.x < 0.5)
                    return 1.0;

                if (fragPos.y < _NewtonParams.z)
                {
                    float result = SAMPLE_TEXTURE2D(_NewtonCausticsTex, sampler_NewtonCausticsTex, shadowCoord).r;
                    if (result <= 0.0001)
                        return 0.2;
                    return result;
                }
                return 1.0;
            }

            half4 FragForward(Varyings input) : SV_Target
            {
                float3 lightDir = normalize(_NewtonLightDir.xyz);
                float3 lightColor = float3(1.0, 1.0, 1.0);

                float ambientStrength = 0.15;
                float diffuseStrength = 0.85;
                float specularStrength = 0.4;
                float shininess = 32.0;

                float3 n = normalize(input.normalWS);
                float3 v = normalize(_WorldSpaceCameraPos.xyz - input.positionWS);
                float3 l = lightDir;

                float shadowFactor = ComputeShadow(input.positionWS, n, input.uv, l);
                diffuseStrength = lerp(diffuseStrength, 0.0, shadowFactor);
                specularStrength = lerp(specularStrength, 0.0, shadowFactor);

                float4 shadowCoord4 = mul(_NewtonShadowVP, float4(input.positionWS, 1.0));
                shadowCoord4.xyz /= shadowCoord4.w;
                shadowCoord4.xyz = shadowCoord4.xyz * 0.5 + 0.5;
                float2 shadowCoord = shadowCoord4.xy;

                float causticFactor = GetCausticFactor(input.positionWS, shadowCoord);
                diffuseStrength *= causticFactor;
                specularStrength *= causticFactor;

                float3 texColor = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv).rgb;

                float3 ambient = ambientStrength * lightColor;
                float diff = max(dot(n, l), 0.0);
                float3 diffuse = diffuseStrength * diff * lightColor;
                float3 reflectDir = reflect(-l, n);
                float spec = pow(max(dot(v, reflectDir), 0.0), shininess);
                float3 specular = specularStrength * spec * lightColor;

                float3 result = (ambient + diffuse + specular) * texColor;
                return half4(result, 1.0);
            }
            ENDHLSL
        }

        // Pass 1: Scene G-Buffer for Newton Eye-Ray Refraction (R = OpenGL [0,1] depth, GBA = World Normal)
        Pass
        {
            Name "NewtonSceneGBuffer"
            Tags { "LightMode" = "NewtonSceneGBuffer" }
            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex VertSceneGBuffer
            #pragma fragment FragSceneGBuffer

            Varyings VertSceneGBuffer(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);

                // Render using the exact OpenGL camera VP matrix so screen UVs and [0,1] depth match 1:1
                float4 glClip = mul(_NewtonCamVP, float4(posWS, 1.0));
                float4 cs = glClip;
                #if UNITY_REVERSED_Z
                    cs.z = (1.0 - glClip.z / glClip.w) * 0.5 * glClip.w;
                #else
                    cs.z = (glClip.z / glClip.w + 1.0) * 0.5 * glClip.w;
                #endif
                #if UNITY_UV_STARTS_AT_TOP
                    cs.y = -cs.y;
                #endif

                output.positionCS = cs;
                output.positionWS = posWS;
                output.normalWS = NormalizeNormalPerVertex(normWS);
                // Pass clip z and w for perspective-correct interpolation in fragment shader
                output.uv = float2(glClip.z, glClip.w);
                return output;
            }

            float4 FragSceneGBuffer(Varyings input) : SV_Target
            {
                float3 n = normalize(input.normalWS);
                float ndcZ = input.uv.x / input.uv.y; // [-1, 1] OpenGL NDC depth
                float glDepth = saturate(ndcZ * 0.5 + 0.5);
                return float4(glDepth, n.x, n.y, n.z);
            }
            ENDHLSL
        }

        // Pass 2: Shadow G-Buffer for Newton Light-Ray Caustics (R = OpenGL [0,1] ortho depth, GBA = World Normal)
        Pass
        {
            Name "NewtonShadowGBuffer"
            Tags { "LightMode" = "NewtonShadowGBuffer" }
            Cull Back
            ZWrite On
            ZTest LEqual

            HLSLPROGRAM
            #pragma vertex VertShadow
            #pragma fragment FragShadowGBuffer

            Varyings VertShadow(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                float3 normWS = TransformObjectToWorldNormal(input.normalOS);

                // Render using the exact OpenGL orthographic shadow VP matrix
                float4 glClip = mul(_NewtonShadowVP, float4(posWS, 1.0));
                float4 cs = glClip;
                // Convert OpenGL NDC z [-1, 1] to Unity clip z for hardware depth testing
                #if UNITY_REVERSED_Z
                    cs.z = (1.0 - glClip.z) * 0.5 * glClip.w;
                #else
                    cs.z = (glClip.z + 1.0) * 0.5 * glClip.w;
                #endif
                #if UNITY_UV_STARTS_AT_TOP
                    cs.y = -cs.y;
                #endif

                output.positionCS = cs;
                output.positionWS = posWS;
                output.normalWS = normWS;
                output.uv = float2(glClip.z * 0.5 + 0.5, 0.0); // Store exact [0, 1] OpenGL depth in uv.x
                return output;
            }

            float4 FragShadowGBuffer(Varyings input) : SV_Target
            {
                float3 n = normalize(input.normalWS);
                float glDepth = saturate(input.uv.x);
                return float4(glDepth, n.x, n.y, n.z);
            }
            ENDHLSL
        }

        // Pass 3: Standard URP DepthOnly (for compatibility with URP SSAO / Depth prepass)
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            Cull Back
            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex VertCommon
            #pragma fragment FragDepthOnly

            half4 FragDepthOnly(Varyings input) : SV_Target
            {
                return input.positionCS.z;
            }
            ENDHLSL
        }

        // Pass 4: Standard URP DepthNormals (for compatibility with URP SSAO)
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            Cull Back
            ZWrite On

            HLSLPROGRAM
            #pragma vertex VertCommon
            #pragma fragment FragDepthNormals

            half4 FragDepthNormals(Varyings input) : SV_Target
            {
                float3 n = normalize(input.normalWS);
                return half4(n * 0.5 + 0.5, 1.0);
            }
            ENDHLSL
        }
    }
}
