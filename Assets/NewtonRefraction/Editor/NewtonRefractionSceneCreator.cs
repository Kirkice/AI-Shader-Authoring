using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace NewtonRefraction.Editor
{
    public static class NewtonRefractionSceneCreator
    {
        [MenuItem("Tools/Newton Refraction/Build & Open Demo Scene")]
        public static void BuildAndOpenScene()
        {
            ConfigureTextureImporters();

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);

            GameObject controller = new GameObject("Newton Refraction Demo Controller");
            controller.AddComponent<NewtonRefractionDemo>();

            string scenePath = "Assets/Scenes/NewtonRefractionScene.unity";
            EditorSceneManager.SaveScene(scene, scenePath);
            AssetDatabase.SaveAssets();
            Debug.Log("[NewtonRefraction] Demo scene created and saved at: " + scenePath);
        }

        static void ConfigureTextureImporters()
        {
            SetTextureSettings("Assets/NewtonRefraction/Resources/StandardCubeMap.png", true, false, TextureWrapMode.Clamp, 2048);
            SetTextureSettings("Assets/NewtonRefraction/Resources/checkerboard_pattern.png", false, true, TextureWrapMode.Repeat, 2048);
            SetTextureSettings("Assets/NewtonRefraction/Resources/waterNormals1.png", false, false, TextureWrapMode.Mirror, 1024);
            SetTextureSettings("Assets/NewtonRefraction/Resources/waterNormals2.png", false, false, TextureWrapMode.Mirror, 1024);
        }

        static void SetTextureSettings(string path, bool readable, bool sRGB, TextureWrapMode wrapMode, int maxSize)
        {
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) return;

            bool changed = false;
            if (importer.isReadable != readable) { importer.isReadable = readable; changed = true; }
            if (importer.sRGBTexture != sRGB) { importer.sRGBTexture = sRGB; changed = true; }
            if (importer.wrapMode != wrapMode) { importer.wrapMode = wrapMode; changed = true; }
            if (importer.maxTextureSize != maxSize) { importer.maxTextureSize = maxSize; changed = true; }
            if (importer.textureCompression != TextureImporterCompression.Uncompressed)
            {
                importer.textureCompression = TextureImporterCompression.Uncompressed;
                changed = true;
            }
            if (changed)
            {
                importer.SaveAndReimport();
            }
        }
    }
}
