// PluginMain.cpp
// Unity Native Vulkan Graphics Plugin for NVIDIA Cooperative Vector (VK_NV_cooperative_vector)
//
// Deferred Neural Material Inference Pipeline:
// 1. Intercepts Unity's Vulkan vkCreateDevice via IUnityGraphicsVulkanV2::AddInterceptInitialization
//    to inject VK_NV_cooperative_vector + float16 + vulkan_memory_model + replicated_composites.
// 2. Converts row-major FP16 MLP weights (16->32->32->16) into hardware InferencingOptimal layout
//    using vkConvertCooperativeVectorMatrixNV.
// 3. Dispatches the Slang-compiled SPIR-V Tensor Core compute shader directly on Unity's VkCommandBuffer
//    with 5 G-Buffer inputs (Lat0, Lat1, Dir, Light+Mask, EnvSH+Exposure) + 1 RW Output + OptimalWeights.
// 4. Caches VkImageView per (VkImage, VkFormat) and destroys them cleanly on device shutdown.

#define VK_USE_PLATFORM_WIN32_KHR
#include <vulkan/vulkan.h>

#include "IUnityInterface.h"
#include "IUnityGraphics.h"
#include "IUnityGraphicsVulkan.h"

#include "NeuralCoopVecInfer_spv.h"

#include <vector>
#include <string>
#include <cstring>
#include <cstdint>
#include <cmath>
#include <mutex>
#include <unordered_map>
#include <algorithm>

namespace
{
    // ---------- FP32 -> IEEE-754 FP16 conversion ----------
    uint16_t FloatToHalf(float value)
    {
        uint32_t f;
        std::memcpy(&f, &value, sizeof(f));
        uint32_t sign = (f >> 16) & 0x8000u;
        int32_t exp = ((f >> 23) & 0xFF) - 127 + 15;
        uint32_t mant = f & 0x007FFFFFu;

        if (exp <= 0)
        {
            if (exp < -10) return static_cast<uint16_t>(sign);
            mant = (mant | 0x00800000u) >> (1 - exp);
            return static_cast<uint16_t>(sign | ((mant + 0x00001000u) >> 13));
        }
        if (exp >= 31)
        {
            return static_cast<uint16_t>(sign | 0x7BFFu);
        }
        return static_cast<uint16_t>(sign | (exp << 10) | ((mant + 0x00001000u) >> 13));
    }

    inline size_t AlignUp(size_t val, size_t align)
    {
        return (val + align - 1) & ~(align - 1);
    }

    // ---------- Push Constants (must match NeuralCoopVecInfer.slang) ----------
    struct InferPushConstants
    {
        uint32_t width;
        uint32_t height;
        uint32_t matOffset0;
        uint32_t biasOffset0;
        uint32_t matOffset1;
        uint32_t biasOffset1;
        uint32_t matOffset2;
        uint32_t biasOffset2;
        float globalExposure;
    };

    struct DispatchParams
    {
        void* gbufLat0Native;
        void* gbufLat1Native;
        void* gbufDirNative;
        void* gbufLightNative;
        void* gbufEnvSHNative;
        void* outputTexNative;
        uint32_t width;
        uint32_t height;
        float globalExposure;
    };

    struct ImageViewKey
    {
        VkImage image;
        VkFormat format;
        bool operator==(const ImageViewKey& o) const { return image == o.image && format == o.format; }
    };

    struct ImageViewKeyHash
    {
        size_t operator()(const ImageViewKey& k) const
        {
            return std::hash<uint64_t>()(reinterpret_cast<uint64_t>(k.image)) ^ (std::hash<uint32_t>()(static_cast<uint32_t>(k.format)) << 1);
        }
    };

    // ---------- Plugin Global State ----------
    IUnityInterfaces* g_UnityInterfaces = nullptr;
    IUnityGraphics* g_Graphics = nullptr;
    IUnityGraphicsVulkan* g_Vulkan = nullptr;

    PFN_vkGetInstanceProcAddr g_OrigGetInstanceProcAddr = nullptr;
    PFN_vkCreateDevice g_OrigCreateDevice = nullptr;
    PFN_vkConvertCooperativeVectorMatrixNV g_ConvertCoopVecMatrixNV = nullptr;

    bool g_InterceptInstalled = false;
    bool g_CoopVecDeviceActive = false;
    std::string g_LastStatus = "Uninitialized (not yet loaded as preload Vulkan plugin)";

    // Vulkan compute pipeline resources
    VkDevice g_Device = VK_NULL_HANDLE;
    VkPhysicalDevice g_PhysicalDevice = VK_NULL_HANDLE;
    VkDescriptorSetLayout g_DescSetLayout = VK_NULL_HANDLE;
    VkPipelineLayout g_PipelineLayout = VK_NULL_HANDLE;
    VkPipeline g_ComputePipeline = VK_NULL_HANDLE;

