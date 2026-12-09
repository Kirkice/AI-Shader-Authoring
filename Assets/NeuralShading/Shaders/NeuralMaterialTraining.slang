// NeuralMaterialTraining.slang
// Primary Source Slang Shader for Unity URP Neural Material Training.
// - Ground-truth BRDF matches Unity URP Lit (Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl):
//   DirectBDRF + DirectBRDFSpecular (Minimalist Cook-Torrance GGX, kDielectricSpec = 0.04).
// - Neural Decoder (Latent Texture + 3-Layer MLP + Rusinkiewicz Parameterization) uses Slang Automatic Differentiation
//   ([Differentiable] + bwd_diff(training_loss)) to generate exact backward gradients automatically.
// - Compiled via slangc.exe (-no-mangle -no-hlsl-binding -no-hlsl-pack-constant-buffer-elements) into NeuralMaterialTraining.compute.

static const uint kNumLatents = 8;
static const uint kInputDim = 14;   // 8 latents + 3 wh + 3 wd
static const uint kHiddenDim = 32;
static const uint kOutputDim = 3;

static const uint kW0Offset = 0;                 // 32 * 14 = 448
static const uint kB0Offset = 448;               // 32
static const uint kW1Offset = 480;               // 32 * 32 = 1024
static const uint kB1Offset = 1504;              // 32
static const uint kW2Offset = 1536;              // 3 * 32 = 96
static const uint kB2Offset = 1632;              // 3
static const uint kTotalWeights = 1635;

static const float kPi = 3.14159265358979323846f;
static const float kMinCos = 0.02f;
static const float kWeightGradScale = 65536.0f;
static const float kLatentGradScale = 1048576.0f;

// Baked PBR source textures from Unity URP Material
Texture2D<float4> _SourceAlbedoMetallic;   // rgb = linear albedo, a = metallic
Texture2D<float4> _SourceNormalRoughness;  // rgb = tangent-space normal (0..1 -> -1..1), a = perceptualRoughness (1 - smoothness)
SamplerState sampler_LinearRepeat;

// Learnable parameters
RWStructuredBuffer<float> _LatentValues;   // [H * W * 8]
RWStructuredBuffer<int> _LatentGradsFixed; // Fixed-point atomic gradient accumulator

RWStructuredBuffer<float> _Weights;        // [1635]
RWStructuredBuffer<int> _WeightGradsFixed; // Fixed-point atomic gradient accumulator

// Adam optimizer states
RWStructuredBuffer<float> _LatentM;
RWStructuredBuffer<float> _LatentV;
RWStructuredBuffer<uint> _LatentSteps;
RWStructuredBuffer<float> _WeightM;
RWStructuredBuffer<float> _WeightV;

// Loss readback: [0] = sum(loss * 65536), [1] = validCount
RWStructuredBuffer<uint> _LossStats;

// Packed output textures (2 x RGBAHalf)
RWTexture2D<float4> _OutLatentTex0;
RWTexture2D<float4> _OutLatentTex1;

cbuffer TrainParams
{
    uint _LatentWidth;
    uint _LatentHeight;
    uint _BatchWidth;
    uint _BatchHeight;
    uint _Seed;
    uint _Iteration;
    float _LearningRate;
    float _GradScale;
};

// ---------------- RNG (PCG32) ----------------

