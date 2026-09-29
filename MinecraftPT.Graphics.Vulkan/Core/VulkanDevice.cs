using System.Runtime.InteropServices;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.GLFW;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

#if DEBUG
using Silk.NET.Vulkan.Extensions.EXT;
#endif

namespace MinecraftPT.Graphics.Vulkan.Core;

public unsafe class VulkanDevice : IDisposable
{
    public readonly Vk Vk;

    public KhrSurface KhrSurface = null!;
    public readonly KhrSwapchain KhrSwapchain;

    public KhrAccelerationStructure KhrAccelerationStructure;
    public KhrRayTracingPipeline? KhrRayTracingPipeline;
    public KhrDeferredHostOperations KhrDeferredHostOperations;
    public Silk.NET.Vulkan.Extensions.EXT.ExtOpacityMicromap? ExtOpacityMicromap;
    public bool IsOpacityMicromapSupported => ExtOpacityMicromap != null;
    public Silk.NET.Vulkan.Extensions.EXT.ExtHdrMetadata? ExtHdrMetadata;
    public bool IsHdrMetadataSupported => ExtHdrMetadata != null;
    public bool IsRayTracingInvocationReorderSupported { get; private set; }
    public bool IsLowLatency2Supported { get; private set; }

#if DEBUG
    public ExtDebugUtils? ExtDebugUtils;
    private DebugUtilsMessengerEXT _debugMessenger;
    private readonly string[] _validationLayers = ["VK_LAYER_KHRONOS_validation"];
#endif

    // Метки проходов для Nsight (VK_EXT_debug_utils): включаются настройкой Debug.Profile (или в DEBUG).
    private readonly bool ProfileLabelsRequested;
    private Silk.NET.Vulkan.Extensions.EXT.ExtDebugUtils? _labelExt;
    private readonly Dictionary<string, nint> _labelNames = [];

    /// <summary>Открывает именованный диапазон на командном буфере (виден в Nsight как GPU-диапазон). Без Debug.Profile в settings.json — no-op.</summary>
    public void BeginLabel(CommandBuffer cmd, string name)
    {
        if (_labelExt == null) return;
        if (!_labelNames.TryGetValue(name, out nint pName))
            _labelNames[name] = pName = SilkMarshal.StringToPtr(name);

        DebugUtilsLabelEXT label = new() { SType = StructureType.DebugUtilsLabelExt, PLabelName = (byte*)pName };
        _labelExt.CmdBeginDebugUtilsLabel(cmd, in label);
    }

    public void EndLabel(CommandBuffer cmd) => _labelExt?.CmdEndDebugUtilsLabel(cmd);

    /// <summary>Присваивает объекту Vulkan имя для сообщений валидации и Nsight (только в DEBUG).</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    public void NameObject(ObjectType type, ulong handle, string name)
    {
#if DEBUG
        if (ExtDebugUtils == null || Device.Handle == 0) return;
        var pName = SilkMarshal.StringToPtr(name);
        try
        {
            DebugUtilsObjectNameInfoEXT info = new() { SType = StructureType.DebugUtilsObjectNameInfoExt, ObjectType = type, ObjectHandle = handle, PObjectName = (byte*)pName };
            ExtDebugUtils.SetDebugUtilsObjectName(Device, in info);
        }
        finally { SilkMarshal.Free(pName); }
#endif
    }

    public Instance Instance;
    public PhysicalDevice PhysicalDevice;
    public Device Device;
    public Queue GraphicsQueue;
    public Queue PresentQueue;
    public Queue TransferQueue;
    public Queue ComputeQueue;
    public SurfaceKHR Surface;

    public CommandPool TransferCommandPool;

    public uint GraphicsFamilyIndex;
    public uint PresentFamilyIndex;
    public uint TransferFamilyIndex;
    public uint ComputeFamilyIndex;

    /// <summary>Различные семейства graphics/transfer/compute — для ресурсов в режиме SharingMode.Concurrent.</summary>
    public uint[] SharedQueueFamilies { get; private set; } = [];

