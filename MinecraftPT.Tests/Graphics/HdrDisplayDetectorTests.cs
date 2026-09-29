using MinecraftPT.Graphics.Vulkan.Core;
using Xunit;
using Xunit.Abstractions;

namespace MinecraftPT.Tests.Graphics;

public class HdrDisplayDetectorTests
{
    private readonly ITestOutputHelper _output;

    public HdrDisplayDetectorTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Detect_ReturnsDisplayCapabilitiesWithoutThrowing()
    {
        var caps = HdrDisplayDetector.Detect();
        _output.WriteLine($"HDR Active: {caps.IsHdrActive}");
        _output.WriteLine($"Max Luminance: {caps.MaxLuminance} nits");
        _output.WriteLine($"Min Luminance: {caps.MinLuminance} nits");
        _output.WriteLine($"Max Full Frame Luminance: {caps.MaxFullFrameLuminance} nits");
        _output.WriteLine($"Red Primary: ({caps.RedPrimaryX}, {caps.RedPrimaryY})");
        _output.WriteLine($"Green Primary: ({caps.GreenPrimaryX}, {caps.GreenPrimaryY})");
        _output.WriteLine($"Blue Primary: ({caps.BluePrimaryX}, {caps.BluePrimaryY})");
        _output.WriteLine($"White Point: ({caps.WhitePointX}, {caps.WhitePointY})");

        // The method should safely complete and return valid numeric fields
        Assert.True(caps.MaxLuminance >= 0.0f);
    }
}
