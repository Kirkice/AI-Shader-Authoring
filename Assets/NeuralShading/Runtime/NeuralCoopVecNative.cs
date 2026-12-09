using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace NeuralShading
{
    /// <summary>
    /// Managed C# bridge to NeuralCoopVecPlugin.dll (NVIDIA VK_NV_cooperative_vector Tensor Core deferred inference).
    /// </summary>
    public static class NeuralCoopVecNative
    {
        private const string PluginName = "NeuralCoopVecPlugin";
        public const int DispatchEventId = 1;

        [DllImport(PluginName)]
        private static extern int NeuralCoopVec_IsSupported();

        [DllImport(PluginName)]
        private static extern int NeuralCoopVec_HasWeights();

        [DllImport(PluginName)]
        private static extern ulong NeuralCoopVec_GetDispatchCount();

        [DllImport(PluginName)]
        private static extern IntPtr NeuralCoopVec_GetStatus();

        [DllImport(PluginName)]
        private static extern int NeuralCoopVec_UploadWeights(float[] weights1635, int count);

        [DllImport(PluginName)]
        private static extern void NeuralCoopVec_SetDispatchParams(
            IntPtr gbufLat0,
            IntPtr gbufLat1,
            IntPtr gbufDir,
            IntPtr gbufLight,
            IntPtr gbufEnvSH,
            IntPtr outputTex,
            uint width,
            uint height,
            float globalExposure);

        [DllImport(PluginName)]
        private static extern IntPtr NeuralCoopVec_GetRenderEventFunc();

        private static NeuralMaterialAsset s_UploadedAsset;

        public static bool IsSupported
        {
            get
            {
                try { return NeuralCoopVec_IsSupported() != 0; }
                catch (Exception) { return false; }
            }
        }

        public static bool HasWeights
        {
            get
            {
                try { return NeuralCoopVec_HasWeights() != 0; }
                catch (Exception) { return false; }
            }
        }

        public static ulong DispatchCount
        {
            get
            {
                try { return NeuralCoopVec_GetDispatchCount(); }
                catch (Exception) { return 0; }
            }
        }

        public static string GetStatus()
        {
            try
            {
                IntPtr ptr = NeuralCoopVec_GetStatus();
                return ptr != IntPtr.Zero ? Marshal.PtrToStringAnsi(ptr) : "No status";
            }
            catch (Exception ex)
            {
                return $"Plugin not loaded: {ex.Message}";
            }
        }

        public static bool UploadWeights(NeuralMaterialAsset asset, bool force = false)
        {
            if (asset == null || asset.packedWeights == null || asset.packedWeights.Length < 1635)
                return false;

            if (!force && ReferenceEquals(s_UploadedAsset, asset) && HasWeights)
                return true;

            try
            {
                bool ok = NeuralCoopVec_UploadWeights(asset.packedWeights, asset.packedWeights.Length) != 0;
                if (ok) s_UploadedAsset = asset;
                return ok;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[NeuralCoopVecNative] UploadWeights failed: {ex.Message}");
                return false;
            }
        }

        public static void EnqueueDeferredInference(
            CommandBuffer cmd,
            Texture gbufLat0,
            Texture gbufLat1,
            Texture gbufDir,
            Texture gbufLight,
            Texture gbufEnvSH,
            RenderTexture outputTex,
            float globalExposure = 1.0f)
        {
            if (cmd == null || gbufLat0 == null || gbufLat1 == null || gbufDir == null ||
                gbufLight == null || gbufEnvSH == null || outputTex == null)
                return;

            NeuralCoopVec_SetDispatchParams(
                gbufLat0.GetNativeTexturePtr(),
                gbufLat1.GetNativeTexturePtr(),
                gbufDir.GetNativeTexturePtr(),
                gbufLight.GetNativeTexturePtr(),
                gbufEnvSH.GetNativeTexturePtr(),
                outputTex.GetNativeTexturePtr(),
                (uint)outputTex.width,
                (uint)outputTex.height,
                globalExposure);

            cmd.IssuePluginEvent(NeuralCoopVec_GetRenderEventFunc(), DispatchEventId);
        }
    }
}
