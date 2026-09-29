using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;
using MinecraftPT.Streamline;

namespace MinecraftPT.Tests.Streamline;

/// <summary>
/// Проверка бинарной совместимости (x64) управляемых структур с заголовками Streamline SDK 2.14.16
/// (<c>streamline-sdk-v2.14.16/include</c>). Ожидаемые смещения вычислены по правилам выравнивания MSVC x64:
/// <c>sl::BaseStructure</c> = { next* @0, StructType @8 (16 байт), size_t structVersion @24 } — 32 байта, выравнивание 8.
/// </summary>
[Collection("Streamline")]
public unsafe class StreamlineAbiLayoutTests
{
    private static long Off<T>(T* basePtr, void* field) where T : unmanaged => (byte*)field - (byte*)basePtr;

    [Fact]
    public void BaseStructure_MatchesSlStructH()
    {
        Assert.Equal(32, sizeof(BaseStructure));
        Assert.Equal(16, sizeof(StructType));
        BaseStructure s = default;
        Assert.Equal(0, Off(&s, &s.Next));
        Assert.Equal(8, Off(&s, &s.StructType));
        Assert.Equal(24, Off(&s, &s.StructVersion));
    }

    [Fact]
    public void Preferences_MatchesSlCoreTypesH()
    {
        Preferences s = default;
        Assert.Equal(144, sizeof(Preferences));
        Assert.Equal(32, Off(&s, &s.ShowConsole));
        Assert.Equal(36, Off(&s, &s.LogLevel));
        Assert.Equal(40, Off(&s, &s.PathsToPlugins));
        Assert.Equal(48, Off(&s, &s.NumPathsToPlugins));
        Assert.Equal(56, Off(&s, &s.PathToLogsAndData));
        Assert.Equal(64, Off(&s, &s.AllocateCallback));
        Assert.Equal(72, Off(&s, &s.ReleaseCallback));
        Assert.Equal(80, Off(&s, &s.LogMessageCallback));
        Assert.Equal(88, Off(&s, &s.Flags));
        Assert.Equal(96, Off(&s, &s.FeaturesToLoad));
        Assert.Equal(104, Off(&s, &s.NumFeaturesToLoad));
        Assert.Equal(108, Off(&s, &s.ApplicationId));
        Assert.Equal(112, Off(&s, &s.Engine));
        Assert.Equal(120, Off(&s, &s.EngineVersion));
        Assert.Equal(128, Off(&s, &s.ProjectId));
        Assert.Equal(136, Off(&s, &s.RenderAPI));
    }

    [Fact]
    public void Resource_MatchesSlCoreTypesH()
    {
        Resource s = default;
        Assert.Equal(112, sizeof(Resource));
        Assert.Equal(1, sizeof(ResourceType));
        Assert.Equal(32, Off(&s, &s.Type));
        Assert.Equal(40, Off(&s, &s.Native));
        Assert.Equal(48, Off(&s, &s.Memory));
        Assert.Equal(56, Off(&s, &s.View));
        Assert.Equal(64, Off(&s, &s.State));
        Assert.Equal(68, Off(&s, &s.Width));
        Assert.Equal(72, Off(&s, &s.Height));
        Assert.Equal(76, Off(&s, &s.NativeFormat));
        Assert.Equal(80, Off(&s, &s.MipLevels));
        Assert.Equal(84, Off(&s, &s.ArrayLayers));
        Assert.Equal(88, Off(&s, &s.GpuVirtualAddress));
        Assert.Equal(96, Off(&s, &s.Flags));
        Assert.Equal(100, Off(&s, &s.Usage));
        Assert.Equal(104, Off(&s, &s.Reserved));
    }