    // Ring buffer of descriptor sets so we never update a descriptor set in-flight
    static constexpr uint32_t kDescSetRingSize = 8;
    VkDescriptorPool g_DescPool = VK_NULL_HANDLE;
    VkDescriptorSet g_DescSets[kDescSetRingSize]{};
    uint32_t g_DescSetCursor = 0;

    // Cached VkImageViews for Unity textures
    std::unordered_map<ImageViewKey, VkImageView, ImageViewKeyHash> g_ImageViewCache;

    // Optimal weight buffer on GPU
    VkBuffer g_WeightBuffer = VK_NULL_HANDLE;
    VkDeviceMemory g_WeightMemory = VK_NULL_HANDLE;
    size_t g_WeightBufferSize = 0;
    InferPushConstants g_WeightOffsets = {};
    bool g_WeightsUploaded = false;
    uint64_t g_DispatchCount = 0;

    std::mutex g_Mutex;
    DispatchParams g_PendingDispatch = {};

    uint32_t FindMemoryType(uint32_t typeFilter, VkMemoryPropertyFlags props)
    {
        VkPhysicalDeviceMemoryProperties memProps{};
        vkGetPhysicalDeviceMemoryProperties(g_PhysicalDevice, &memProps);
        for (uint32_t i = 0; i < memProps.memoryTypeCount; ++i)
        {
            if ((typeFilter & (1u << i)) && (memProps.memoryTypes[i].propertyFlags & props) == props)
                return i;
        }
        return UINT32_MAX;
    }

    VkImageView GetOrCreateImageView(const UnityVulkanImage& img)
    {
        ImageViewKey key{ img.image, img.format };
        auto it = g_ImageViewCache.find(key);
        if (it != g_ImageViewCache.end())
            return it->second;

        VkImageViewCreateInfo vi{};
        vi.sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO;
        vi.image = img.image;
        vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
        vi.format = img.format;
        vi.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        vi.subresourceRange.baseMipLevel = 0;
        vi.subresourceRange.levelCount = 1;
        vi.subresourceRange.baseArrayLayer = 0;
        vi.subresourceRange.layerCount = 1;

        VkImageView view = VK_NULL_HANDLE;
        if (vkCreateImageView(g_Device, &vi, nullptr, &view) == VK_SUCCESS)
        {
            g_ImageViewCache.emplace(key, view);
        }
        return view;
    }

    // ---------- Vulkan Initialization Interception ----------
    bool PhysicalDeviceSupportsExtension(VkPhysicalDevice physDev, const char* extName)
    {
        uint32_t count = 0;
        if (vkEnumerateDeviceExtensionProperties(physDev, nullptr, &count, nullptr) != VK_SUCCESS || count == 0)
            return false;
        std::vector<VkExtensionProperties> exts(count);
        vkEnumerateDeviceExtensionProperties(physDev, nullptr, &count, exts.data());
        for (const auto& e : exts)
        {
            if (std::strcmp(e.extensionName, extName) == 0)
                return true;
        }
        return false;
    }

