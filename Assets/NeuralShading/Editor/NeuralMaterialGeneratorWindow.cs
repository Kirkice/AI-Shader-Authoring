using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NeuralShading.Editor
{
    public class NeuralMaterialGeneratorWindow : EditorWindow
    {
        private Material _sourceMaterial;
        private int _latentResolution = 64;
        private int _iterations = 1500;
        private int _batchSize = 64;
        private float _learningRateMax = 8e-3f;
        private string _outputFolder = "Assets/NeuralShading/Generated";
        private string _lastStatus = "Select a URP Material and click Generate Neural Material.";

        [MenuItem("Tools/Neural Shading/Neural Material Generator")]
        public static void ShowWindow()
        {
            var win = GetWindow<NeuralMaterialGeneratorWindow>("Neural Material Generator");
            win.minSize = new Vector2(380, 280);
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
            GUILayout.Label("SIGGRAPH 2026 Neural Material Generator (URP)", EditorStyles.boldLabel);
            EditorGUILayout.Space(4);

            _sourceMaterial = (Material)EditorGUILayout.ObjectField("Source Material", _sourceMaterial, typeof(Material), false);
            _latentResolution = EditorGUILayout.IntPopup("Latent Resolution", _latentResolution,
                new[] { "32 x 32", "64 x 64", "128 x 128", "256 x 256" },
                new[] { 32, 64, 128, 256 });
            _iterations = EditorGUILayout.IntSlider("Training Iterations", _iterations, 200, 5000);
            _batchSize = EditorGUILayout.IntPopup("Batch Size", _batchSize,
                new[] { "32 x 32 (1024)", "64 x 64 (4096)" },
                new[] { 32, 64 });
            _learningRateMax = EditorGUILayout.FloatField("Max Learning Rate", _learningRateMax);
            _outputFolder = EditorGUILayout.TextField("Output Folder", _outputFolder);

            EditorGUILayout.Space(10);

            GUI.enabled = _sourceMaterial != null;
            if (GUILayout.Button("Generate Neural Material (GPU Train)", GUILayout.Height(34)))
            {
                RunTraining();
            }
            GUI.enabled = true;

            EditorGUILayout.Space(6);
            if (GUILayout.Button("Build & Train Demo Comparison Scene", GUILayout.Height(28)))
            {
                NeuralMaterialDemoCreator.BuildAndOpenDemoScene();
            }

            EditorGUILayout.Space(8);
            EditorGUILayout.HelpBox(_lastStatus, MessageType.Info);
        }

        private void RunTraining()
        {
            var config = NeuralMaterialTrainer.TrainingConfig.Default;
            config.latentResolution = _latentResolution;
            config.iterations = _iterations;
            config.batchSize = _batchSize;
            config.learningRateMax = _learningRateMax;

            try
            {
                var result = NeuralMaterialTrainer.TrainFromMaterial(_sourceMaterial, _outputFolder, config, (p, msg) =>
                {
                    EditorUtility.DisplayProgressBar("Training Neural Material (GPU)", msg, p);
                });
                _lastStatus = $"Done in {result.elapsedSeconds:F2}s! Loss: {result.initialLoss:F5} -> {result.finalLoss:F5}\nSaved: {result.materialPath}";
                Selection.activeObject = result.neuralMaterial;
                EditorGUIUtility.PingObject(result.neuralMaterial);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }
    }

    /// <summary>
    /// Creates a side-by-side comparison scene: Reference URP Lit Material vs Trained Neural Material.
    /// </summary>
    public static class NeuralMaterialDemoCreator
    {
        [MenuItem("Tools/Neural Shading/Build & Train Demo Scene")]
        public static void BuildAndOpenDemoScene()
        {
            const string outputDir = "Assets/NeuralShading/Generated";
            if (!AssetDatabase.IsValidFolder(outputDir))
            {
                if (!AssetDatabase.IsValidFolder("Assets/NeuralShading"))
                    AssetDatabase.CreateFolder("Assets", "NeuralShading");
                AssetDatabase.CreateFolder("Assets/NeuralShading", "Generated");
            }

            // 1. Create a rich procedural textured URP Lit source material (Ceramic/Stone style with Albedo + Normal)
            string srcMatPath = outputDir + "/Source_TexturedPBR.mat";
            Material sourceMat = AssetDatabase.LoadAssetAtPath<Material>(srcMatPath);
            if (sourceMat == null)
            {
                Shader urpLit = Shader.Find("Universal Render Pipeline/Lit");
                sourceMat = new Material(urpLit);
                sourceMat.name = "Source_TexturedPBR";

                Texture2D albedoTex = CreateProceduralAlbedo(outputDir + "/Source_Albedo.png");
                Texture2D normalTex = CreateProceduralNormal(outputDir + "/Source_Normal.png");

                sourceMat.SetTexture("_BaseMap", albedoTex);
                sourceMat.SetColor("_BaseColor", Color.white);
                sourceMat.SetTexture("_BumpMap", normalTex);
                sourceMat.SetFloat("_BumpScale", 0.8f);
                sourceMat.EnableKeyword("_NORMALMAP");
                sourceMat.SetFloat("_Metallic", 0.15f);
                sourceMat.SetFloat("_Smoothness", 0.72f);

                AssetDatabase.CreateAsset(sourceMat, srcMatPath);
                AssetDatabase.SaveAssets();
            }

            // 2. Train Neural Material directly on GPU
            var config = NeuralMaterialTrainer.TrainingConfig.Default;
            config.latentResolution = 64;
            config.iterations = 2000;
            config.batchSize = 64;
            config.learningRateMax = 8e-3f;
            config.learningRateMin = 5e-4f;

            var trainRes = NeuralMaterialTrainer.TrainFromMaterial(sourceMat, outputDir, config);

            // 3. Build Comparison Scene
            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            // Setup Camera
            Camera cam = Camera.main;
            if (cam != null)
            {
                cam.transform.position = new Vector3(0f, 1.35f, -3.2f);
                cam.transform.LookAt(new Vector3(0f, 1.0f, 0f));
                cam.backgroundColor = new Color(0.12f, 0.14f, 0.18f, 1f);
            }

            // Setup Directional Light
            Light dirLight = Object.FindFirstObjectByType<Light>();
            if (dirLight != null)
            {
                dirLight.transform.rotation = Quaternion.Euler(42f, -35f, 0f);
                dirLight.intensity = 1.6f;
            }

            // Ground plane
            GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.position = Vector3.zero;
            ground.transform.localScale = new Vector3(1.5f, 1f, 1.5f);

            // Left Sphere: Original URP Lit Material
            GameObject refSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            refSphere.name = "Reference_URP_Lit_Sphere";
            refSphere.transform.position = new Vector3(-0.85f, 1.0f, 0f);
            refSphere.transform.localScale = Vector3.one * 1.25f;
            refSphere.GetComponent<MeshRenderer>().sharedMaterial = sourceMat;

            // Right Sphere: Trained Neural Material
            GameObject neuralSphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            neuralSphere.name = "Trained_Neural_Material_Sphere";
            neuralSphere.transform.position = new Vector3(0.85f, 1.0f, 0f);
            neuralSphere.transform.localScale = Vector3.one * 1.25f;
            neuralSphere.GetComponent<MeshRenderer>().sharedMaterial = trainRes.neuralMaterial;

            string scenePath = "Assets/Scenes/NeuralMaterialDemoScene.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();

            Debug.Log($"[NeuralShading] Demo Scene saved at {scenePath}. Left = Reference URP Lit, Right = Trained Neural Material (Loss {trainRes.initialLoss:F5} -> {trainRes.finalLoss:F5}, {trainRes.elapsedSeconds:F2}s).");
        }

        private static Texture2D CreateProceduralAlbedo(string assetPath)
        {
            const int size = 256;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, true, false);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float v = (float)y / size;
                    // Checker + ceramic wave pattern
                    int cx = Mathf.FloorToInt(u * 6f);
                    int cy = Mathf.FloorToInt(v * 6f);
                    bool tile = ((cx + cy) & 1) == 0;
                    float wave = 0.5f + 0.5f * Mathf.Sin(u * Mathf.PI * 8f) * Mathf.Cos(v * Mathf.PI * 8f);
                    Color c = tile
                        ? Color.Lerp(new Color(0.18f, 0.42f, 0.72f), new Color(0.28f, 0.62f, 0.85f), wave)
                        : Color.Lerp(new Color(0.85f, 0.52f, 0.22f), new Color(0.92f, 0.78f, 0.45f), wave);
                    tex.SetPixel(x, y, c);
                }
            }
            tex.Apply();
            File.WriteAllBytes(assetPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(assetPath);
            return AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        }

        private static Texture2D CreateProceduralNormal(string assetPath)
        {
            const int size = 256;
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, true, true);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float v = (float)y / size;
                    float du = Mathf.Cos(u * Mathf.PI * 12f) * 0.35f;
                    float dv = Mathf.Cos(v * Mathf.PI * 12f) * 0.35f;
                    Vector3 n = new Vector3(-du, -dv, 1f).normalized;
                    tex.SetPixel(x, y, new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f));
                }
            }
            tex.Apply();
            File.WriteAllBytes(assetPath, tex.EncodeToPNG());
            Object.DestroyImmediate(tex);
            AssetDatabase.ImportAsset(assetPath);

            var importer = AssetImporter.GetAtPath(assetPath) as TextureImporter;
            if (importer != null)
            {
                importer.textureType = TextureImporterType.NormalMap;
                importer.SaveAndReimport();
            }
            return AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath);
        }
    }
}
