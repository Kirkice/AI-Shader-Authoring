using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace NeuralShading.Editor
{
    /// <summary>
    /// Extracts PBR channels (Albedo, Metallic, Tangent-Space Normal, Roughness) from any Unity URP/Standard Material
    /// and trains a Neural Material (Latent Texture + 3-Layer MLP) entirely on the GPU via Compute Shader.
    /// </summary>
    public static class NeuralMaterialTrainer
    {
        private const int MaxBakeResolution = 2048;
        private const int MaxLatentResolution = 1024;

        public struct TrainingConfig
        {
            public int bakeResolution;
            public int latentResolution;
            public int batchSize;
            public int iterations;
            public float learningRateMax;
            public float learningRateMin;
            public int randomSeed;

            public static TrainingConfig Default => new TrainingConfig
            {
                // Zero means infer each setting independently for this material.
                bakeResolution = 0,
                latentResolution = 0,
                batchSize = 64,
                iterations = 0,
                learningRateMax = 1e-2f,
                learningRateMin = 3e-4f,
                randomSeed = 42
            };
        }

        public struct TrainingResult
        {
            public NeuralMaterialAsset asset;
            public Material neuralMaterial;
            public string assetPath;
            public string materialPath;
            public float initialLoss;
            public float finalLoss;
            public double elapsedSeconds;
        }

        public static TrainingConfig ResolveConfig(Material sourceMat, TrainingConfig config)
        {
            int importedSize = 0;
            if (sourceMat != null)
            {
                foreach (string prop in new[] { "_BaseMap", "_MainTex", "_BumpMap", "_MetallicGlossMap" })
                {
                    if (!sourceMat.HasProperty(prop) || sourceMat.GetTexture(prop) is not Texture tex)
                        continue;
                    importedSize = Mathf.Max(importedSize, Mathf.Max(tex.width, tex.height));
                }
            }

            int maxBake = Mathf.Min(MaxBakeResolution, SystemInfo.maxTextureSize);
            int maxLatent = Mathf.Min(MaxLatentResolution, SystemInfo.maxTextureSize);
            if (config.bakeResolution == 0)
                config.bakeResolution = Mathf.NextPowerOfTwo(Mathf.Clamp(importedSize, 256, maxBake));
            config.bakeResolution = Mathf.Clamp(config.bakeResolution, 64, maxBake);

            if (config.latentResolution == 0)
                config.latentResolution = Mathf.Min(config.bakeResolution, Mathf.Max(256, config.bakeResolution / 2));
            config.latentResolution = Mathf.Clamp(config.latentResolution, 64, maxLatent);

            if (config.iterations == 0)
                config.iterations = config.latentResolution >= 1024 ? 12000 : config.latentResolution >= 512 ? 8000 : 4000;
            config.iterations = Mathf.Clamp(config.iterations, 1, 32000);
            return config;
        }

        public static TrainingResult TrainFromMaterial(Material sourceMat, string outputDir, TrainingConfig config, Action<float, string> onProgress = null)
        {
            if (sourceMat == null)
                throw new ArgumentNullException(nameof(sourceMat));

            config = ResolveConfig(sourceMat, config);
            var startTime = EditorApplication.timeSinceStartup;

            ComputeShader cs = AssetDatabase.LoadAssetAtPath<ComputeShader>("Assets/NeuralShading/Shaders/NeuralMaterialTraining.compute");
            if (cs == null)
                throw new FileNotFoundException("Could not find Assets/NeuralShading/Shaders/NeuralMaterialTraining.compute");

            Shader neuralShader = Shader.Find("NeuralShading/URP Neural Material");
            if (neuralShader == null)
                throw new Exception("Could not find shader 'NeuralShading/URP Neural Material'");

            // 1. Bake Source Material into 2 linear textures:
            //    albedoMetallic (RGB = linear albedo, A = metallic)
            //    normalRoughness (RGB = tangent normal 0..1, A = roughness)
            onProgress?.Invoke(0.05f, $"Baking {config.bakeResolution}×{config.bakeResolution} source PBR maps...");
            BakeSourcePBRMaps(sourceMat, config.bakeResolution, out Texture2D albedoMetallicTex, out Texture2D normalRoughnessTex);

            int latW = config.latentResolution;
            int latH = config.latentResolution;
            int totalLatents = latW * latH * NeuralMaterialAsset.NumLatents;
            int totalWeights = NeuralMaterialAsset.TotalWeightFloats;

            var latentBuf = new ComputeBuffer(totalLatents, sizeof(float));
            var latentGradBuf = new ComputeBuffer(totalLatents, sizeof(int));
            var latentMBuf = new ComputeBuffer(totalLatents, sizeof(float));
            var latentVBuf = new ComputeBuffer(totalLatents, sizeof(float));

            var weightBuf = new ComputeBuffer(totalWeights, sizeof(float));
            var weightGradBuf = new ComputeBuffer(totalWeights, sizeof(int));
            var weightMBuf = new ComputeBuffer(totalWeights, sizeof(float));
            var weightVBuf = new ComputeBuffer(totalWeights, sizeof(float));
            var latentStepBuf = new ComputeBuffer(latW * latH, sizeof(uint));

            var lossStatsBuf = new ComputeBuffer(2, sizeof(uint));

            var outLat0RT = new RenderTexture(latW, latH, 0, RenderTextureFormat.ARGBHalf) { enableRandomWrite = true };
            var outLat1RT = new RenderTexture(latW, latH, 0, RenderTextureFormat.ARGBHalf) { enableRandomWrite = true };
            outLat0RT.Create();
            outLat1RT.Create();

            try
            {
                // 2. Initialize weights (He/Xavier) & physics-guided initial latents from baked PBR maps
                var rng = new System.Random(config.randomSeed);
                float[] initLatents = InitializeLatentsFromPBR(albedoMetallicTex, normalRoughnessTex, latW, latH);
                latentBuf.SetData(initLatents);

                float[] initWeights = InitializeWeights(rng);
                weightBuf.SetData(initWeights);

                int[] zeroIntLat = new int[totalLatents];
                float[] zeroFloatLat = new float[totalLatents];
                latentGradBuf.SetData(zeroIntLat);
                latentMBuf.SetData(zeroFloatLat);
                latentVBuf.SetData(zeroFloatLat);

                int[] zeroIntW = new int[totalWeights];
                float[] zeroFloatW = new float[totalWeights];
                weightGradBuf.SetData(zeroIntW);
                weightMBuf.SetData(zeroFloatW);
                weightVBuf.SetData(zeroFloatW);

                uint[] zeroSteps = new uint[latW * latH];
                latentStepBuf.SetData(zeroSteps);

                int kTrain = cs.FindKernel("TrainBatch");
                int kOptW = cs.FindKernel("OptimizeWeights");
                int kOptL = cs.FindKernel("OptimizeLatents");
                int kClear = cs.FindKernel("ClearLossStats");
                int kPack = cs.FindKernel("PackLatentTextures");

                // Bind common buffers
                cs.SetTexture(kTrain, "_SourceAlbedoMetallic", albedoMetallicTex);
                cs.SetTexture(kTrain, "_SourceNormalRoughness", normalRoughnessTex);
                cs.SetBuffer(kTrain, "_LatentValues", latentBuf);
                cs.SetBuffer(kTrain, "_LatentGradsFixed", latentGradBuf);
                cs.SetBuffer(kTrain, "_Weights", weightBuf);
                cs.SetBuffer(kTrain, "_WeightGradsFixed", weightGradBuf);
                cs.SetBuffer(kTrain, "_LossStats", lossStatsBuf);

                cs.SetBuffer(kOptW, "_Weights", weightBuf);
                cs.SetBuffer(kOptW, "_WeightGradsFixed", weightGradBuf);
                cs.SetBuffer(kOptW, "_WeightM", weightMBuf);
                cs.SetBuffer(kOptW, "_WeightV", weightVBuf);

                cs.SetBuffer(kOptL, "_LatentValues", latentBuf);
                cs.SetBuffer(kOptL, "_LatentGradsFixed", latentGradBuf);
                cs.SetBuffer(kOptL, "_LatentM", latentMBuf);
                cs.SetBuffer(kOptL, "_LatentV", latentVBuf);
                cs.SetBuffer(kOptL, "_LatentSteps", latentStepBuf);

                cs.SetBuffer(kClear, "_LossStats", lossStatsBuf);

                cs.SetBuffer(kPack, "_LatentValues", latentBuf);
                cs.SetTexture(kPack, "_OutLatentTex0", outLat0RT);
                cs.SetTexture(kPack, "_OutLatentTex1", outLat1RT);

                cs.SetInt("_LatentWidth", latW);
                cs.SetInt("_LatentHeight", latH);
                cs.SetInt("_BatchWidth", config.batchSize);
                cs.SetInt("_BatchHeight", config.batchSize);
                cs.SetFloat("_GradScale", 65536.0f);

                int batchGroupsX = Mathf.CeilToInt(config.batchSize / 8.0f);
                int batchGroupsY = Mathf.CeilToInt(config.batchSize / 8.0f);
                int weightGroups = Mathf.CeilToInt(totalWeights / 64.0f);
                int latentGroupsX = Mathf.CeilToInt(latW / 8.0f);
                int latentGroupsY = Mathf.CeilToInt(latH / 8.0f);

                float initialLoss = 0f;
                float lastLoss = 0f;
                float emaLoss = 0f;
                uint[] statsReadback = new uint[2];
                int reportStep = Mathf.Max(config.iterations / 10, 1);

                // 3. GPU Training Loop
                for (int iter = 1; iter <= config.iterations; iter++)
                {
                    float t = (float)(iter - 1) / Mathf.Max(config.iterations - 1, 1);
                    float lr = config.learningRateMin + 0.5f * (config.learningRateMax - config.learningRateMin) * (1.0f + Mathf.Cos(Mathf.PI * t));

                    bool measureLoss = (iter == 1 || iter == config.iterations || iter % reportStep == 0);
                    if (measureLoss)
                    {
                        cs.Dispatch(kClear, 1, 1, 1);
                    }

                    cs.SetInt("_Seed", config.randomSeed * 100000 + iter);
                    cs.SetInt("_Iteration", iter);
                    cs.SetFloat("_LearningRate", lr);

                    cs.Dispatch(kTrain, batchGroupsX, batchGroupsY, 1);
                    cs.Dispatch(kOptW, weightGroups, 1, 1);
                    cs.Dispatch(kOptL, latentGroupsX, latentGroupsY, 1);

                    if (measureLoss)
                    {
                        lossStatsBuf.GetData(statsReadback);
                        float loss = statsReadback[1] > 0 ? (statsReadback[0] / 65536.0f) / statsReadback[1] : 0f;
                        if (iter == 1)
                        {
                            initialLoss = loss;
                            emaLoss = loss;
                        }
                        else
                        {
                            emaLoss = Mathf.Lerp(emaLoss, loss, 0.25f);
                        }
                        lastLoss = emaLoss;
                        onProgress?.Invoke(0.1f + 0.8f * ((float)iter / config.iterations), $"Iter {iter}/{config.iterations} | Loss: {emaLoss:F5} | LR: {lr:E2}");
                    }
                }

                // 4. Pack Latent Textures & Readback
                onProgress?.Invoke(0.92f, "Packing latent textures & saving assets...");
                cs.Dispatch(kPack, Mathf.CeilToInt(latW / 8.0f), Mathf.CeilToInt(latH / 8.0f), 1);

                Texture2D latTex0 = ReadbackRTToTexture2D(outLat0RT, sourceMat.name + "_Latent0");
                Texture2D latTex1 = ReadbackRTToTexture2D(outLat1RT, sourceMat.name + "_Latent1");

                float[] finalWeights = new float[totalWeights];
                weightBuf.GetData(finalWeights);

                // 5. Save ScriptableObject + Sub-Asset Textures + Neural Material
                EnsureDirectoryExists(outputDir);
                // Keep different resolutions (including existing pre-upgrade assets) available for A/B.
                string safeName = $"{MakeSafeFileName(sourceMat.name)}_B{config.bakeResolution}_L{config.latentResolution}";
                string assetPath = Path.Combine(outputDir, $"{safeName}_NeuralAsset.asset").Replace("\\", "/");
                string matPath = Path.Combine(outputDir, $"{safeName}_Neural.mat").Replace("\\", "/");

                if (AssetDatabase.LoadAssetAtPath<NeuralMaterialAsset>(assetPath) != null)
                    AssetDatabase.DeleteAsset(assetPath);

                var neuralAsset = ScriptableObject.CreateInstance<NeuralMaterialAsset>();
                neuralAsset.name = safeName + "_NeuralAsset";
                neuralAsset.sourceMaterial = sourceMat;
                neuralAsset.latentResolution = config.latentResolution;
                neuralAsset.trainingIterations = config.iterations;
                neuralAsset.finalLoss = lastLoss;
                neuralAsset.packedWeights = finalWeights;
                neuralAsset.latentTexture0 = latTex0;
                neuralAsset.latentTexture1 = latTex1;
                neuralAsset.RebuildWeightTexture();

                AssetDatabase.CreateAsset(neuralAsset, assetPath);
                AssetDatabase.AddObjectToAsset(latTex0, neuralAsset);
                AssetDatabase.AddObjectToAsset(latTex1, neuralAsset);
                AssetDatabase.AddObjectToAsset(neuralAsset.weightTexture, neuralAsset);
                EditorUtility.SetDirty(neuralAsset);

                Material neuralMat = AssetDatabase.LoadAssetAtPath<Material>(matPath);
                if (neuralMat == null)
                {
                    neuralMat = new Material(neuralShader);
                    AssetDatabase.CreateAsset(neuralMat, matPath);
                }
                else
                {
                    neuralMat.shader = neuralShader;
                }
                neuralAsset.ApplyToMaterial(neuralMat);
                EditorUtility.SetDirty(neuralMat);

                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();

                double elapsed = EditorApplication.timeSinceStartup - startTime;
                Debug.Log($"[NeuralShading] Trained neural material for '{sourceMat.name}' in {elapsed:F2}s | Bake={config.bakeResolution} | Latent={config.latentResolution} | Iter={config.iterations} | Loss: {initialLoss:F5} -> {lastLoss:F5} | Output: {matPath}");

                return new TrainingResult
                {
                    asset = neuralAsset,
                    neuralMaterial = neuralMat,
                    assetPath = assetPath,
                    materialPath = matPath,
                    initialLoss = initialLoss,
                    finalLoss = lastLoss,
                    elapsedSeconds = elapsed
                };
            }
            finally
            {
                latentBuf.Dispose();
                latentGradBuf.Dispose();
                latentMBuf.Dispose();
                latentVBuf.Dispose();
                weightBuf.Dispose();
                weightGradBuf.Dispose();
                weightMBuf.Dispose();
                weightVBuf.Dispose();
                latentStepBuf.Dispose();
                lossStatsBuf.Dispose();
                outLat0RT.Release();
                outLat1RT.Release();
                UnityEngine.Object.DestroyImmediate(outLat0RT);
                UnityEngine.Object.DestroyImmediate(outLat1RT);
                UnityEngine.Object.DestroyImmediate(albedoMetallicTex);
                UnityEngine.Object.DestroyImmediate(normalRoughnessTex);
            }
        }

            private static float[] InitializeLatentsFromPBR(Texture2D amTex, Texture2D nrTex, int latW, int latH)
        {
            float[] latents = new float[latW * latH * NeuralMaterialAsset.NumLatents];
            for (int y = 0; y < latH; y++)
            {
                float v = (y + 0.5f) / latH;
                for (int x = 0; x < latW; x++)
                {
                    float u = (x + 0.5f) / latW;
                    Color am = amTex.GetPixelBilinear(u, v);
                    Color nr = nrTex.GetPixelBilinear(u, v);

                    int b = (y * latW + x) * NeuralMaterialAsset.NumLatents;
                    // Channels 0..2: zero-centered linear albedo
                    latents[b + 0] = (am.r - 0.5f) * 2.0f;
                    latents[b + 1] = (am.g - 0.5f) * 2.0f;
                    latents[b + 2] = (am.b - 0.5f) * 2.0f;
                    // Channel 3: metallic
                    latents[b + 3] = (am.a - 0.5f) * 2.0f;
                    // Channels 4..6: tangent-space normal (-1..1)
                    latents[b + 4] = nr.r * 2.0f - 1.0f;
                    latents[b + 5] = nr.g * 2.0f - 1.0f;
                    latents[b + 6] = (nr.b * 2.0f - 1.0f) - 1.0f; // deviation from (0,0,1)
                    // Channel 7: roughness
                    latents[b + 7] = (nr.a - 0.5f) * 2.0f;
                }
            }
            return latents;
        }

        private static float[] InitializeWeights(System.Random rng)
        {
            float[] w = new float[NeuralMaterialAsset.TotalWeightFloats];
            InitLayer(w, 0, NeuralMaterialAsset.HiddenDim, NeuralMaterialAsset.InputDim, rng);
            InitLayer(w, 480, NeuralMaterialAsset.HiddenDim, NeuralMaterialAsset.HiddenDim, rng);
            InitLayer(w, 1536, NeuralMaterialAsset.OutputDim, NeuralMaterialAsset.HiddenDim, rng);
            // Initialize output bias slightly negative so initial exp(z) starts near ~0.2 reflectance instead of 1.0
            w[1632] = -1.6f;
            w[1633] = -1.6f;
            w[1634] = -1.6f;
            return w;
        }

        private static void InitLayer(float[] weights, int offset, int outDim, int inDim, System.Random rng)
        {
            float scale = Mathf.Sqrt(2.0f / inDim);
            int count = outDim * inDim;
            for (int i = 0; i < count; i++)
            {
                // Box-Muller normal
                double u1 = Math.Max(rng.NextDouble(), 1e-7);
                double u2 = rng.NextDouble();
                double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
                weights[offset + i] = (float)(z * scale);
            }
        }

        private static void BakeSourcePBRMaps(Material mat, int resolution, out Texture2D albedoMetallicTex, out Texture2D normalRoughnessTex)
        {
            // Read URP Lit / Standard material properties
            Color baseColor = mat.HasProperty("_BaseColor") ? mat.GetColor("_BaseColor").linear
                            : mat.HasProperty("_Color") ? mat.GetColor("_Color").linear
                            : Color.white;

            Texture baseMap = mat.HasProperty("_BaseMap") ? mat.GetTexture("_BaseMap")
                            : mat.HasProperty("_MainTex") ? mat.GetTexture("_MainTex")
                            : null;

            float metallic = mat.HasProperty("_Metallic") ? mat.GetFloat("_Metallic") : 0f;
            float smoothness = mat.HasProperty("_Smoothness") ? mat.GetFloat("_Smoothness")
                             : mat.HasProperty("_Glossiness") ? mat.GetFloat("_Glossiness")
                             : 0.5f;
            float smoothnessChannel = mat.HasProperty("_SmoothnessTextureChannel") ? mat.GetFloat("_SmoothnessTextureChannel") : 0f;
            bool smoothnessFromAlbedoAlpha = smoothnessChannel > 0.5f || mat.IsKeywordEnabled("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");

            Texture metallicMap = mat.HasProperty("_MetallicGlossMap") ? mat.GetTexture("_MetallicGlossMap") : null;
            Texture bumpMap = mat.HasProperty("_BumpMap") ? mat.GetTexture("_BumpMap") : null;
            float bumpScale = mat.HasProperty("_BumpScale") ? mat.GetFloat("_BumpScale") : 1.0f;

            Vector2 tiling = mat.HasProperty("_BaseMap") ? mat.GetTextureScale("_BaseMap") : Vector2.one;
            Vector2 offset = mat.HasProperty("_BaseMap") ? mat.GetTextureOffset("_BaseMap") : Vector2.zero;

            Color[] basePixels = ReadTexturePixels(baseMap, resolution, true);
            Color[] metalPixels = ReadTexturePixels(metallicMap, resolution, false);
            Color[] bumpPixels = ReadNormalTexturePixels(bumpMap, resolution, bumpScale);

            albedoMetallicTex = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true);
            normalRoughnessTex = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true);

            Color[] amOut = new Color[resolution * resolution];
            Color[] nrOut = new Color[resolution * resolution];

            for (int y = 0; y < resolution; y++)
            {
                for (int x = 0; x < resolution; x++)
                {
                    int idx = y * resolution + x;

                    // Compute tiled UV index
                    float u = Mathf.Repeat(((x + 0.5f) / resolution) * tiling.x + offset.x, 1f);
                    float v = Mathf.Repeat(((y + 0.5f) / resolution) * tiling.y + offset.y, 1f);
                    int sx = Mathf.Clamp(Mathf.FloorToInt(u * resolution), 0, resolution - 1);
                    int sy = Mathf.Clamp(Mathf.FloorToInt(v * resolution), 0, resolution - 1);
                    int sIdx = sy * resolution + sx;

                    Color albedo = baseColor;
                    if (basePixels != null)
                    {
                        Color texC = basePixels[sIdx];
                        albedo.r *= texC.r;
                        albedo.g *= texC.g;
                        albedo.b *= texC.b;
                    }

                    float m = metallic;
                    float sm = smoothness;
                    if (metalPixels != null)
                    {
                        m = metalPixels[sIdx].r;
                        if (!smoothnessFromAlbedoAlpha)
                            sm = metalPixels[sIdx].a * smoothness;
                    }
                    if (smoothnessFromAlbedoAlpha && basePixels != null)
                    {
                        sm = basePixels[sIdx].a * smoothness;
                    }
                    float roughness = Mathf.Clamp(1.0f - sm, 0.05f, 1.0f);

                    Vector3 normalTS = Vector3.forward;
                    if (bumpPixels != null)
                    {
                        Color bc = bumpPixels[sIdx];
                        normalTS = new Vector3(bc.r * 2f - 1f, bc.g * 2f - 1f, bc.b * 2f - 1f).normalized;
                    }

                    amOut[idx] = new Color(albedo.r, albedo.g, albedo.b, m);
                    nrOut[idx] = new Color(normalTS.x * 0.5f + 0.5f, normalTS.y * 0.5f + 0.5f, normalTS.z * 0.5f + 0.5f, roughness);
                }
            }

            albedoMetallicTex.SetPixels(amOut);
            albedoMetallicTex.Apply(false, false);

            albedoMetallicTex.wrapMode = TextureWrapMode.Repeat;
            normalRoughnessTex.wrapMode = TextureWrapMode.Repeat;
            normalRoughnessTex.SetPixels(nrOut);
            normalRoughnessTex.Apply(false, false);
        }

        private static Color[] ReadNormalTexturePixels(Texture tex, int resolution, float bumpScale)
        {
            if (tex == null) return null;

            Shader unpackShader = Shader.Find("Hidden/NeuralShading/BakeNormal");
            if (unpackShader == null)
                return ReadTexturePixels(tex, resolution, false);

            Material mat = new Material(unpackShader);
            mat.SetFloat("_BumpScale", bumpScale);

            RenderTexture rt = RenderTexture.GetTemporary(resolution, resolution, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            RenderTexture prev = RenderTexture.active;
            Graphics.Blit(tex, rt, mat);
            RenderTexture.active = rt;

            Texture2D tmp = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true);
            tmp.ReadPixels(new Rect(0, 0, resolution, resolution), 0, 0);
            tmp.Apply();

            Color[] pixels = tmp.GetPixels();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            UnityEngine.Object.DestroyImmediate(tmp);
            UnityEngine.Object.DestroyImmediate(mat);
            return pixels;
        }

        private static Color[] ReadTexturePixels(Texture tex, int resolution, bool isSRGB)
        {
            if (tex == null) return null;

            RenderTexture rt = RenderTexture.GetTemporary(resolution, resolution, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            RenderTexture prev = RenderTexture.active;
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;

            Texture2D tmp = new Texture2D(resolution, resolution, TextureFormat.RGBAHalf, false, true);
            tmp.ReadPixels(new Rect(0, 0, resolution, resolution), 0, 0);
            tmp.Apply();

            Color[] pixels = tmp.GetPixels();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            UnityEngine.Object.DestroyImmediate(tmp);
            return pixels;
        }

        private static Texture2D ReadbackRTToTexture2D(RenderTexture rt, string texName)
        {
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            Texture2D tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, true, true);
            tex.name = texName;
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
            tex.Apply(true, false);
            RenderTexture.active = prev;
            return tex;
        }

        private static void EnsureDirectoryExists(string assetDir)
        {
            if (AssetDatabase.IsValidFolder(assetDir)) return;
            string[] parts = assetDir.Split('/');
            string current = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                    AssetDatabase.CreateFolder(current, parts[i]);
                current = next;
            }
        }

        private static string MakeSafeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return string.IsNullOrEmpty(name) ? "Material" : name;
        }
    }
}