    VKAPI_ATTR VkResult VKAPI_CALL HookedCreateDevice(
        VkPhysicalDevice physicalDevice,
        const VkDeviceCreateInfo* pCreateInfo,
        const VkAllocationCallbacks* pAllocator,
        VkDevice* pDevice)
    {
        if (!g_OrigCreateDevice)
            return VK_ERROR_INITIALIZATION_FAILED;

        if (!PhysicalDeviceSupportsExtension(physicalDevice, VK_NV_COOPERATIVE_VECTOR_EXTENSION_NAME))
        {
            g_LastStatus = "GPU/Driver does not expose VK_NV_cooperative_vector";
            return g_OrigCreateDevice(physicalDevice, pCreateInfo, pAllocator, pDevice);
        }

        std::vector<const char*> exts;
        if (pCreateInfo->ppEnabledExtensionNames && pCreateInfo->enabledExtensionCount > 0)
        {
            exts.assign(pCreateInfo->ppEnabledExtensionNames,
                        pCreateInfo->ppEnabledExtensionNames + pCreateInfo->enabledExtensionCount);
        }

        auto addExtIfMissing = [&](const char* name) {
            if (!PhysicalDeviceSupportsExtension(physicalDevice, name)) return;
            for (const char* e : exts)
                if (std::strcmp(e, name) == 0) return;
            exts.push_back(name);
        };

        addExtIfMissing(VK_NV_COOPERATIVE_VECTOR_EXTENSION_NAME);
        addExtIfMissing(VK_KHR_SHADER_FLOAT16_INT8_EXTENSION_NAME);
        addExtIfMissing(VK_KHR_VULKAN_MEMORY_MODEL_EXTENSION_NAME);
        addExtIfMissing(VK_EXT_SHADER_REPLICATED_COMPOSITES_EXTENSION_NAME);

        auto hasStructInChain = [](const void* pNext, VkStructureType sType) -> bool {
            const VkBaseInStructure* cur = reinterpret_cast<const VkBaseInStructure*>(pNext);
            while (cur)
            {
                if (cur->sType == sType) return true;
                cur = cur->pNext;
            }
            return false;
        };

        void* nextHead = const_cast<void*>(pCreateInfo->pNext);

        VkPhysicalDeviceCooperativeVectorFeaturesNV coopVecFeat{};
        coopVecFeat.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_COOPERATIVE_VECTOR_FEATURES_NV;
        coopVecFeat.pNext = nextHead;
        coopVecFeat.cooperativeVector = VK_TRUE;
        coopVecFeat.cooperativeVectorTraining = VK_FALSE;
        nextHead = &coopVecFeat;

        VkPhysicalDeviceShaderReplicatedCompositesFeaturesEXT repCompFeat{};
        if (!hasStructInChain(pCreateInfo->pNext, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_REPLICATED_COMPOSITES_FEATURES_EXT))
        {
            repCompFeat.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_REPLICATED_COMPOSITES_FEATURES_EXT;
            repCompFeat.pNext = nextHead;
            repCompFeat.shaderReplicatedComposites = VK_TRUE;
            nextHead = &repCompFeat;
        }

        VkPhysicalDeviceShaderFloat16Int8Features f16Feat{};
        VkPhysicalDeviceVulkanMemoryModelFeatures vmmFeat{};
        const bool hasVk12 = hasStructInChain(pCreateInfo->pNext, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES);
        if (!hasVk12)
        {
            if (!hasStructInChain(pCreateInfo->pNext, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES))
            {
                f16Feat.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_SHADER_FLOAT16_INT8_FEATURES;
                f16Feat.pNext = nextHead;
                f16Feat.shaderFloat16 = VK_TRUE;
                nextHead = &f16Feat;
            }
            if (!hasStructInChain(pCreateInfo->pNext, VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_MEMORY_MODEL_FEATURES))
            {
                vmmFeat.sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_MEMORY_MODEL_FEATURES;
                vmmFeat.pNext = nextHead;
                vmmFeat.vulkanMemoryModel = VK_TRUE;
                vmmFeat.vulkanMemoryModelDeviceScope = VK_TRUE;
                nextHead = &vmmFeat;
            }
        }

        VkDeviceCreateInfo modifiedInfo = *pCreateInfo;
        modifiedInfo.pNext = nextHead;
        modifiedInfo.enabledExtensionCount = static_cast<uint32_t>(exts.size());
        modifiedInfo.ppEnabledExtensionNames = exts.data();

        VkResult res = g_OrigCreateDevice(physicalDevice, &modifiedInfo, pAllocator, pDevice);
        if (res == VK_SUCCESS)
        {
            g_CoopVecDeviceActive = true;
            g_LastStatus = "VK_NV_cooperative_vector successfully enabled on Unity VkDevice!";
            return res;
        }

        g_LastStatus = "Failed to chain VK_NV_cooperative_vector; fell back to standard VkDevice";
        return g_OrigCreateDevice(physicalDevice, pCreateInfo, pAllocator, pDevice);
    }

    VKAPI_ATTR PFN_vkVoidFunction VKAPI_CALL HookedGetInstanceProcAddr(VkInstance instance, const char* name)
    {
        if (name && std::strcmp(name, "vkCreateDevice") == 0)
        {
            g_OrigCreateDevice = reinterpret_cast<PFN_vkCreateDevice>(g_OrigGetInstanceProcAddr(instance, name));
            return reinterpret_cast<PFN_vkVoidFunction>(&HookedCreateDevice);
        }
        return g_OrigGetInstanceProcAddr ? g_OrigGetInstanceProcAddr(instance, name) : nullptr;
    }

    PFN_vkGetInstanceProcAddr UNITY_INTERFACE_API InterceptVulkanInit(PFN_vkGetInstanceProcAddr getInstanceProcAddr, void* /*userdata*/)
    {
        g_OrigGetInstanceProcAddr = getInstanceProcAddr;
        return &HookedGetInstanceProcAddr;
    }

