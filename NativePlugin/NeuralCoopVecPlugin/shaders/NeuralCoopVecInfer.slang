// NeuralCoopVecInfer.slang
// Hardware-accelerated Deferred Neural Material MLP Inference using NVIDIA Cooperative Vectors (VK_NV_cooperative_vector)
// Evaluates Direct Light + Diffuse Ambient IBL on Tensor Cores (FP16 coopVecMatMulAdd, InferencingOptimal)
//
// Bindings:
//   0: _GBufferLat0   (RGBAHalf)  - latent channels 0..3
//   1: _GBufferLat1   (RGBAHalf)  - latent channels 4..7
//   2: _GBufferDir    (RGBAHalf)  - xy = wiTS.xy, zw = woTS.xy (mask == 0 when all zero -> skip pixel)
//   3: _GBufferLight  (RGBAHalf)  - rgb = mainLightColor * atten * shadow * P1, a = mask (1.0 = neural pixel, 0.0 = background)
//   4: _GBufferEnvSH  (RGBAHalf)  - rgb = SampleSH(N) * ambientStrength * P1, a = exposure
//   5: _OutputTex     (RGBAHalf)  - RW output lit color (a = mask)
//   6: _OptimalWeights (ByteAddressBuffer) - InferencingOptimal FP16 weights + biases

[[vk::binding(0, 0)]] Texture2D<float4> _GBufferLat0;
[[vk::binding(1, 0)]] Texture2D<float4> _GBufferLat1;
[[vk::binding(2, 0)]] Texture2D<float4> _GBufferDir;
[[vk::binding(3, 0)]] Texture2D<float4> _GBufferLight;
[[vk::binding(4, 0)]] Texture2D<float4> _GBufferEnvSH;
[[vk::binding(5, 0)]] RWTexture2D<float4> _OutputTex;
[[vk::binding(6, 0)]] ByteAddressBuffer _OptimalWeights;

struct PushConstants
{
    uint width;
    uint height;
    uint matOffset0;
    uint biasOffset0;
    uint matOffset1;
    uint biasOffset1;
    uint matOffset2;
    uint biasOffset2;
    float globalExposure;
};

[[vk::push_constant]] PushConstants pc;

static const half kLeakySlope = half(0.01);

CoopVec<half, N> leaky_relu<let N : int>(CoopVec<half, N> v)
{
    return max(v, v * CoopVec<half, N>(kLeakySlope));
}

void rusinkiewicz_parameterize(float3 wi, float3 wo, out float3 wh, out float3 wd)
{
    wh = normalize(wi + wo);
    float3 v = float3(wh.y, -wh.x, 0.0);
    wd = wi * wh.z + cross(v, wi) + dot(v, wi) * v / max(1.0 + wh.z, 1e-4);
}

float3 eval_mlp_coopvec(float4 lat0, float4 lat1, float3 wi, float3 wo)
{
    if (min(wi.z, wo.z) <= 1e-4)
        return float3(0.0, 0.0, 0.0);

    float3 wh, wd;
    rusinkiewicz_parameterize(wi, wo, wh, wd);

    CoopVec<half, 16> x0;
    x0[0]  = half(lat0.x); x0[1]  = half(lat0.y); x0[2]  = half(lat0.z); x0[3]  = half(lat0.w);
    x0[4]  = half(lat1.x); x0[5]  = half(lat1.y); x0[6]  = half(lat1.z); x0[7]  = half(lat1.w);
    x0[8]  = half(wh.x);   x0[9]  = half(wh.y);   x0[10] = half(wh.z);
    x0[11] = half(wd.x);   x0[12] = half(wd.y);   x0[13] = half(wd.z);
    x0[14] = half(0.0);    x0[15] = half(0.0);

    // Layer 0: 16 -> 32
    CoopVec<half, 32> h0 = coopVecMatMulAdd<half, 32>(
        x0,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.matOffset0,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.biasOffset0,
        CoopVecComponentType::Float16,
        CoopVecMatrixLayout::InferencingOptimal,
        false,
        0
    );
    h0 = leaky_relu<32>(h0);

    // Layer 1: 32 -> 32
    CoopVec<half, 32> h1 = coopVecMatMulAdd<half, 32>(
        h0,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.matOffset1,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.biasOffset1,
        CoopVecComponentType::Float16,
        CoopVecMatrixLayout::InferencingOptimal,
        false,
        0
    );
    h1 = leaky_relu<32>(h1);

    // Layer 2: 32 -> 16 (channels 0..2 are log-RGB)
    CoopVec<half, 16> outVec = coopVecMatMulAdd<half, 16>(
        h1,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.matOffset2,
        CoopVecComponentType::Float16,
        _OptimalWeights,
        pc.biasOffset2,
        CoopVecComponentType::Float16,
        CoopVecMatrixLayout::InferencingOptimal,
        false,
        0
    );

    float3 rgb = float3(
        exp(clamp(float(outVec[0]), -10.0, 5.0)),
        exp(clamp(float(outVec[1]), -10.0, 5.0)),
        exp(clamp(float(outVec[2]), -10.0, 5.0))
    );
    return max(rgb, float3(0.0, 0.0, 0.0));
}

[shader("compute")]
[numthreads(8, 8, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID)
{
    if (tid.x >= pc.width || tid.y >= pc.height)
        return;

    float4 lightData = _GBufferLight.Load(int3(tid.xy, 0));
    float mask = lightData.a;
    if (mask < 0.5)
    {
        _OutputTex[tid.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float4 lat0  = _GBufferLat0.Load(int3(tid.xy, 0));
    float4 lat1  = _GBufferLat1.Load(int3(tid.xy, 0));
    float4 dirs  = _GBufferDir.Load(int3(tid.xy, 0));
    float4 envSH = _GBufferEnvSH.Load(int3(tid.xy, 0));

    float2 wiXY = dirs.xy;
    float2 woXY = dirs.zw;
    float wiZ = sqrt(max(1.0 - dot(wiXY, wiXY), 0.0));
    float woZ = sqrt(max(1.0 - dot(woXY, woXY), 0.0));

    // 1. Main Directional Light via Tensor Core MLP
    float3 mainReflect = eval_mlp_coopvec(lat0, lat1, float3(wiXY, wiZ), float3(woXY, woZ));
    float3 color = mainReflect * lightData.rgb;

    // 2. Ambient / Diffuse IBL via Tensor Core MLP
    if (dot(envSH.rgb, envSH.rgb) > 1e-8)
    {
        float3 diffResp = eval_mlp_coopvec(lat0, lat1, float3(0.0, 0.0, 1.0), float3(0.0, 0.0, 1.0));
        color += diffResp * envSH.rgb;
    }

    float exposure = envSH.a > 0.0 ? envSH.a : pc.globalExposure;
    color *= exposure;

    _OutputTex[tid.xy] = float4(max(color, float3(0.0, 0.0, 0.0)), 1.0);
}
