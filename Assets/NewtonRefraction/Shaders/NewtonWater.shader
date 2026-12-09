Shader "NewtonRefraction/Water"
{
    Properties
    {
        _WaterNormal1 ("Water Normal 1", 2D) = "bump" {}
        _WaterNormal2 ("Water Normal 2", 2D) = "bump" {}
        _SkyboxCube ("Skybox Cubemap", Cube) = "" {}
        _WaterColor ("Water Absorption Color", Color) = (0.55, 0.71, 0.78, 1.0)
        _WaterIOR ("Water IOR", Range(1.01, 2.0)) = 1.33
        _AbsorptionCoeff ("Absorption Coeff", Range(0.0, 0.5)) = 0.05
        _Iterations ("Newton Iterations", Range(1, 8)) = 4
        _EnableSSR ("Enable Screen Space Reflection", Float) = 1.0
        _RefractionMode ("Refraction Mode (0=Newton, 1=Raymarch, 2=FailureMask)", Float) = 0.0
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
        }

        Pass
        {
            Name "NewtonWaterForward"
            Tags { "LightMode" = "UniversalForward" }
            Cull Off
            ZWrite Off
            ZTest LEqual

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VertWater
            #pragma fragment FragWater

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _WaterColor;
                float _WaterIOR;
                float _AbsorptionCoeff;
                float _Iterations;
                float _EnableSSR;
                float _RefractionMode;
            CBUFFER_END

            TEXTURE2D(_WaterNormal1);
            SAMPLER(sampler_WaterNormal1);

            TEXTURE2D(_WaterNormal2);
            SAMPLER(sampler_WaterNormal2);

            TEXTURECUBE(_SkyboxCube);
            SAMPLER(sampler_SkyboxCube);

            // URP Opaque Color Texture
            TEXTURE2D(_CameraOpaqueTexture);
            SAMPLER(sampler_CameraOpaqueTexture);

            // Scene G-Buffer (R = OpenGL [0,1] depth, GBA = World Normal)
            TEXTURE2D(_NewtonSceneGBufferTex);
            SAMPLER(sampler_NewtonSceneGBufferTex);

            float4x4 _NewtonCamView;
            float4x4 _NewtonCamProj;
            float4x4 _NewtonCamVP;
            float4x4 _NewtonCamInvView;
            float4x4 _NewtonCamInvProj;
            float4 _NewtonScreenParams; // xy = screen width/height, z = time, w = nearPlaneZ (-0.01)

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
                float4 screenPos  : TEXCOORD3;
            };

            struct Ray
            {
                float3 start;
                float3 dir;
            };

            struct Plane
            {
                float3 pt;
                float3 normal;
            };

            Varyings VertWater(Attributes input)
            {
                Varyings output;
                VertexPositionInputs posInputs = GetVertexPositionInputs(input.positionOS.xyz);
                VertexNormalInputs normInputs = GetVertexNormalInputs(input.normalOS);

                output.positionCS = posInputs.positionCS;
                output.positionWS = posInputs.positionWS;
                output.normalWS = NormalizeNormalPerVertex(normInputs.normalWS);
                output.uv = input.uv;
                output.screenPos = ComputeScreenPos(posInputs.positionCS);
                return output;
            }

            float FresnelSchlick(float cosTheta, float F0)
            {
                return F0 + (1.0 - F0) * pow(max(0.0, 1.0 - cosTheta), 5.0);
            }

            bool IsPointValid(float2 texCoords)
            {
                return (texCoords.x <= 1.0 && texCoords.x >= 0.0 && texCoords.y <= 1.0 && texCoords.y >= 0.0);
            }

            float DistanceSquared(float2 a, float2 b)
            {
                float2 diff = a - b;
                return dot(diff, diff);
            }

            float3 GetWorldPosFromDepth(float2 screenSpace, float ndcDepth)
            {
                float3 ndcCoords = float3(2.0 * screenSpace - 1.0, ndcDepth);
                float4 viewPos = mul(_NewtonCamInvProj, float4(ndcCoords, 1.0));
                viewPos.xyz /= viewPos.w;
                viewPos.w = 1.0;
                float3 worldPos = mul(_NewtonCamInvView, viewPos).xyz;
                return worldPos;
            }

            float PlaneRayIntersection(Plane plane, Ray ray)
            {
                float denom = dot(plane.normal, ray.dir);
                if (abs(denom) > 0.0001)
                {
                    return dot(plane.pt - ray.start, plane.normal) / denom;
                }
                return -1.0;
            }

            float DistanceFromEdge(float2 texCoords)
            {
                return texCoords.y;
            }

            // Newton's Method Single Iteration Step (Mayer et al. JCGT 2026)
            float3 RunRefraction(float2 seed, Ray refractedRay, out float3 worldPos)
            {
                float4 gbuf = SAMPLE_TEXTURE2D_LOD(_NewtonSceneGBufferTex, sampler_NewtonSceneGBufferTex, seed, 0);
                float depth = gbuf.r;
                float ndcDepth = depth * 2.0 - 1.0;
                worldPos = GetWorldPosFromDepth(seed, ndcDepth);

                float3 normal = normalize(gbuf.gba);
                Plane plane;
                plane.pt = worldPos;
                plane.normal = normal;

                float t = PlaneRayIntersection(plane, refractedRay);
                if (t >= 0.0)
                {
                    return refractedRay.start + refractedRay.dir * t;
                }
                return float3(-1.0, -1.0, -1.0);
            }

            float2 FindClosestPointOnRay(float3 resultWorldPos, Ray refractedRay)
            {
                float3 pointToRay = resultWorldPos - refractedRay.start;
                float t = dot(pointToRay, refractedRay.dir);
                float3 closestPointOnRay = refractedRay.start + t * refractedRay.dir;
                float4 closestPointScreenSpace = mul(_NewtonCamVP, float4(closestPointOnRay, 1.0));
                float2 ndcPoint = closestPointScreenSpace.xy / closestPointScreenSpace.w;
                return ndcPoint * 0.5 + 0.5;
            }

            // McGuire & Mara (JCGT 2014) 2D DDA Screen-Space Raymarching
            bool TraceScreenSpaceRay(
                float3 csOrig,
                float3 csDir,
                float4x4 proj,
                float2 csZBufferSize,
                float zThickness,
                float nearPlaneZ,
                float stride,
                float jitter,
                int maxSteps,
                float maxDistance,
                out float2 hitPixelUV,
                out float3 cameraSpaceHitPoint)
            {
                hitPixelUV = float2(-1.0, -1.0);
                cameraSpaceHitPoint = float3(0.0, 0.0, 0.0);

                float rayLength = maxDistance;
                if ((csOrig.z + csDir.z * maxDistance) > nearPlaneZ)
                {
                    if (abs(csDir.z) > 1e-6)
                    {
                        rayLength = (nearPlaneZ - csOrig.z) / csDir.z;
                        if (rayLength < 0.0) rayLength = maxDistance;
                    }
                }
                float3 csEndPoint = csOrig + csDir * rayLength;

                float4 H0 = mul(proj, float4(csOrig, 1.0));
                float4 H1 = mul(proj, float4(csEndPoint, 1.0));

                float k0 = 1.0 / H0.w;
                float k1 = 1.0 / H1.w;
                float3 Q0 = csOrig * k0;
                float3 Q1 = csEndPoint * k1;

                float2 N0 = (H0.xy / H0.w) * 0.5 + 0.5;
                float2 N1 = (H1.xy / H1.w) * 0.5 + 0.5;
                float2 P0 = N0 * csZBufferSize;
                float2 P1 = N1 * csZBufferSize;

                if (DistanceSquared(P0, P1) < 0.000001)
                {
                    P1 += float2(0.01, 0.0);
                }

                float2 delta = P1 - P0;
                bool permute = false;
                if (abs(delta.x) < abs(delta.y))
                {
                    permute = true;
                    delta = delta.yx;
                    P0 = P0.yx;
                    P1 = P1.yx;
                }

                float stepDir = sign(delta.x);
                if (stepDir == 0.0) stepDir = 1.0;
                float invdx = stepDir / delta.x;

                float3 dQ = (Q1 - Q0) * invdx;
                float dk = (k1 - k0) * invdx;
                float2 dP = float2(stepDir, delta.y * invdx);

                dP *= stride;
                dQ *= stride;
                dk *= stride;

                P0 += dP * jitter;
                Q0 += dQ * jitter;
                k0 += dk * jitter;

                float prevZMaxEstimate = csOrig.z;
                float2 P = P0;
                float end = P1.x * stepDir;

                [loop]
                for (int stepCount = 0; (P.x * stepDir) <= end && (stepCount < maxSteps); stepCount++)
                {
                    float2 hitPixelF = permute ? P.yx : P;
                    int2 hitPix = int2(floor(hitPixelF + float2(0.5, 0.5)));

                    float rayZMin = prevZMaxEstimate;
                    float rayZMax = (dQ.z * 0.5 + Q0.z) / (dk * 0.5 + k0);
                    prevZMaxEstimate = rayZMax;
                    if (rayZMin > rayZMax)
                    {
                        float tmp = rayZMin;
                        rayZMin = rayZMax;
                        rayZMax = tmp;
                    }

                    if (hitPix.x >= 0 && hitPix.x < int(csZBufferSize.x) && hitPix.y >= 0 && hitPix.y < int(csZBufferSize.y))
                    {
                        float2 sampleUV = (float2(hitPix) + 0.5) / csZBufferSize;
                        float depthBuffer = SAMPLE_TEXTURE2D_LOD(_NewtonSceneGBufferTex, sampler_NewtonSceneGBufferTex, sampleUV, 0).r;
                        float ndcDepth = depthBuffer * 2.0 - 1.0;
                        float3 worldSpace = GetWorldPosFromDepth(sampleUV, ndcDepth);
                        float sceneZ = mul(_NewtonCamView, float4(worldSpace, 1.0)).z;

                        float sceneZMax = sceneZ;
                        float sceneZMin = sceneZMax - zThickness;

                        if ((rayZMax >= sceneZMin) && (rayZMin <= sceneZMax))
                        {
                            cameraSpaceHitPoint = Q0 * (1.0 / k0);
                            hitPixelUV = sampleUV;
                            return true;
                        }
                    }

                    P += dP;
                    Q0 += dQ;
                    k0 += dk;
                }
                return false;
            }

            half4 FragWater(Varyings input) : SV_Target
            {
                float timeVal = _NewtonScreenParams.z;
                float2 screenRes = _NewtonScreenParams.xy;

                // Animated dual normal maps (exact port of water.frag)
                float timeScale = 0.1;
                float2 timeOffset = float2(timeVal, 0.0) * timeScale;
                float3 n = SAMPLE_TEXTURE2D(_WaterNormal1, sampler_WaterNormal1, input.uv + timeOffset).xyz * 2.0 - 1.0;
                n = normalize(n).xzy;
                float3 n2 = SAMPLE_TEXTURE2D(_WaterNormal2, sampler_WaterNormal2, input.uv - timeOffset).xyz * 2.0 - 1.0;
                n2 = normalize(n2).xzy;
                n += n2;
                n.y *= 4.0;
                n = normalize(n);

                float3 v = normalize(_WorldSpaceCameraPos.xyz - input.positionWS);
                float2 sceneTexCoords = input.screenPos.xy / input.screenPos.w;

                // Fragment's OpenGL depth [0, 1]
                float4 fragGLClip = mul(_NewtonCamVP, float4(input.positionWS, 1.0));
                float fragGLDepth = (fragGLClip.z / fragGLClip.w) * 0.5 + 0.5;

                Ray refractedRay;
                refractedRay.start = input.positionWS;
                refractedRay.dir = normalize(refract(-v, n, 1.0 / max(_WaterIOR, 1.001)));

                float3 csOrig = mul(_NewtonCamView, float4(input.positionWS, 1.0)).xyz;
                float3 csDir = mul(_NewtonCamView, float4(refractedRay.dir, 0.0)).xyz;
                float zThickness = 0.1;
                float nearPlaneZ = _NewtonScreenParams.w;

                float3 refractionCoords = float3(sceneTexCoords, 0.0);
                float3 worldPosBehind = input.positionWS;
                bool raymarchSuccess = false;

                int numIterations = clamp((int)_Iterations, 1, 8);
                int mode = (int)round(_RefractionMode);

                if (mode == 1)
                {
                    // Raymarching reference mode (McGuire & Mara 2014)
                    float2 hitUV;
                    float3 csHit;
                    raymarchSuccess = TraceScreenSpaceRay(
                        csOrig, csDir, _NewtonCamProj, screenRes,
                        zThickness, nearPlaneZ, 2.0, 0.0, 500, 100.0,
                        hitUV, csHit);
                    refractionCoords.xy = hitUV;
                    float depthBehind = SAMPLE_TEXTURE2D_LOD(_NewtonSceneGBufferTex, sampler_NewtonSceneGBufferTex, sceneTexCoords, 0).r;
                    worldPosBehind = GetWorldPosFromDepth(sceneTexCoords, depthBehind * 2.0 - 1.0);
                }
                else
                {
                    // Newton's Method Refraction Solver (Mayer et al. JCGT 2026)
                    float2 seed = sceneTexCoords;
                    float3 worldSpaceRefractionCoords = input.positionWS;
                    float3 finalWorldPosBehind = input.positionWS;

                    [loop]
                    for (int i = 0; i < numIterations; i++)
                    {
                        float alpha = max(1.0 - 0.22 * float(i), 0.1);
                        worldSpaceRefractionCoords = RunRefraction(seed, refractedRay, finalWorldPosBehind);
                        if (i == 0) worldPosBehind = finalWorldPosBehind;

                        float4 ndcCoords = mul(_NewtonCamVP, float4(worldSpaceRefractionCoords, 1.0));
                        ndcCoords.xyz /= ndcCoords.w;
                        refractionCoords = (ndcCoords.xyz + 1.0) * 0.5;
                        seed = seed * (1.0 - alpha) + alpha * refractionCoords.xy;
                    }
                    refractionCoords.xy = seed;
                }

                // Error detection & Sousa (GPU Gems 2) fallback
                float2 fallbackRefractionCoords = sceneTexCoords + n.xz * 0.15;
                float fade = 0.0;
                float distFromEdge = DistanceFromEdge(refractionCoords.xy);
                float beginFade = 0.1;

                float resultDepth = SAMPLE_TEXTURE2D_LOD(_NewtonSceneGBufferTex, sampler_NewtonSceneGBufferTex, refractionCoords.xy, 0).r;
                float resultNDCDepth = resultDepth * 2.0 - 1.0;
                float3 resultWorldPos = GetWorldPosFromDepth(refractionCoords.xy, resultNDCDepth);
                float waterDepth = distance(resultWorldPos, refractedRay.start);

                if (!IsPointValid(refractionCoords.xy))
                {
                    fade = 1.0;
                }
                else if (distFromEdge < beginFade)
                {
                    fade = (beginFade - distFromEdge) / beginFade;
                }

                float2 closestPoint = FindClosestPointOnRay(resultWorldPos, refractedRay) * screenRes;
                float2 curPoint = refractionCoords.xy * screenRes;
                bool pixelConverged = (distance(curPoint, closestPoint) <= 1.0) && IsPointValid(refractionCoords.xy);

                if (mode == 1)
                {
                    if (!raymarchSuccess)
                    {
                        fade = 1.0;
                        waterDepth = distance(worldPosBehind, refractedRay.start);
                    }
                }
                else
                {
                    if (!pixelConverged)
                    {
                        fade = 1.0;
                        waterDepth = distance(worldPosBehind, refractedRay.start);
                    }
                }

                // Visualize convergence / failure mask (Table 2 column 4 of paper)
                if (mode == 2)
                {
                    return pixelConverged ? half4(0.1, 0.85, 0.25, 1.0) : half4(0.95, 0.1, 0.8, 1.0);
                }

                float fallbackDepth = SAMPLE_TEXTURE2D_LOD(_NewtonSceneGBufferTex, sampler_NewtonSceneGBufferTex, fallbackRefractionCoords, 0).r;
                if (fallbackDepth < fragGLDepth || !IsPointValid(fallbackRefractionCoords))
                {
                    fallbackRefractionCoords = sceneTexCoords;
                }

                float2 finalRefractUV = lerp(refractionCoords.xy, fallbackRefractionCoords, fade);
                float3 refractionColor = SAMPLE_TEXTURE2D_LOD(_CameraOpaqueTexture, sampler_CameraOpaqueTexture, finalRefractUV, 0).rgb;

                // Beer-Lambert Law water absorption
                refractionColor = lerp(_WaterColor.rgb, refractionColor, exp(-_AbsorptionCoeff * waterDepth));

                // Screen-Space Reflection + Skybox Cubemap fallback
                float3 reflDir = reflect(-v, n);
                float3 reflectionColor = SAMPLE_TEXTURECUBE(_SkyboxCube, sampler_SkyboxCube, reflDir).rgb;

                if (_EnableSSR > 0.5)
                {
                    float3 reflDirCameraSpace = mul(_NewtonCamView, float4(reflDir, 0.0)).xyz;
                    float2 reflectionCoords;
                    float3 cameraSpaceReflectionCoords;
                    bool reflectionSuccess = TraceScreenSpaceRay(
                        csOrig, reflDirCameraSpace, _NewtonCamProj, screenRes,
                        zThickness, nearPlaneZ, 2.0, 0.0, 400, 100.0,
                        reflectionCoords, cameraSpaceReflectionCoords);

                    if (IsPointValid(reflectionCoords) && reflectionSuccess)
                    {
                        reflectionColor = SAMPLE_TEXTURE2D_LOD(_CameraOpaqueTexture, sampler_CameraOpaqueTexture, reflectionCoords, 0).rgb;
                    }
                }

                // Schlick Fresnel blend
                float F0 = 0.04;
                float cosTheta = max(dot(n, v), 0.0);
                float fresnel = FresnelSchlick(cosTheta, F0);

                float3 colorToRender = lerp(refractionColor, reflectionColor, fresnel);
                return half4(colorToRender, 1.0);
            }
            ENDHLSL
        }
    }
}