    [Fact]
    public void Constants_MatchesSlConstsH()
    {
        Constants s = default;
        Assert.Equal(456, sizeof(Constants));
        Assert.Equal(1, sizeof(MinecraftPT.Streamline.Boolean));
        Assert.Equal(32, Off(&s, &s.CameraViewToClip));
        Assert.Equal(96, Off(&s, &s.ClipToCameraView));
        Assert.Equal(160, Off(&s, &s.ClipToLensClip));
        Assert.Equal(224, Off(&s, &s.ClipToPrevClip));
        Assert.Equal(288, Off(&s, &s.PrevClipToClip));
        Assert.Equal(352, Off(&s, &s.JitterOffset));
        Assert.Equal(360, Off(&s, &s.MvecScale));
        Assert.Equal(368, Off(&s, &s.CameraPinholeOffset));
        Assert.Equal(376, Off(&s, &s.CameraPos));
        Assert.Equal(388, Off(&s, &s.CameraUp));
        Assert.Equal(400, Off(&s, &s.CameraRight));
        Assert.Equal(412, Off(&s, &s.CameraFwd));
        Assert.Equal(424, Off(&s, &s.CameraNear));
        Assert.Equal(428, Off(&s, &s.CameraFar));
        Assert.Equal(432, Off(&s, &s.CameraFOV));
        Assert.Equal(436, Off(&s, &s.CameraAspectRatio));
        Assert.Equal(440, Off(&s, &s.MotionVectorsInvalidValue));
        Assert.Equal(444, Off(&s, &s.DepthInverted));
        Assert.Equal(445, Off(&s, &s.CameraMotionIncluded));
        Assert.Equal(446, Off(&s, &s.MotionVectors3D));
        Assert.Equal(447, Off(&s, &s.Reset));
        Assert.Equal(448, Off(&s, &s.OrthographicProjection));
        Assert.Equal(449, Off(&s, &s.MotionVectorsDilated));
        Assert.Equal(450, Off(&s, &s.MotionVectorsJittered));
        Assert.Equal(452, Off(&s, &s.MinRelativeLinearDepthObjectSeparation));
    }

    [Fact]
    public void DLSSOptions_MatchesSlDlssH()
    {
        DLSSOptions s = default;
        Assert.Equal(88, sizeof(DLSSOptions));
        Assert.Equal(32, Off(&s, &s.Mode));
        Assert.Equal(36, Off(&s, &s.OutputWidth));
        Assert.Equal(40, Off(&s, &s.OutputHeight));
        Assert.Equal(44, Off(&s, &s.Sharpness));
        Assert.Equal(48, Off(&s, &s.PreExposure));
        Assert.Equal(52, Off(&s, &s.ExposureScale));
        Assert.Equal(56, Off(&s, &s.ColorBuffersHDR));
        Assert.Equal(57, Off(&s, &s.IndicatorInvertAxisX));
        Assert.Equal(58, Off(&s, &s.IndicatorInvertAxisY));
        Assert.Equal(60, Off(&s, &s.DlaaPreset));
        Assert.Equal(64, Off(&s, &s.QualityPreset));
        Assert.Equal(68, Off(&s, &s.BalancedPreset));
        Assert.Equal(72, Off(&s, &s.PerformancePreset));
        Assert.Equal(76, Off(&s, &s.UltraPerformancePreset));
        Assert.Equal(80, Off(&s, &s.UltraQualityPreset));
        Assert.Equal(84, Off(&s, &s.UseAutoExposure));
        Assert.Equal(85, Off(&s, &s.AlphaUpscalingEnabled));
    }

    [Fact]
    public void DLSSDOptions_MatchesSlDlssDH()
    {
        DLSSDOptions s = default;
        Assert.Equal(224, sizeof(DLSSDOptions));
        Assert.Equal(32, Off(&s, &s.Mode));
        Assert.Equal(36, Off(&s, &s.OutputWidth));
        Assert.Equal(40, Off(&s, &s.OutputHeight));
        Assert.Equal(44, Off(&s, &s.Sharpness));
        Assert.Equal(48, Off(&s, &s.PreExposure));
        Assert.Equal(52, Off(&s, &s.ExposureScale));
        Assert.Equal(56, Off(&s, &s.ColorBuffersHDR));
        Assert.Equal(57, Off(&s, &s.IndicatorInvertAxisX));
        Assert.Equal(58, Off(&s, &s.IndicatorInvertAxisY));
        Assert.Equal(60, Off(&s, &s.NormalRoughnessMode));
        Assert.Equal(64, Off(&s, &s.WorldToCameraView));
        Assert.Equal(128, Off(&s, &s.CameraViewToWorld));
        Assert.Equal(192, Off(&s, &s.AlphaUpscalingEnabled));
        Assert.Equal(196, Off(&s, &s.DlaaPreset));
        Assert.Equal(200, Off(&s, &s.QualityPreset));
        Assert.Equal(204, Off(&s, &s.BalancedPreset));
        Assert.Equal(208, Off(&s, &s.PerformancePreset));
        Assert.Equal(212, Off(&s, &s.UltraPerformancePreset));
        Assert.Equal(216, Off(&s, &s.UltraQualityPreset));
    }

    [Fact]
    public void ReflexReports_MatchSlReflexH()
    {
        Assert.Equal(152, sizeof(ReflexReport));
        Assert.Equal(48, sizeof(ReflexReport2));

        ReflexReport r = default;
        Assert.Equal(32, Off(&r, &r.FrameID));
        Assert.Equal(136, Off(&r, &r.GpuRenderEndTime));
        Assert.Equal(144, Off(&r, &r.GpuActiveRenderTimeUs));
        Assert.Equal(148, Off(&r, &r.GpuFrameTimeUs));

        ReflexReport2 r2 = default;
        Assert.Equal(32, Off(&r2, &r2.CameraConstructedTime));
        Assert.Equal(40, Off(&r2, &r2.CrossAdapterCopyTimeUs));
    }

