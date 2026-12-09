using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Creates and controls a small ANF validation scene. ExecuteAlways makes the scene visible while editing;
/// the actual ANF native path is available only in a supported Android Vulkan player.
/// </summary>
[ExecuteAlways]
public sealed class ANFTestBootstrap : MonoBehaviour
{
    const string TestSceneName = "ANFTestScene";
    const string GeneratedRootName = "ANF Test Environment (Generated)";
    const string AnfUpscalerId = "qualcomm.anf";
    const string FallbackUpscalerId = "unity.auto";

    readonly List<Transform> movers = new List<Transform>();
    GUIStyle labelStyle;
    GUIStyle buttonStyle;
    float nextPipelineCheck;
    string pipelineStatus = "Waiting for URP...";
    bool anfRequested = true;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void CreateForTestScene()
    {
        if (SceneManager.GetActiveScene().name == TestSceneName && FindAnyObjectByType<ANFTestBootstrap>() == null)
            new GameObject("ANF Test Controller").AddComponent<ANFTestBootstrap>();
    }

    void OnEnable()
    {
        if (gameObject.scene.name != TestSceneName)
            return;

        if (Application.isPlaying)
        {
            Application.targetFrameRate = 60;
            Screen.sleepTimeout = SleepTimeout.NeverSleep;
        }

        ConfigureCamera();
        EnsureSceneContent();
    }

    void ConfigureCamera()
    {
        Camera camera = Camera.main;
        if (camera == null)
            return;

        camera.transform.SetPositionAndRotation(new Vector3(0f, 3.2f, -11f), Quaternion.Euler(10f, 0f, 0f));
        camera.fieldOfView = 30f;
        camera.allowDynamicResolution = false;
        camera.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
    }

    void EnsureSceneContent()
    {
        Transform root = transform.Find(GeneratedRootName);
        if (root != null)
        {
            CacheMovers(root);
            return;
        }

        root = new GameObject(GeneratedRootName).transform;
        root.SetParent(transform, false);

        Shader litShader = Shader.Find("Universal Render Pipeline/Lit");
        if (litShader == null)
            return;

        Material source = new Material(litShader) { name = "ANF Test Lit (Generated)" };
        CreatePrimitive(root, PrimitiveType.Plane, "Ground", new Vector3(0f, -1.25f, 3f), new Vector3(2.5f, 1f, 2.5f), source, new Color(0.12f, 0.15f, 0.2f), false);

        // A colorful ring of moving objects exercises geometry motion vectors and temporal reconstruction.
        PrimitiveType[] shapes = { PrimitiveType.Cube, PrimitiveType.Sphere, PrimitiveType.Capsule };
        for (int i = 0; i < 15; ++i)
        {
            float angle = i * Mathf.PI * 2f / 15f;
            Vector3 position = new Vector3(Mathf.Sin(angle) * 4.5f, (i % 3) * 0.8f - 0.7f, 3f + Mathf.Cos(angle) * 2.2f);
            Color color = Color.HSVToRGB(i / 15f, 0.75f, 1f);
            CreatePrimitive(root, shapes[i % shapes.Length], "Moving Detail " + i, position,
                Vector3.one * (0.45f + (i % 4) * 0.08f), source, color, true);
        }

        // Thin alternating bars make shimmer, ghosting and loss of reconstructed detail easy to spot.
        for (int i = -12; i <= 12; ++i)
        {
            Color color = (i & 1) == 0 ? Color.white : new Color(0.01f, 0.01f, 0.01f);
            CreatePrimitive(root, PrimitiveType.Cube, "Resolution Bar " + i,
                new Vector3(i * 0.22f, 1.8f, 5.5f), new Vector3(0.09f, 2.2f, 0.09f), source, color, false);
        }

        // A few small objects expose disocclusion artifacts as the foreground objects move.
        for (int x = -5; x <= 5; ++x)
            CreatePrimitive(root, PrimitiveType.Sphere, "Small Detail " + x,
                new Vector3(x * 0.75f, -0.75f, 6.5f), Vector3.one * 0.15f, source,
                (x & 1) == 0 ? Color.cyan : Color.yellow, false);

        if (Application.isPlaying)
            Destroy(source);
        else
            DestroyImmediate(source);
    }

    GameObject CreatePrimitive(Transform parent, PrimitiveType type, string objectName, Vector3 position,
        Vector3 scale, Material source, Color color, bool moving)
    {
        GameObject go = GameObject.CreatePrimitive(type);
        go.name = objectName;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = position;
        go.transform.localScale = scale;
        Material material = new Material(source) { color = color, name = objectName + " Material" };
        go.GetComponent<Renderer>().sharedMaterial = material;
        if (moving)
            movers.Add(go.transform);
        return go;
    }