uint pcg_hash(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float next_float(inout uint state)
{
    return (float)pcg_hash(state) * (1.0f / 4294967296.0f);
}

// ---------------- Exact Unity URP Lit BRDF ([Differentiable]) ----------------
// Matches Packages/com.unity.render-pipelines.universal/ShaderLibrary/BRDF.hlsl & Lighting.hlsl:
//   kDielectricSpec = half4(0.04, 0.04, 0.04, 0.96)
//   oneMinusReflectivity = 0.96 * (1 - metallic)
//   brdfDiffuse = albedo * oneMinusReflectivity
//   brdfSpecular = lerp(0.04, albedo, metallic)
//   perceptualRoughness = 1 - smoothness
//   roughness = max(perceptualRoughness^2, HALF_MIN_SQRT)
//   roughness2 = max(roughness^2, HALF_MIN)
//   normalizationTerm = roughness * 4.0 + 2.0
//   d = NoH^2 * (roughness2 - 1.0) + 1.00001
//   specularTerm = roughness2 / ((d * d) * max(0.1, LoH^2) * normalizationTerm)
//   DirectBRDF = brdfDiffuse + specularTerm * brdfSpecular
// Note: Because our runtime shader multiplies EvalNeuralMaterial(...) by (light.color * PI),
// we divide Unity's DirectBRDF * NdotL by PI here so that:
//   EvalNeuralMaterial * light.color * PI == Unity LightingPhysicallyBased(brdfData, light, N, V)!

[Differentiable]
float3 eval_unity_urp_lit_brdf_cos(
    float3 albedo,
    float3 L,
    float3 V,
    float3 N,
    float perceptualRoughness,
    float metallic)
{
    float NdotL = dot(N, L);
    float NdotV = dot(N, V);
    if (NdotL <= 1e-4f || NdotV <= 1e-4f)
        return float3(0.0f, 0.0f, 0.0f);

    float oneMinusReflectivity = 0.96f * (1.0f - saturate(metallic));
    float3 brdfDiffuse = albedo * oneMinusReflectivity;
    float3 brdfSpecular = lerp(float3(0.04f, 0.04f, 0.04f), albedo, saturate(metallic));

    float pr = clamp(perceptualRoughness, 0.045f, 1.0f);
    float roughness = max(pr * pr, 0.0078125f);
    float roughness2 = max(roughness * roughness, 6.103515625e-5f);
    float normalizationTerm = roughness * 4.0f + 2.0f;
    float roughness2MinusOne = roughness2 - 1.0f;

    float3 halfDir = normalize(L + V);
    float NoH = saturate(dot(N, halfDir));
    float LoH = saturate(dot(L, halfDir));

    float d = NoH * NoH * roughness2MinusOne + 1.00001f;
    float LoH2 = max(0.1f, LoH * LoH);
    float specularTerm = roughness2 / ((d * d) * LoH2 * normalizationTerm);
    specularTerm = clamp(specularTerm, 0.0f, 100.0f);

    float3 urpDirectBRDF = brdfDiffuse + specularTerm * brdfSpecular;
    return (urpDirectBRDF * saturate(NdotL)) * (1.0f / kPi);
}

// ---------------- Rusinkiewicz Parameterization ([Differentiable]) ----------------

[Differentiable]
void rusinkiewicz_parameterize(float3 wi, float3 wo, out float3 wh, out float3 wd)
{
    wh = normalize(wi + wo);
    float3 v = float3(wh.y, -wh.x, 0.0f);
    wd = wi * wh.z + cross(v, wi) + dot(v, wi) * v / max(1.0f + wh.z, 1e-4f);
}

float3 spherical_to_cartesian(float theta, float phi)
{
    float st, ct, sp, cp;
    sincos(theta, st, ct);
    sincos(phi, sp, cp);
    return float3(st * cp, st * sp, ct);
}

float3 rotate_y(float3 v, float angle)
{
    float s, c;
    sincos(angle, s, c);
    return float3(v.x * c + v.z * s, v.y, -v.x * s + v.z * c);
}

float3 rotate_z(float3 v, float angle)
{
    float s, c;
    sincos(angle, s, c);
    return float3(v.x * c - v.y * s, v.x * s + v.y * c, v.z);
}

// Importance-mixed Rusinkiewicz + Cosine hemisphere sampling
// Focusing 60% of samples on Cosine hemisphere (matching diffuse + moderate roughness lobes)
// and 40% on Rusinkiewicz half-angle (concentrating near specular peak theta_h^2) dramatically lowers variance & loss.
bool sample_training_directions(inout uint rng, float perceptualRoughness, out float3 wi, out float3 wo)
{
    float uMode = next_float(rng);
    if (uMode < 0.5f)
    {
        // Cosine-weighted hemisphere sampling for wi and wo
        float u1 = next_float(rng);
        float u2 = next_float(rng) * 2.0f * kPi;
        float r1 = sqrt(u1);
        wi = float3(r1 * cos(u2), r1 * sin(u2), sqrt(max(1.0f - u1, 1e-4f)));

        float v1 = next_float(rng);
        float v2 = next_float(rng) * 2.0f * kPi;
        float r2 = sqrt(v1);
        wo = float3(r2 * cos(v2), r2 * sin(v2), sqrt(max(1.0f - v1, 1e-4f)));
        return min(wi.z, wo.z) > kMinCos;
    }
    else
    {
        // GGX / Specular biased half-angle sampling
        float u_h = next_float(rng);
        float theta_h = (u_h * u_h) * (kPi * 0.48f);
        float theta_d = sqrt(next_float(rng)) * (kPi * 0.48f);
        float phi_h = next_float(rng) * kPi * 2.0f;
        float phi_d = next_float(rng) * kPi * 2.0f;

        float3 d = spherical_to_cartesian(theta_d, phi_d);
        float3 half_vec = spherical_to_cartesian(theta_h, phi_h);
        wi = rotate_z(rotate_y(d, theta_h), phi_h);
        wo = normalize(2.0f * dot(wi, half_vec) * half_vec - wi);
        return min(wi.z, wo.z) > kMinCos;
    }
}

// ---------------- Differentiable Neural Decoder (Slang AutoDiff) ----------------

void atomic_add_fixed(RWStructuredBuffer<int> buf, uint idx, float grad, float scale)
{
    if (isnan(grad) || isinf(grad)) return;
    float clamped = clamp(grad, -50.0f, 50.0f);
    int fixedVal = (int)round(clamped * scale);
    if (fixedVal != 0)
        InterlockedAdd(buf[idx], fixedVal);
}

[BackwardDerivative(load_weight_bwd)]
float load_weight(uint idx)
{
    return _Weights[idx];
}

void load_weight_bwd(uint idx, float grad)
{
    atomic_add_fixed(_WeightGradsFixed, idx, grad, kWeightGradScale);
}

[BackwardDerivative(load_latent_bwd)]
float load_latent(uint idx)
{
    return _LatentValues[idx];
}

void load_latent_bwd(uint idx, float grad)
{
    atomic_add_fixed(_LatentGradsFixed, idx, grad, kLatentGradScale);
}

[Differentiable]
float leaky_relu(float x)
{
    return x > 0.0f ? x : x * 0.01f;
}

[Differentiable]
float power_log(float x)
{
    float p = 3.0f;
    return p * (pow(max(x, 1e-6f), 1.0f / p) - 1.0f);
}

[Differentiable]
float training_loss(
    no_diff uint idx00, no_diff uint idx10, no_diff uint idx01, no_diff uint idx11,
    no_diff float w00, no_diff float w10, no_diff float w01, no_diff float w11,
    no_diff float3 wh, no_diff float3 wd, no_diff float3 reference)
{
    float inputs[kInputDim];
    [ForceUnroll]
    for (uint i = 0; i < kNumLatents; ++i)
    {
        inputs[i] = load_latent(idx00 + i) * w00
                  + load_latent(idx10 + i) * w10
                  + load_latent(idx01 + i) * w01
                  + load_latent(idx11 + i) * w11;
    }
    inputs[8]  = wh.x; inputs[9]  = wh.y; inputs[10] = wh.z;
    inputs[11] = wd.x; inputs[12] = wd.y; inputs[13] = wd.z;

    // Layer 0: 14 -> 32
    float h0[kHiddenDim];
    [MaxIters(32)]
    for (uint r0 = 0; r0 < kHiddenDim; ++r0)
    {
        float sum = load_weight(kB0Offset + r0);
        uint rowOff = kW0Offset + r0 * kInputDim;
        [ForceUnroll]
        for (uint c = 0; c < kInputDim; ++c)
            sum += load_weight(rowOff + c) * inputs[c];
        h0[r0] = leaky_relu(sum);
    }

    // Layer 1: 32 -> 32
    float h1[kHiddenDim];
    [MaxIters(32)]
    for (uint r1 = 0; r1 < kHiddenDim; ++r1)
    {
        float sum = load_weight(kB1Offset + r1);
        uint rowOff = kW1Offset + r1 * kHiddenDim;
        [ForceUnroll]
        for (uint c = 0; c < kHiddenDim; ++c)
            sum += load_weight(rowOff + c) * h0[c];
        h1[r1] = leaky_relu(sum);
    }

    // Layer 2: 32 -> 3 + exp()
    float3 pred;
    [ForceUnroll]
    for (uint r2 = 0; r2 < kOutputDim; ++r2)
    {
        float sum = load_weight(kB2Offset + r2);
        uint rowOff = kW2Offset + r2 * kHiddenDim;
        [ForceUnroll]
        for (uint c = 0; c < kHiddenDim; ++c)
            sum += load_weight(rowOff + c) * h1[c];
        pred[r2] = exp(clamp(sum, -10.0f, 5.0f));
    }

    // L1 Power-Log loss
    float loss = (abs(power_log(pred.x) - power_log(reference.x))
                + abs(power_log(pred.y) - power_log(reference.y))
                + abs(power_log(pred.z) - power_log(reference.z))) / 3.0f;
    return loss;
}

// ---------------- Kernel 0: TrainBatch (Slang bwd_diff) ----------------

[shader("compute")]
[numthreads(8, 8, 1)]
void TrainBatch(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= _BatchWidth || tid.y >= _BatchHeight)
        return;

    uint rng = (tid.y * 1973u + tid.x * 9277u + _Seed * 26699u) | 1u;
    float2 uv = (float2(tid.xy) + float2(next_float(rng), next_float(rng))) / float2(_BatchWidth, _BatchHeight);

    // Bilinear sample latent texture matching GPU hardware Repeat filtering (texel center at +0.5)
    float2 fuv = frac(uv) * float2((float)_LatentWidth, (float)_LatentHeight) - 0.5f;
    int2 c0i = (int2)floor(fuv);
    float2 f = fuv - float2(c0i);
    uint2 c0 = uint2((c0i.x + (int)_LatentWidth) % (int)_LatentWidth,
                     (c0i.y + (int)_LatentHeight) % (int)_LatentHeight);
    uint2 c1 = uint2((c0.x + 1u) % _LatentWidth,
                     (c0.y + 1u) % _LatentHeight);

    float w00 = (1.0f - f.x) * (1.0f - f.y);
    float w10 = f.x * (1.0f - f.y);
    float w01 = (1.0f - f.x) * f.y;
    float w11 = f.x * f.y;

    // Supervise against the baked material at the actual sample UV.
    // Only the model inputs, not the reference, are filtered on the latent grid.
    float4 am = _SourceAlbedoMetallic.SampleLevel(sampler_LinearRepeat, uv, 0);
    float4 nr = _SourceNormalRoughness.SampleLevel(sampler_LinearRepeat, uv, 0);

    float3 wi, wo;
    if (!sample_training_directions(rng, nr.a, wi, wo))
        return;

    float3 normalTS = normalize(nr.rgb * 2.0f - 1.0f);
    // Evaluate exact Unity URP Lit BRDF (wi = viewDirTS, wo = lightDirTS)
    float3 refVal = eval_unity_urp_lit_brdf_cos(am.rgb, wo, wi, normalTS, nr.a, am.a);
    if (any(isnan(refVal)) || any(isinf(refVal)))
        return;

    float3 wh, wd;
    rusinkiewicz_parameterize(wi, wo, wh, wd);

    uint idx00 = (c0.y * _LatentWidth + c0.x) * kNumLatents;
    uint idx10 = (c0.y * _LatentWidth + c1.x) * kNumLatents;
    uint idx01 = (c1.y * _LatentWidth + c0.x) * kNumLatents;
    uint idx11 = (c1.y * _LatentWidth + c1.x) * kNumLatents;

    float loss = training_loss(idx00, idx10, idx01, idx11, w00, w10, w01, w11, wh, wd, refVal);
    bwd_diff(training_loss)(idx00, idx10, idx01, idx11, w00, w10, w01, w11, wh, wd, refVal, 1.0f);

    if (!isnan(loss) && !isinf(loss))
    {
        InterlockedAdd(_LossStats[0], (uint)clamp(loss * 65536.0f, 0.0f, 10000000.0f));
        InterlockedAdd(_LossStats[1], 1u);
    }
}

