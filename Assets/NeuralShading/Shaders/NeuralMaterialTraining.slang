// NeuralMaterialTraining.slang
// Source Slang shader with Automatic Differentiation ([Differentiable] + bwd_diff)
// Based on SIGGRAPH 2026 Neural Shading Course (neural/step_03_rusinkiewicz_parameterization + mipmap/brdf.slang).
// Compiled to Unity Compute Shader HLSL via slangc or used directly as reference.

static const int kNumLatents = 8;
static const int kInputDim = 14;   // 8 latents + 3 wh + 3 wd
static const int kHiddenDim = 32;
static const int kOutputDim = 3;

static const int kW0Offset = 0;                 // 32 * 14 = 448
static const int kB0Offset = 448;               // 32
static const int kW1Offset = 480;               // 32 * 32 = 1024
static const int kB1Offset = 1504;              // 32
static const int kW2Offset = 1536;              // 3 * 32 = 96
static const int kB2Offset = 1632;              // 3
static const int kTotalWeights = 1635;

static const float kPi = 3.14159265358979323846f;
static const float kMinCos = 0.02f;

// Baked PBR source textures from Unity Material
Texture2D<float4> _SourceAlbedoMetallic;   // rgb = linear albedo, a = metallic
Texture2D<float4> _SourceNormalRoughness;  // rgb = tangent-space normal (0..1 -> -1..1), a = roughness
SamplerState sampler_LinearRepeat;

// Learnable parameters
RWStructuredBuffer<float> _LatentValues;   // [H * W * 8]
RWStructuredBuffer<int> _LatentGradsFixed; // Fixed-point atomic gradient accumulator (scale = 65536.0)

RWStructuredBuffer<float> _Weights;        // [1635]
RWStructuredBuffer<int> _WeightGradsFixed; // Fixed-point atomic gradient accumulator

// Adam optimizer states
RWStructuredBuffer<float> _LatentM;
RWStructuredBuffer<float> _LatentV;
RWStructuredBuffer<float> _WeightM;
RWStructuredBuffer<float> _WeightV;

// Loss readback (fixed-point sum + count)
RWStructuredBuffer<uint> _LossStats;       // [0] = sum(loss * 65536), [1] = validCount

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

// ---------------- Reference Disney/GGX BRDF (from neural-shading-s26/mipmap/brdf.slang) ----------------

float schlick_fresnel(float u)
{
    float m = saturate(1.0f - u);
    float m2 = m * m;
    return m2 * m2 * m;
}

float gtr2(float NdotH, float a)
{
    float a2 = a * a;
    float t = 1.0f + (a2 - 1.0f) * NdotH * NdotH;
    return a2 / max(kPi * t * t, 1e-6f);
}

float smith_g_ggx(float NdotV, float alphaG)
{
    float a = alphaG * alphaG;
    float b = NdotV * NdotV;
    return 1.0f / max(NdotV + sqrt(max(a + b - a * b, 1e-6f)), 1e-6f);
}

float3 eval_disney_brdf_cos(float3 baseColor, float3 L, float3 V, float3 N, float roughness, float metallic)
{
    float NdotL = dot(N, L);
    float NdotV = dot(N, V);
    if (NdotL <= 1e-4f || NdotV <= 1e-4f)
        return float3(0.0f, 0.0f, 0.0f);

    float3 H = normalize(L + V);
    float NdotH = saturate(dot(N, H));
    float LdotH = saturate(dot(L, H));

    float3 Cspec0 = lerp(float3(0.04f, 0.04f, 0.04f), baseColor, metallic);

    float FL = schlick_fresnel(NdotL);
    float FV = schlick_fresnel(NdotV);
    float Fd90 = 0.5f + 2.0f * LdotH * LdotH * roughness;
    float Fd = lerp(1.0f, Fd90, FL) * lerp(1.0f, Fd90, FV);

    float r = clamp(roughness, 0.05f, 1.0f);
    float a = r * r;
    float Ds = gtr2(NdotH, a);
    float FH = schlick_fresnel(LdotH);
    float3 Fs = lerp(Cspec0, float3(1.0f, 1.0f, 1.0f), FH);
    float Gs = smith_g_ggx(NdotL, a) * smith_g_ggx(NdotV, a);

    float3 brdf = ((1.0f / kPi) * Fd * baseColor) * (1.0f - metallic) + Gs * Fs * Ds;
    return brdf * NdotL;
}

// ---------------- Rusinkiewicz Parameterization ----------------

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

bool sample_uniform_rusinkiewicz(inout uint rng, out float3 wi, out float3 wo)
{
    float theta_h = next_float(rng) * kPi * 0.5f;
    float theta_d = next_float(rng) * kPi * 0.5f;
    float phi_h = next_float(rng) * kPi * 2.0f;
    float phi_d = next_float(rng) * kPi * 2.0f;

    float3 d = spherical_to_cartesian(theta_d, phi_d);
    float3 half_vec = spherical_to_cartesian(theta_h, phi_h);
    wi = rotate_z(rotate_y(d, theta_h), phi_h);
    wo = normalize(2.0f * dot(wi, half_vec) * half_vec - wi);
    return min(wi.z, wo.z) > kMinCos;
}

