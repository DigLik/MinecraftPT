using System.Numerics;
using System.Runtime.InteropServices;

using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Engine.Configuration;

using Silk.NET.Vulkan;

namespace MinecraftPT.Graphics.Vulkan.Core;

[StructLayout(LayoutKind.Sequential, Size = 128)]
public struct AtmosphereParams
{
    public Vector3 SunDirection;        // 0..11
    public float TimeOfDay;             // 12..15
    public Vector3 MoonDirection;       // 16..27
    public float DayFactor;             // 28..31
    public Vector3 SunIrradianceScale;  // 32..43
    public float NightFactor;           // 44..47
    public float CameraAltitudeKm;      // 48..51
    public float CloudBaseZ;            // 52..55
    public float CloudThickness;        // 56..59
    public float CloudCellSize;         // 60..63
    public float CloudSpeed;            // 64..67
    public float CloudCoverage;         // 68..71
    public float CloudMaxDist;          // 72..75
    public uint CloudFlags;             // 76..79 (bit0=Enabled, bit1=CastShadows, bit2=SecondaryRays)
    public float AerialMaxDist;         // 80..83
    public uint AerialEnabled;          // 84..87
    public float WaterRippleStrength;   // 88..91
    public float WaterRippleSpeed;      // 92..95
    public float WaterFadeStart;        // 96..99
    public float WaterFadeEnd;          // 100..103
    public uint WaterRippleEnabled;     // 104..107
    public uint Pad0;                   // 108..111
    public Vector4 MoonIrradianceScale; // 112..127 (xyz = cool moonlight irradiance, w = blockToKm = AltitudeScale * 0.001)
}

public unsafe class VulkanAtmospherePipeline : IDisposable
{
    public const uint TransmittanceWidth = 256;
    public const uint TransmittanceHeight = 64;
    public const uint MultiScatterSize = 32;
    public const uint SkyViewWidth = 192;
    public const uint SkyViewHeight = 108;
    public const uint AerialSize = 32;

    // Calibrated TOA solar irradiance so noon E_TOA * T(zenith) ~= (5.03, 4.51, 3.09) matching common.slang.
    // Hillaire 2020 zenith optical depths (matching atmosphere.slang Mie extinction 4.40e-3):
    //   tau_R = (5.802, 13.558, 33.1)e-3 * 8.0, tau_M = 4.40e-3 * 1.2, tau_O = (0.650, 1.881, 0.085)e-3 * 15.0
    //   T_zenith ~= (0.9404, 0.8677, 0.7623) -> E_TOA ~= (5.35, 5.20, 4.05)
    private static readonly Vector3 DefaultSunIrradianceToa = new(5.35f, 5.20f, 4.05f);
    private static readonly Vector4 DefaultMoonIrradianceScale = new(0.045f, 0.060f, 0.095f, 0.0f);

    private readonly VulkanDevice _device;
    private readonly int _maxFramesInFlight;

    // LUT images, memories, views, and samplers
    private Image _transmittanceImage;
    private DeviceMemory _transmittanceMemory;
    public ImageView TransmittanceImageView;
    public Sampler TransmittanceSampler;

    private Image _multiScatterImage;
    private DeviceMemory _multiScatterMemory;
    private ImageView _multiScatterImageView;
    private Sampler _multiScatterSampler;

    private Image _skyViewImage;
    private DeviceMemory _skyViewMemory;
    public ImageView SkyViewImageView;
    public Sampler SkyViewSampler;

    private Image _aerialImage;
    private DeviceMemory _aerialMemory;
    public ImageView AerialPerspectiveImageView;
    public Sampler AerialPerspectiveSampler;

    // Descriptor set layouts & pipeline layouts
    private DescriptorSetLayout _transmittanceSetLayout;
    private PipelineLayout _transmittancePipelineLayout;
    private Pipeline _transmittancePipeline;

    private DescriptorSetLayout _multiScatterSetLayout;
    private PipelineLayout _multiScatterPipelineLayout;
    private Pipeline _multiScatterPipeline;

    private DescriptorSetLayout _skyViewSetLayout;
    private PipelineLayout _skyViewPipelineLayout;
    private Pipeline _skyViewPipeline;

    private DescriptorSetLayout _aerialSetLayout;
    private PipelineLayout _aerialPipelineLayout;
    private Pipeline _aerialPipeline;