// ---------------- Adam Optimizer Helper ----------------

float adam_update(float primal, float grad, inout float m, inout float v, float lr, uint iter)
{
    const float beta1 = 0.9f;
    const float beta2 = 0.999f;
    const float eps = 1e-8f;

    float g = (isnan(grad) || isinf(grad)) ? 0.0f : grad;
    m = lerp(g, m, beta1);
    v = lerp(g * g, v, beta2);

    float mHat = m / max(1.0f - pow(beta1, (float)iter), 1e-6f);
    float vHat = v / max(1.0f - pow(beta2, (float)iter), 1e-6f);
    float nextP = primal - lr * mHat / (sqrt(max(vHat, 0.0f)) + eps);
    return (isnan(nextP) || isinf(nextP)) ? primal : nextP;
}

// ---------------- Kernel 1: OptimizeWeights ----------------

[shader("compute")]
[numthreads(64, 1, 1)]
void OptimizeWeights(uint3 tid : SV_DispatchThreadID)
{
    uint idx = tid.x;
    if (idx >= kTotalWeights)
        return;

    float invBatch = 1.0f / max((float)(_BatchWidth * _BatchHeight), 1.0f);
    float grad = ((float)_WeightGradsFixed[idx] / kWeightGradScale) * invBatch;
    _WeightGradsFixed[idx] = 0;

    float m = _WeightM[idx];
    float v = _WeightV[idx];
    float p = _Weights[idx];
    p = adam_update(p, grad, m, v, _LearningRate, max(_Iteration, 1u));

    _Weights[idx] = p;
    _WeightM[idx] = m;
    _WeightV[idx] = v;
}

