using System;
using UnityEngine;

namespace NeuralShading
{
    /// <summary>
    /// Stores a trained neural material (2x4-channel latent textures + 3-layer MLP decoder weights/biases).
    /// Compatible with the SIGGRAPH 2026 Neural Shading Rusinkiewicz parameterization architecture:
    /// Input (14): 8 latents + 3 half-vector (wh) + 3 diff-vector (wd)
    /// Hidden 0 (32) -> LeakyReLU(0.01)
    /// Hidden 1 (32) -> LeakyReLU(0.01)
    /// Output (3) -> exp(x) -> RGB reflectance (BSDF * cos_i)
    /// </summary>
    [CreateAssetMenu(fileName = "NewNeuralMaterialAsset", menuName = "Neural Shading/Neural Material Asset")]
    public class NeuralMaterialAsset : ScriptableObject
    {
        public const int NumLatents = 8;
        public const int InputDim = NumLatents + 6; // 14
        public const int HiddenDim = 32;
        public const int OutputDim = 3;

        public const int Layer0WeightCount = HiddenDim * InputDim;   // 448
        public const int Layer0BiasCount = HiddenDim;                // 32
        public const int Layer1WeightCount = HiddenDim * HiddenDim;  // 1024
        public const int Layer1BiasCount = HiddenDim;                // 32
        public const int Layer2WeightCount = OutputDim * HiddenDim;  // 96
        public const int Layer2BiasCount = OutputDim;                // 3
        public const int TotalWeightFloats =
            Layer0WeightCount + Layer0BiasCount +
            Layer1WeightCount + Layer1BiasCount +
            Layer2WeightCount + Layer2BiasCount;                     // 1635

        [Header("Source")]
        public Material sourceMaterial;
        public int latentResolution = 128;
        public int trainingIterations = 0;
        public float finalLoss = 0f;

        [Header("Latent Textures (8 channels packed into 2 RGBAHalf textures)")]
        public Texture2D latentTexture0; // channels 0..3
        public Texture2D latentTexture1; // channels 4..7

        [Header("MLP Weights (Packed 1635 floats)")]
        public float[] packedWeights = new float[TotalWeightFloats];

        [Header("Packed Weight Texture (64x32 RFloat for zero-script material binding)")]
        public Texture2D weightTexture;

        public const int WeightTexWidth = 64;
        public const int WeightTexHeight = 32; // 2048 >= 1635

        public void RebuildWeightTexture()
        {
            if (packedWeights == null || packedWeights.Length != TotalWeightFloats)
                return;

            if (weightTexture == null || weightTexture.width != WeightTexWidth || weightTexture.height != WeightTexHeight)
            {
                weightTexture = new Texture2D(WeightTexWidth, WeightTexHeight, TextureFormat.RFloat, false, true);
                weightTexture.name = name + "_Weights";
                weightTexture.filterMode = FilterMode.Point;
                weightTexture.wrapMode = TextureWrapMode.Clamp;
            }

            var colors = new Color[WeightTexWidth * WeightTexHeight];
            for (int i = 0; i < TotalWeightFloats; i++)
            {
                colors[i] = new Color(packedWeights[i], 0f, 0f, 1f);
            }
            weightTexture.SetPixels(colors);
            weightTexture.Apply(false, false);
        }

        public void ApplyToMaterial(Material neuralMat)
        {
            if (neuralMat == null) return;
            if (weightTexture == null) RebuildWeightTexture();

            neuralMat.SetTexture("_LatentTex0", latentTexture0);
            neuralMat.SetTexture("_LatentTex1", latentTexture1);
            neuralMat.SetTexture("_WeightTex", weightTexture);
        }
    }
}
