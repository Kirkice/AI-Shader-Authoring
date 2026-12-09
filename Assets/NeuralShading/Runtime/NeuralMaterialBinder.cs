using UnityEngine;

namespace NeuralShading
{
    /// <summary>
    /// Optional helper component that pushes NeuralMaterialAsset's vectorized weights into the material's
    /// Constant Buffer (_NeuralWeights[425]) on load/edit for zero-TEX-fetch GPU inference.
    /// (Materials still work without this component via the 32x16 RGBAHalf fallback texture.)
    /// </summary>
    [ExecuteAlways]
    [RequireComponent(typeof(Renderer))]
    public class NeuralMaterialBinder : MonoBehaviour
    {
        public NeuralMaterialAsset asset;

        private void OnEnable()
        {
            Bind();
        }

        private void OnValidate()
        {
            Bind();
        }

        public void Bind()
        {
            if (asset == null) return;
            var r = GetComponent<Renderer>();
            if (r == null || r.sharedMaterial == null) return;
            asset.ApplyToMaterial(r.sharedMaterial);
        }
    }
}