    [Fact]
    public void ReflexState_MatchesSlReflexH()
    {
        ReflexState s = default;
        Assert.Equal(12848, sizeof(ReflexState));
        Assert.Equal(32, Off(&s, &s.LowLatencyAvailable));
        Assert.Equal(33, Off(&s, &s.LatencyReportAvailable));
        Assert.Equal(36, Off(&s, &s.StatsWindowMessage));
        Assert.Equal(40, Off(&s, s.FrameReportRaw));
        Assert.Equal(40 + 64 * 152, Off(&s, &s.FlashIndicatorDriverControlled));
        Assert.Equal(9776, Off(&s, s.FrameReport2Raw));
    }

    private sealed class ReflexStateHolder
    {
        public ReflexState State;
    }

    [Fact]
    public void ReflexState_FrameReports_ReadFromHeapInstance()
    {
        var holder = new ReflexStateHolder { State = ReflexState.Create() };
        holder.State.FrameReportRaw[3 * 152 + 32] = 0x2A; // frameReport[3].frameID младший байт
        holder.State.FrameReport2Raw[5 * 48 + 40] = 0x07; // frameReport2[5].crossAdapterCopyTimeUs

        ReadOnlySpan<ReflexReport> reports = holder.State.FrameReports;
        ReadOnlySpan<ReflexReport2> reports2 = holder.State.FrameReports2;

        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

        Assert.Equal(ReflexState.ReflexFrameReportCount, reports.Length);
        Assert.Equal(ReflexState.ReflexFrameReportCount, reports2.Length);
        Assert.Equal(0x2AUL, reports[3].FrameID);
        Assert.Equal(7u, reports2[5].CrossAdapterCopyTimeUs);
        Assert.True(Unsafe.AreSame(
            ref Unsafe.As<ReflexReport, byte>(ref Unsafe.AsRef(in reports[0])),
            ref holder.State.FrameReportRaw[0]));
    }

    [Fact]
    public void ResetFeatureFunctions_ClearsAllPointers()
    {
        StreamlineMockHelper.EnsureMockFunctionPointers();
        try
        {
            Assert.True(DlssAPI.IsLoaded);
            Assert.True(DlssdAPI.IsLoaded);
            Assert.True(ReflexAPI.IsLoaded);
            Assert.True(PclAPI.IsLoaded);

            StreamlineAPI.ResetFeatureFunctions();

            Assert.False(DlssAPI.IsLoaded);
            Assert.False(DlssdAPI.IsLoaded);
            Assert.False(ReflexAPI.IsLoaded);
            Assert.False(PclAPI.IsLoaded);
            Assert.True(DlssAPI.GetStatePtr == null && DlssAPI.GetOptimalSettingsPtr == null);
            Assert.True(DlssdAPI.GetStatePtr == null && DlssdAPI.GetOptimalSettingsPtr == null);
            Assert.True(ReflexAPI.SleepPtr == null && ReflexAPI.GetStatePtr == null && ReflexAPI.SetCameraDataPtr == null);
            Assert.True(PclAPI.SetOptionsPtr == null && PclAPI.GetStatePtr == null);

            var vp = new ViewportHandle(1);
            Assert.Equal(Result.eErrorNotInitialized, DlssAPI.SetOptions(in vp, DLSSOptions.Create()));
            Assert.Equal(Result.eErrorNotInitialized, ReflexAPI.SetOptions(ReflexOptions.Create()));
        }
        finally
        {
            // Восстанавливаем моки для остальных тестов коллекции "Streamline"
            typeof(StreamlineMockHelper)
                .GetField("_initialized", BindingFlags.NonPublic | BindingFlags.Static)!
                .SetValue(null, false);
            StreamlineMockHelper.EnsureMockFunctionPointers();
        }
    }

    [Fact]
    public void ConsoleSilencer_NestedBeginEnd_IsBalanced()
    {
        var outer = ConsoleSilencer.BeginSilence();
        var inner = ConsoleSilencer.BeginSilence();
        ConsoleSilencer.EndSilence(inner);
        ConsoleSilencer.EndSilence(outer);

        // Лишний EndSilence с неактивным контекстом не должен нарушать состояние
        ConsoleSilencer.EndSilence(default);

        int result = ConsoleSilencer.RunSilenced(() => ConsoleSilencer.RunSilenced(() => 42));
        Assert.Equal(42, result);
    }
}
