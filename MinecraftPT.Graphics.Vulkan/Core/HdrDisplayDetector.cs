using System.Runtime.InteropServices;

using Microsoft.Extensions.Logging;
using Silk.NET.DXGI;

namespace MinecraftPT.Graphics.Vulkan.Core;

public struct HdrCapabilities
{
    public string DeviceName;
    public bool IsHdrSupported;
    public bool IsHdrActive;
    public float MaxLuminance;
    public float MinLuminance;
    public float MaxFullFrameLuminance;
    public float RedPrimaryX;
    public float RedPrimaryY;
    public float GreenPrimaryX;
    public float GreenPrimaryY;
    public float BluePrimaryX;
    public float BluePrimaryY;
    public float WhitePointX;
    public float WhitePointY;
}

public static unsafe partial class HdrDisplayDetector
{
    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(in Guid riid, out void* ppFactory);

    public static HdrCapabilities Detect(ILogger? logger = null)
    {
        HdrCapabilities caps = default;
        try
        {
            Guid factoryGuid = IDXGIFactory1.Guid;
            int hr = CreateDXGIFactory1(in factoryGuid, out void* pFactory);
            if (hr < 0 || pFactory == null)
            {
                return caps;
            }

            IDXGIFactory1* factory = (IDXGIFactory1*)pFactory;

            uint adapterIndex = 0;
            IDXGIAdapter1* adapter = null;
            bool foundActiveHdr = false;

            while (factory->EnumAdapters1(adapterIndex++, &adapter) >= 0)
            {
                uint outputIndex = 0;
                IDXGIOutput* output = null;
                while (adapter->EnumOutputs(outputIndex++, &output) >= 0)
                {
                    Guid output6Guid = IDXGIOutput6.Guid;
                    void* pOutput6 = null;
                    if (output->QueryInterface(&output6Guid, &pOutput6) >= 0 && pOutput6 != null)
                    {
                        IDXGIOutput6* output6 = (IDXGIOutput6*)pOutput6;
                        OutputDesc1 desc1;
                        if (output6->GetDesc1(&desc1) >= 0)
                        {
                            bool isHdrActive = desc1.ColorSpace == ColorSpaceType.RgbFullG2084NoneP2020;
                            bool isHdrSupported = desc1.MaxLuminance > 250.0f;
                            bool isPrimary = desc1.DesktopCoordinates.Min.X == 0 && desc1.DesktopCoordinates.Min.Y == 0;
                            string devName = new string(desc1.DeviceName);

                            // Приоритет:
                            // 1. Активный HDR монитор
                            // 2. Основной монитор (Primary display at 0,0)
                            // 3. Первый найденный
                            bool shouldSelect = isHdrActive || (!foundActiveHdr && (isPrimary || caps.MaxLuminance == 0));

                            if (shouldSelect)
                            {
                                caps.DeviceName = devName.TrimEnd('\0');
                                caps.IsHdrSupported = isHdrSupported;
                                caps.IsHdrActive = isHdrActive;
                                caps.MaxLuminance = desc1.MaxLuminance;
                                caps.MinLuminance = desc1.MinLuminance;
                                caps.MaxFullFrameLuminance = desc1.MaxFullFrameLuminance;
                                caps.RedPrimaryX = desc1.RedPrimary[0];
                                caps.RedPrimaryY = desc1.RedPrimary[1];
                                caps.GreenPrimaryX = desc1.GreenPrimary[0];
                                caps.GreenPrimaryY = desc1.GreenPrimary[1];
                                caps.BluePrimaryX = desc1.BluePrimary[0];
                                caps.BluePrimaryY = desc1.BluePrimary[1];
                                caps.WhitePointX = desc1.WhitePoint[0];
                                caps.WhitePointY = desc1.WhitePoint[1];

                                if (isHdrActive)
                                {
                                    foundActiveHdr = true;
                                }
                            }
                        }
                        output6->Release();
                    }
                    output->Release();
                }
                adapter->Release();
            }

            factory->Release();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "DXGI HDR detection failed");
        }

        return caps;
    }
}