    private DescriptorPool _descriptorPool;
    private DescriptorSet _transmittanceSet;
    private DescriptorSet _multiScatterSet;
    private readonly DescriptorSet[] _skyViewSets;
    private readonly DescriptorSet[] _aerialSets;

    private readonly VulkanBuffer[] _atmosphereBuffers;

    private ImageLayout _transmittanceLayout = ImageLayout.Undefined;
    private ImageLayout _multiScatterLayout = ImageLayout.Undefined;
    private ImageLayout _skyViewLayout = ImageLayout.Undefined;
    private ImageLayout _aerialLayout = ImageLayout.Undefined;

    private bool _skyViewInitialized;
    private Vector3 _lastSunDir;
    private float _lastAltKm = float.NaN;
    private bool _isDisposed;

    public VulkanAtmospherePipeline(VulkanDevice device, int maxFramesInFlight = 3)
    {
        _device = device;
        _maxFramesInFlight = maxFramesInFlight;
        _skyViewSets = new DescriptorSet[maxFramesInFlight];
        _aerialSets = new DescriptorSet[maxFramesInFlight];
        _atmosphereBuffers = new VulkanBuffer[maxFramesInFlight];

        for (int i = 0; i < maxFramesInFlight; i++)
        {
            _atmosphereBuffers[i] = new VulkanBuffer(
                _device,
                (ulong)sizeof(AtmosphereParams),
                BufferUsageFlags.UniformBufferBit,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        }

        CreateImagesAndSamplers();
        CreateLayoutsAndPipelines();
        CreateDescriptorPoolAndSets();
    }

    public VulkanBuffer GetAtmosphereBuffer(int frameIndex) => _atmosphereBuffers[frameIndex];

    private void CreateImagesAndSamplers()
    {
        CreateLutImage(
            ImageType.Type2D, ImageViewType.Type2D,
            TransmittanceWidth, TransmittanceHeight, 1,
            out _transmittanceImage, out _transmittanceMemory, out TransmittanceImageView);
        _device.NameObject(ObjectType.Image, (ulong)_transmittanceImage.Handle, "Atmosphere TransmittanceLUT");
        TransmittanceSampler = CreateLinearSampler(SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge);

        CreateLutImage(
            ImageType.Type2D, ImageViewType.Type2D,
            MultiScatterSize, MultiScatterSize, 1,
            out _multiScatterImage, out _multiScatterMemory, out _multiScatterImageView);
        _device.NameObject(ObjectType.Image, (ulong)_multiScatterImage.Handle, "Atmosphere MultiScatterLUT");
        _multiScatterSampler = CreateLinearSampler(SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge);

        CreateLutImage(
            ImageType.Type2D, ImageViewType.Type2D,
            SkyViewWidth, SkyViewHeight, 1,
            out _skyViewImage, out _skyViewMemory, out SkyViewImageView);
        _device.NameObject(ObjectType.Image, (ulong)_skyViewImage.Handle, "Atmosphere SkyViewLUT");
        SkyViewSampler = CreateLinearSampler(SamplerAddressMode.Repeat, SamplerAddressMode.ClampToEdge);

        CreateLutImage(
            ImageType.Type3D, ImageViewType.Type3D,
            AerialSize, AerialSize, AerialSize,
            out _aerialImage, out _aerialMemory, out AerialPerspectiveImageView);
        _device.NameObject(ObjectType.Image, (ulong)_aerialImage.Handle, "Atmosphere AerialPerspectiveLUT");
        AerialPerspectiveSampler = CreateLinearSampler(SamplerAddressMode.ClampToEdge, SamplerAddressMode.ClampToEdge);
    }

    private void CreateLutImage(
        ImageType imageType, ImageViewType viewType,
        uint width, uint height, uint depth,
        out Image image, out DeviceMemory memory, out ImageView view)
    {
        ImageCreateInfo imageInfo = new()
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = imageType,
            Format = Format.R16G16B16A16Sfloat,
            Extent = new Extent3D(width, height, depth),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined
        };
        _device.Vk.CreateImage(_device.Device, in imageInfo, null, out image).Check("vkCreateImage (Atmosphere LUT)");

        _device.Vk.GetImageMemoryRequirements(_device.Device, image, out var memReqs);
        MemoryAllocateInfo allocInfo = new()
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReqs.Size,
            MemoryTypeIndex = _device.FindMemoryType(memReqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        _device.Vk.AllocateMemory(_device.Device, in allocInfo, null, out memory).Check("vkAllocateMemory (Atmosphere LUT)");
        _device.Vk.BindImageMemory(_device.Device, image, memory, 0).Check("vkBindImageMemory (Atmosphere LUT)");

        ImageViewCreateInfo viewInfo = new()
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = viewType,
            Format = Format.R16G16B16A16Sfloat,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        _device.Vk.CreateImageView(_device.Device, in viewInfo, null, out view).Check("vkCreateImageView (Atmosphere LUT)");
    }

    private Sampler CreateLinearSampler(SamplerAddressMode modeU, SamplerAddressMode modeV)
    {
        SamplerCreateInfo samplerInfo = new()
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Linear,
            MinFilter = Filter.Linear,
            AddressModeU = modeU,
            AddressModeV = modeV,
            AddressModeW = SamplerAddressMode.ClampToEdge,
            MipmapMode = SamplerMipmapMode.Nearest
        };
        _device.Vk.CreateSampler(_device.Device, in samplerInfo, null, out Sampler sampler).Check("vkCreateSampler (Atmosphere LUT)");
        return sampler;
    }

