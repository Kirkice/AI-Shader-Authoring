using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.Universal;

namespace NeuralShading.Editor
{
    public class NeuralMaterialGeneratorWindow : EditorWindow
    {
        private const string PcRendererPath = "Assets/Settings/PC_Renderer.asset";

        private Material _sourceMaterial;
        private int _bakeResolution;
        private int _latentResolution;
        private bool _customIterations;
        private int _iterations = 12000;
        private static readonly string[] BakeLabels = { "Auto (imported texture size)", "256 x 256", "512 x 512", "1024 x 1024", "2048 x 2048" };
        private static readonly int[] BakeSizes = { 0, 256, 512, 1024, 2048 };
        private static readonly string[] LatentLabels = { "Auto (512 for 1K / 1024 for 2K)", "64 x 64", "128 x 128", "256 x 256", "512 x 512", "1024 x 1024" };
        private static readonly int[] LatentSizes = { 0, 64, 128, 256, 512, 1024 };
        private int _batchSize = 64;
        private float _learningRateMax = 1e-2f;
        private string _outputFolder = "Assets/NeuralShading/Generated";
        private string _lastStatus = "Select a URP Material and click Generate Neural Material (RTX Tensor Core).";

        private static NeuralMaterialGeneratorWindow s_ActiveInstance;

        private void OnEnable() => s_ActiveInstance = this;
        private void OnDisable() { if (s_ActiveInstance == this) s_ActiveInstance = null; }

        [MenuItem("Tools/Neural Shading/Neural Material Generator", priority = 1)]
        public static void ShowWindow()
        {
            var win = GetWindow<NeuralMaterialGeneratorWindow>("Neural Material (RTX)");
            win.minSize = new Vector2(450, 390);
        }