// ---------------- Kernel 2: OptimizeLatents ----------------

[shader("compute")]
[numthreads(8, 8, 1)]
void OptimizeLatents(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= _LatentWidth || tid.y >= _LatentHeight)
        return;

    // One invocation owns all channels and advances the texel's Adam step once.
    // A 2D dispatch also avoids the group-count limit of a flattened 1K grid.
    uint texelIdx = tid.y * _LatentWidth + tid.x;
    uint baseIdx = texelIdx * kNumLatents;
    int grads[kNumLatents];
    int anyGrad = 0;
    [unroll]
    for (uint c = 0; c < kNumLatents; ++c)
    {
        grads[c] = _LatentGradsFixed[baseIdx + c];
        anyGrad |= grads[c];
    }
    if (anyGrad == 0)
        return;

    uint step = _LatentSteps[texelIdx] + 1u;
    _LatentSteps[texelIdx] = step;
    [unroll]
    for (uint c = 0; c < kNumLatents; ++c)
    {
        if (grads[c] != 0)
        {
            uint idx = baseIdx + c;
            _LatentGradsFixed[idx] = 0;
            float m = _LatentM[idx];
            float v = _LatentV[idx];
            float p = adam_update(_LatentValues[idx], (float)grads[c] / kLatentGradScale,
                                  m, v, _LearningRate * 2.5f, step);
            _LatentValues[idx] = clamp(p, -8.0f, 8.0f);
            _LatentM[idx] = m;
            _LatentV[idx] = v;
        }
    }
}

// ---------------- Kernel 3: ClearLossStats ----------------

[shader("compute")]
[numthreads(1, 1, 1)]
void ClearLossStats(uint3 tid : SV_DispatchThreadID)
{
    _LossStats[0] = 0u;
    _LossStats[1] = 0u;
}

// ---------------- Kernel 4: PackLatentTextures ----------------

[shader("compute")]
[numthreads(8, 8, 1)]
void PackLatentTextures(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= _LatentWidth || tid.y >= _LatentHeight)
        return;

    uint baseIdx = (tid.y * _LatentWidth + tid.x) * kNumLatents;
    _OutLatentTex0[tid.xy] = float4(
        _LatentValues[baseIdx + 0],
        _LatentValues[baseIdx + 1],
        _LatentValues[baseIdx + 2],
        _LatentValues[baseIdx + 3]
    );
    _OutLatentTex1[tid.xy] = float4(
        _LatentValues[baseIdx + 4],
        _LatentValues[baseIdx + 5],
        _LatentValues[baseIdx + 6],
        _LatentValues[baseIdx + 7]
    );
}