    private void CreateLayoutsAndPipelines()
    {
        // atmosphere_transmittance: b0 StorageImage OutTransmittance
        DescriptorSetLayoutBinding* transBindings = stackalloc DescriptorSetLayoutBinding[1];
        transBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        _transmittanceSetLayout = CreateSetLayout(transBindings, 1);
        _transmittancePipelineLayout = CreatePipelineLayout(_transmittanceSetLayout);
        _transmittancePipeline = CreateComputePipeline("atmosphere_transmittance", _transmittancePipelineLayout);

        // atmosphere_multiscatter: b0 CIS TransmittanceLUT, b1 StorageImage OutMultiScatter
        DescriptorSetLayoutBinding* msBindings = stackalloc DescriptorSetLayoutBinding[2];
        msBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        msBindings[1] = new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        _multiScatterSetLayout = CreateSetLayout(msBindings, 2);
        _multiScatterPipelineLayout = CreatePipelineLayout(_multiScatterSetLayout);
        _multiScatterPipeline = CreateComputePipeline("atmosphere_multiscatter", _multiScatterPipelineLayout);

        // atmosphere_skyview: b0 UBO AtmosphereParams, b1 CIS TransmittanceLUT, b2 CIS MultiScatterLUT, b3 StorageImage OutSkyView
        DescriptorSetLayoutBinding* skyBindings = stackalloc DescriptorSetLayoutBinding[4];
        skyBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        skyBindings[1] = new() { Binding = 1, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        skyBindings[2] = new() { Binding = 2, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        skyBindings[3] = new() { Binding = 3, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        _skyViewSetLayout = CreateSetLayout(skyBindings, 4);
        _skyViewPipelineLayout = CreatePipelineLayout(_skyViewSetLayout);
        _skyViewPipeline = CreateComputePipeline("atmosphere_skyview", _skyViewPipelineLayout);

        // atmosphere_aerial: b0 UBO Camera, b1 UBO AtmosphereParams, b2 CIS TransmittanceLUT, b3 CIS MultiScatterLUT, b4 StorageImage OutAerialPerspective
        DescriptorSetLayoutBinding* aerialBindings = stackalloc DescriptorSetLayoutBinding[5];
        aerialBindings[0] = new() { Binding = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        aerialBindings[1] = new() { Binding = 1, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        aerialBindings[2] = new() { Binding = 2, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        aerialBindings[3] = new() { Binding = 3, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        aerialBindings[4] = new() { Binding = 4, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        _aerialSetLayout = CreateSetLayout(aerialBindings, 5);
        _aerialPipelineLayout = CreatePipelineLayout(_aerialSetLayout);
        _aerialPipeline = CreateComputePipeline("atmosphere_aerial", _aerialPipelineLayout);
    }

    private DescriptorSetLayout CreateSetLayout(DescriptorSetLayoutBinding* bindings, uint count)
    {
        DescriptorSetLayoutCreateInfo info = new()
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = count,
            PBindings = bindings
        };
        _device.Vk.CreateDescriptorSetLayout(_device.Device, in info, null, out DescriptorSetLayout layout).Check("vkCreateDescriptorSetLayout (Atmosphere)");
        return layout;
    }

    private PipelineLayout CreatePipelineLayout(DescriptorSetLayout setLayout)
    {
        PipelineLayoutCreateInfo info = new()
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout
        };
        _device.Vk.CreatePipelineLayout(_device.Device, in info, null, out PipelineLayout layout).Check("vkCreatePipelineLayout (Atmosphere)");
        return layout;
    }

    private static byte[] GetShaderResourceBytes(string name)
    {
        using var stream = System.Reflection.Assembly.GetEntryAssembly()!.GetManifestResourceStream("MinecraftPT.Assets.Shaders." + name + ".spv")
            ?? throw new FileNotFoundException($"Shader resource {name} not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private Pipeline CreateComputePipeline(string shaderName, PipelineLayout layout)
    {
        byte[] spv = GetShaderResourceBytes(shaderName);
        ShaderModuleCreateInfo moduleInfo = new() { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)spv.Length };
        ShaderModule module;
        fixed (byte* pCode = spv)
        {
            moduleInfo.PCode = (uint*)pCode;
            _device.Vk.CreateShaderModule(_device.Device, in moduleInfo, null, out module).Check($"vkCreateShaderModule ({shaderName})");
        }

        try
        {
            fixed (byte* pMain = "main\0"u8)
            {
                ComputePipelineCreateInfo pipelineInfo = new()
                {
                    SType = StructureType.ComputePipelineCreateInfo,
                    Stage = new()
                    {
                        SType = StructureType.PipelineShaderStageCreateInfo,
                        Stage = ShaderStageFlags.ComputeBit,
                        Module = module,
                        PName = pMain
                    },
                    Layout = layout
                };
                _device.Vk.CreateComputePipelines(_device.Device, default, 1, in pipelineInfo, null, out Pipeline pipeline).Check($"vkCreateComputePipelines ({shaderName})");
                return pipeline;
            }
        }
        finally
        {
            _device.Vk.DestroyShaderModule(_device.Device, module, null);
        }
    }

    private void CreateDescriptorPoolAndSets()
    {
        uint frames = (uint)_maxFramesInFlight;
        DescriptorPoolSize* poolSizes = stackalloc DescriptorPoolSize[3];
        poolSizes[0] = new() { Type = DescriptorType.StorageImage, DescriptorCount = 2 + frames * 2 };
        poolSizes[1] = new() { Type = DescriptorType.CombinedImageSampler, DescriptorCount = 1 + frames * 4 };
        poolSizes[2] = new() { Type = DescriptorType.UniformBuffer, DescriptorCount = frames * 3 };

        DescriptorPoolCreateInfo poolInfo = new()
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            PoolSizeCount = 3,
            PPoolSizes = poolSizes,
            MaxSets = 2 + frames * 2
        };
        _device.Vk.CreateDescriptorPool(_device.Device, in poolInfo, null, out _descriptorPool).Check("vkCreateDescriptorPool (Atmosphere)");

        _transmittanceSet = AllocateSingleSet(_transmittanceSetLayout);
        _multiScatterSet = AllocateSingleSet(_multiScatterSetLayout);

        DescriptorSetLayout* skyLayouts = stackalloc DescriptorSetLayout[_maxFramesInFlight];
        DescriptorSetLayout* aerialLayouts = stackalloc DescriptorSetLayout[_maxFramesInFlight];
        for (int i = 0; i < _maxFramesInFlight; i++)
        {
            skyLayouts[i] = _skyViewSetLayout;
            aerialLayouts[i] = _aerialSetLayout;
        }

        DescriptorSetAllocateInfo skyAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool,
            DescriptorSetCount = frames,
            PSetLayouts = skyLayouts
        };
        fixed (DescriptorSet* pSets = _skyViewSets)
            _device.Vk.AllocateDescriptorSets(_device.Device, in skyAlloc, pSets).Check("vkAllocateDescriptorSets (SkyView)");

        DescriptorSetAllocateInfo aerialAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool,
            DescriptorSetCount = frames,
            PSetLayouts = aerialLayouts
        };
        fixed (DescriptorSet* pSets = _aerialSets)
            _device.Vk.AllocateDescriptorSets(_device.Device, in aerialAlloc, pSets).Check("vkAllocateDescriptorSets (Aerial)");

        // Static descriptor writes for Transmittance, MultiScatter, SkyView, and Aerial (camera bound later via BindCameraBuffers)
        DescriptorImageInfo transStorageInfo = new() { ImageLayout = ImageLayout.General, ImageView = TransmittanceImageView };
        DescriptorImageInfo transSampleInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = TransmittanceImageView, Sampler = TransmittanceSampler };
        DescriptorImageInfo msStorageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _multiScatterImageView };
        DescriptorImageInfo msSampleInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = _multiScatterImageView, Sampler = _multiScatterSampler };
        DescriptorImageInfo skyStorageInfo = new() { ImageLayout = ImageLayout.General, ImageView = SkyViewImageView };
        DescriptorImageInfo aerialStorageInfo = new() { ImageLayout = ImageLayout.General, ImageView = AerialPerspectiveImageView };

        WriteDescriptorSet* staticWrites = stackalloc WriteDescriptorSet[3];
        staticWrites[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _transmittanceSet, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &transStorageInfo };
        staticWrites[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _multiScatterSet, DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &transSampleInfo };
        staticWrites[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _multiScatterSet, DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &msStorageInfo };
        _device.Vk.UpdateDescriptorSets(_device.Device, 3, staticWrites, 0, null);

        WriteDescriptorSet* frameWrites = stackalloc WriteDescriptorSet[8];
        DescriptorBufferInfo atmoInfo = default;
        for (int i = 0; i < _maxFramesInFlight; i++)
        {
            atmoInfo = new() { Buffer = _atmosphereBuffers[i].Buffer, Offset = 0, Range = (ulong)sizeof(AtmosphereParams) };

            frameWrites[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _skyViewSets[i], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.UniformBuffer, PBufferInfo = &atmoInfo };
            frameWrites[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _skyViewSets[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &transSampleInfo };
            frameWrites[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _skyViewSets[i], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &msSampleInfo };
            frameWrites[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _skyViewSets[i], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &skyStorageInfo };

            frameWrites[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _aerialSets[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.UniformBuffer, PBufferInfo = &atmoInfo };
            frameWrites[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _aerialSets[i], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &transSampleInfo };
            frameWrites[6] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _aerialSets[i], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &msSampleInfo };
            frameWrites[7] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _aerialSets[i], DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &aerialStorageInfo };

            _device.Vk.UpdateDescriptorSets(_device.Device, 8, frameWrites, 0, null);
        }
    }

    private DescriptorSet AllocateSingleSet(DescriptorSetLayout layout)
    {
        DescriptorSetAllocateInfo alloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool,
            DescriptorSetCount = 1,
            PSetLayouts = &layout
        };
        _device.Vk.AllocateDescriptorSets(_device.Device, in alloc, out DescriptorSet set).Check("vkAllocateDescriptorSets (Atmosphere)");
        return set;
    }

