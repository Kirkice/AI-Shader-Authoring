using System;
using UnityEngine;

namespace NeuralShading
{
    /// <summary>
    /// Stores a trained neural material (2x4-channel latent textures + 3-layer MLP decoder weights/biases).
    /// Packs weights into 425 aligned float4 vectors (for zero-TEX CBUFFER inference and 32x16 RGBAHalf fallback).
    /// </summary>
    [CreateAssetMenu(fileName = "NewNeuralMaterialAsset", menuName = "Neural Shading/Neural Material Asset")]
    public class NeuralMaterialAsset : ScriptableObject
    {
        public const int NumLatents = 8;
        public const int InputDim = NumLatents + 6; // 14 (padded to 16 = 4x float4 for vectorized inference)
        public const int HiddenDim = 32;            // 8x float4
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

        // Vectorized float4 layout:
        // W0: 32 * 4 = 128 (0..127), B0: 8 (128..135)
        // W1: 32 * 8 = 256 (136..391), B1: 8 (392..399)
        // W2: 3 * 8  = 24  (400..423), B2: 1 (424)
        public const int TotalWeightVectors = 425;
        public const int WeightTexWidth = 32;
        public const int WeightTexHeight = 16; // 512 >= 425

        [Header("Source")]
        public Material sourceMaterial;
        public int latentResolution = 128;
        public int trainingIterations = 0;
        public float finalLoss = 0f;

        [Header("Latent Textures (8 channels packed into 2 RGBAHalf textures)")]
        public Texture2D latentTexture0; // channels 0..3
        public Texture2D latentTexture1; // channels 4..7

        [Header("MLP Weights (Raw 1635 floats)")]
        public float[] packedWeights = new float[TotalWeightFloats];

        [Header("Vectorized Weights (425 float4s for fast CBUFFER / RGBAHalf inference)")]
        public Vector4[] packedWeightVectors = new Vector4[TotalWeightVectors];

        [Header("Packed Weight Texture (32x16 RGBAHalf for zero-script material binding)")]
        public Texture2D weightTexture;

        public void RebuildWeightTexture()
        {
            if (packedWeights == null || packedWeights.Length != TotalWeightFloats)
                return;

            if (packedWeightVectors == null || packedWeightVectors.Length != TotalWeightVectors)
                packedWeightVectors = new Vector4[TotalWeightVectors];

            // Pack Layer 0 Weights (32 x 14 -> 32 x 4 float4, padded with 0s at 14, 15)
            int vecIdx = 0;
            for (int r = 0; r < HiddenDim; r++)
            {
                int rowOff = r * InputDim;
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[rowOff + 0], packedWeights[rowOff + 1], packedWeights[rowOff + 2], packedWeights[rowOff + 3]);
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[rowOff + 4], packedWeights[rowOff + 5], packedWeights[rowOff + 6], packedWeights[rowOff + 7]);
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[rowOff + 8], packedWeights[rowOff + 9], packedWeights[rowOff + 10], packedWeights[rowOff + 11]);
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[rowOff + 12], packedWeights[rowOff + 13], 0f, 0f);
            }
            // Pack Layer 0 Biases (32 -> 8 float4)
            for (int i = 0; i < 8; i++)
            {
                int bOff = 448 + i * 4;
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[bOff + 0], packedWeights[bOff + 1], packedWeights[bOff + 2], packedWeights[bOff + 3]);
            }
            // Pack Layer 1 Weights (32 x 32 -> 32 x 8 float4)
            for (int r = 0; r < HiddenDim; r++)
            {
                int rowOff = 480 + r * HiddenDim;
                for (int g = 0; g < 8; g++)
                {
                    int c = rowOff + g * 4;
                    packedWeightVectors[vecIdx++] = new Vector4(packedWeights[c + 0], packedWeights[c + 1], packedWeights[c + 2], packedWeights[c + 3]);
                }
            }
            // Pack Layer 1 Biases (32 -> 8 float4)
            for (int i = 0; i < 8; i++)
            {
                int bOff = 1504 + i * 4;
                packedWeightVectors[vecIdx++] = new Vector4(packedWeights[bOff + 0], packedWeights[bOff + 1], packedWeights[bOff + 2], packedWeights[bOff + 3]);
            }
            // Pack Layer 2 Weights (3 x 32 -> 3 x 8 float4)
            for (int r = 0; r < OutputDim; r++)
            {
                int rowOff = 1536 + r * HiddenDim;
                for (int g = 0; g < 8; g++)
                {
                    int c = rowOff + g * 4;
                    packedWeightVectors[vecIdx++] = new Vector4(packedWeights[c + 0], packedWeights[c + 1], packedWeights[c + 2], packedWeights[c + 3]);
                }
            }
            // Pack Layer 2 Biases (3 -> 1 float4)
            packedWeightVectors[vecIdx++] = new Vector4(packedWeights[1632], packedWeights[1633], packedWeights[1634], 0f);

            // Upload to 32x16 RGBAHalf texture (4x fewer fetches than RFloat)
            if (weightTexture == null || weightTexture.width != WeightTexWidth || weightTexture.height != WeightTexHeight || weightTexture.format != TextureFormat.RGBAHalf)
            {
                weightTexture = new Texture2D(WeightTexWidth, WeightTexHeight, TextureFormat.RGBAHalf, false, true);
                weightTexture.name = name + "_Weights";
                weightTexture.filterMode = FilterMode.Point;
                weightTexture.wrapMode = TextureWrapMode.Clamp;
            }

            var colors = new Color[WeightTexWidth * WeightTexHeight];
            for (int i = 0; i < TotalWeightVectors; i++)
            {
                Vector4 v = packedWeightVectors[i];
                colors[i] = new Color(v.x, v.y, v.z, v.w);
            }
            weightTexture.SetPixels(colors);
            weightTexture.Apply(false, false);
        }

        public void ApplyToMaterial(Material neuralMat)
        {
            if (neuralMat == null) return;
            if (weightTexture == null || packedWeightVectors == null || packedWeightVectors.Length != TotalWeightVectors)
                RebuildWeightTexture();

            neuralMat.SetTexture("_LatentTex0", latentTexture0);
            neuralMat.SetTexture("_LatentTex1", latentTexture1);
            neuralMat.SetTexture("_WeightTex", weightTexture);
            neuralMat.SetVectorArray("_NeuralWeights", packedWeightVectors);
            neuralMat.SetFloat("_UseCBufferWeights", 1f);
        }
    }
}
