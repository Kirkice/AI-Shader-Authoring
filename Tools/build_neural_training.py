"""Regenerate Unity's training compute shader: python Tools/build_neural_training.py --slangc <path>."""
import argparse
from pathlib import Path
import re
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--slangc", default="slangc")
    args = parser.parse_args()
    shaders = Path(__file__).resolve().parents[1] / "Assets/NeuralShading/Shaders"
    source_path = shaders / "NeuralMaterialTraining.slang"
    source = source_path.read_text(encoding="utf-8")
    with tempfile.TemporaryDirectory() as tmp:
        compiled = Path(tmp) / "TrainBatch.hlsl"
        subprocess.run([
            args.slangc, str(source_path), "-target", "hlsl", "-profile", "cs_6_0",
            "-entry", "TrainBatch", "-no-mangle", "-no-hlsl-binding",
            "-no-hlsl-pack-constant-buffer-elements", "-line-directive-mode", "none",
            "-o", str(compiled),
        ], check=True)
        train = compiled.read_text(encoding="utf-8")

    # Use Unity's default uniform block so ComputeShader.Set* binds as expected.
    train = re.sub(r"struct SLANG_ParameterGroup_TrainParams_\d+\s*\{[^}]*\};\s*", "", train)
    train, count = re.subn(r"cbuffer TrainParams\s*\{\n([^}]+)\};?\n", r"// Unity ComputeShader Global Uniforms\n\1\n", train)
    if count != 1 or "s_bwd_training_loss" not in train:
        raise RuntimeError("Unexpected Slang output: expected TrainParams and the autodiff backward pass")

    # The optimizer/pack code uses the common Slang/HLSL subset. Append it as-is,
    # minus Slang entry attributes, sharing the training resource bindings.
    marker = "float adam_update("
    helpers = marker + source.split(marker, 1)[1]
    helpers = helpers.replace('[shader("compute")]\n', "")
    header = "// AUTO-GENERATED from NeuralMaterialTraining.slang by Tools/build_neural_training.py.\n\n"
    entries = ("TrainBatch", "OptimizeWeights", "OptimizeLatents", "ClearLossStats", "PackLatentTextures")
    header += "".join(f"#pragma kernel {entry}\n" for entry in entries)
    shared = []
    for line in source.splitlines():
        # Add resources and constants that were stripped (or inlined) in TrainBatch.
        match = re.match(r"(?:RW\w+<\w+>|static const \w+)\s+(\w+)\b.*?;", line)
        if match and not re.search(r"\b" + match[1] + r"\b", train) and re.search(r"\b" + match[1] + r"\b", helpers):
            shared.append(line.split("//", 1)[0].rstrip())
    result = header + "\n" + "\n".join(shared) + "\n\n" + train.rstrip() + "\n\n" + helpers
    (shaders / "NeuralMaterialTraining.compute").write_text(result, encoding="utf-8", newline="\r\n")


if __name__ == "__main__":
    main()