    public void BindCameraBuffers(VulkanBuffer[] cameraBuffers)
    {
        int count = Math.Min(_maxFramesInFlight, cameraBuffers.Length);
        DescriptorBufferInfo camInfo = default;
        WriteDescriptorSet write = default;
        for (int i = 0; i < count; i++)
        {
            camInfo = new() { Buffer = cameraBuffers[i].Buffer, Offset = 0, Range = (ulong)sizeof(CameraData) };
            write = new()
            {
                SType = StructureType.WriteDescriptorSet,
                DstSet = _aerialSets[i],
                DstBinding = 0,
                DescriptorCount = 1,
                DescriptorType = DescriptorType.UniformBuffer,
                PBufferInfo = &camInfo
            };
            _device.Vk.UpdateDescriptorSets(_device.Device, 1, &write, 0, null);
        }
    }

    public void BakeStaticLuts(CommandBuffer cmd)
    {
        ImageMemoryBarrier2* initBarriers = stackalloc ImageMemoryBarrier2[4];
        initBarriers[0] = MakeBarrier(_transmittanceImage, _transmittanceLayout, ImageLayout.General, PipelineStageFlags2.TopOfPipeBit, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit);
        initBarriers[1] = MakeBarrier(_multiScatterImage, _multiScatterLayout, ImageLayout.General, PipelineStageFlags2.TopOfPipeBit, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit);
        initBarriers[2] = MakeBarrier(_skyViewImage, _skyViewLayout, ImageLayout.ShaderReadOnlyOptimal, PipelineStageFlags2.TopOfPipeBit, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
        initBarriers[3] = MakeBarrier(_aerialImage, _aerialLayout, ImageLayout.ShaderReadOnlyOptimal, PipelineStageFlags2.TopOfPipeBit, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
        DependencyInfo initDep = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 4, PImageMemoryBarriers = initBarriers };
        _device.Vk.CmdPipelineBarrier2(cmd, in initDep);

        _transmittanceLayout = ImageLayout.General;
        _multiScatterLayout = ImageLayout.General;
        _skyViewLayout = ImageLayout.ShaderReadOnlyOptimal;
        _aerialLayout = ImageLayout.ShaderReadOnlyOptimal;

        // 1. Transmittance LUT (256x64, [numthreads(8,8,1)] -> 32x8x1)
        var transSet = _transmittanceSet;
        _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _transmittancePipeline);
        _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _transmittancePipelineLayout, 0, 1, &transSet, 0, null);
        _device.Vk.CmdDispatch(cmd, TransmittanceWidth / 8, TransmittanceHeight / 8, 1);