    public Lock QueueLock = new();
    public Lock TransferQueueLock = new();
    public Lock ComputeQueueLock = new();

    private readonly ILogger<VulkanDevice> _logger;

    public VulkanDevice(void* windowHandle, ILogger<VulkanDevice>? logger = null, bool enableDebugLabels = false)
    {
        ProfileLabelsRequested = enableDebugLabels;
        _logger = logger ?? NullLogger<VulkanDevice>.Instance;
        Vk = Vk.GetApi();
        CreateInstance();
        SetupDebugMessenger();
        if (ProfileLabelsRequested)
            Vk.TryGetInstanceExtension(Instance, out _labelExt);
        CreateSurface(windowHandle);

        PickPhysicalDevice();
        SharedQueueFamilies = new[] { GraphicsFamilyIndex, TransferFamilyIndex, ComputeFamilyIndex }.Distinct().ToArray();
        CreateLogicalDevice();

        if (!Vk.TryGetDeviceExtension(Instance, Device, out KhrSwapchain)) throw new Exception("Vulkan KHR_swapchain extension not found.");
        if (!Vk.TryGetDeviceExtension(Instance, Device, out KhrAccelerationStructure)) throw new Exception("VK_KHR_acceleration_structure not found.");
        Vk.TryGetDeviceExtension(Instance, Device, out KhrRayTracingPipeline);
        if (!Vk.TryGetDeviceExtension(Instance, Device, out KhrDeferredHostOperations)) throw new Exception("VK_KHR_deferred_host_operations not found.");
        Vk.TryGetDeviceExtension(Instance, Device, out ExtOpacityMicromap);
        Vk.TryGetDeviceExtension(Instance, Device, out ExtHdrMetadata);
    }

    private void CreateInstance()
    {
#if DEBUG
        if (!CheckValidationLayerSupport())
            throw new Exception("Validation layers requested, but not available!");
#endif

        fixed (byte* pAppName = "MinecraftPT\0"u8, pEngineName = "MinecraftPT Engine\0"u8)
        {
            ApplicationInfo appInfo = new()
            {
                SType = StructureType.ApplicationInfo,
                PApplicationName = pAppName,
                ApplicationVersion = new Version32(1, 0, 0),
                PEngineName = pEngineName,
                EngineVersion = new Version32(1, 0, 0),
                ApiVersion = new Version32(1, 3, 0)
            };

            var glfw = Glfw.GetApi();
            byte** glfwExtensions = glfw.GetRequiredInstanceExtensions(out uint glfwExtensionCount);

            var extensions = new List<string>();

            for (int i = 0; i < glfwExtensionCount; i++)
                extensions.Add(Marshal.PtrToStringAnsi((IntPtr)glfwExtensions[i])!);

#if DEBUG
            extensions.Add(ExtDebugUtils.ExtensionName);
#else
            if (ProfileLabelsRequested)
                extensions.Add("VK_EXT_debug_utils");
#endif

            // Extensions required by Streamline/NGX
            extensions.Add("VK_KHR_get_physical_device_properties2");
            extensions.Add("VK_KHR_external_memory_capabilities");
            extensions.Add("VK_KHR_external_semaphore_capabilities");

            // Extension for HDR scRGB surface colorspace support
            extensions.Add("VK_EXT_swapchain_colorspace");

            var pExtensions = SilkMarshal.StringArrayToPtr([.. extensions]);

            InstanceCreateInfo createInfo = new()
            {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &appInfo,
                EnabledExtensionCount = (uint)extensions.Count,
                PpEnabledExtensionNames = (byte**)pExtensions,
            };

#if DEBUG
            var pValidationLayers = SilkMarshal.StringArrayToPtr(_validationLayers);
            createInfo.EnabledLayerCount = (uint)_validationLayers.Length;
            createInfo.PpEnabledLayerNames = (byte**)pValidationLayers;

            DebugUtilsMessengerCreateInfoEXT debugCreateInfo = new();
            PopulateDebugMessengerCreateInfo(ref debugCreateInfo);
            createInfo.PNext = &debugCreateInfo;
#else
            createInfo.EnabledLayerCount = 0;
            createInfo.PNext = null;
#endif

            if (Vk.CreateInstance(in createInfo, null, out Instance) != Result.Success)
                throw new Exception("Failed to create Vulkan Instance!");

            SilkMarshal.Free(pExtensions);
#if DEBUG
            SilkMarshal.Free((nint)pValidationLayers);
#endif
        }

        if (!Vk.TryGetInstanceExtension(Instance, out KhrSurface))
            throw new Exception("Vulkan KHR_surface extension not found.");
    }

#if DEBUG
    private bool CheckValidationLayerSupport()
    {
        uint layerCount = 0;
        Vk.EnumerateInstanceLayerProperties(ref layerCount, null);
        var availableLayers = new LayerProperties[layerCount];
        Vk.EnumerateInstanceLayerProperties(ref layerCount, ref availableLayers[0]);

        foreach (var layerName in _validationLayers)
        {
            bool layerFound = false;

            foreach (var layerProperties in availableLayers)
            {
                var name = Marshal.PtrToStringAnsi((IntPtr)layerProperties.LayerName);

                if (name == layerName)
                {
                    layerFound = true;
                    break;
                }
            }
            if (!layerFound) return false;
        }
        return true;
    }

