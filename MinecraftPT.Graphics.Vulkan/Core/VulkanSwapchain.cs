using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Engine.Configuration;
using MinecraftPT.Utils.Math;

using Silk.NET.Vulkan;

using StreamlineAPI = MinecraftPT.Streamline.StreamlineAPI;

namespace MinecraftPT.Graphics.Vulkan.Core;

public unsafe class VulkanSwapchain : IDisposable
{
    private readonly VulkanDevice _device;
    private readonly ILogger<VulkanSwapchain> _logger;
    private readonly DisplaySettings _display;
    private readonly bool _useStreamlineInterposer;

    public SwapchainKHR Swapchain;
    public Format ImageFormat;
    public ColorSpaceKHR ImageColorSpace;
    public Extent2D Extent;
    public bool IsHdrActive { get; private set; }
    public HdrCapabilities HdrCapabilities { get; private set; }

    public Image[] Images = [];
    public ImageView[] ImageViews = [];

    public VulkanSwapchain(VulkanDevice device, Vector2Int windowSize, ILogger<VulkanSwapchain>? logger = null, DisplaySettings? display = null, bool useStreamlineInterposer = false)
    {
        _display = display ?? new DisplaySettings();
        _logger = logger ?? NullLogger<VulkanSwapchain>.Instance;
        _device = device;
        _useStreamlineInterposer = useStreamlineInterposer;
        CreateSwapchain(windowSize);
        CreateImageViews();
    }

