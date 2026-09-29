using System.Runtime.InteropServices;
using Silk.NET.Vulkan;

namespace MinecraftPT.Graphics.Vulkan.Core;

[StructLayout(LayoutKind.Sequential)]
public struct EyeAdaptationPushConstants
{
    public float DeltaTime;
    public float MinExposure;
    public float MaxExposure;
    public float TargetLuminance;
    public float AdaptSpeedUp;
    public float AdaptSpeedDown;
}

[StructLayout(LayoutKind.Sequential)]
public struct TonemapPushConstants
{
    public uint IsHDR;
    public float MaxLuminance;
    public float PaperWhiteLuminance;
    public float Pad;
}

public unsafe class VulkanPostProcessPipeline : IDisposable
{
    private readonly VulkanDevice _device;

    public PipelineLayout EyeAdaptationLayout;
    public DescriptorSetLayout EyeAdaptationDescriptorSetLayout;
    public Pipeline EyeAdaptationPipeline;

    public PipelineLayout TonemapLayout;
    public DescriptorSetLayout TonemapDescriptorSetLayout;
    public Pipeline TonemapPipeline;

    public VulkanPostProcessPipeline(VulkanDevice device)
    {
        _device = device;
        CreateEyeAdaptationPipeline();
        CreateTonemapPipeline();
    }

    private static byte[] GetShaderResourceBytes(string name)
    {
        using var stream = System.Reflection.Assembly.GetEntryAssembly()!.GetManifestResourceStream("MinecraftPT.Assets.Shaders." + name + ".spv")
            ?? throw new FileNotFoundException($"Shader resource {name} not found.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private void CreateEyeAdaptationPipeline()
    {
        // Binding 0: InHDRColor (StorageImage)
        // Binding 1: OutExposure (StorageImage 1x1 R32_SFLOAT)
        DescriptorSetLayoutBinding[] bindings = [
            new() { Binding = 0, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        ];

        fixed (DescriptorSetLayoutBinding* pBindings = bindings)
        {
            DescriptorSetLayoutCreateInfo layoutInfo = new()
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = (uint)bindings.Length,
                PBindings = pBindings
            };
            _device.Vk.CreateDescriptorSetLayout(_device.Device, in layoutInfo, null, out EyeAdaptationDescriptorSetLayout);
        }

        PushConstantRange pushConstantRange = new()
        {
            StageFlags = ShaderStageFlags.ComputeBit,
            Offset = 0,
            Size = (uint)sizeof(EyeAdaptationPushConstants)
        };

        var dsl = EyeAdaptationDescriptorSetLayout;
        PipelineLayoutCreateInfo pipelineLayoutInfo = new()
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &dsl,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstantRange
        };
        _device.Vk.CreatePipelineLayout(_device.Device, in pipelineLayoutInfo, null, out EyeAdaptationLayout);

        byte[] spv = GetShaderResourceBytes("eye_adaptation");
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
                Layout = EyeAdaptationLayout
            };

            _device.Vk.CreateComputePipelines(_device.Device, default, 1, in pipelineInfo, null, out EyeAdaptationPipeline);
            _device.Vk.DestroyShaderModule(_device.Device, module, null);
        }
    }

    private void CreateTonemapPipeline()
    {
        // Binding 0: InHDRImage (StorageImage)
        // Binding 1: InExposure (StorageImage 1x1 R32_SFLOAT)
        // Binding 2: OutLDRImage (StorageImage)
        DescriptorSetLayoutBinding[] bindings = [
            new() { Binding = 0, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 1, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit },
            new() { Binding = 2, DescriptorType = DescriptorType.StorageImage, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit }
        ];

        fixed (DescriptorSetLayoutBinding* pBindings = bindings)
        {
            DescriptorSetLayoutCreateInfo layoutInfo = new()
            {
                SType = StructureType.DescriptorSetLayoutCreateInfo,
                BindingCount = (uint)bindings.Length,
                PBindings = pBindings
            };
            _device.Vk.CreateDescriptorSetLayout(_device.Device, in layoutInfo, null, out TonemapDescriptorSetLayout);
        }

        PushConstantRange pushConstantRange = new()
        {
            StageFlags = ShaderStageFlags.ComputeBit,
            Offset = 0,
            Size = (uint)sizeof(TonemapPushConstants)
        };

        var dsl = TonemapDescriptorSetLayout;
        PipelineLayoutCreateInfo pipelineLayoutInfo = new()
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &dsl,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &pushConstantRange
        };
        _device.Vk.CreatePipelineLayout(_device.Device, in pipelineLayoutInfo, null, out TonemapLayout);

        byte[] spv = GetShaderResourceBytes("tonemap");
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
                Layout = TonemapLayout
            };

            _device.Vk.CreateComputePipelines(_device.Device, default, 1, in pipelineInfo, null, out TonemapPipeline);
            _device.Vk.DestroyShaderModule(_device.Device, module, null);
        }
    }

    private ShaderModule CreateShaderModule(byte[] code)
    {
        ShaderModuleCreateInfo createInfo = new()
        {
            SType = StructureType.ShaderModuleCreateInfo,
            CodeSize = (nuint)code.Length
        };
        fixed (byte* pCode = code)
        {
            createInfo.PCode = (uint*)pCode;
            _device.Vk.CreateShaderModule(_device.Device, in createInfo, null, out ShaderModule module);
            return module;
        }
    }

    public void Dispose()
    {
        _device.Vk.DestroyPipeline(_device.Device, EyeAdaptationPipeline, null);
        _device.Vk.DestroyPipelineLayout(_device.Device, EyeAdaptationLayout, null);
        _device.Vk.DestroyDescriptorSetLayout(_device.Device, EyeAdaptationDescriptorSetLayout, null);

        _device.Vk.DestroyPipeline(_device.Device, TonemapPipeline, null);
        _device.Vk.DestroyPipelineLayout(_device.Device, TonemapLayout, null);
        _device.Vk.DestroyDescriptorSetLayout(_device.Device, TonemapDescriptorSetLayout, null);
    }
}