    private void PopulateDebugMessengerCreateInfo(ref DebugUtilsMessengerCreateInfoEXT createInfo)
    {
        createInfo.SType = StructureType.DebugUtilsMessengerCreateInfoExt;
        createInfo.MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.VerboseBitExt |
                                     DebugUtilsMessageSeverityFlagsEXT.WarningBitExt |
                                     DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt;
        createInfo.MessageType = DebugUtilsMessageTypeFlagsEXT.GeneralBitExt |
                                 DebugUtilsMessageTypeFlagsEXT.ValidationBitExt |
                                 DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt;
        createInfo.PfnUserCallback = (PfnDebugUtilsMessengerCallbackEXT)DebugCallback;
    }

    private void SetupDebugMessenger()
    {
        if (!Vk.TryGetInstanceExtension(Instance, out ExtDebugUtils)) return;

        DebugUtilsMessengerCreateInfoEXT createInfo = new();
        PopulateDebugMessengerCreateInfo(ref createInfo);

        if (ExtDebugUtils!.CreateDebugUtilsMessenger(Instance, in createInfo, null, out _debugMessenger) != Result.Success)
            throw new Exception("Failed to set up debug messenger!");
    }

    private uint DebugCallback(DebugUtilsMessageSeverityFlagsEXT messageSeverity, DebugUtilsMessageTypeFlagsEXT messageTypes, DebugUtilsMessengerCallbackDataEXT* pCallbackData, void* pUserData)
    {
        try
        {
            string message = Marshal.PtrToStringAnsi((IntPtr)pCallbackData->PMessage) ?? "Unknown Vulkan Error";

            var level = messageSeverity switch
            {
                >= DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt => LogLevel.Error,
                >= DebugUtilsMessageSeverityFlagsEXT.WarningBitExt => LogLevel.Warning,
                >= DebugUtilsMessageSeverityFlagsEXT.InfoBitExt => LogLevel.Debug,
                _ => LogLevel.Trace
            };
            _logger.Log(level, "[Vulkan] {ValidationMessage}", message);
        }
        catch
        {
            // Исключение не должно уйти через нативный колбэк драйвера
        }

        return Vk.False;
    }
#else
    private static void SetupDebugMessenger() { }
#endif

    private void CreateSurface(void* windowHandle)
    {
        var glfw = Glfw.GetApi();

        VkNonDispatchableHandle surfaceHandle;
        if (glfw.CreateWindowSurface(new VkHandle(Instance.Handle), (WindowHandle*)windowHandle, null, &surfaceHandle) != (int)Result.Success)
            throw new Exception("Failed to create window surface!");

        Surface = new SurfaceKHR(surfaceHandle.Handle);
    }

