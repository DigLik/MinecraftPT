using MinecraftPT.Engine.Configuration;
using Xunit;
using MinecraftPT.Graphics.Vulkan;
using MinecraftPT.Streamline;

namespace MinecraftPT.Tests.Streamline;

public class DlssConfigurationTests
{
    [Fact]
    public void DlssConfiguration_DefaultValues_AreConfiguredForPerformanceGen2()
    {
        // Убеждаемся, что по умолчанию для SR выставлен Performance + Preset M (Gen 2 Transformer)
        Assert.Equal(DLSSMode.eMaxPerformance, DlssConfiguration.SrMode);
        Assert.Equal(DLSSPreset.ePresetM, DlssConfiguration.SrPreset);

        // Убеждаемся, что для DLSS Ray Reconstruction по умолчанию выставлен Balanced и пресет F (Gen 2 Transformer)
        Assert.Equal(DLSSMode.eBalanced, DlssConfiguration.RrMode);
        Assert.Equal(DLSSDPreset.ePresetF, DlssConfiguration.RrPreset);
        Assert.Equal(DLSSDNormalRoughnessMode.ePacked, DlssConfiguration.RrNormalRoughnessMode);
    }

    [Fact]
    public void DlssConfiguration_CanBeModifiedCentrally()
    {
        var prevSrMode = DlssConfiguration.SrMode;
        var prevSrPreset = DlssConfiguration.SrPreset;

        try
        {
            // Проверяем возможность смены на DLAA + Preset K
            DlssConfiguration.SrMode = DLSSMode.eDLAA;
            DlssConfiguration.SrPreset = DLSSPreset.ePresetK;

            Assert.Equal(DLSSMode.eDLAA, DlssConfiguration.SrMode);
            Assert.Equal(DLSSPreset.ePresetK, DlssConfiguration.SrPreset);
        }
        finally
        {
            // Восстанавливаем дефолтное состояние
            DlssConfiguration.SrMode = prevSrMode;
            DlssConfiguration.SrPreset = prevSrPreset;
        }
    }

    [Fact]
    public void RenderPipelineInterface_HasRequestHistoryResetContract()
    {
        var method = typeof(MinecraftPT.Engine.Abstractions.IRenderPipeline).GetMethod("RequestHistoryReset");
        Assert.NotNull(method);
        Assert.Equal(typeof(void), method.ReturnType);
        Assert.Empty(method.GetParameters());
    }

    [Fact]
    public void DefaultDlssSettings_MatchPreviousHardcodedConfiguration()
    {
        var prev = (DlssConfiguration.SrMode, DlssConfiguration.SrPreset, DlssConfiguration.RrMode, DlssConfiguration.RrPreset);
        try
        {
            DlssConfiguration.Apply(new DlssSettings());
            Assert.Equal(DLSSMode.eMaxPerformance, DlssConfiguration.SrMode);
            Assert.Equal(DLSSPreset.ePresetM, DlssConfiguration.SrPreset);
            Assert.Equal(DLSSMode.eBalanced, DlssConfiguration.RrMode);
            Assert.Equal(DLSSDPreset.ePresetF, DlssConfiguration.RrPreset);
        }
        finally
        {
            (DlssConfiguration.SrMode, DlssConfiguration.SrPreset, DlssConfiguration.RrMode, DlssConfiguration.RrPreset) = prev;
        }
    }

    [Fact]
    public void RenderSettings_JitterPhases_MeetsDlssRrMinimum()
    {
        Assert.True(new RenderSettings().JitterPhases >= 32);
    }

    [Fact]
    public void StreamlineAPI_WhenNotInitialized_ShutdownReturnsNotInitializedWithoutThrowing()
    {
        Assert.False(StreamlineAPI.IsInitialized);
        Assert.Equal((int)Result.eErrorNotInitialized, StreamlineAPI.slShutdown());
    }
}