    // ---------- Pipeline Setup ----------
    void DestroyPipelineResources()
    {
        if (g_Device == VK_NULL_HANDLE) return;
        vkDeviceWaitIdle(g_Device);

        for (auto& kv : g_ImageViewCache)
            if (kv.second) vkDestroyImageView(g_Device, kv.second, nullptr);
        g_ImageViewCache.clear();

        if (g_WeightBuffer) { vkDestroyBuffer(g_Device, g_WeightBuffer, nullptr); g_WeightBuffer = VK_NULL_HANDLE; }
        if (g_WeightMemory) { vkFreeMemory(g_Device, g_WeightMemory, nullptr); g_WeightMemory = VK_NULL_HANDLE; }
        if (g_DescPool) { vkDestroyDescriptorPool(g_Device, g_DescPool, nullptr); g_DescPool = VK_NULL_HANDLE; }
        if (g_ComputePipeline) { vkDestroyPipeline(g_Device, g_ComputePipeline, nullptr); g_ComputePipeline = VK_NULL_HANDLE; }
        if (g_PipelineLayout) { vkDestroyPipelineLayout(g_Device, g_PipelineLayout, nullptr); g_PipelineLayout = VK_NULL_HANDLE; }
        if (g_DescSetLayout) { vkDestroyDescriptorSetLayout(g_Device, g_DescSetLayout, nullptr); g_DescSetLayout = VK_NULL_HANDLE; }

        std::memset(g_DescSets, 0, sizeof(g_DescSets));
        g_WeightsUploaded = false;
    }

    bool InitializePipeline()
    {
        if (!g_Vulkan) return false;
        UnityVulkanInstance inst = g_Vulkan->Instance();
        g_Device = inst.device;
        g_PhysicalDevice = inst.physicalDevice;

        if (!g_Device || !g_PhysicalDevice)
            return false;

        g_ConvertCoopVecMatrixNV = reinterpret_cast<PFN_vkConvertCooperativeVectorMatrixNV>(
            vkGetDeviceProcAddr(g_Device, "vkConvertCooperativeVectorMatrixNV"));

        if (!g_CoopVecDeviceActive || !g_ConvertCoopVecMatrixNV)
        {
            if (g_LastStatus.find("Uninitialized") != std::string::npos)
                g_LastStatus = "Plugin loaded after Vulkan device creation. Restart Unity Editor so Preload hook injects VK_NV_cooperative_vector.";
            return false;
        }

        // Bindings:
        // 0..4: SAMPLED_IMAGE (_GBufferLat0, _GBufferLat1, _GBufferDir, _GBufferLight, _GBufferEnvSH)
        // 5:    STORAGE_IMAGE (_OutputTex)
        // 6:    STORAGE_BUFFER (_OptimalWeights)
        VkDescriptorSetLayoutBinding bindings[7]{};
        for (uint32_t i = 0; i < 5; ++i)
        {
            bindings[i].binding = i;
            bindings[i].descriptorType = VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE;
            bindings[i].descriptorCount = 1;
            bindings[i].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
        }
        bindings[5].binding = 5;
        bindings[5].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
        bindings[5].descriptorCount = 1;
        bindings[5].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;

        bindings[6].binding = 6;
        bindings[6].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
        bindings[6].descriptorCount = 1;
        bindings[6].stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;

        VkDescriptorSetLayoutCreateInfo dslInfo{};
        dslInfo.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO;
        dslInfo.bindingCount = 7;
        dslInfo.pBindings = bindings;
        if (vkCreateDescriptorSetLayout(g_Device, &dslInfo, nullptr, &g_DescSetLayout) != VK_SUCCESS)
            return false;

        VkPushConstantRange pcRange{};
        pcRange.stageFlags = VK_SHADER_STAGE_COMPUTE_BIT;
        pcRange.offset = 0;
        pcRange.size = sizeof(InferPushConstants);

        VkPipelineLayoutCreateInfo plInfo{};
        plInfo.sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO;
        plInfo.setLayoutCount = 1;
        plInfo.pSetLayouts = &g_DescSetLayout;
        plInfo.pushConstantRangeCount = 1;
        plInfo.pPushConstantRanges = &pcRange;
        if (vkCreatePipelineLayout(g_Device, &plInfo, nullptr, &g_PipelineLayout) != VK_SUCCESS)
            return false;

        VkShaderModuleCreateInfo smInfo{};
        smInfo.sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO;
        smInfo.codeSize = sizeof(kNeuralCoopVecInferSpv);
        smInfo.pCode = kNeuralCoopVecInferSpv;

        VkShaderModule shaderModule = VK_NULL_HANDLE;
        if (vkCreateShaderModule(g_Device, &smInfo, nullptr, &shaderModule) != VK_SUCCESS)
        {
            g_LastStatus = "vkCreateShaderModule failed for Cooperative Vector SPIR-V";
            return false;
        }

        VkComputePipelineCreateInfo cpInfo{};
        cpInfo.sType = VK_STRUCTURE_TYPE_COMPUTE_PIPELINE_CREATE_INFO;
        cpInfo.stage.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO;
        cpInfo.stage.stage = VK_SHADER_STAGE_COMPUTE_BIT;
        cpInfo.stage.module = shaderModule;
        cpInfo.stage.pName = "main";
        cpInfo.layout = g_PipelineLayout;

        VkResult pipeRes = vkCreateComputePipelines(g_Device, inst.pipelineCache, 1, &cpInfo, nullptr, &g_ComputePipeline);
        vkDestroyShaderModule(g_Device, shaderModule, nullptr);

        if (pipeRes != VK_SUCCESS)
        {
            g_LastStatus = "vkCreateComputePipelines failed (VkResult=" + std::to_string(static_cast<int>(pipeRes)) + ")";
            return false;
        }

        VkDescriptorPoolSize poolSizes[3]{
            { VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE, 5 * kDescSetRingSize },
            { VK_DESCRIPTOR_TYPE_STORAGE_IMAGE, 1 * kDescSetRingSize },
            { VK_DESCRIPTOR_TYPE_STORAGE_BUFFER, 1 * kDescSetRingSize }
        };
        VkDescriptorPoolCreateInfo dpInfo{};
        dpInfo.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO;
        dpInfo.maxSets = kDescSetRingSize;
        dpInfo.poolSizeCount = 3;
        dpInfo.pPoolSizes = poolSizes;
        if (vkCreateDescriptorPool(g_Device, &dpInfo, nullptr, &g_DescPool) != VK_SUCCESS)
            return false;

        VkDescriptorSetLayout layouts[kDescSetRingSize];
        for (uint32_t i = 0; i < kDescSetRingSize; ++i) layouts[i] = g_DescSetLayout;

        VkDescriptorSetAllocateInfo dsAlloc{};
        dsAlloc.sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO;
        dsAlloc.descriptorPool = g_DescPool;
        dsAlloc.descriptorSetCount = kDescSetRingSize;
        dsAlloc.pSetLayouts = layouts;
        if (vkAllocateDescriptorSets(g_Device, &dsAlloc, g_DescSets) != VK_SUCCESS)
            return false;

        g_LastStatus = "RTX Cooperative Vector Deferred Pipeline Ready (VK_NV_cooperative_vector FP16 Tensor Cores)";
        return true;
    }