    private static readonly string[] RequiredDeviceExtensions =
    [
        KhrSwapchain.ExtensionName,
        KhrAccelerationStructure.ExtensionName,
        KhrDeferredHostOperations.ExtensionName,
        "VK_KHR_ray_query"
    ];

    private void PickPhysicalDevice()
    {
        uint deviceCount = 0;
        Vk.EnumeratePhysicalDevices(Instance, ref deviceCount, null);
        if (deviceCount == 0) throw new NotSupportedException("No Vulkan-capable GPU found.");
        var devices = new PhysicalDevice[deviceCount];
        Vk.EnumeratePhysicalDevices(Instance, ref deviceCount, ref devices[0]);

        PhysicalDevice bestDevice = default;
        int bestScore = -1;
        QueueFamilies bestFamilies = default;
        var rejections = new List<string>();

        foreach (var device in devices)
        {
            Vk.GetPhysicalDeviceProperties(device, out var props);
            string name = SilkMarshal.PtrToString((nint)props.DeviceName) ?? "Unknown GPU";

            if (!TryFindQueueFamilies(device, out var families))
            {
                rejections.Add($"{name}: no graphics/present queue");
                continue;
            }

            string? missing = GetMissingRequirement(device, props.ApiVersion);
            if (missing != null)
            {
                rejections.Add($"{name}: {missing}");
                continue;
            }

            int score = props.DeviceType switch
            {
                PhysicalDeviceType.DiscreteGpu => 1000,
                PhysicalDeviceType.IntegratedGpu => 100,
                PhysicalDeviceType.VirtualGpu => 50,
                _ => 10
            };
            if (score > bestScore)
            {
                bestScore = score;
                bestDevice = device;
                bestFamilies = families;
            }
        }

        if (bestScore < 0)
            throw new NotSupportedException("No GPU supports the required Vulkan 1.3 ray query feature set:" + System.Environment.NewLine + string.Join(System.Environment.NewLine, rejections));

        PhysicalDevice = bestDevice;
        GraphicsFamilyIndex = bestFamilies.Graphics;
        PresentFamilyIndex = bestFamilies.Present;
        ComputeFamilyIndex = bestFamilies.Compute;
        TransferFamilyIndex = bestFamilies.Transfer;
    }

    private readonly record struct QueueFamilies(uint Graphics, uint Present, uint Compute, uint Transfer);

    private bool TryFindQueueFamilies(PhysicalDevice device, out QueueFamilies families)
    {
        uint queueFamilyCount = 0;
        Vk.GetPhysicalDeviceQueueFamilyProperties(device, ref queueFamilyCount, null);
        var queueFamilies = new QueueFamilyProperties[queueFamilyCount];
        Vk.GetPhysicalDeviceQueueFamilyProperties(device, ref queueFamilyCount, out queueFamilies[0]);

        uint? graphicsFamily = null;
        uint? presentFamily = null;
        uint? transferFamily = null;
        uint? computeFamily = null;

        for (uint i = 0; i < queueFamilyCount; i++)
        {
            var flags = queueFamilies[i].QueueFlags;
            KhrSurface.GetPhysicalDeviceSurfaceSupport(device, i, Surface, out var presentSupport);

            // Предпочитаем семейство, которое умеет и графику, и present
            if (flags.HasFlag(QueueFlags.GraphicsBit) && (graphicsFamily == null || (presentSupport && presentFamily != graphicsFamily)))
            {
                graphicsFamily = i;
                if (presentSupport) presentFamily = i;
            }

            if (presentSupport) presentFamily ??= i;

            if (flags.HasFlag(QueueFlags.ComputeBit) && !flags.HasFlag(QueueFlags.GraphicsBit))
                computeFamily ??= i;

            if (flags.HasFlag(QueueFlags.TransferBit) && !flags.HasFlag(QueueFlags.GraphicsBit) && !flags.HasFlag(QueueFlags.ComputeBit))
                transferFamily ??= i;
        }

        families = default;
        if (!graphicsFamily.HasValue || !presentFamily.HasValue) return false;

        families = new QueueFamilies(graphicsFamily.Value, presentFamily.Value, computeFamily ?? graphicsFamily.Value, transferFamily ?? computeFamily ?? graphicsFamily.Value);
        return true;
    }