        ImageMemoryBarrier2 transToRead = MakeBarrier(_transmittanceImage, ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
        DependencyInfo transDep = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 1, PImageMemoryBarriers = &transToRead };
        _device.Vk.CmdPipelineBarrier2(cmd, in transDep);
        _transmittanceLayout = ImageLayout.ShaderReadOnlyOptimal;

        // 2. MultiScatter LUT (32x32 groups, each group computes 64 directions via groupshared reduction)
        var msSet = _multiScatterSet;
        _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _multiScatterPipeline);
        _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _multiScatterPipelineLayout, 0, 1, &msSet, 0, null);
        _device.Vk.CmdDispatch(cmd, MultiScatterSize, MultiScatterSize, 1);

        ImageMemoryBarrier2 msToRead = MakeBarrier(_multiScatterImage, ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit, PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
        DependencyInfo msDep = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 1, PImageMemoryBarriers = &msToRead };
        _device.Vk.CmdPipelineBarrier2(cmd, in msDep);
        _multiScatterLayout = ImageLayout.ShaderReadOnlyOptimal;

        _skyViewInitialized = false;
        _lastAltKm = float.NaN;
    }

    public void UpdateFrame(
        CommandBuffer cmd,
        int frameIndex,
        VulkanBuffer cameraBuffer,
        in CameraData cam,
        AtmosphereSettings atmo,
        CloudSettings clouds,
        WaterSettings water,
        Action<CommandBuffer, string>? gpuBegin = null,
        Action<CommandBuffer>? gpuEnd = null)
    {
        _ = cameraBuffer; // Bound once via BindCameraBuffers(_cameraBuffers)

        Vector3 rawSun = new(cam.SunDirection.X, cam.SunDirection.Y, cam.SunDirection.Z);
        Vector3 sunDir = rawSun.LengthSquared() > 1e-8f ? Vector3.Normalize(rawSun) : Vector3.UnitZ;

        float az = atmo.SunAzimuthDegrees * (MathF.PI / 180.0f);
        float elMax = atmo.SunMaxElevationDegrees * (MathF.PI / 180.0f);
        Vector3 horiz = new(MathF.Cos(az), MathF.Sin(az), 0.0f);
        Vector3 right = new(-MathF.Sin(az), MathF.Cos(az), 0.0f);
        Vector3 tiltAxis = new(MathF.Cos(elMax) * right.X, MathF.Cos(elMax) * right.Y, MathF.Sin(elMax));
        float timeOfDay = Wrap01(MathF.Atan2(Vector3.Dot(sunDir, tiltAxis), Vector3.Dot(sunDir, horiz)) / (2.0f * MathF.PI));

        float dayFactor = Smoothstep(-0.08f, 0.04f, sunDir.Z);
        float nightFactor = 1.0f - Smoothstep(-0.10f, 0.02f, sunDir.Z);

        float worldZ = cam.ChunkPosition.Z * 16.0f + cam.LocalPosition.Z;
        float altKm = Math.Clamp(MathF.Max(worldZ - 64.0f, 0.0f) * atmo.AltitudeScale / 1000.0f, 0.001f, 99.0f);

        uint cloudFlags = 0u;
        if (clouds.Enabled) cloudFlags |= 1u;
        if (clouds.CastShadows) cloudFlags |= 2u;
        if (clouds.SecondaryRays) cloudFlags |= 4u;

        AtmosphereParams atmoParams = new()
        {
            SunDirection = sunDir,
            TimeOfDay = timeOfDay,
            MoonDirection = -sunDir,
            DayFactor = dayFactor,
            SunIrradianceScale = DefaultSunIrradianceToa,
            NightFactor = nightFactor,
            CameraAltitudeKm = altKm,
            CloudBaseZ = clouds.BaseAltitude,
            CloudThickness = clouds.Thickness,
            CloudCellSize = clouds.CellSize,
            CloudSpeed = clouds.Speed,
            CloudCoverage = clouds.Coverage,
            CloudMaxDist = clouds.MaxDistance,
            CloudFlags = cloudFlags,
            AerialMaxDist = atmo.AerialPerspectiveMaxDistance,
            AerialEnabled = atmo.AerialPerspectiveEnabled ? 1u : 0u,
            WaterRippleStrength = water.RippleStrength,
            WaterRippleSpeed = water.RippleSpeed,
            WaterFadeStart = water.FadeStart,
            WaterFadeEnd = water.FadeEnd,
            WaterRippleEnabled = water.RippleEnabled ? 1u : 0u,
            Pad0 = 0u,
            MoonIrradianceScale = new Vector4(DefaultMoonIrradianceScale.X, DefaultMoonIrradianceScale.Y, DefaultMoonIrradianceScale.Z, atmo.AltitudeScale * 0.001f)
        };
        _atmosphereBuffers[frameIndex].UpdateData(in atmoParams);

        bool needSkyView = !_skyViewInitialized
            || Vector3.Dot(sunDir, _lastSunDir) < 0.9999995f
            || MathF.Abs(altKm - _lastAltKm) > 0.002f;

        // Transition target LUT(s) to General for compute write
        ImageMemoryBarrier2* preBarriers = stackalloc ImageMemoryBarrier2[2];
        uint preCount = 0;
        if (needSkyView)
        {
            preBarriers[preCount++] = MakeBarrier(
                _skyViewImage, _skyViewLayout, ImageLayout.General,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit);
            _skyViewLayout = ImageLayout.General;
        }
        preBarriers[preCount++] = MakeBarrier(
            _aerialImage, _aerialLayout, ImageLayout.General,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit);
        _aerialLayout = ImageLayout.General;

        DependencyInfo preDep = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = preCount, PImageMemoryBarriers = preBarriers };
        _device.Vk.CmdPipelineBarrier2(cmd, in preDep);

        if (needSkyView)
        {
            gpuBegin?.Invoke(cmd, "SkyView");
            var skySet = _skyViewSets[frameIndex];
            _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _skyViewPipeline);
            _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _skyViewPipelineLayout, 0, 1, &skySet, 0, null);
            _device.Vk.CmdDispatch(cmd, (SkyViewWidth + 7) / 8, (SkyViewHeight + 7) / 8, 1);
            gpuEnd?.Invoke(cmd);

            _lastSunDir = sunDir;
            _lastAltKm = altKm;
            _skyViewInitialized = true;
        }

        gpuBegin?.Invoke(cmd, "AerialPerspective");
        var aerialSet = _aerialSets[frameIndex];
        _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _aerialPipeline);
        _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _aerialPipelineLayout, 0, 1, &aerialSet, 0, null);
        _device.Vk.CmdDispatch(cmd, (AerialSize + 7) / 8, (AerialSize + 7) / 8, 1);
        gpuEnd?.Invoke(cmd);

        // Transition updated LUT(s) to ShaderReadOnlyOptimal for sampling in wavefront shaders
        ImageMemoryBarrier2* postBarriers = stackalloc ImageMemoryBarrier2[2];
        uint postCount = 0;
        if (needSkyView)
        {
            postBarriers[postCount++] = MakeBarrier(
                _skyViewImage, ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
                PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
            _skyViewLayout = ImageLayout.ShaderReadOnlyOptimal;
        }
        postBarriers[postCount++] = MakeBarrier(
            _aerialImage, ImageLayout.General, ImageLayout.ShaderReadOnlyOptimal,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderStorageWriteBit,
            PipelineStageFlags2.ComputeShaderBit, AccessFlags2.ShaderSampledReadBit);
        _aerialLayout = ImageLayout.ShaderReadOnlyOptimal;

        DependencyInfo postDep = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = postCount, PImageMemoryBarriers = postBarriers };
        _device.Vk.CmdPipelineBarrier2(cmd, in postDep);
    }

    private static ImageMemoryBarrier2 MakeBarrier(
        Image image, ImageLayout oldLayout, ImageLayout newLayout,
        PipelineStageFlags2 srcStage, AccessFlags2 srcAccess,
        PipelineStageFlags2 dstStage, AccessFlags2 dstAccess) => new()
    {
        SType = StructureType.ImageMemoryBarrier2,
        OldLayout = oldLayout,
        NewLayout = newLayout,
        SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
        DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
        Image = image,
        SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        SrcStageMask = srcStage,
        SrcAccessMask = srcAccess,
        DstStageMask = dstStage,
        DstAccessMask = dstAccess
    };

    private static float Wrap01(float x)
    {
        x -= MathF.Floor(x);
        return x >= 1.0f ? 0.0f : x;
    }

    private static float Smoothstep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0f, 1.0f);
        return t * t * (3.0f - 2.0f * t);
    }

    private void DestroyImage(ref Image image, ref DeviceMemory memory, ref ImageView view, ref Sampler sampler)
    {
        if (sampler.Handle != 0)
        {
            _device.Vk.DestroySampler(_device.Device, sampler, null);
            sampler = default;
        }
        if (view.Handle != 0)
        {
            _device.Vk.DestroyImageView(_device.Device, view, null);
            view = default;
        }
        if (image.Handle != 0)
        {
            _device.Vk.DestroyImage(_device.Device, image, null);
            image = default;
        }
        if (memory.Handle != 0)
        {
            _device.Vk.FreeMemory(_device.Device, memory, null);
            memory = default;
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        if (_descriptorPool.Handle != 0)
        {
            _device.Vk.DestroyDescriptorPool(_device.Device, _descriptorPool, null);
            _descriptorPool = default;
        }

        if (_transmittancePipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _transmittancePipeline, null);
        if (_multiScatterPipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _multiScatterPipeline, null);
        if (_skyViewPipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _skyViewPipeline, null);
        if (_aerialPipeline.Handle != 0) _device.Vk.DestroyPipeline(_device.Device, _aerialPipeline, null);
        _transmittancePipeline = default;
        _multiScatterPipeline = default;
        _skyViewPipeline = default;
        _aerialPipeline = default;

        if (_transmittancePipelineLayout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _transmittancePipelineLayout, null);
        if (_multiScatterPipelineLayout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _multiScatterPipelineLayout, null);
        if (_skyViewPipelineLayout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _skyViewPipelineLayout, null);
        if (_aerialPipelineLayout.Handle != 0) _device.Vk.DestroyPipelineLayout(_device.Device, _aerialPipelineLayout, null);
        _transmittancePipelineLayout = default;
        _multiScatterPipelineLayout = default;
        _skyViewPipelineLayout = default;
        _aerialPipelineLayout = default;

        if (_transmittanceSetLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _transmittanceSetLayout, null);
        if (_multiScatterSetLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _multiScatterSetLayout, null);
        if (_skyViewSetLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _skyViewSetLayout, null);
        if (_aerialSetLayout.Handle != 0) _device.Vk.DestroyDescriptorSetLayout(_device.Device, _aerialSetLayout, null);
        _transmittanceSetLayout = default;
        _multiScatterSetLayout = default;
        _skyViewSetLayout = default;
        _aerialSetLayout = default;

        DestroyImage(ref _transmittanceImage, ref _transmittanceMemory, ref TransmittanceImageView, ref TransmittanceSampler);
        DestroyImage(ref _multiScatterImage, ref _multiScatterMemory, ref _multiScatterImageView, ref _multiScatterSampler);
        DestroyImage(ref _skyViewImage, ref _skyViewMemory, ref SkyViewImageView, ref SkyViewSampler);
        DestroyImage(ref _aerialImage, ref _aerialMemory, ref AerialPerspectiveImageView, ref AerialPerspectiveSampler);

        for (int i = 0; i < _atmosphereBuffers.Length; i++)
        {
            _atmosphereBuffers[i]?.Dispose();
            _atmosphereBuffers[i] = null!;
        }
    }
}
