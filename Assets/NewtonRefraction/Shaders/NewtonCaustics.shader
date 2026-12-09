Shader "NewtonRefraction/Caustics"
{
    Properties
    {
        _WaterNormal1 ("Water Normal 1", 2D) = "bump" {}
        _WaterNormal2 ("Water Normal 2", 2D) = "bump" {}
    }

    SubShader
    {
        Tags
        {
            "RenderPipeline" = "UniversalPipeline"
            "RenderType" = "Transparent"
        }

        Pass
        {
            Name "NewtonCaustics"
            Cull Off
            ZWrite Off
            ZTest Off
            Blend One One

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex VertCaustics
            #pragma fragment FragCaustics

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_NewtonShadowDepthTex);
            SAMPLER(sampler_NewtonShadowDepthTex);

            TEXTURE2D(_WaterNormal1);
            SAMPLER(sampler_WaterNormal1);

            TEXTURE2D(_WaterNormal2);
            SAMPLER(sampler_WaterNormal2);

            float4x4 _NewtonShadowVP;
            float4x4 _NewtonShadowInvProj;
            float4x4 _NewtonShadowInvView;
            float4 _NewtonCausticsParams; // x = time, y = waterIOR (1.33), z = iterations (2), w = absorption (0.1)
            float4 _NewtonLightDir;       // xyz = normalized sun light direction

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv         : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS    : SV_POSITION;
                float3 oldPos        : TEXCOORD0;
                float3 newPos        : TEXCOORD1;
                float  shouldDiscard : TEXCOORD2;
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

            float3 GetWorldPosFromShadowDepth(float2 screenSpace, float ndcDepth)
            {
                float3 ndcCoords = float3(2.0 * screenSpace - 1.0, ndcDepth);
                float4 viewPos = mul(_NewtonShadowInvProj, float4(ndcCoords, 1.0));
                viewPos.xyz /= viewPos.w;
                viewPos.w = 1.0;
                float3 worldPos = mul(_NewtonShadowInvView, viewPos).xyz;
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

            float3 RunRefraction(float2 seed, Ray refractedRay, out float3 worldPos)
            {
                float4 gbuf = SAMPLE_TEXTURE2D_LOD(_NewtonShadowDepthTex, sampler_NewtonShadowDepthTex, seed, 0);
                float depth = gbuf.r;
                float ndcDepth = depth * 2.0 - 1.0;
                worldPos = GetWorldPosFromShadowDepth(seed, ndcDepth);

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
                float4 closestPointScreenSpace = mul(_NewtonShadowVP, float4(closestPointOnRay, 1.0));
                float2 ndcPoint = closestPointScreenSpace.xy / closestPointScreenSpace.w;
                return ndcPoint * 0.5 + 0.5;
            }

            Varyings VertCaustics(Attributes input)
            {
                Varyings output;
                float3 posWS = TransformObjectToWorld(input.positionOS.xyz);
                output.oldPos = posWS;

                float4 oldPosProj = mul(_NewtonShadowVP, float4(posWS, 1.0));
                oldPosProj.xyz /= oldPosProj.w;
                float3 textureSpaceCoords = oldPosProj.xyz * 0.5 + 0.5;

                float shadowDepthAtOld = SAMPLE_TEXTURE2D_LOD(_NewtonShadowDepthTex, sampler_NewtonShadowDepthTex, textureSpaceCoords.xy, 0).r;
                if (textureSpaceCoords.z > shadowDepthAtOld)
                {
                    output.shouldDiscard = -5.0;
                    output.newPos = posWS;
                    output.positionCS = float4(-2.0, -2.0, -2.0, 1.0);
                    return output;
                }

                float timeVal = _NewtonCausticsParams.x;
                float waterIOR = max(_NewtonCausticsParams.y, 1.001);
                int numIterations = clamp((int)_NewtonCausticsParams.z, 1, 8);

                float timeScale = 0.1;
                float2 timeOffset = float2(timeVal, 0.0) * timeScale;

                float3 n = SAMPLE_TEXTURE2D_LOD(_WaterNormal1, sampler_WaterNormal1, input.uv + timeOffset, 0).xyz * 2.0 - 1.0;
                n = normalize(n).xzy;
                float3 n2 = SAMPLE_TEXTURE2D_LOD(_WaterNormal2, sampler_WaterNormal2, input.uv - timeOffset, 0).xyz * 2.0 - 1.0;
                n2 = normalize(n2).xzy;

                n += n2;
                n.y *= 4.0;
                n = normalize(n);

                Ray refractedRay;
                refractedRay.start = posWS;
                float3 incidentDir = normalize(-_NewtonLightDir.xyz); // Ray from sun (-0.5, -1, 0.5)
                refractedRay.dir = normalize(refract(incidentDir, n, 1.0 / waterIOR));

                output.shouldDiscard = 1.0;

                float3 worldPosBehind = posWS;
                float2 intersectionPoint = textureSpaceCoords.xy;
                float3 refractionWorldPos = posWS;

                [loop]
                for (int i = 0; i < numIterations; i++)
                {
                    refractionWorldPos = RunRefraction(intersectionPoint, refractedRay, worldPosBehind);
                    float4 refractionNDC = mul(_NewtonShadowVP, float4(refractionWorldPos, 1.0));
                    refractionNDC.xyz /= refractionNDC.w;
                    float3 refractionCoords = (refractionNDC.xyz + 1.0) * 0.5;
                    intersectionPoint = refractionCoords.xy;

                    if (all(refractionWorldPos == float3(-1.0, -1.0, -1.0)) || worldPosBehind.y > 0.0)
                    {
                        output.shouldDiscard = -5.0;
                    }
                }

                float finalDepth = SAMPLE_TEXTURE2D_LOD(_NewtonShadowDepthTex, sampler_NewtonShadowDepthTex, intersectionPoint, 0).r;
                float3 finalNewPos = GetWorldPosFromShadowDepth(intersectionPoint, finalDepth * 2.0 - 1.0);
                output.newPos = finalNewPos;

                float2 screenRes = float2(2000.0, 1600.0);
                float2 closestPoint = FindClosestPointOnRay(finalNewPos, refractedRay) * screenRes;
                float2 curPoint = intersectionPoint * screenRes;
                if (distance(curPoint, closestPoint) > 1.0)
                {
                    output.shouldDiscard = -5.0;
                }

                float4 glClip = mul(_NewtonShadowVP, float4(finalNewPos, 1.0));
                float4 cs = glClip;
                #if UNITY_REVERSED_Z
                    cs.z = (1.0 - glClip.z) * 0.5 * glClip.w;
                #else
                    cs.z = (glClip.z + 1.0) * 0.5 * glClip.w;
                #endif
                #if UNITY_UV_STARTS_AT_TOP
                    cs.y = -cs.y;
                #endif

                output.positionCS = cs;
                return output;
            }

            float4 FragCaustics(Varyings input) : SV_Target
            {
                if (input.shouldDiscard < 1.0)
                {
                    discard;
                }

                float4 posProjected = mul(_NewtonShadowVP, float4(input.newPos, 1.0));
                posProjected.xyz /= posProjected.w;
                posProjected.xyz = posProjected.xyz * 0.5 + 0.5;

                float depth = SAMPLE_TEXTURE2D(_NewtonShadowDepthTex, sampler_NewtonShadowDepthTex, posProjected.xy).r;
                if (abs(posProjected.z - depth) > 0.0002)
                {
                    discard;
                }

                float oldArea = length(ddx(input.oldPos)) * length(ddy(input.oldPos));
                float3 dx = ddx(input.newPos);
                float3 dy = ddy(input.newPos);
                float newArea = max(length(dx) * length(dy), 1e-8);

                float absorptionCoeff = _NewtonCausticsParams.w;
                float col = (oldArea / newArea) * exp(-absorptionCoeff * length(input.newPos - input.oldPos));

                return float4(col, 0.0, 0.0, 1.0);
            }
            ENDHLSL
        }
    }
}