    // ---------- Convert & Upload Weights in InferencingOptimal Layout ----------
    bool UploadWeightsInternal(const float* rawWeights1635)
    {
        if (!g_Device || !g_ConvertCoopVecMatrixNV || !rawWeights1635)
            return false;

        std::vector<uint16_t> w0(32 * 16, 0), b0(32, 0);
        std::vector<uint16_t> w1(32 * 32, 0), b1(32, 0);
        std::vector<uint16_t> w2(16 * 32, 0), b2(16, 0);

        for (int r = 0; r < 32; ++r)
        {
            for (int c = 0; c < 14; ++c)
                w0[r * 16 + c] = FloatToHalf(rawWeights1635[r * 14 + c]);
            b0[r] = FloatToHalf(rawWeights1635[448 + r]);
        }
        for (int r = 0; r < 32; ++r)
        {
            for (int c = 0; c < 32; ++c)
                w1[r * 32 + c] = FloatToHalf(rawWeights1635[480 + r * 32 + c]);
            b1[r] = FloatToHalf(rawWeights1635[1504 + r]);
        }
        for (int r = 0; r < 3; ++r)
        {
            for (int c = 0; c < 32; ++c)
                w2[r * 32 + c] = FloatToHalf(rawWeights1635[1536 + r * 32 + c]);
            b2[r] = FloatToHalf(rawWeights1635[1632 + r]);
        }

        auto convertMatrix = [&](const std::vector<uint16_t>& src, uint32_t rows, uint32_t cols, std::vector<uint8_t>& outDst) -> bool {
            VkConvertCooperativeVectorMatrixInfoNV info{};
            info.sType = VK_STRUCTURE_TYPE_CONVERT_COOPERATIVE_VECTOR_MATRIX_INFO_NV;
            info.srcSize = src.size() * sizeof(uint16_t);
            info.srcData.hostAddress = src.data();
            info.srcComponentType = VK_COMPONENT_TYPE_FLOAT16_KHR;
            info.dstComponentType = VK_COMPONENT_TYPE_FLOAT16_KHR;
            info.numRows = rows;
            info.numColumns = cols;
            info.srcLayout = VK_COOPERATIVE_VECTOR_MATRIX_LAYOUT_ROW_MAJOR_NV;
            info.srcStride = cols * sizeof(uint16_t);
            info.dstLayout = VK_COOPERATIVE_VECTOR_MATRIX_LAYOUT_INFERENCING_OPTIMAL_NV;
            info.dstStride = 0;

            size_t dstSize = 0;
            info.pDstSize = &dstSize;
            info.dstData.hostAddress = nullptr;

            if (g_ConvertCoopVecMatrixNV(g_Device, &info) != VK_SUCCESS || dstSize == 0)
                return false;

            outDst.resize(dstSize);
            info.dstData.hostAddress = outDst.data();
            return g_ConvertCoopVecMatrixNV(g_Device, &info) == VK_SUCCESS;
        };

        std::vector<uint8_t> optW0, optW1, optW2;
        if (!convertMatrix(w0, 32, 16, optW0) ||
            !convertMatrix(w1, 32, 32, optW1) ||
            !convertMatrix(w2, 16, 32, optW2))
        {
            g_LastStatus = "vkConvertCooperativeVectorMatrixNV failed";
            return false;
        }

        size_t offset = 0;
        g_WeightOffsets.matOffset0 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + optW0.size(), 64);
        g_WeightOffsets.biasOffset0 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + b0.size() * sizeof(uint16_t), 64);

        g_WeightOffsets.matOffset1 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + optW1.size(), 64);
        g_WeightOffsets.biasOffset1 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + b1.size() * sizeof(uint16_t), 64);

        g_WeightOffsets.matOffset2 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + optW2.size(), 64);
        g_WeightOffsets.biasOffset2 = static_cast<uint32_t>(offset);
        offset = AlignUp(offset + b2.size() * sizeof(uint16_t), 64);

        std::vector<uint8_t> packed(offset, 0);
        std::memcpy(packed.data() + g_WeightOffsets.matOffset0, optW0.data(), optW0.size());
        std::memcpy(packed.data() + g_WeightOffsets.biasOffset0, b0.data(), b0.size() * sizeof(uint16_t));
        std::memcpy(packed.data() + g_WeightOffsets.matOffset1, optW1.data(), optW1.size());
        std::memcpy(packed.data() + g_WeightOffsets.biasOffset1, b1.data(), b1.size() * sizeof(uint16_t));
        std::memcpy(packed.data() + g_WeightOffsets.matOffset2, optW2.data(), optW2.size());
        std::memcpy(packed.data() + g_WeightOffsets.biasOffset2, b2.data(), b2.size() * sizeof(uint16_t));

        // Reuse existing buffer if size matches; otherwise reallocate after waiting idle
        if (g_WeightBuffer && g_WeightBufferSize != packed.size())
        {
            vkDeviceWaitIdle(g_Device);
            vkDestroyBuffer(g_Device, g_WeightBuffer, nullptr);
            vkFreeMemory(g_Device, g_WeightMemory, nullptr);
            g_WeightBuffer = VK_NULL_HANDLE;
            g_WeightMemory = VK_NULL_HANDLE;
        }

        if (!g_WeightBuffer)
        {
            VkBufferCreateInfo bufInfo{};
            bufInfo.sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO;
            bufInfo.size = packed.size();
            bufInfo.usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT;
            bufInfo.sharingMode = VK_SHARING_MODE_EXCLUSIVE;
            if (vkCreateBuffer(g_Device, &bufInfo, nullptr, &g_WeightBuffer) != VK_SUCCESS)
                return false;

            VkMemoryRequirements memReq{};
            vkGetBufferMemoryRequirements(g_Device, g_WeightBuffer, &memReq);

            uint32_t memType = FindMemoryType(memReq.memoryTypeBits,
                VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT);
            if (memType == UINT32_MAX)
                return false;

            VkMemoryAllocateInfo allocInfo{};
            allocInfo.sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO;
            allocInfo.allocationSize = memReq.size;
            allocInfo.memoryTypeIndex = memType;
            if (vkAllocateMemory(g_Device, &allocInfo, nullptr, &g_WeightMemory) != VK_SUCCESS)
                return false;

            vkBindBufferMemory(g_Device, g_WeightBuffer, g_WeightMemory, 0);
            g_WeightBufferSize = packed.size();
        }

        void* mapped = nullptr;
        if (vkMapMemory(g_Device, g_WeightMemory, 0, packed.size(), 0, &mapped) != VK_SUCCESS)
            return false;
        std::memcpy(mapped, packed.data(), packed.size());
        vkUnmapMemory(g_Device, g_WeightMemory);

        g_WeightsUploaded = true;
        return true;
    }

    // ---------- Render Thread Event Callback ----------
    void UNITY_INTERFACE_API OnRenderEvent(int eventID)
    {
        if (eventID != 1 || !g_Vulkan || !g_ComputePipeline || !g_WeightsUploaded)
            return;

        DispatchParams params;
        {
            std::lock_guard<std::mutex> lock(g_Mutex);
            params = g_PendingDispatch;
        }
        if (!params.gbufLat0Native || !params.gbufLat1Native || !params.gbufDirNative ||
            !params.gbufLightNative || !params.gbufEnvSHNative || !params.outputTexNative ||
            params.width == 0 || params.height == 0)
            return;

        g_Vulkan->EnsureOutsideRenderPass();

        UnityVulkanImage imgs[6]{};
        bool ok =
            g_Vulkan->AccessTexture(params.gbufLat0Native, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[0]) &&
            g_Vulkan->AccessTexture(params.gbufLat1Native, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[1]) &&
            g_Vulkan->AccessTexture(params.gbufDirNative, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[2]) &&
            g_Vulkan->AccessTexture(params.gbufLightNative, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[3]) &&
            g_Vulkan->AccessTexture(params.gbufEnvSHNative, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_READ_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[4]) &&
            g_Vulkan->AccessTexture(params.outputTexNative, UnityVulkanWholeImage, VK_IMAGE_LAYOUT_GENERAL,
                VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VK_ACCESS_SHADER_WRITE_BIT, kUnityVulkanResourceAccess_PipelineBarrier, &imgs[5]);

        if (!ok) return;

        UnityVulkanRecordingState rec{};
        if (!g_Vulkan->CommandRecordingState(&rec, kUnityVulkanGraphicsQueueAccess_DontCare) || !rec.commandBuffer)
            return;

        VkImageView views[6]{};
        for (int i = 0; i < 6; ++i)
        {
            views[i] = GetOrCreateImageView(imgs[i]);
            if (!views[i]) return;
        }

        VkDescriptorSet descSet = g_DescSets[g_DescSetCursor];
        g_DescSetCursor = (g_DescSetCursor + 1) % kDescSetRingSize;

        VkDescriptorImageInfo imgInfos[6]{};
        for (int i = 0; i < 5; ++i)
        {
            imgInfos[i].imageView = views[i];
            imgInfos[i].imageLayout = VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL;
        }
        imgInfos[5].imageView = views[5];
        imgInfos[5].imageLayout = VK_IMAGE_LAYOUT_GENERAL;

        VkDescriptorBufferInfo bufInfo{};
        bufInfo.buffer = g_WeightBuffer;
        bufInfo.offset = 0;
        bufInfo.range = g_WeightBufferSize;

        VkWriteDescriptorSet writes[7]{};
        for (uint32_t i = 0; i < 6; ++i)
        {
            writes[i].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
            writes[i].dstSet = descSet;
            writes[i].dstBinding = i;
            writes[i].descriptorCount = 1;
            writes[i].descriptorType = (i < 5) ? VK_DESCRIPTOR_TYPE_SAMPLED_IMAGE : VK_DESCRIPTOR_TYPE_STORAGE_IMAGE;
            writes[i].pImageInfo = &imgInfos[i];
        }
        writes[6].sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET;
        writes[6].dstSet = descSet;
        writes[6].dstBinding = 6;
        writes[6].descriptorCount = 1;
        writes[6].descriptorType = VK_DESCRIPTOR_TYPE_STORAGE_BUFFER;
        writes[6].pBufferInfo = &bufInfo;

        vkUpdateDescriptorSets(g_Device, 7, writes, 0, nullptr);

        InferPushConstants pc = g_WeightOffsets;
        pc.width = params.width;
        pc.height = params.height;
        pc.globalExposure = params.globalExposure;

        vkCmdBindPipeline(rec.commandBuffer, VK_PIPELINE_BIND_POINT_COMPUTE, g_ComputePipeline);
        vkCmdBindDescriptorSets(rec.commandBuffer, VK_PIPELINE_BIND_POINT_COMPUTE, g_PipelineLayout, 0, 1, &descSet, 0, nullptr);
        vkCmdPushConstants(rec.commandBuffer, g_PipelineLayout, VK_SHADER_STAGE_COMPUTE_BIT, 0, sizeof(InferPushConstants), &pc);
        vkCmdDispatch(rec.commandBuffer, (params.width + 7) / 8, (params.height + 7) / 8, 1);

        // Make storage image writes visible to subsequent Unity fragment sampling (composite pass)
        VkImageMemoryBarrier barrier{};
        barrier.sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
        barrier.srcAccessMask = VK_ACCESS_SHADER_WRITE_BIT;
        barrier.dstAccessMask = VK_ACCESS_SHADER_READ_BIT;
        barrier.oldLayout = VK_IMAGE_LAYOUT_GENERAL;
        barrier.newLayout = VK_IMAGE_LAYOUT_GENERAL;
        barrier.srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
        barrier.image = imgs[5].image;
        barrier.subresourceRange.aspectMask = VK_IMAGE_ASPECT_COLOR_BIT;
        barrier.subresourceRange.baseMipLevel = 0;
        barrier.subresourceRange.levelCount = 1;
        barrier.subresourceRange.baseArrayLayer = 0;
        barrier.subresourceRange.layerCount = 1;
        vkCmdPipelineBarrier(
            rec.commandBuffer,
            VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT,
            VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
            0, 0, nullptr, 0, nullptr, 1, &barrier);

        ++g_DispatchCount;
    }

    void UNITY_INTERFACE_API OnGraphicsDeviceEvent(UnityGfxDeviceEventType eventType)
    {
        if (!g_Graphics || g_Graphics->GetRenderer() != kUnityGfxRendererVulkan || !g_Vulkan)
            return;

        if (eventType == kUnityGfxDeviceEventInitialize)
        {
            if (g_Vulkan->ConfigureEvent)
            {
                UnityVulkanPluginEventConfig cfg{};
                cfg.renderPassPrecondition = kUnityVulkanRenderPass_EnsureOutside;
                cfg.graphicsQueueAccess = kUnityVulkanGraphicsQueueAccess_DontCare;
                cfg.flags = kUnityVulkanEventConfigFlag_EnsurePreviousFrameSubmission |
                            kUnityVulkanEventConfigFlag_ModifiesCommandBuffersState;
                g_Vulkan->ConfigureEvent(1, &cfg);
            }
            InitializePipeline();
        }
        else if (eventType == kUnityGfxDeviceEventShutdown)
        {
            DestroyPipelineResources();
        }
    }
}