    private void CreateSwapchain(Vector2Int windowSize)
    {
        _device.KhrSurface.GetPhysicalDeviceSurfaceCapabilities(_device.PhysicalDevice, _device.Surface, out var capabilities);

        Extent = new Extent2D((uint)Math.Max(1, windowSize.X), (uint)Math.Max(1, windowSize.Y));

        var hdrCaps = HdrDisplayDetector.Detect(_logger);
        if (_display.MaxLuminanceNits > 0)
            hdrCaps.MaxLuminance = _display.MaxLuminanceNits;
        HdrCapabilities = hdrCaps;

        uint formatCount = 0;
        _device.KhrSurface.GetPhysicalDeviceSurfaceFormats(_device.PhysicalDevice, _device.Surface, ref formatCount, null);
        var surfaceFormats = new SurfaceFormatKHR[formatCount];
        _device.KhrSurface.GetPhysicalDeviceSurfaceFormats(_device.PhysicalDevice, _device.Surface, ref formatCount, out surfaceFormats[0]);

        bool hdrSelected = false;
        if (HdrCapabilities.IsHdrActive && _display.Hdr == HdrMode.Auto)
        {
            // Поиск scRGB: 16-bit Float с Extended Linear sRGB colorspace
            foreach (var sf in surfaceFormats)
            {
                if (sf.Format == Format.R16G16B16A16Sfloat && sf.ColorSpace == ColorSpaceKHR.SpaceExtendedSrgbLinearExt)
                {
                    ImageFormat = sf.Format;
                    ImageColorSpace = sf.ColorSpace;
                    IsHdrActive = true;
                    hdrSelected = true;
                    _logger.LogInformation("HDR scRGB 16-bit float swapchain enabled, display peak luminance {MaxLuminance:F0} nits", HdrCapabilities.MaxLuminance);
                    break;
                }
            }

            if (!hdrSelected)
            {
                _logger.LogWarning("HDR is active on the monitor, but VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT (R16G16B16A16_SFLOAT) is not supported by surface formats. Falling back to SDR");
            }
        }

        if (!hdrSelected)
        {
            // Для SDR выбираем UNORM: Swapchain принимает уже готовые дисплейные sRGB значения напрямую 1:1
            // без аппаратной повторной гамма-конверсии
            // Порядок: RGBA8 (storage-запись обязательна по спецификации Vulkan), затем BGRA8.
            bool unormSupported = false;
            foreach (var sf in surfaceFormats)
            {
                if (sf.Format == Format.R8G8B8A8Unorm && sf.ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
                {
                    ImageFormat = sf.Format;
                    ImageColorSpace = sf.ColorSpace;
                    unormSupported = true;
                    break;
                }
            }

            if (!unormSupported)
            {
                foreach (var sf in surfaceFormats)
                {
                    if (sf.Format == Format.B8G8R8A8Unorm && sf.ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
                    {
                        ImageFormat = sf.Format;
                        ImageColorSpace = sf.ColorSpace;
                        unormSupported = true;
                        break;
                    }
                }
            }

            if (!unormSupported)
            {
                ImageFormat = Format.B8G8R8A8Unorm;
                ImageColorSpace = ColorSpaceKHR.SpaceSrgbNonlinearKhr;
            }

            IsHdrActive = false;
            _logger.LogInformation("SDR direct sRGB (UNORM) swapchain enabled: {Format} (display HDR active: {IsHdrActive})", ImageFormat, HdrCapabilities.IsHdrActive);
        }

        // Финальный tonemap пишет прямо в swapchain-изображение как в storage image (без промежуточной картинки и blit).
        if ((capabilities.SupportedUsageFlags & ImageUsageFlags.StorageBit) == 0)
            throw new NotSupportedException("Swapchain images do not support STORAGE usage on this GPU/surface, which is required.");

        _device.Vk.GetPhysicalDeviceFormatProperties(_device.PhysicalDevice, ImageFormat, out var formatProps);
        if ((formatProps.OptimalTilingFeatures & FormatFeatureFlags.StorageImageBit) == 0)
            throw new NotSupportedException($"Swapchain format {ImageFormat} does not support storage image writes on this GPU.");

        uint imageCount = 3;
        if (capabilities.MinImageCount > imageCount) imageCount = capabilities.MinImageCount;
        if (capabilities.MaxImageCount > 0 && imageCount > capabilities.MaxImageCount) imageCount = capabilities.MaxImageCount;

        uint presentModeCount = 0;
        _device.KhrSurface.GetPhysicalDeviceSurfacePresentModes(_device.PhysicalDevice, _device.Surface, ref presentModeCount, null);
        var presentModes = new PresentModeKHR[presentModeCount];
        _device.KhrSurface.GetPhysicalDeviceSurfacePresentModes(_device.PhysicalDevice, _device.Surface, ref presentModeCount, out presentModes[0]);

        bool hasMailbox = false;
        bool hasImmediate = false;
        foreach (var mode in presentModes)
        {
            if (mode == PresentModeKHR.MailboxKhr) hasMailbox = true;
            else if (mode == PresentModeKHR.ImmediateKhr) hasImmediate = true;
        }

        // FIFO поддерживается всегда; остальные режимы — с откатом к следующему по списку
        PresentModeKHR presentMode = _display.VSync switch
        {
            VSyncMode.Off => hasImmediate ? PresentModeKHR.ImmediateKhr : hasMailbox ? PresentModeKHR.MailboxKhr : PresentModeKHR.FifoKhr,
            VSyncMode.Mailbox => hasMailbox ? PresentModeKHR.MailboxKhr : PresentModeKHR.FifoKhr,
            _ => PresentModeKHR.FifoKhr
        };

        _logger.LogInformation("Swapchain present mode: {PresentMode}", presentMode);

        uint* queueFamilyIndices = stackalloc uint[2] { _device.GraphicsFamilyIndex, _device.PresentFamilyIndex };
        bool sameQueue = _device.GraphicsFamilyIndex == _device.PresentFamilyIndex;

        SwapchainCreateInfoKHR createInfo = new()
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = _device.Surface,
            MinImageCount = imageCount,
            ImageFormat = ImageFormat,
            ImageColorSpace = ImageColorSpace,
            ImageExtent = Extent,
            ImageArrayLayers = 1,
            ImageUsage = ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.StorageBit,
            ImageSharingMode = sameQueue ? SharingMode.Exclusive : SharingMode.Concurrent,
            QueueFamilyIndexCount = sameQueue ? 0u : 2u,
            PQueueFamilyIndices = sameQueue ? null : queueFamilyIndices,
            PreTransform = capabilities.CurrentTransform,
            CompositeAlpha = CompositeAlphaFlagsKHR.OpaqueBitKhr,
            PresentMode = presentMode,
            Clipped = Vk.True
        };

        if (_useStreamlineInterposer)
        {
            // Проходим через sl.interposer.dll, чтобы sl.reflex внедрил VkSwapchainLatencyCreateInfoNV
            // и зарегистрировал дескриптор swapchain в VkNvLowLatency2 (VK_NV_low_latency2).
            ulong swapchainHandle = 0;
            Result res = (Result)StreamlineAPI.vkCreateSwapchainKHR((void*)_device.Device.Handle, &createInfo, null, &swapchainHandle);
            res.Check("vkCreateSwapchainKHR");
            if (swapchainHandle == 0)
                throw new VulkanResultException(Result.ErrorUnknown, "vkCreateSwapchainKHR");
            Swapchain = new SwapchainKHR(swapchainHandle);
        }
        else
        {
            _device.KhrSwapchain.CreateSwapchain(_device.Device, in createInfo, null, out Swapchain).Check("vkCreateSwapchainKHR");
        }

        _device.KhrSwapchain.GetSwapchainImages(_device.Device, Swapchain, ref imageCount, null);
        Images = new Image[imageCount];
        _device.KhrSwapchain.GetSwapchainImages(_device.Device, Swapchain, ref imageCount, out Images[0]);

        if (IsHdrActive && _device.IsHdrMetadataSupported)
        {
            SetHdrMetadata();
        }
    }

    private void SetHdrMetadata()
    {
        if (_device.ExtHdrMetadata == null) return;

        HdrMetadataEXT metadata = new()
        {
            SType = StructureType.HdrMetadataExt,
            DisplayPrimaryRed = new XYColorEXT(HdrCapabilities.RedPrimaryX, HdrCapabilities.RedPrimaryY),
            DisplayPrimaryGreen = new XYColorEXT(HdrCapabilities.GreenPrimaryX, HdrCapabilities.GreenPrimaryY),
            DisplayPrimaryBlue = new XYColorEXT(HdrCapabilities.BluePrimaryX, HdrCapabilities.BluePrimaryY),
            WhitePoint = new XYColorEXT(HdrCapabilities.WhitePointX, HdrCapabilities.WhitePointY),
            MaxLuminance = HdrCapabilities.MaxLuminance > 0 ? HdrCapabilities.MaxLuminance : 1000.0f,
            MinLuminance = HdrCapabilities.MinLuminance > 0 ? HdrCapabilities.MinLuminance : 0.001f,
            MaxContentLightLevel = HdrCapabilities.MaxLuminance > 0 ? HdrCapabilities.MaxLuminance : 1000.0f,
            MaxFrameAverageLightLevel = HdrCapabilities.MaxFullFrameLuminance > 0 ? HdrCapabilities.MaxFullFrameLuminance : 400.0f
        };

        var swapchain = Swapchain;
        _device.ExtHdrMetadata.SetHdrMetadata(_device.Device, 1, &swapchain, &metadata);
        _logger.LogInformation("HDR metadata sent to display: MaxLuminance = {MaxLuminance:F0} nits, MinLuminance = {MinLuminance:F4} nits", metadata.MaxLuminance, metadata.MinLuminance);
    }

    private void CreateImageViews()
    {
        ImageViews = new ImageView[Images.Length];

        for (int i = 0; i < Images.Length; i++)
        {
            ImageViewCreateInfo createInfo = new()
            {
                SType = StructureType.ImageViewCreateInfo,
                Image = Images[i],
                ViewType = ImageViewType.Type2D,
                Format = ImageFormat,
                Components = new ComponentMapping(ComponentSwizzle.Identity, ComponentSwizzle.Identity, ComponentSwizzle.Identity, ComponentSwizzle.Identity),
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
            };

            _device.Vk.CreateImageView(_device.Device, in createInfo, null, out ImageViews[i]);
        }
    }

    public void Dispose()
    {
        foreach (var iv in ImageViews)
        {
            if (iv.Handle != 0) _device.Vk.DestroyImageView(_device.Device, iv, null);
        }
        ImageViews = [];

        if (Swapchain.Handle != 0)
        {
            if (_useStreamlineInterposer)
            {
                StreamlineAPI.vkDestroySwapchainKHR((void*)_device.Device.Handle, Swapchain.Handle, null);
            }
            else
            {
                _device.KhrSwapchain.DestroySwapchain(_device.Device, Swapchain, null);
            }
            Swapchain = default;
        }
    }
}