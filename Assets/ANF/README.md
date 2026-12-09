# Qualcomm ANF URP Test Scene

Open `Assets/Scenes/ANFTestScene.unity`. The serialized `ANF Test Controller` builds a visible test environment in Edit Mode and keeps it under `ANF Test Environment (Generated)`. It contains colorful primitives, moving geometry, small disocclusion targets, and thin high-frequency bars for temporal reconstruction checks.

In Play Mode use the on-screen **ANF ON** / **ANF OFF** buttons, or press **Space**, to switch between `qualcomm.anf` and Unity Auto/Bilinear fallback. The overlay always displays the active upscaler. Desktop can exercise the UI and fallback comparison but cannot execute the Android-only native ANF library.

## Configured integration

- Package is referenced from `Packages/manifest.json`.
- Android define: `ENABLE_UPSCALER_FRAMEWORK`.
- Android: IL2CPP, ARM64, Vulkan only.
- `Mobile_RPAsset`: render scale `0.5`, depth enabled, ANF first in upscaler priority and Auto as fallback.
- Test camera: dynamic resolution disabled; depth and motion vectors requested.
- Test scene is first in Build Settings.

The Windows editor uses the fallback path because the native ANF libraries target Android ARM64. Native ANF output must be verified on supported Snapdragon hardware.

## Device validation

1. Switch the active build profile to Android.
2. Build and run `ANFTestScene` on supported hardware.
3. Confirm the overlay reports Vulkan and render scale 0.50.
4. Inspect logs:

```text
adb logcat -s Unity:* "[ANF-Native]:*"
```

Look for ANF initialization/dispatch messages and ensure there are no unsupported format/path warnings. Compare moving object edges and the alternating vertical bars while profiling GPU cost with Snapdragon Profiler.