// ---------- Unity Plugin Entry Points ----------
extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginLoad(IUnityInterfaces* unityInterfaces)
{
    g_UnityInterfaces = unityInterfaces;
    g_Graphics = g_UnityInterfaces ? g_UnityInterfaces->Get<IUnityGraphics>() : nullptr;
    g_Vulkan = g_UnityInterfaces ? g_UnityInterfaces->Get<IUnityGraphicsVulkan>() : nullptr;

    if (g_Vulkan)
    {
        IUnityGraphicsVulkanV2* vulkanV2 = g_UnityInterfaces->Get<IUnityGraphicsVulkanV2>();
        if (vulkanV2 && vulkanV2->AddInterceptInitialization)
        {
            g_InterceptInstalled = vulkanV2->AddInterceptInitialization(&InterceptVulkanInit, nullptr, 0);
        }
        else if (g_Vulkan->InterceptInitialization)
        {
            g_InterceptInstalled = g_Vulkan->InterceptInitialization(&InterceptVulkanInit, nullptr);
        }
    }

    if (g_Graphics)
    {
        g_Graphics->RegisterDeviceEventCallback(OnGraphicsDeviceEvent);
        if (g_Graphics->GetRenderer() == kUnityGfxRendererVulkan && g_Vulkan && g_Vulkan->Instance)
        {
            UnityVulkanInstance inst = g_Vulkan->Instance();
            if (inst.device != VK_NULL_HANDLE)
            {
                OnGraphicsDeviceEvent(kUnityGfxDeviceEventInitialize);
            }
        }
    }
}