    void CacheMovers(Transform root)
    {
        movers.Clear();
        for (int i = 0; i < root.childCount; ++i)
            if (root.GetChild(i).name.StartsWith("Moving Detail"))
                movers.Add(root.GetChild(i));
    }

    void Update()
    {
        if (!Application.isPlaying)
            return;

        float time = Time.time;
        for (int i = 0; i < movers.Count; ++i)
        {
            Transform item = movers[i];
            item.Rotate((20f + i * 3f) * Time.deltaTime, (35f + i * 5f) * Time.deltaTime, 0f, Space.World);
            Vector3 p = item.position;
            p.y = -0.2f + (i % 3) * 0.65f + Mathf.Sin(time * (0.8f + i * 0.03f) + i) * 0.25f;
            item.position = p;
        }

#if ENABLE_INPUT_SYSTEM
        if (Keyboard.current != null && Keyboard.current.spaceKey.wasPressedThisFrame)
            SetAnfEnabled(!anfRequested);
#elif ENABLE_LEGACY_INPUT_MANAGER
        if (Input.GetKeyDown(KeyCode.Space))
            SetAnfEnabled(!anfRequested);
#endif

        if (Time.unscaledTime >= nextPipelineCheck)
        {
            nextPipelineCheck = Time.unscaledTime + 0.5f;
            RefreshPipelineStatus();
        }
    }

    public void SetAnfEnabled(bool enabled)
    {
        var pipeline = RenderPipelineManager.currentPipeline as UniversalRenderPipeline;
        if (pipeline == null)
        {
            pipelineStatus = "URP pipeline is not ready";
            return;
        }

        string id = enabled ? AnfUpscalerId : FallbackUpscalerId;
        if (!pipeline.SetUpscaler(id))
        {
            pipelineStatus = "Upscaler is not registered: " + id;
            return;
        }

        anfRequested = enabled;
        pipelineStatus = enabled ? "ANF requested" : "ANF OFF - Unity Auto/Bilinear fallback";
        Debug.Log("[ANF Test] " + pipelineStatus);
    }

    void RefreshPipelineStatus()
    {
        var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        var pipeline = RenderPipelineManager.currentPipeline as UniversalRenderPipeline;
        if (asset == null || pipeline == null)
        {
            pipelineStatus = "URP is not active";
            return;
        }

        bool registered = false;
        foreach (string id in pipeline.availableUpscalerIds)
            registered |= id == AnfUpscalerId;

        string active = pipeline.activeUpscalerName;
        bool devicePath = Application.platform == RuntimePlatform.Android && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Vulkan;
        pipelineStatus = !registered
            ? "ANF not registered - check Android define/package import"
            : devicePath
                ? "Active: " + active
                : "Desktop preview - Active: " + active + " (native ANF requires Android Vulkan)";
        anfRequested = active == "ANF Upscaler";
    }

    void OnGUI()
    {
        if (!Application.isPlaying)
            return;

        if (labelStyle == null)
        {
            labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 18, normal = { textColor = Color.white } };
            buttonStyle = new GUIStyle(GUI.skin.button) { fontSize = 20, fontStyle = FontStyle.Bold };
        }

        var asset = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        string info = "QUALCOMM ANF / URP VALIDATION\n" + pipelineStatus + "\n" +
                      "Graphics API: " + SystemInfo.graphicsDeviceType + "\n" +
                      "Output: " + Screen.width + " x " + Screen.height + "\n" +
                      "Render Scale: " + (asset != null ? asset.renderScale.ToString("0.00") : "n/a") + " (ANF requires 0.50)\n" +
                      "Dynamic Resolution: OFF | Motion Vectors: ON\n" +
                      "Frame: " + Time.frameCount + " | FPS: " + (1f / Mathf.Max(Time.unscaledDeltaTime, 0.0001f)).ToString("0");

        GUI.Box(new Rect(16, 16, 760, 225), GUIContent.none);
        GUI.Label(new Rect(28, 24, 730, 155), info, labelStyle);

        GUI.enabled = !anfRequested;
        if (GUI.Button(new Rect(28, 182, 220, 44), "ANF ON", buttonStyle))
            SetAnfEnabled(true);
        GUI.enabled = anfRequested;
        if (GUI.Button(new Rect(260, 182, 220, 44), "ANF OFF", buttonStyle))
            SetAnfEnabled(false);
        GUI.enabled = true;
        GUI.Label(new Rect(500, 192, 250, 30), "Space: toggle", labelStyle);
    }
}
