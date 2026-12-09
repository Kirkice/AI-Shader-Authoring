using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace NeuralShading
{
    /// <summary>
    /// URP ScriptableRendererFeature that routes Neural Material objects through a Deferred G-Buffer pass
    /// followed by NVIDIA Cooperative Vector (VK_NV_cooperative_vector FP16 Tensor Core) native compute inference
    /// and a masked fullscreen composite onto the camera color target.
    /// </summary>
    public class NeuralCoopVecRendererFeature : ScriptableRendererFeature
    {
        [Header("NVIDIA Cooperative Vector Settings")]
        [Tooltip("Enable Tensor Core deferred inference when VK_NV_cooperative_vector is supported.")]
        public bool enableCoopVecDeferred = true;

        [Tooltip("Optional default NeuralMaterialAsset whose MLP weights are uploaded to Tensor Core memory. " +
                 "If unset, the feature automatically locates an active NeuralMaterialBinder in the scene.")]
        public NeuralMaterialAsset defaultNeuralAsset;

        public float globalExposure = 1.0f;

        private NeuralCoopVecPass _pass;
        private Material _compositeMaterial;
        private static NeuralCoopVecPass s_LastPass;

        public static void DebugDumpLatestStats()
        {
            if (s_LastPass == null)
            {
                Debug.Log("[NeuralCoopVec] No active pass instance.");
                return;
            }
            s_LastPass.DumpStats();
        }

        public override void Create()
        {
            Shader compShader = Shader.Find("Hidden/NeuralShading/CoopVecComposite");
            if (compShader != null)
            {
                _compositeMaterial = CoreUtils.CreateEngineMaterial(compShader);
            }

            _pass = new NeuralCoopVecPass(this)
            {
                renderPassEvent = RenderPassEvent.AfterRenderingOpaques
            };
            s_LastPass = _pass;
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            bool active = enableCoopVecDeferred && NeuralCoopVecNative.IsSupported;

            if (active)
            {
                NeuralMaterialAsset asset = ResolveActiveAsset();
                if (asset == null || !NeuralCoopVecNative.UploadWeights(asset))
                {
                    active = false;
                }
            }

            // Toggle global shader keyword so NeuralMaterialURP's Forward pass skips scalar/vec4 HLSL MLP when active
            if (active)
                Shader.EnableKeyword("_NEURAL_COOPVEC_DEFERRED");
            else
                Shader.DisableKeyword("_NEURAL_COOPVEC_DEFERRED");

            if (!active || _pass == null)
                return;

            if (renderingData.cameraData.isPreviewCamera)
                return;

            if (_compositeMaterial == null)
            {
                Shader compShader = Shader.Find("Hidden/NeuralShading/CoopVecComposite");
                if (compShader != null)
                    _compositeMaterial = CoreUtils.CreateEngineMaterial(compShader);
            }

            if (_compositeMaterial == null)
                return;

            _pass.Setup(_compositeMaterial, globalExposure);
            renderer.EnqueuePass(_pass);
        }

        private NeuralMaterialAsset ResolveActiveAsset()
        {
            var binder = UnityEngine.Object.FindAnyObjectByType<NeuralMaterialBinder>();
            if (binder != null && binder.asset != null)
            {
                defaultNeuralAsset = binder.asset;
                return defaultNeuralAsset;
            }
            if (defaultNeuralAsset != null)
                return defaultNeuralAsset;
            return null;
        }

        protected override void Dispose(bool disposing)
        {
            Shader.DisableKeyword("_NEURAL_COOPVEC_DEFERRED");
            _pass?.Dispose();
            if (_compositeMaterial != null)
            {
                CoreUtils.Destroy(_compositeMaterial);
                _compositeMaterial = null;
            }
        }

        private class NeuralCoopVecPass : ScriptableRenderPass
        {
            private static readonly ShaderTagId s_GBufferTag = new ShaderTagId("NeuralGBuffer");
            private static readonly int s_OutputTexId = Shader.PropertyToID("_NeuralCoopVecOutput");

            private readonly NeuralCoopVecRendererFeature _feature;
            private Material _compositeMaterial;
            private float _globalExposure = 1.0f;

            // Persistent native-friendly RenderTextures (allocated per resolution so GetNativeTexturePtr is stable)
            private RenderTexture _gbufLat0;
            private RenderTexture _gbufLat1;
            private RenderTexture _gbufDir;
            private RenderTexture _gbufLight;
            private RenderTexture _gbufEnvSH;
            private RenderTexture _gbufDepth;
            private RenderTexture _coopVecOutput;
            private RTHandle _rhLat0, _rhLat1, _rhDir, _rhLight, _rhEnvSH, _rhDepth, _rhOut;
            private int _allocW;
            private int _allocH;

            public NeuralCoopVecPass(NeuralCoopVecRendererFeature feature)
            {
                _feature = feature;
            }

            public void Setup(Material compositeMaterial, float exposure)
            {
                _compositeMaterial = compositeMaterial;
                _globalExposure = exposure;
            }

            private void EnsureTextures(int w, int h)
            {
                if (_allocW == w && _allocH == h && _coopVecOutput != null)
                    return;

                ReleaseTextures();

                RenderTexture CreateRT(string name, bool enableRandomWrite)
                {
                    var rt = new RenderTexture(w, h, 0, GraphicsFormat.R16G16B16A16_SFloat)
                    {
                        name = name,
                        enableRandomWrite = enableRandomWrite,
                        filterMode = FilterMode.Point,
                        wrapMode = TextureWrapMode.Clamp,
                        antiAliasing = 1
                    };
                    rt.Create();
                    return rt;
                }

                _gbufLat0 = CreateRT("_NeuralGBufLat0", false);
                _gbufLat1 = CreateRT("_NeuralGBufLat1", false);
                _gbufDir = CreateRT("_NeuralGBufDir", false);
                _gbufLight = CreateRT("_NeuralGBufLight", false);
                _gbufEnvSH = CreateRT("_NeuralGBufEnvSH", false);
                _coopVecOutput = CreateRT("_NeuralCoopVecOutput", true);

                _gbufDepth = new RenderTexture(w, h, 24, RenderTextureFormat.Depth)
                {
                    name = "_NeuralGBufDepth",
                    filterMode = FilterMode.Point,
                    antiAliasing = 1
                };
                _gbufDepth.Create();

                _rhLat0 = RTHandles.Alloc(_gbufLat0);
                _rhLat1 = RTHandles.Alloc(_gbufLat1);
                _rhDir = RTHandles.Alloc(_gbufDir);
                _rhLight = RTHandles.Alloc(_gbufLight);
                _rhEnvSH = RTHandles.Alloc(_gbufEnvSH);
                _rhDepth = RTHandles.Alloc(_gbufDepth);
                _rhOut = RTHandles.Alloc(_coopVecOutput);

                _allocW = w;
                _allocH = h;
            }

            private void ReleaseTextures()
            {
                void DestroyRH(ref RTHandle rh)
                {
                    if (rh != null) { rh.Release(); rh = null; }
                }
                DestroyRH(ref _rhLat0);
                DestroyRH(ref _rhLat1);
                DestroyRH(ref _rhDir);
                DestroyRH(ref _rhLight);
                DestroyRH(ref _rhEnvSH);
                DestroyRH(ref _rhDepth);
                DestroyRH(ref _rhOut);

                void DestroyRT(ref RenderTexture rt)
                {
                    if (rt != null)
                    {
                        rt.Release();
                        UnityEngine.Object.DestroyImmediate(rt);
                        rt = null;
                    }
                }
                DestroyRT(ref _gbufLat0);
                DestroyRT(ref _gbufLat1);
                DestroyRT(ref _gbufDir);
                DestroyRT(ref _gbufLight);
                DestroyRT(ref _gbufEnvSH);
                DestroyRT(ref _gbufDepth);
                DestroyRT(ref _coopVecOutput);
                _allocW = 0;
                _allocH = 0;
            }

            public void DumpStats()
            {
                string InspectRT(string label, RenderTexture rt)
                {
                    if (rt == null) return $"{label}=null";
                    var prev = RenderTexture.active;
                    RenderTexture.active = rt;
                    var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false, true);
                    tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                    tex.Apply();
                    RenderTexture.active = prev;
                    var px = tex.GetPixels();
                    UnityEngine.Object.DestroyImmediate(tex);
                    int nonZero = 0;
                    float maxR = 0, maxG = 0, maxB = 0, maxA = 0;
                    double sumR = 0, sumG = 0, sumB = 0;
                    foreach (var c in px)
                    {
                        if (Mathf.Abs(c.r) + Mathf.Abs(c.g) + Mathf.Abs(c.b) + Mathf.Abs(c.a) > 1e-5f) nonZero++;
                        if (c.r > maxR) maxR = c.r;
                        if (c.g > maxG) maxG = c.g;
                        if (c.b > maxB) maxB = c.b;
                        if (c.a > maxA) maxA = c.a;
                        sumR += c.r; sumG += c.g; sumB += c.b;
                    }
                    double n = Mathf.Max(1, nonZero);
                    return $"{label}({rt.width}x{rt.height}): nz={nonZero}, max=({maxR:F3},{maxG:F3},{maxB:F3},{maxA:F3}), meanNZ=({sumR/n:F3},{sumG/n:F3},{sumB/n:F3})";
                }

                Debug.Log("[NeuralCoopVec RT] " +
                    InspectRT("Lat0", _gbufLat0) + " | " +
                    InspectRT("Light", _gbufLight) + " | " +
                    InspectRT("Out", _coopVecOutput));
            }

            public void Dispose()
            {
                ReleaseTextures();
            }

            private class GBufferRasterPassData
            {
                public RendererListHandle rendererList;
            }

            private class CoopVecComputePassData
            {
                public NeuralCoopVecPass pass;
                public float exposure;
            }

            private class CompositePassData
            {
                public Material compositeMaterial;
                public TextureHandle coopVecOutput;
            }

            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                UniversalResourceData resourceData = frameData.Get<UniversalResourceData>();
                UniversalCameraData cameraData = frameData.Get<UniversalCameraData>();
                UniversalRenderingData renderingData = frameData.Get<UniversalRenderingData>();
                UniversalLightData lightData = frameData.Get<UniversalLightData>();

                if (cameraData.cameraType != CameraType.Game && cameraData.cameraType != CameraType.SceneView)
                    return;

                int w = cameraData.cameraTargetDescriptor.width;
                int h = cameraData.cameraTargetDescriptor.height;
                if (w <= 0 || h <= 0)
                    return;

                EnsureTextures(w, h);

                TextureHandle hLat0 = renderGraph.ImportTexture(_rhLat0);
                TextureHandle hLat1 = renderGraph.ImportTexture(_rhLat1);
                TextureHandle hDir = renderGraph.ImportTexture(_rhDir);
                TextureHandle hLight = renderGraph.ImportTexture(_rhLight);
                TextureHandle hEnvSH = renderGraph.ImportTexture(_rhEnvSH);
                TextureHandle hDepth = renderGraph.ImportTexture(_rhDepth);
                TextureHandle hOut = renderGraph.ImportTexture(_rhOut);

                var drawingSettings = RenderingUtils.CreateDrawingSettings(
                    s_GBufferTag, renderingData, cameraData, lightData, SortingCriteria.CommonOpaque);
                var filteringSettings = new FilteringSettings(RenderQueueRange.opaque);
                var rlParams = new RendererListParams(renderingData.cullResults, drawingSettings, filteringSettings);
                RendererListHandle rlHandle = renderGraph.CreateRendererList(rlParams);

                // Pass 1 (RasterRenderPass): Render Neural Material 5-MRT G-Buffer cleanly inside RenderGraph
                using (var builder = renderGraph.AddRasterRenderPass<GBufferRasterPassData>("NeuralCoopVec_GBuffer", out var passData))
                {
                    passData.rendererList = rlHandle;
                    builder.UseRendererList(rlHandle);
                    builder.SetRenderAttachment(hLat0, 0, AccessFlags.Write);
                    builder.SetRenderAttachment(hLat1, 1, AccessFlags.Write);
                    builder.SetRenderAttachment(hDir, 2, AccessFlags.Write);
                    builder.SetRenderAttachment(hLight, 3, AccessFlags.Write);
                    builder.SetRenderAttachment(hEnvSH, 4, AccessFlags.Write);
                    builder.SetRenderAttachmentDepth(hDepth, AccessFlags.Write);
                    builder.AllowPassCulling(false);

                    builder.SetRenderFunc((GBufferRasterPassData data, RasterGraphContext ctx) =>
                    {
                        ctx.cmd.ClearRenderTarget(true, true, Color.clear);
                        ctx.cmd.DrawRendererList(data.rendererList);
                    });
                }

                // Pass 2 (UnsafePass): Dispatch Native Vulkan NVIDIA Cooperative Vector Tensor Core Compute
                using (var builder = renderGraph.AddUnsafePass<CoopVecComputePassData>("NeuralCoopVec_TensorCoreInfer", out var passData))
                {
                    passData.pass = this;
                    passData.exposure = _globalExposure;

                    builder.UseTexture(hLat0, AccessFlags.Read);
                    builder.UseTexture(hLat1, AccessFlags.Read);
                    builder.UseTexture(hDir, AccessFlags.Read);
                    builder.UseTexture(hLight, AccessFlags.Read);
                    builder.UseTexture(hEnvSH, AccessFlags.Read);
                    builder.UseTexture(hOut, AccessFlags.Write);
                    builder.AllowPassCulling(false);

                    builder.SetRenderFunc((CoopVecComputePassData data, UnsafeGraphContext ctx) =>
                    {
                        CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                        NeuralCoopVecPass p = data.pass;
                        NeuralCoopVecNative.EnqueueDeferredInference(
                            cmd,
                            p._gbufLat0,
                            p._gbufLat1,
                            p._gbufDir,
                            p._gbufLight,
                            p._gbufEnvSH,
                            p._coopVecOutput,
                            data.exposure);
                    });
                }

                // Pass 3 (RasterRenderPass): Composite Tensor Core output onto activeColorTexture
                using (var builder = renderGraph.AddRasterRenderPass<CompositePassData>("NeuralCoopVec_Composite", out var passData))
                {
                    passData.compositeMaterial = _compositeMaterial;
                    passData.coopVecOutput = hOut;

                    builder.UseTexture(hOut, AccessFlags.Read);
                    builder.SetRenderAttachment(resourceData.activeColorTexture, 0, AccessFlags.Write);
                    builder.AllowPassCulling(false);

                    builder.SetRenderFunc((CompositePassData data, RasterGraphContext ctx) =>
                    {
                        data.compositeMaterial.SetTexture(s_OutputTexId, data.coopVecOutput);
                        ctx.cmd.DrawProcedural(Matrix4x4.identity, data.compositeMaterial, 0, MeshTopology.Triangles, 3);
                    });
                }
            }
        }
    }
}