// ---------------- Differentiable Neural Decoder (Slang AutoDiff) ----------------

void atomic_add_fixed(RWStructuredBuffer<int> buf, uint idx, float grad)
{
    if (isnan(grad) || isinf(grad)) return;
    float clamped = clamp(grad, -1000.0f, 1000.0f);
    int fixedVal = (int)round(clamped * _GradScale);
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
    atomic_add_fixed(_WeightGradsFixed, idx, grad);
}

[BackwardDerivative(load_latent_bwd)]
float load_latent(uint x, uint y, uint c)
{
    return _LatentValues[(y * _LatentWidth + x) * kNumLatents + c];
}

void load_latent_bwd(uint x, uint y, uint c, float grad)
{
    atomic_add_fixed(_LatentGradsFixed, (y * _LatentWidth + x) * kNumLatents + c, grad);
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
float training_loss(no_diff float2 uv, no_diff float3 wh, no_diff float3 wd, no_diff float3 reference)
{
    // Bilinear sample latent texture
    float2 texel_uv = uv * float2((float)_LatentWidth - 1.0f, (float)_LatentHeight - 1.0f);
    uint2 c0 = clamp((uint2)texel_uv, uint2(0, 0), uint2(_LatentWidth - 1, _LatentHeight - 1));
    uint2 c1 = min(c0 + uint2(1, 1), uint2(_LatentWidth - 1, _LatentHeight - 1));
    float2 f = saturate(texel_uv - float2(c0));

    float inputs[kInputDim];
    [ForceUnroll]
    for (int i = 0; i < kNumLatents; ++i)
    {
        float v00 = load_latent(c0.x, c0.y, (uint)i);
        float v10 = load_latent(c1.x, c0.y, (uint)i);
        float v01 = load_latent(c0.x, c1.y, (uint)i);
        float v11 = load_latent(c1.x, c1.y, (uint)i);
        inputs[i] = lerp(lerp(v00, v10, f.x), lerp(v01, v11, f.x), f.y);
    }
    inputs[8] = wh.x; inputs[9] = wh.y; inputs[10] = wh.z;
    inputs[11] = wd.x; inputs[12] = wd.y; inputs[13] = wd.z;

    // Layer 0: 14 -> 32
    float h0[kHiddenDim];
    for (int r0 = 0; r0 < kHiddenDim; ++r0)
    {
        float sum = load_weight((uint)(kB0Offset + r0));
        [ForceUnroll]
        for (int c = 0; c < kInputDim; ++c)
            sum += load_weight((uint)(kW0Offset + r0 * kInputDim + c)) * inputs[c];
        h0[r0] = leaky_relu(sum);
    }

    // Layer 1: 32 -> 32
    float h1[kHiddenDim];
    for (int r1 = 0; r1 < kHiddenDim; ++r1)
    {
        float sum = load_weight((uint)(kB1Offset + r1));
        for (int c = 0; c < kHiddenDim; ++c)
            sum += load_weight((uint)(kW1Offset + r1 * kHiddenDim + c)) * h0[c];
        h1[r1] = leaky_relu(sum);
    }

    // Layer 2: 32 -> 3 + exp()
    float3 pred;
    [ForceUnroll]
    for (int r2 = 0; r2 < kOutputDim; ++r2)
    {
        float sum = load_weight((uint)(kB2Offset + r2));
        for (int c = 0; c < kHiddenDim; ++c)
            sum += load_weight((uint)(kW2Offset + r2 * kHiddenDim + c)) * h1[c];
        pred[r2] = exp(clamp(sum, -10.0f, 5.0f));
    }

    // L1 Power-Log loss
    float loss = (abs(power_log(pred.x) - power_log(reference.x))
                + abs(power_log(pred.y) - power_log(reference.y))
                + abs(power_log(pred.z) - power_log(reference.z))) / 3.0f;
    return loss;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void TrainBatch(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= _BatchWidth || tid.y >= _BatchHeight)
        return;

    uint rng = (tid.y * 1973u + tid.x * 9277u + _Seed * 26699u) | 1u;
    float2 uv = (float2(tid.xy) + float2(next_float(rng), next_float(rng))) / float2(_BatchWidth, _BatchHeight);

    float3 wi, wo;
    if (!sample_uniform_rusinkiewicz(rng, wi, wo))
        return;

    float4 am = _SourceAlbedoMetallic.SampleLevel(sampler_LinearRepeat, uv, 0);
    float4 nr = _SourceNormalRoughness.SampleLevel(sampler_LinearRepeat, uv, 0);
    float3 normalTS = normalize(nr.rgb * 2.0f - 1.0f);
    float3 refVal = eval_disney_brdf_cos(am.rgb, wo, wi, normalTS, nr.a, am.a);

    float3 wh, wd;
    rusinkiewicz_parameterize(wi, wo, wh, wd);

    float loss = training_loss(uv, wh, wd, refVal);
    bwd_diff(training_loss)(uv, wh, wd, refVal, 1.0f);

    if (!isnan(loss) && !isinf(loss))
    {
        InterlockedAdd(_LossStats[0], (uint)clamp(loss * 65536.0f, 0.0f, 10000000.0f));
        InterlockedAdd(_LossStats[1], 1u);
    }
}