        [MenuItem("Tools/Neural Shading/Fit Scene Reference Sphere", priority = 2)]
        public static void FitSceneReferenceSphere()
        {
            var refGo = GameObject.Find("Reference_URP_Lit_Sphere");
            if (refGo == null)
            {
                Debug.LogError("[NeuralShading] Could not find GameObject 'Reference_URP_Lit_Sphere' in active scene.");
                return;
            }
            var refRenderer = refGo.GetComponent<MeshRenderer>();
            if (refRenderer == null || refRenderer.sharedMaterial == null)
            {
                Debug.LogError("[NeuralShading] Reference_URP_Lit_Sphere has no MeshRenderer or sharedMaterial.");
                return;
            }

            Material sourceMat = refRenderer.sharedMaterial;
            string outputDir = s_ActiveInstance != null ? s_ActiveInstance._outputFolder : "Assets/NeuralShading/Generated";
            var config = NeuralMaterialTrainer.ResolveConfig(sourceMat,
                s_ActiveInstance != null ? s_ActiveInstance.GetConfig() : NeuralMaterialTrainer.TrainingConfig.Default);

            try
            {
                var result = NeuralMaterialTrainer.TrainFromMaterial(sourceMat, outputDir, config, (p, msg) =>
                {
                    if (!Application.isBatchMode)
                        EditorUtility.DisplayProgressBar("Training Neural Material (GPU)", msg, p);
                });

                bool uploaded = ActivateCoopVecAsset(result.asset);

                var neuralGo = GameObject.Find("Trained_Neural_Material_Sphere");
                if (neuralGo == null)
                {
                    neuralGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                    neuralGo.name = "Trained_Neural_Material_Sphere";
                    neuralGo.transform.position = refGo.transform.position + new Vector3(2.2f, 0f, 0f);
                    neuralGo.transform.rotation = refGo.transform.rotation;
                    neuralGo.transform.localScale = refGo.transform.localScale;
                }

                var neuralRenderer = neuralGo.GetComponent<MeshRenderer>();
                if (neuralRenderer != null)
                    neuralRenderer.sharedMaterial = result.neuralMaterial;

                var binder = neuralGo.GetComponent<NeuralMaterialBinder>();
                if (binder == null)
                    binder = neuralGo.AddComponent<NeuralMaterialBinder>();
                binder.asset = result.asset;
                result.asset.ApplyToMaterial(result.neuralMaterial);

                EditorUtility.SetDirty(neuralGo);
                UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(
                    UnityEditor.SceneManagement.EditorSceneManager.GetActiveScene());
                UnityEditor.SceneManagement.EditorSceneManager.SaveScene(neuralGo.scene);
                AssetDatabase.SaveAssets();

                Debug.Log($"[NeuralCoopVec] Fitted '{sourceMat.name}' -> '{result.neuralMaterial.name}' " +
                          $"(Bake {config.bakeResolution}, Latent {config.latentResolution}, {config.iterations} iters, {result.elapsedSeconds:F2}s, " +
                          $"Loss {result.initialLoss:F5} -> {result.finalLoss:F5}, TensorCoreUploaded={uploaded}).");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        [MenuItem("Assets/Neural Shading/Generate Neural Material", true)]
        private static bool ValidateContextGenerate()
        {
            return Selection.activeObject is Material;
        }

        [MenuItem("Assets/Neural Shading/Generate Neural Material")]
        private static void ContextGenerate()
        {
            var mat = Selection.activeObject as Material;
            if (mat == null) return;

            string matPath = AssetDatabase.GetAssetPath(mat);
            string dir = string.IsNullOrEmpty(matPath) ? "Assets/NeuralShading/Generated" : Path.GetDirectoryName(matPath).Replace("\\", "/");
            var config = NeuralMaterialTrainer.TrainingConfig.Default;

            try
            {
                var res = NeuralMaterialTrainer.TrainFromMaterial(mat, dir, config, (p, msg) =>
                {
                    EditorUtility.DisplayProgressBar("Training Neural Material (GPU)", msg, p);
                });
                ActivateCoopVecAsset(res.asset);
                Selection.activeObject = res.neuralMaterial;
                EditorGUIUtility.PingObject(res.neuralMaterial);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        private void OnGUI()
        {
            GUILayout.Label("Neural Material Generator (RTX Cooperative Vector)", EditorStyles.boldLabel);

            bool supported = NeuralCoopVecNative.IsSupported;
            bool hasWeights = NeuralCoopVecNative.HasWeights;
            string hwSummary = supported
                ? $"Tensor Core Ready | GPU: {SystemInfo.graphicsDeviceName} | Weights Loaded: {hasWeights}"
                : $"CoopVec Unavailable ({NeuralCoopVecNative.GetStatus()})";
            EditorGUILayout.HelpBox(hwSummary, supported ? MessageType.Info : MessageType.Warning);

            EditorGUILayout.Space(4);
            _sourceMaterial = (Material)EditorGUILayout.ObjectField("Source Material", _sourceMaterial, typeof(Material), false);
            _bakeResolution = EditorGUILayout.IntPopup("Source Bake Resolution", _bakeResolution, BakeLabels, BakeSizes);
            _latentResolution = EditorGUILayout.IntPopup("Latent Resolution", _latentResolution, LatentLabels, LatentSizes);
            _customIterations = EditorGUILayout.Toggle("Custom Iterations", _customIterations);
            if (_customIterations)
                _iterations = EditorGUILayout.IntSlider("Training Iterations", _iterations, 500, 32000);
            _batchSize = EditorGUILayout.IntPopup("Batch Size", _batchSize,
                new[] { "32 x 32 (1024)", "64 x 64 (4096)" },
                new[] { 32, 64 });
            _learningRateMax = EditorGUILayout.FloatField("Max Learning Rate", _learningRateMax);
            _outputFolder = EditorGUILayout.TextField("Output Folder", _outputFolder);

            if (_sourceMaterial != null)
            {
                var resolved = NeuralMaterialTrainer.ResolveConfig(_sourceMaterial, GetConfig());
                float latentMiB = resolved.latentResolution * resolved.latentResolution * 16f / (1024f * 1024f);
                EditorGUILayout.LabelField("Training Plan",
                    $"Bake {resolved.bakeResolution} / Latent {resolved.latentResolution} / {resolved.iterations:N0} steps");
                EditorGUILayout.LabelField("Latent GPU Storage", $"~{latentMiB:F1} MiB before mipmaps");
            }
            EditorGUILayout.Space(8);

            GUI.enabled = _sourceMaterial != null;
            if (GUILayout.Button("Generate & Upload to Tensor Core", GUILayout.Height(34)))
            {
                RunTraining();
            }
            GUI.enabled = true;

            EditorGUILayout.Space(4);
            if (GUILayout.Button("Fit Scene Reference Sphere", GUILayout.Height(28)))
            {
                FitSceneReferenceSphere();
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.HelpBox(_lastStatus, MessageType.None);
        }

        private NeuralMaterialTrainer.TrainingConfig GetConfig()
        {
            var config = NeuralMaterialTrainer.TrainingConfig.Default;
            config.bakeResolution = _bakeResolution;
            config.latentResolution = _latentResolution;
            config.iterations = _customIterations ? _iterations : 0;
            config.batchSize = _batchSize;
            config.learningRateMax = _learningRateMax;
            return config;
        }

        private void RunTraining()
        {
            var config = NeuralMaterialTrainer.ResolveConfig(_sourceMaterial, GetConfig());
            try
            {
                var result = NeuralMaterialTrainer.TrainFromMaterial(_sourceMaterial, _outputFolder, config, (p, msg) =>
                {
                    EditorUtility.DisplayProgressBar("Training Neural Material (GPU)", msg, p);
                });
                bool uploaded = ActivateCoopVecAsset(result.asset);
                _lastStatus = $"Done in {result.elapsedSeconds:F2}s | Loss: {result.initialLoss:F5} -> {result.finalLoss:F5} | TensorCore={uploaded}\nSaved: {result.materialPath}";
                Selection.activeObject = result.neuralMaterial;
                EditorGUIUtility.PingObject(result.neuralMaterial);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        private static bool ActivateCoopVecAsset(NeuralMaterialAsset asset)
        {
            bool uploaded = NeuralCoopVecNative.UploadWeights(asset, force: true);

            var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(PcRendererPath);
            if (rendererData != null)
            {
                foreach (var f in rendererData.rendererFeatures)
                {
                    if (f is NeuralCoopVecRendererFeature nrf)
                    {
                        nrf.defaultNeuralAsset = asset;
                        nrf.enableCoopVecDeferred = true;
                        EditorUtility.SetDirty(nrf);
                    }
                }
                EditorUtility.SetDirty(rendererData);
            }
            return uploaded;
        }
    }
}