extern "C" void UNITY_INTERFACE_EXPORT UNITY_INTERFACE_API UnityPluginUnload()
{
    if (g_Graphics)
        g_Graphics->UnregisterDeviceEventCallback(OnGraphicsDeviceEvent);
    DestroyPipelineResources();
}

// ---------- Managed C# P/Invoke Exports ----------
extern "C"
{
    UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API NeuralCoopVec_IsSupported()
    {
        return (g_CoopVecDeviceActive && g_ComputePipeline != VK_NULL_HANDLE) ? 1 : 0;
    }

    UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API NeuralCoopVec_HasWeights()
    {
        return g_WeightsUploaded ? 1 : 0;
    }

    UNITY_INTERFACE_EXPORT uint64_t UNITY_INTERFACE_API NeuralCoopVec_GetDispatchCount()
    {
        return g_DispatchCount;
    }

    UNITY_INTERFACE_EXPORT const char* UNITY_INTERFACE_API NeuralCoopVec_GetStatus()
    {
        return g_LastStatus.c_str();
    }

    UNITY_INTERFACE_EXPORT int UNITY_INTERFACE_API NeuralCoopVec_UploadWeights(const float* weights1635, int count)
    {
        if (!weights1635 || count < 1635) return 0;
        std::lock_guard<std::mutex> lock(g_Mutex);
        return UploadWeightsInternal(weights1635) ? 1 : 0;
    }

    UNITY_INTERFACE_EXPORT void UNITY_INTERFACE_API NeuralCoopVec_SetDispatchParams(
        void* gbufLat0,
        void* gbufLat1,
        void* gbufDir,
        void* gbufLight,
        void* gbufEnvSH,
        void* outputTex,
        uint32_t width,
        uint32_t height,
        float globalExposure)
    {
        std::lock_guard<std::mutex> lock(g_Mutex);
        g_PendingDispatch.gbufLat0Native = gbufLat0;
        g_PendingDispatch.gbufLat1Native = gbufLat1;
        g_PendingDispatch.gbufDirNative = gbufDir;
        g_PendingDispatch.gbufLightNative = gbufLight;
        g_PendingDispatch.gbufEnvSHNative = gbufEnvSH;
        g_PendingDispatch.outputTexNative = outputTex;
        g_PendingDispatch.width = width;
        g_PendingDispatch.height = height;
        g_PendingDispatch.globalExposure = globalExposure;
    }

    UNITY_INTERFACE_EXPORT UnityRenderingEvent UNITY_INTERFACE_API NeuralCoopVec_GetRenderEventFunc()
    {
        return OnRenderEvent;
    }
}
