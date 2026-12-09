using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace NewtonRefraction
{
    /// <summary>
    /// URP port of "Ultrafast Screen-Space Refractions and Caustics via Newton's Method"
    /// (Chase Mayer, Ulf Assarsson, Erik Sintorn - JCGT Vol. 15, No. 1, 2026).
    /// Self-contained bootstrap and URP offscreen pass controller.
    /// </summary>
    [ExecuteAlways]
    public sealed class NewtonRefractionDemo : MonoBehaviour
    {
        public enum RefractionSolverMode
        {
            NewtonMethod = 0,
            RayMarching = 1,
            ConvergenceFailureMask = 2
        }

        const string GeneratedRootName = "Newton Refraction Environment (Generated)";
        const int ShadowMapResolution = 2048;
        const int CausticsMeshResolution = 200;

        [Header("Refraction & Caustics Settings")]
        public RefractionSolverMode solverMode = RefractionSolverMode.NewtonMethod;
        [Range(1, 8)] public int eyeRefractionIterations = 4;
        [Range(1, 6)] public int causticsRefractionIterations = 2;
        [Range(1.01f, 2.0f)] public float waterIOR = 1.33f;
        [Range(0.0f, 0.25f)] public float waterAbsorption = 0.05f;
        public bool enableCaustics = true;
        public bool enableScreenSpaceReflection = true;
        public bool animateWater = true;

        // Preset viewpoints from original main.cpp
        static readonly Vector3[] PresetPositions =
        {
            new Vector3(2.88537574f, 16.0f, 12.5140343f),
            new Vector3(13.4655485f, 16.0f, -7.26100874f),
            new Vector3(-14.5f, 13.5f, -13.5f)
        };

        static readonly Vector3[] PresetTargets =
        {
            new Vector3(2.10622692f, -0.0122699738f, 12.4981375f),
            new Vector3(3.47687912f, 7.09196472f, 1.56359339f),
            new Vector3(1.5f, -2.5f, 3.5f)
        };

        int currentPreset = 0; // Preset 1 (or 3) shows the pool floor, pillars, refractions and caustics clearly
        float simulationTime = 2.5f;

        // Generated scene references
        readonly List<MeshFilter> poolMeshFilters = new List<MeshFilter>();
        Mesh causticsMesh;
        Mesh waterPlaneMesh;
        Material poolMaterial;
        Material waterMaterial;
        Material causticsMaterial;
        Material skyboxMaterial;

        // Render targets
        RenderTexture shadowGBufferRT;
        RenderTexture causticsRT;
        RenderTexture sceneGBufferRT;

        // Cached textures
        Texture2D checkerboardTex;
        Texture2D waterNormal1Tex;
        Texture2D waterNormal2Tex;
        Cubemap skyboxCubemap;

        // Shader property IDs
        static readonly int PropShadowDepthTex = Shader.PropertyToID("_NewtonShadowDepthTex");
        static readonly int PropCausticsTex = Shader.PropertyToID("_NewtonCausticsTex");
        static readonly int PropSceneGBufferTex = Shader.PropertyToID("_NewtonSceneGBufferTex");
        static readonly int PropShadowVP = Shader.PropertyToID("_NewtonShadowVP");
        static readonly int PropShadowInvProj = Shader.PropertyToID("_NewtonShadowInvProj");
        static readonly int PropShadowInvView = Shader.PropertyToID("_NewtonShadowInvView");
        static readonly int PropLightDir = Shader.PropertyToID("_NewtonLightDir");
        static readonly int PropParams = Shader.PropertyToID("_NewtonParams");
        static readonly int PropCausticsParams = Shader.PropertyToID("_NewtonCausticsParams");
        static readonly int PropCamView = Shader.PropertyToID("_NewtonCamView");
        static readonly int PropCamProj = Shader.PropertyToID("_NewtonCamProj");
        static readonly int PropCamVP = Shader.PropertyToID("_NewtonCamVP");
        static readonly int PropCamInvView = Shader.PropertyToID("_NewtonCamInvView");
        static readonly int PropCamInvProj = Shader.PropertyToID("_NewtonCamInvProj");
        static readonly int PropScreenParams = Shader.PropertyToID("_NewtonScreenParams");

        GUIStyle boxStyle;
        GUIStyle titleStyle;
        GUIStyle labelStyle;
        GUIStyle buttonStyle;

        void OnEnable()
        {
            if (Application.isPlaying)
            {
                Application.targetFrameRate = 120;
            }

            LoadResourcesAndBuildScene();
            ApplyCameraPreset(currentPreset);

            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            ReleaseRenderTargets();
        }

        void ReleaseRenderTargets()
        {
            if (shadowGBufferRT != null) { shadowGBufferRT.Release(); DestroyImmediate(shadowGBufferRT); shadowGBufferRT = null; }
            if (causticsRT != null) { causticsRT.Release(); DestroyImmediate(causticsRT); causticsRT = null; }
            if (sceneGBufferRT != null) { sceneGBufferRT.Release(); DestroyImmediate(sceneGBufferRT); sceneGBufferRT = null; }
        }

        public void ApplyCameraPreset(int presetIndex)
        {
            currentPreset = Mathf.Clamp(presetIndex, 0, PresetPositions.Length - 1);
            Camera cam = Camera.main;
            if (cam == null)
                cam = FindAnyObjectByType<Camera>();
            if (cam == null)
                return;

            Vector3 pos = PresetPositions[currentPreset];
            Vector3 target = PresetTargets[currentPreset];
            cam.transform.position = pos;
            cam.transform.LookAt(target, Vector3.up);
            cam.fieldOfView = 45.0f;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 200.0f;
            cam.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.DepthNormals;

            var camData = cam.GetUniversalAdditionalCameraData();
            if (camData != null)
            {
                camData.requiresColorOption = CameraOverrideOption.On;
                camData.requiresDepthOption = CameraOverrideOption.On;
            }
        }

        void LoadResourcesAndBuildScene()
        {
            checkerboardTex = Resources.Load<Texture2D>("checkerboard_pattern");
            waterNormal1Tex = Resources.Load<Texture2D>("waterNormals1");
            waterNormal2Tex = Resources.Load<Texture2D>("waterNormals2");

            if (waterNormal1Tex != null) waterNormal1Tex.wrapMode = TextureWrapMode.Mirror;
            if (waterNormal2Tex != null) waterNormal2Tex.wrapMode = TextureWrapMode.Mirror;

            if (skyboxCubemap == null)
            {
                Texture2D crossTex = Resources.Load<Texture2D>("StandardCubeMap");
                if (crossTex != null)
                {
                    skyboxCubemap = BuildCubemapFromCrossTexture(crossTex);
                }
            }

            Shader poolShader = Shader.Find("NewtonRefraction/PoolOpaque");
            Shader waterShader = Shader.Find("NewtonRefraction/Water");
            Shader causticsShader = Shader.Find("NewtonRefraction/Caustics");
            Shader skyShader = Shader.Find("NewtonRefraction/Skybox");

            if (poolShader != null && poolMaterial == null)
            {
                poolMaterial = new Material(poolShader) { name = "Newton Pool Opaque Material" };
                if (checkerboardTex != null) poolMaterial.SetTexture("_BaseMap", checkerboardTex);
            }

            if (waterShader != null && waterMaterial == null)
            {
                waterMaterial = new Material(waterShader) { name = "Newton Water Material" };
                if (waterNormal1Tex != null) waterMaterial.SetTexture("_WaterNormal1", waterNormal1Tex);
                if (waterNormal2Tex != null) waterMaterial.SetTexture("_WaterNormal2", waterNormal2Tex);
                if (skyboxCubemap != null) waterMaterial.SetTexture("_SkyboxCube", skyboxCubemap);
            }

            if (causticsShader != null && causticsMaterial == null)
            {
                causticsMaterial = new Material(causticsShader) { name = "Newton Caustics Material" };
                if (waterNormal1Tex != null) causticsMaterial.SetTexture("_WaterNormal1", waterNormal1Tex);
                if (waterNormal2Tex != null) causticsMaterial.SetTexture("_WaterNormal2", waterNormal2Tex);
            }

            if (skyShader != null && skyboxCubemap != null)
            {
                if (skyboxMaterial == null)
                    skyboxMaterial = new Material(skyShader) { name = "Newton Skybox Material" };
                skyboxMaterial.SetTexture("_SkyboxCube", skyboxCubemap);
                RenderSettings.skybox = skyboxMaterial;
            }

            // Build or locate scene geometry
            Transform root = transform.Find(GeneratedRootName);
            if (root != null)
            {
                DestroyImmediate(root.gameObject);
            }

            root = new GameObject(GeneratedRootName).transform;
            root.SetParent(transform, false);

            poolMeshFilters.Clear();
            TextAsset meshBytes = Resources.Load<TextAsset>("pool_meshes");
            if (meshBytes != null)
            {
                LoadPoolMeshesFromBinary(meshBytes.bytes, root);
            }

            // Create Water Plane (40 x 40 matching poolBounds [-20, 20])
            if (waterPlaneMesh == null)
                waterPlaneMesh = GenerateGridMesh(40.0f, 40.0f, 1, 1, "WaterPlaneMesh");

            GameObject waterGO = new GameObject("Water Surface");
            waterGO.transform.SetParent(root, false);
            waterGO.transform.localPosition = Vector3.zero;
            MeshFilter waterMF = waterGO.AddComponent<MeshFilter>();
            waterMF.sharedMesh = waterPlaneMesh;
            MeshRenderer waterMR = waterGO.AddComponent<MeshRenderer>();
            waterMR.sharedMaterial = waterMaterial;
            waterMR.shadowCastingMode = ShadowCastingMode.Off;
            waterMR.receiveShadows = false;

            // Create 200x200 Tessellated Caustics Mesh
            if (causticsMesh == null)
                causticsMesh = GenerateGridMesh(40.0f, 40.0f, CausticsMeshResolution, CausticsMeshResolution, "CausticsGrid200x200");
        }

        void LoadPoolMeshesFromBinary(byte[] bytes, Transform parent)
        {
            using (MemoryStream ms = new MemoryStream(bytes))
            using (BinaryReader br = new BinaryReader(ms))
            {
                int nodeCount = br.ReadInt32();
                for (int i = 0; i < nodeCount; i++)
                {
                    int nameLen = br.ReadInt32();
                    int vCount = br.ReadInt32();
                    int iCount = br.ReadInt32();
                    string nodeName = System.Text.Encoding.UTF8.GetString(br.ReadBytes(nameLen));

                    Vector3[] positions = new Vector3[vCount];
                    for (int v = 0; v < vCount; v++)
                        positions[v] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                    Vector3[] normals = new Vector3[vCount];
                    for (int v = 0; v < vCount; v++)
                        normals[v] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

                    Vector2[] uvs = new Vector2[vCount];
                    for (int v = 0; v < vCount; v++)
                        uvs[v] = new Vector2(br.ReadSingle(), br.ReadSingle());

                    int[] indices = new int[iCount];
                    for (int idx = 0; idx < iCount; idx++)
                        indices[idx] = br.ReadInt32();

                    Mesh m = new Mesh { name = "Pool_" + nodeName };
                    m.vertices = positions;
                    m.normals = normals;
                    m.uv = uvs;
                    m.triangles = indices;
                    m.RecalculateBounds();

                    GameObject nodeGO = new GameObject(nodeName);
                    nodeGO.transform.SetParent(parent, false);
                    MeshFilter mf = nodeGO.AddComponent<MeshFilter>();
                    mf.sharedMesh = m;
                    MeshRenderer mr = nodeGO.AddComponent<MeshRenderer>();
                    mr.sharedMaterial = poolMaterial;
                    poolMeshFilters.Add(mf);
                }
            }
        }

        static Mesh GenerateGridMesh(float width, float length, int resX, int resZ, string meshName)
        {
            int vertCountX = resX + 1;
            int vertCountZ = resZ + 1;
            int totalVerts = vertCountX * vertCountZ;

            Vector3[] verts = new Vector3[totalVerts];
            Vector3[] norms = new Vector3[totalVerts];
            Vector2[] uvs = new Vector2[totalVerts];
            int[] tris = new int[resX * resZ * 6];

            float halfW = width * 0.5f;
            float halfL = length * 0.5f;

            int vIdx = 0;
            for (int z = 0; z < vertCountZ; z++)
            {
                float fz = (float)z / resZ;
                for (int x = 0; x < vertCountX; x++)
                {
                    float fx = (float)x / resX;
                    verts[vIdx] = new Vector3((fx * 2.0f - 1.0f) * halfW, 0.0f, (fz * 2.0f - 1.0f) * halfL);
                    norms[vIdx] = Vector3.up;
                    uvs[vIdx] = new Vector2(fx, fz);
                    vIdx++;
                }
            }

            int tIdx = 0;
            for (int z = 0; z < resZ; z++)
            {
                for (int x = 0; x < resX; x++)
                {
                    int i0 = z * vertCountX + x;
                    int i1 = i0 + 1;
                    int i2 = (z + 1) * vertCountX + x;
                    int i3 = i2 + 1;

                    tris[tIdx++] = i0;
                    tris[tIdx++] = i2;
                    tris[tIdx++] = i1;

                    tris[tIdx++] = i1;
                    tris[tIdx++] = i2;
                    tris[tIdx++] = i3;
                }
            }

            Mesh mesh = new Mesh
            {
                name = meshName,
                indexFormat = totalVerts > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        static Cubemap BuildCubemapFromCrossTexture(Texture2D crossTex)
        {
            // Layout: 4x3 horizontal cross
            int faceSize = crossTex.width / 4;
            Cubemap cube = new Cubemap(faceSize, TextureFormat.RGBA32, false)
            {
                name = "GeneratedStandardCubemap",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            CopyFace(crossTex, cube, CubemapFace.PositiveX, 2, 1, faceSize);
            CopyFace(crossTex, cube, CubemapFace.NegativeX, 0, 1, faceSize);
            CopyFace(crossTex, cube, CubemapFace.PositiveY, 1, 2, faceSize);
            CopyFace(crossTex, cube, CubemapFace.NegativeY, 1, 0, faceSize);
            CopyFace(crossTex, cube, CubemapFace.PositiveZ, 1, 1, faceSize);
            CopyFace(crossTex, cube, CubemapFace.NegativeZ, 3, 1, faceSize);

            cube.Apply(false, false);
            return cube;
        }

        static void CopyFace(Texture2D src, Cubemap dst, CubemapFace face, int gridX, int gridY, int size)
        {
            Color[] pixels = src.GetPixels(gridX * size, gridY * size, size, size);
            // Flip vertically for Unity Cubemap face orientation
            Color[] flipped = new Color[pixels.Length];
            for (int y = 0; y < size; y++)
            {
                Array.Copy(pixels, y * size, flipped, (size - 1 - y) * size, size);
            }
            dst.SetPixels(flipped, face);
        }

        void EnsureRenderTargets(int screenW, int screenH)
        {
            if (shadowGBufferRT == null)
            {
                shadowGBufferRT = new RenderTexture(ShadowMapResolution, ShadowMapResolution, 24, GraphicsFormat.R32G32B32A32_SFloat)
                {
                    name = "NewtonShadowGBufferRT",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                shadowGBufferRT.Create();
            }

            if (causticsRT == null)
            {
                causticsRT = new RenderTexture(ShadowMapResolution, ShadowMapResolution, 0, GraphicsFormat.R32_SFloat)
                {
                    name = "NewtonCausticsRT",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                causticsRT.Create();
            }

            screenW = Mathf.Max(screenW, 64);
            screenH = Mathf.Max(screenH, 64);
            if (sceneGBufferRT == null || sceneGBufferRT.width != screenW || sceneGBufferRT.height != screenH)
            {
                if (sceneGBufferRT != null)
                {
                    sceneGBufferRT.Release();
                    DestroyImmediate(sceneGBufferRT);
                }
                sceneGBufferRT = new RenderTexture(screenW, screenH, 24, GraphicsFormat.R32G32B32A32_SFloat)
                {
                    name = "NewtonSceneGBufferRT",
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                sceneGBufferRT.Create();
            }
        }

        static Matrix4x4 CreateOpenGLPerspective(float fovYDeg, float aspect, float near, float far)
        {
            float f = 1.0f / Mathf.Tan(fovYDeg * Mathf.Deg2Rad * 0.5f);
            Matrix4x4 m = Matrix4x4.zero;
            m.m00 = f / aspect;
            m.m11 = f;
            m.m22 = (far + near) / (near - far);
            m.m23 = (2.0f * far * near) / (near - far);
            m.m32 = -1.0f;
            return m;
        }

        static Matrix4x4 CreateOpenGLOrtho(float left, float right, float bottom, float top, float near, float far)
        {
            Matrix4x4 m = Matrix4x4.identity;
            m.m00 = 2.0f / (right - left);
            m.m11 = 2.0f / (top - bottom);
            m.m22 = -2.0f / (far - near);
            m.m03 = -(right + left) / (right - left);
            m.m13 = -(top + bottom) / (top - bottom);
            m.m23 = -(far + near) / (far - near);
            return m;
        }

        static Matrix4x4 CreateOpenGLLookAt(Vector3 eye, Vector3 target, Vector3 up)
        {
            Vector3 z = Vector3.Normalize(eye - target); // OpenGL right-handed camera looks along -Z
            Vector3 x = Vector3.Normalize(Vector3.Cross(up, z));
            Vector3 y = Vector3.Cross(z, x);

            Matrix4x4 m = Matrix4x4.identity;
            m.m00 = x.x; m.m01 = x.y; m.m02 = x.z; m.m03 = -Vector3.Dot(x, eye);
            m.m10 = y.x; m.m11 = y.y; m.m12 = y.z; m.m13 = -Vector3.Dot(y, eye);
            m.m20 = z.x; m.m21 = z.y; m.m22 = z.z; m.m23 = -Vector3.Dot(z, eye);
            return m;
        }

        void OnBeginCameraRendering(ScriptableRenderContext context, Camera cam)
        {
            if (poolMaterial == null || waterMaterial == null || causticsMaterial == null || poolMeshFilters.Count == 0)
                return;

            // Only execute for Game or Scene cameras
            if (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView)
                return;

            int camW = cam.pixelWidth;
            int camH = cam.pixelHeight;
            EnsureRenderTargets(camW, camH);

            // 1. Setup Sun Shadow Orthographic Matrices (matching main.cpp shadowCamera)
            Vector3 sunDir = new Vector3(-0.5f, -1.0f, 0.5f).normalized;
            Vector3 sunPos = -sunDir * 100.0f;
            Matrix4x4 shadowView = CreateOpenGLLookAt(sunPos, Vector3.zero, new Vector3(0.0f, 0.0f, 1.0f));
            Matrix4x4 shadowProj = CreateOpenGLOrtho(-35.0f, 35.0f, -35.0f, 35.0f, 0.01f, 300.0f);
            Matrix4x4 shadowVP = shadowProj * shadowView;
            Matrix4x4 shadowInvProj = shadowProj.inverse;
            Matrix4x4 shadowInvView = shadowView.inverse;

            // 2. Setup Main Camera OpenGL Convention Matrices (matching main.cpp waterShader uniforms)
            Matrix4x4 camView = cam.worldToCameraMatrix; // Unity's worldToCameraMatrix already has -Z forward
            float aspect = (float)camW / Mathf.Max(camH, 1);
            Matrix4x4 camProj = CreateOpenGLPerspective(cam.fieldOfView, aspect, cam.nearClipPlane, cam.farClipPlane);
            Matrix4x4 camVP = camProj * camView;
            Matrix4x4 camInvView = camView.inverse;
            Matrix4x4 camInvProj = camProj.inverse;

            // Set Global Shader Properties
            Shader.SetGlobalMatrix(PropShadowVP, shadowVP);
            Shader.SetGlobalMatrix(PropShadowInvProj, shadowInvProj);
            Shader.SetGlobalMatrix(PropShadowInvView, shadowInvView);
            Shader.SetGlobalVector(PropLightDir, new Vector4(-sunDir.x, -sunDir.y, -sunDir.z, 0.0f));
            Shader.SetGlobalVector(PropParams, new Vector4(enableCaustics ? 1.0f : 0.0f, ShadowMapResolution, 0.0f, 0.0f));
            Shader.SetGlobalVector(PropCausticsParams, new Vector4(simulationTime, waterIOR, causticsRefractionIterations, 0.1f));

            Shader.SetGlobalMatrix(PropCamView, camView);
            Shader.SetGlobalMatrix(PropCamProj, camProj);
            Shader.SetGlobalMatrix(PropCamVP, camVP);
            Shader.SetGlobalMatrix(PropCamInvView, camInvView);
            Shader.SetGlobalMatrix(PropCamInvProj, camInvProj);
            Shader.SetGlobalVector(PropScreenParams, new Vector4(camW, camH, simulationTime, -cam.nearClipPlane));

            // Update Water Material Properties
            waterMaterial.SetFloat("_WaterIOR", waterIOR);
            waterMaterial.SetFloat("_AbsorptionCoeff", waterAbsorption);
            waterMaterial.SetFloat("_Iterations", eyeRefractionIterations);
            waterMaterial.SetFloat("_EnableSSR", enableScreenSpaceReflection ? 1.0f : 0.0f);
            waterMaterial.SetFloat("_RefractionMode", (float)solverMode);

            CommandBuffer cmd = CommandBufferPool.Get("NewtonRefractionPasses");

            // Pass A: Render Shadow G-Buffer (Depth + World Normal from Sun Viewpoint)
            cmd.SetRenderTarget(shadowGBufferRT);
            cmd.ClearRenderTarget(true, true, new Color(1.0f, 0.0f, 1.0f, 0.0f));
            for (int i = 0; i < poolMeshFilters.Count; i++)
            {
                MeshFilter mf = poolMeshFilters[i];
                if (mf != null && mf.sharedMesh != null)
                {
                    cmd.DrawMesh(mf.sharedMesh, mf.transform.localToWorldMatrix, poolMaterial, 0, 2); // Pass 2: NewtonShadowGBuffer
                }
            }
            cmd.SetGlobalTexture(PropShadowDepthTex, shadowGBufferRT);

            // Pass B: Render Screen-Space Caustics via Newton's Method (200x200 Tessellated Water Grid)
            cmd.SetRenderTarget(causticsRT);
            cmd.ClearRenderTarget(false, true, Color.black);
            if (enableCaustics && causticsMesh != null)
            {
                cmd.DrawMesh(causticsMesh, Matrix4x4.identity, causticsMaterial, 0, 0);
            }
            cmd.SetGlobalTexture(PropCausticsTex, causticsRT);

            // Pass C: Render Scene G-Buffer (OpenGL Depth [0,1] + World Normal from Camera Viewpoint)
            cmd.SetRenderTarget(sceneGBufferRT);
            cmd.ClearRenderTarget(true, true, new Color(1.0f, 0.0f, 1.0f, 0.0f));
            cmd.SetViewProjectionMatrices(cam.worldToCameraMatrix, cam.projectionMatrix);
            for (int i = 0; i < poolMeshFilters.Count; i++)
            {
                MeshFilter mf = poolMeshFilters[i];
                if (mf != null && mf.sharedMesh != null)
                {
                    cmd.DrawMesh(mf.sharedMesh, mf.transform.localToWorldMatrix, poolMaterial, 0, 1); // Pass 1: NewtonSceneGBuffer
                }
            }
            cmd.SetGlobalTexture(PropSceneGBufferTex, sceneGBufferRT);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
        }

        void Update()
        {
            if (Application.isPlaying && animateWater)
            {
                simulationTime += Time.deltaTime;
            }

            if (!Application.isPlaying)
                return;

#if ENABLE_INPUT_SYSTEM
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.digit1Key.wasPressedThisFrame) ApplyCameraPreset(0);
                if (kb.digit2Key.wasPressedThisFrame) ApplyCameraPreset(1);
                if (kb.digit3Key.wasPressedThisFrame) ApplyCameraPreset(2);
                if (kb.mKey.wasPressedThisFrame)
                    solverMode = (RefractionSolverMode)(((int)solverMode + 1) % 3);
                if (kb.cKey.wasPressedThisFrame)
                    enableCaustics = !enableCaustics;
                if (kb.rKey.wasPressedThisFrame)
                    enableScreenSpaceReflection = !enableScreenSpaceReflection;
                if (kb.upArrowKey.wasPressedThisFrame)
                    eyeRefractionIterations = Mathf.Clamp(eyeRefractionIterations + 1, 1, 8);
                if (kb.downArrowKey.wasPressedThisFrame)
                    eyeRefractionIterations = Mathf.Clamp(eyeRefractionIterations - 1, 1, 8);
            }
#endif
        }

        void OnGUI()
        {
            if (boxStyle == null)
            {
                boxStyle = new GUIStyle(GUI.skin.box);
                titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold, normal = { textColor = new Color(0.4f, 0.9f, 1.0f) } };
                labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 14, normal = { textColor = Color.white } };
                buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 14, fontStyle = FontStyle.Bold };
            }

            GUI.Box(new Rect(14, 14, 520, 290), GUIContent.none, boxStyle);
            GUI.Label(new Rect(28, 22, 490, 28), "JCGT 2026: Screen-Space Refractions & Caustics via Newton's Method", titleStyle);

            float fps = 1.0f / Mathf.Max(Time.unscaledDeltaTime, 0.0001f);
            string info =
                $"Solver Mode: {solverMode}   |   FPS: {fps:0}\n" +
                $"Eye Refraction Iterations: {eyeRefractionIterations}   |   Caustics Iterations: {causticsRefractionIterations}\n" +
                $"Water IOR: {waterIOR:F2}   |   Caustics: {(enableCaustics ? "ON" : "OFF")}   |   SSR: {(enableScreenSpaceReflection ? "ON" : "OFF")}\n" +
                $"Camera Preset: #{currentPreset + 1} (Keys 1 / 2 / 3 to switch viewpoint)";

            GUI.Label(new Rect(28, 54, 490, 85), info, labelStyle);

            // Interactive buttons
            if (GUI.Button(new Rect(28, 145, 150, 34), "View 1 (Top-Down)", buttonStyle)) ApplyCameraPreset(0);
            if (GUI.Button(new Rect(188, 145, 150, 34), "View 2 (Oblique)", buttonStyle)) ApplyCameraPreset(1);
            if (GUI.Button(new Rect(348, 145, 160, 34), "View 3 (Wide Pool)", buttonStyle)) ApplyCameraPreset(2);

            if (GUI.Button(new Rect(28, 188, 150, 34), "Mode: Newton", buttonStyle)) solverMode = RefractionSolverMode.NewtonMethod;
            if (GUI.Button(new Rect(188, 188, 150, 34), "Mode: RayMarch", buttonStyle)) solverMode = RefractionSolverMode.RayMarching;
            if (GUI.Button(new Rect(348, 188, 160, 34), "Mode: Error Mask", buttonStyle)) solverMode = RefractionSolverMode.ConvergenceFailureMask;

            if (GUI.Button(new Rect(28, 231, 150, 34), $"Iter ({eyeRefractionIterations}) -/+", buttonStyle))
                eyeRefractionIterations = (eyeRefractionIterations % 6) + 1;
            if (GUI.Button(new Rect(188, 231, 150, 34), $"Caustics: {(enableCaustics ? "ON" : "OFF")}", buttonStyle))
                enableCaustics = !enableCaustics;
            if (GUI.Button(new Rect(348, 231, 160, 34), $"SSR: {(enableScreenSpaceReflection ? "ON" : "OFF")}", buttonStyle))
                enableScreenSpaceReflection = !enableScreenSpaceReflection;

            GUI.Label(new Rect(28, 272, 490, 24), "Hotkeys: [1/2/3] View  [M] Mode  [Up/Down] Iterations  [C] Caustics  [R] SSR", labelStyle);
        }
    }
}