    private HashSet<string> GetSupportedExtensions(PhysicalDevice device)
    {
        uint extensionCount = 0;
        Vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &extensionCount, null);
        var availableExtensions = new ExtensionProperties[extensionCount];
        var supportedExtensions = new HashSet<string>();
        fixed (ExtensionProperties* pExtensions = availableExtensions)
        {
            Vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &extensionCount, pExtensions);
            for (int e = 0; e < extensionCount; e++)
                supportedExtensions.Add(Marshal.PtrToStringAnsi((IntPtr)pExtensions[e].ExtensionName)!);
        }
        return supportedExtensions;
    }

    /// <summary>Возвращает описание первого неподдерживаемого требования или null, если устройство подходит.</summary>
    private string? GetMissingRequirement(PhysicalDevice device, uint apiVersion)
    {
        if (apiVersion < Vk.Version13) return "Vulkan 1.3 is not supported";

        var extensions = GetSupportedExtensions(device);
        foreach (var ext in RequiredDeviceExtensions)
            if (!extensions.Contains(ext)) return $"missing {ext}";

        PhysicalDeviceRayQueryFeaturesKHR rq = new() { SType = StructureType.PhysicalDeviceRayQueryFeaturesKhr };
        PhysicalDeviceAccelerationStructureFeaturesKHR accel = new() { SType = StructureType.PhysicalDeviceAccelerationStructureFeaturesKhr, PNext = &rq };
        PhysicalDeviceVulkan13Features v13 = new() { SType = StructureType.PhysicalDeviceVulkan13Features, PNext = &accel };
        PhysicalDeviceVulkan12Features v12 = new() { SType = StructureType.PhysicalDeviceVulkan12Features, PNext = &v13 };
        PhysicalDeviceVulkan11Features v11 = new() { SType = StructureType.PhysicalDeviceVulkan11Features, PNext = &v12 };
        PhysicalDeviceFeatures2 features = new() { SType = StructureType.PhysicalDeviceFeatures2, PNext = &v11 };
        Vk.GetPhysicalDeviceFeatures2(device, &features);

        if (!rq.RayQuery) return "rayQuery is not supported";
        if (!accel.AccelerationStructure) return "accelerationStructure is not supported";
        if (!v13.Synchronization2) return "synchronization2 is not supported";
        if (!v12.BufferDeviceAddress || !v12.TimelineSemaphore || !v12.ShaderFloat16) return "bufferDeviceAddress/timelineSemaphore/shaderFloat16 is not supported";
        if (!v11.StorageBuffer16BitAccess || !v11.UniformAndStorageBuffer16BitAccess) return "16-bit storage access is not supported";
        if (!features.Features.ShaderInt64 || !features.Features.ShaderInt16) return "shaderInt64/shaderInt16 is not supported";
        // Tonemap пишет прямо в swapchain-изображение, формат которого выбирается в рантайме
        if (!features.Features.ShaderStorageImageWriteWithoutFormat) return "shaderStorageImageWriteWithoutFormat is not supported";
        return null;
    }

    private void CreateLogicalDevice()
    {
        uint queueFamilyPropCount = 0;
        Vk.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, ref queueFamilyPropCount, null);
        var queueFamilyProps = new QueueFamilyProperties[queueFamilyPropCount];
        Vk.GetPhysicalDeviceQueueFamilyProperties(PhysicalDevice, ref queueFamilyPropCount, out queueFamilyProps[0]);

        var familyQueueAlloc = new Dictionary<uint, uint>();
        uint GetNextQueueIndex(uint familyIndex)
        {
            familyQueueAlloc.TryGetValue(familyIndex, out uint currentAllocated);
            uint maxQueues = queueFamilyProps[familyIndex].QueueCount;
            if (currentAllocated < maxQueues)
            {
                familyQueueAlloc[familyIndex] = currentAllocated + 1;
                return currentAllocated;
            }
            return 0;
        }

        uint graphicsQueueIndex = GetNextQueueIndex(GraphicsFamilyIndex);
        uint presentQueueIndex = (PresentFamilyIndex == GraphicsFamilyIndex)
            ? graphicsQueueIndex
            : GetNextQueueIndex(PresentFamilyIndex);
        uint computeQueueIndex = GetNextQueueIndex(ComputeFamilyIndex);
        uint transferQueueIndex = GetNextQueueIndex(TransferFamilyIndex);

        var queueCreateInfos = new DeviceQueueCreateInfo[familyQueueAlloc.Count];
        float* pPriorities = stackalloc float[32];
        for (int p = 0; p < 32; p++) pPriorities[p] = 1.0f;

        int i = 0;
        foreach (var (queueFamily, count) in familyQueueAlloc)
        {
            queueCreateInfos[i++] = new DeviceQueueCreateInfo
            {
                SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = queueFamily,
                QueueCount = count,
                PQueuePriorities = pPriorities
            };
        }

        var supportedExtensions = GetSupportedExtensions(PhysicalDevice);
        var enabledExtensions = new List<string>(RequiredDeviceExtensions);

        // Все пайплайны — compute с ray query; RT pipeline не обязателен (нужен только для SER)
        bool rtPipelineSupported = supportedExtensions.Contains(KhrRayTracingPipeline.ExtensionName);
        if (rtPipelineSupported)
        {
            enabledExtensions.Add(KhrRayTracingPipeline.ExtensionName);
        }

        if (supportedExtensions.Contains("VK_NVX_binary_import"))
        {
            enabledExtensions.Add("VK_NVX_binary_import");
        }
        if (supportedExtensions.Contains("VK_KHR_push_descriptor"))
        {
            enabledExtensions.Add("VK_KHR_push_descriptor");
        }

        // Extensions required by Streamline/NGX for CUDA integration and sharing
        if (supportedExtensions.Contains("VK_KHR_external_memory"))
        {
            enabledExtensions.Add("VK_KHR_external_memory");
        }
        if (supportedExtensions.Contains("VK_KHR_external_memory_win32"))
        {
            enabledExtensions.Add("VK_KHR_external_memory_win32");
        }
        if (supportedExtensions.Contains("VK_KHR_external_semaphore"))
        {
            enabledExtensions.Add("VK_KHR_external_semaphore");
        }
        if (supportedExtensions.Contains("VK_KHR_external_semaphore_win32"))
        {
            enabledExtensions.Add("VK_KHR_external_semaphore_win32");
        }
        if (supportedExtensions.Contains("VK_NVX_image_view_handle"))
        {
            enabledExtensions.Add("VK_NVX_image_view_handle");
        }

        bool ommSupported = supportedExtensions.Contains("VK_EXT_opacity_micromap");
        if (ommSupported)
        {
            enabledExtensions.Add("VK_EXT_opacity_micromap");
        }

        bool serSupported = rtPipelineSupported && supportedExtensions.Contains("VK_EXT_ray_tracing_invocation_reorder");
        if (serSupported)
        {
            enabledExtensions.Add("VK_EXT_ray_tracing_invocation_reorder");
        }
        IsRayTracingInvocationReorderSupported = serSupported;

        bool hdrMetadataSupported = supportedExtensions.Contains("VK_EXT_hdr_metadata");
        if (hdrMetadataSupported)
        {
            enabledExtensions.Add("VK_EXT_hdr_metadata");
        }

        bool lowLatency2Supported = supportedExtensions.Contains("VK_NV_low_latency2");
        if (lowLatency2Supported)
        {
            enabledExtensions.Add("VK_NV_low_latency2");
            _logger.LogInformation("VK_NV_low_latency2 device extension enabled (native Vulkan Reflex 2)");
        }
        else
        {
            _logger.LogInformation("VK_NV_low_latency2 device extension is not supported by this GPU/driver");
        }
        IsLowLatency2Supported = lowLatency2Supported;

        var deviceExtensions = enabledExtensions.ToArray();
        var pDeviceExtensions = SilkMarshal.StringArrayToPtr(deviceExtensions);

        PhysicalDeviceVulkan11Features vk11Features = new()
        {
            SType = StructureType.PhysicalDeviceVulkan11Features,
            StorageBuffer16BitAccess = Vk.True,
            UniformAndStorageBuffer16BitAccess = Vk.True // half в структурах StructuredBuffer/ConstantBuffer (capability UniformAndStorageBuffer16BitAccess в SPIR-V)
        };

        PhysicalDeviceVulkan12Features vk12Features = new()
        {
            SType = StructureType.PhysicalDeviceVulkan12Features,
            TimelineSemaphore = Vk.True,
            BufferDeviceAddress = Vk.True,
            ShaderFloat16 = Vk.True,
            PNext = &vk11Features
        };

        PhysicalDeviceVulkan13Features vk13Features = new()
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            Synchronization2 = Vk.True,
            PrivateData = Vk.True,
            PNext = &vk12Features
        };

        PhysicalDeviceAccelerationStructureFeaturesKHR asFeatures = new()
        {
            SType = StructureType.PhysicalDeviceAccelerationStructureFeaturesKhr,
            AccelerationStructure = Vk.True,
            PNext = &vk13Features
        };

        PhysicalDeviceOpacityMicromapFeaturesEXT ommFeatures = new()
        {
            SType = StructureType.PhysicalDeviceOpacityMicromapFeaturesExt,
            Micromap = ommSupported ? Vk.True : Vk.False,
            PNext = &asFeatures
        };

        PhysicalDeviceRayTracingInvocationReorderFeaturesEXT serFeatures = new()
        {
            SType = (StructureType)1000581000, // VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_RAY_TRACING_INVOCATION_REORDER_FEATURES_EXT
            RayTracingInvocationReorder = serSupported ? Vk.True : Vk.False,
            PNext = ommSupported ? &ommFeatures : &asFeatures
        };

        PhysicalDeviceRayTracingPipelineFeaturesKHR rtFeatures = new()
        {
            SType = StructureType.PhysicalDeviceRayTracingPipelineFeaturesKhr,
            RayTracingPipeline = Vk.True,
            PNext = serSupported ? &serFeatures : (ommSupported ? &ommFeatures : &asFeatures)
        };

        PhysicalDeviceRayQueryFeaturesKHR rqFeatures = new()
        {
            SType = StructureType.PhysicalDeviceRayQueryFeaturesKhr,
            RayQuery = Vk.True,
            PNext = rtPipelineSupported ? &rtFeatures : (ommSupported ? &ommFeatures : &asFeatures)
        };

        // Обязательные фичи проверены в PickPhysicalDevice, здесь — только опциональные
        Vk.GetPhysicalDeviceFeatures(PhysicalDevice, out var supportedFeatures);

        PhysicalDeviceFeatures2 deviceFeatures = new()
        {
            SType = StructureType.PhysicalDeviceFeatures2,
            Features = new PhysicalDeviceFeatures { SamplerAnisotropy = supportedFeatures.SamplerAnisotropy, ShaderInt64 = Vk.True, ShaderInt16 = Vk.True, ShaderStorageImageWriteWithoutFormat = Vk.True },
            PNext = &rqFeatures
        };

        fixed (DeviceQueueCreateInfo* pQueueCreateInfos = queueCreateInfos)
        {
            DeviceCreateInfo createInfo = new()
            {
                SType = StructureType.DeviceCreateInfo,
                QueueCreateInfoCount = (uint)queueCreateInfos.Length,
                PQueueCreateInfos = pQueueCreateInfos,
                PNext = &deviceFeatures,
                EnabledExtensionCount = (uint)deviceExtensions.Length,
                PpEnabledExtensionNames = (byte**)pDeviceExtensions
            };

            if (Vk.CreateDevice(PhysicalDevice, in createInfo, null, out Device) != Result.Success)
                throw new Exception("Failed to create logical device!");
        }

        SilkMarshal.Free(pDeviceExtensions);

        Vk.GetDeviceQueue(Device, GraphicsFamilyIndex, graphicsQueueIndex, out GraphicsQueue);
        Vk.GetDeviceQueue(Device, PresentFamilyIndex, presentQueueIndex, out PresentQueue);
        Vk.GetDeviceQueue(Device, TransferFamilyIndex, transferQueueIndex, out TransferQueue);
        Vk.GetDeviceQueue(Device, ComputeFamilyIndex, computeQueueIndex, out ComputeQueue);

        TransferQueueLock = (TransferQueue.Handle == GraphicsQueue.Handle) ? QueueLock : new Lock();
        ComputeQueueLock = (ComputeQueue.Handle == GraphicsQueue.Handle) ? QueueLock :
                           (ComputeQueue.Handle == TransferQueue.Handle) ? TransferQueueLock : new Lock();

        CommandPoolCreateInfo poolInfo = new()
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.TransientBit,
            QueueFamilyIndex = TransferFamilyIndex
        };

        Vk.CreateCommandPool(Device, in poolInfo, null, out TransferCommandPool);
    }

    public uint FindMemoryType(uint typeFilter, MemoryPropertyFlags properties)
    {
        Vk.GetPhysicalDeviceMemoryProperties(PhysicalDevice, out var memProperties);
        for (int i = 0; i < memProperties.MemoryTypeCount; i++)
            if ((typeFilter & (1 << i)) != 0 && (memProperties.MemoryTypes[i].PropertyFlags & properties) == properties)
                return (uint)i;

        throw new Exception("Failed to find suitable memory type!");
    }

    public CommandBuffer BeginSingleTimeCommands()
    {
        CommandBufferAllocateInfo allocInfo = new()
        {
            SType = StructureType.CommandBufferAllocateInfo,
            Level = CommandBufferLevel.Primary,
            CommandPool = TransferCommandPool,
            CommandBufferCount = 1
        };

        Vk.AllocateCommandBuffers(Device, in allocInfo, out CommandBuffer commandBuffer);
        NameObject(ObjectType.CommandBuffer, (ulong)commandBuffer.Handle, "SingleTimeCommands (transfer pool)");

        CommandBufferBeginInfo beginInfo = new()
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };

        Vk.BeginCommandBuffer(commandBuffer, in beginInfo);

        return commandBuffer;
    }

    public void EndSingleTimeCommands(CommandBuffer commandBuffer)
    {
        Vk.EndCommandBuffer(commandBuffer);

        CommandBufferSubmitInfo cmdInfo = new() { SType = StructureType.CommandBufferSubmitInfo, CommandBuffer = commandBuffer };
        SubmitInfo2 submitInfo = new() { SType = StructureType.SubmitInfo2, CommandBufferInfoCount = 1, PCommandBufferInfos = &cmdInfo };

        lock (TransferQueueLock)
        {
            Vk.QueueSubmit2(TransferQueue, 1, in submitInfo, default);
            Vk.QueueWaitIdle(TransferQueue);
        }

        Vk.FreeCommandBuffers(Device, TransferCommandPool, 1, in commandBuffer);
    }

    public void Dispose()
    {
        ExtOpacityMicromap?.Dispose();
        KhrDeferredHostOperations?.Dispose();
        KhrRayTracingPipeline?.Dispose();
        KhrAccelerationStructure?.Dispose();

        Vk.DestroyCommandPool(Device, TransferCommandPool, null);
        Vk.DestroyDevice(Device, null);

#if DEBUG
        if (ExtDebugUtils != null)
        {
            ExtDebugUtils.DestroyDebugUtilsMessenger(Instance, _debugMessenger, null);
            ExtDebugUtils.Dispose();
        }
#endif

        KhrSurface.DestroySurface(Instance, Surface, null);
        Vk.DestroyInstance(Instance, null);
        Vk.Dispose();
    }
}

[StructLayout(LayoutKind.Sequential)]
public unsafe struct PhysicalDeviceRayTracingInvocationReorderFeaturesEXT
{
    public StructureType SType;
    public void* PNext;
    public Silk.NET.Core.Bool32 RayTracingInvocationReorder;
}