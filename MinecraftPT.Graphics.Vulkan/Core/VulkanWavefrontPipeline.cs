using System.Runtime.InteropServices;
using Silk.NET.Vulkan;

namespace MinecraftPT.Graphics.Vulkan.Core;

public unsafe class VulkanWavefrontPipeline : IDisposable
{
    private readonly VulkanDevice _device;

    public PipelineLayout PipelineLayout;
    public DescriptorSetLayout SceneDescriptorSetLayout;
    public DescriptorSetLayout WavefrontDescriptorSetLayout;

    public Pipeline PrimaryPipeline;
    public Pipeline IntersectPipeline;
    public Pipeline BinningPipeline;
    public Pipeline ShadeOpaquePipeline;
    public Pipeline ShadeGlassPipeline;
    public Pipeline ShadowPipeline;
    public Pipeline PrepareIndirectPipeline;
    public Pipeline PrepareNextBouncePipeline;
    public Pipeline SpawnPipeline;

    public VulkanWavefrontPipeline(VulkanDevice device)
    {
        _device = device;
        CreateDescriptorSetLayouts();
        CreatePipelines();
    }

    private void CreateDescriptorSetLayouts()
    {
        // Set 0: Scene, Camera, Atmosphere, Textures, G-Buffers
        DescriptorSetLayoutBinding[] sceneBindings = [
            new() { Binding = 0, DescriptorType = DescriptorType.AccelerationStructureKhr, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // AtmosphereParams
            new() { Binding = 2, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 3, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 4, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 5, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 6, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 7, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 8, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // TransmittanceLUT
            new() { Binding = 9, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 10, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 11, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 12, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 13, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 14, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 15, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // BiasCurrentColorHint
            new() { Binding = 16, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // ColorBeforeTransparency
            new() { Binding = 19, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // SkyViewLUT
            new() { Binding = 20, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // NormalTexArray
            new() { Binding = 21, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // SpecularTexArray
            new() { Binding = 22, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // StbnTexArray
            new() { Binding = 23, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }  // AerialPerspectiveLUT
        ];

        fixed (DescriptorSetLayoutBinding* pBindings = sceneBindings)
        {
            DescriptorSetLayoutCreateInfo layoutInfo = new() { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = (uint)sceneBindings.Length, PBindings = pBindings };
            _device.Vk.CreateDescriptorSetLayout(_device.Device, in layoutInfo, null, out SceneDescriptorSetLayout);
        }

        // Set 1: Wavefront Queues, Hit Records, Counters
        DescriptorSetLayoutBinding[] wfBindings = [
            new() { Binding = 0, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // Counters
            new() { Binding = 1, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // RayQueuePing
            new() { Binding = 2, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // RayQueuePong
            new() { Binding = 3, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // HitRecords
            new() { Binding = 4, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // OpaqueQueue
            new() { Binding = 5, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // GlassQueue
            new() { Binding = 6, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }, // ShadowQueue
            new() { Binding = 7, DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }  // PrimaryPathStates
        ];

        fixed (DescriptorSetLayoutBinding* pBindings = wfBindings)
        {
            DescriptorSetLayoutCreateInfo layoutInfo = new() { SType = StructureType.DescriptorSetLayoutCreateInfo, BindingCount = (uint)wfBindings.Length, PBindings = pBindings };
            _device.Vk.CreateDescriptorSetLayout(_device.Device, in layoutInfo, null, out WavefrontDescriptorSetLayout);
        }

        var layouts = stackalloc DescriptorSetLayout[2] { SceneDescriptorSetLayout, WavefrontDescriptorSetLayout };
        PipelineLayoutCreateInfo pipelineLayoutInfo = new() { SType = StructureType.PipelineLayoutCreateInfo, SetLayoutCount = 2, PSetLayouts = layouts };
        _device.Vk.CreatePipelineLayout(_device.Device, in pipelineLayoutInfo, null, out PipelineLayout);
    }

    private static byte[] GetShaderResourceBytes(string name)
    {
        using var stream = System.Reflection.Assembly.GetEntryAssembly()!.GetManifestResourceStream("MinecraftPT.Assets.Shaders." + name + ".spv")
            ?? throw new FileNotFoundException($"Shader resource {name} not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void CreatePipelines()
    {
        PrimaryPipeline = CreateComputePipeline("wavefront_primary");
        IntersectPipeline = CreateComputePipeline("wavefront_intersect");
        BinningPipeline = CreateComputePipeline("wavefront_binning");
        ShadeOpaquePipeline = CreateComputePipeline("wavefront_shade_opaque");
        ShadeGlassPipeline = CreateComputePipeline("wavefront_shade_glass");
        ShadowPipeline = CreateComputePipeline("wavefront_shadow");
        PrepareIndirectPipeline = CreateComputePipeline("wavefront_prepare_indirect");
        PrepareNextBouncePipeline = CreateComputePipeline("wavefront_prepare_next_bounce");
        SpawnPipeline = CreateComputePipeline("wavefront_spawn");
    }

    private Pipeline CreateComputePipeline(string shaderName)
    {
        byte[] spv = GetShaderResourceBytes(shaderName);
        ShaderModule module = CreateShaderModule(spv);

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
                Layout = PipelineLayout
            };

            _device.Vk.CreateComputePipelines(_device.Device, default, 1, in pipelineInfo, null, out Pipeline pipeline);
            _device.Vk.DestroyShaderModule(_device.Device, module, null);
            return pipeline;
        }
    }

    private ShaderModule CreateShaderModule(byte[] code)
    {
        ShaderModuleCreateInfo createInfo = new() { SType = StructureType.ShaderModuleCreateInfo, CodeSize = (nuint)code.Length };
        fixed (byte* pCode = code)
        {
            createInfo.PCode = (uint*)pCode;
            _device.Vk.CreateShaderModule(_device.Device, in createInfo, null, out ShaderModule module);
            return module;
        }
    }

    public void Dispose()
    {
        _device.Vk.DestroyPipeline(_device.Device, PrimaryPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, IntersectPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, BinningPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, ShadeOpaquePipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, ShadeGlassPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, ShadowPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, PrepareIndirectPipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, PrepareNextBouncePipeline, null);
        _device.Vk.DestroyPipeline(_device.Device, SpawnPipeline, null);

        _device.Vk.DestroyPipelineLayout(_device.Device, PipelineLayout, null);
        _device.Vk.DestroyDescriptorSetLayout(_device.Device, WavefrontDescriptorSetLayout, null);
        _device.Vk.DestroyDescriptorSetLayout(_device.Device, SceneDescriptorSetLayout, null);
    }
}
