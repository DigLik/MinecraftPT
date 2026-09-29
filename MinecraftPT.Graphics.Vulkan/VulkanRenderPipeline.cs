using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Graphics.Vulkan.Core;
using MinecraftPT.Streamline;
using MinecraftPT.Utils.Math;

using Silk.NET.Vulkan;

using Result = Silk.NET.Vulkan.Result;
using Semaphore = Silk.NET.Vulkan.Semaphore;
using SlBoolean = MinecraftPT.Streamline.Boolean;
using SlResult = MinecraftPT.Streamline.Result;

namespace MinecraftPT.Graphics.Vulkan;

public unsafe partial class VulkanRenderPipeline : IRenderPipeline
{
    private struct DrawCall
    {
        public IMesh Mesh;
        public Vector3 Position;
    }

    public struct InstanceData
    {
        public uint VertexOffset;
        public uint IndexOffset;
        public uint OpaqueIndexCount;
        public uint Pad2;
        public ulong VertexAddress;
        public ulong IndexAddress;
    }

    private const int MaxFramesInFlight = 3;
    private const int WavefrontBindingCount = 8;
    private const uint MaxSamplesPerPixel = RenderSettings.MaxSamplesPerPixel;
    private int _currentFrame = 0;

    private readonly VulkanDevice _device;
    private VulkanSwapchain _swapchain;
    private VulkanWavefrontPipeline? _pipeline;
    private VulkanPostProcessPipeline? _postProcessPipeline;
    private VulkanAtmospherePipeline? _atmospherePipeline;
    private Action<CommandBuffer, string>? _gpuBeginAction;
    private Action<CommandBuffer>? _gpuEndAction;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<VulkanRenderPipeline> _logger;

    // Wavefront Queues & Buffers
    private VulkanBuffer? _wavefrontCountersBuffer;
    private VulkanBuffer? _rayQueuePingBuffer;
    private VulkanBuffer? _rayQueuePongBuffer;
    private VulkanBuffer? _hitRecordsBuffer;
    private VulkanBuffer? _opaqueQueueBuffer;
    private VulkanBuffer? _glassQueueBuffer;
    private VulkanBuffer? _shadowQueueBuffer;
    private VulkanBuffer? _primaryPathStateBuffer;

    private DescriptorPool _wavefrontDescriptorPool;
    private readonly DescriptorSet[] _wavefrontDescriptorSetsPing = new DescriptorSet[MaxFramesInFlight];
    private readonly DescriptorSet[] _wavefrontDescriptorSetsPong = new DescriptorSet[MaxFramesInFlight];

    private CommandPool _commandPool;
    private readonly CommandBuffer[] _commandBuffers = new CommandBuffer[MaxFramesInFlight];

    private readonly Semaphore[] _imageAvailableSemaphores = new Semaphore[MaxFramesInFlight];
    private Semaphore[] _renderFinishedSemaphores = [];
    private readonly Fence[] _inFlightFences = new Fence[MaxFramesInFlight];

    private readonly VulkanBuffer[] _cameraBuffers = new VulkanBuffer[MaxFramesInFlight];
    private DescriptorPool _descriptorPool;
    private readonly DescriptorSet[] _descriptorSets = new DescriptorSet[MaxFramesInFlight];

    private Vector2Int _framebufferSize;
    private bool _framebufferResized = false;

    // Output target image (high-res)
    private Image _storageImage;
    private DeviceMemory _storageImageMemory;
    private ImageView _storageImageView;

    // DLSS / G-buffer resources
    // Имена диапазонов для Nsight (Debug.Profile): по одному набору на номер отскока
    private static readonly string[] IntersectLabels = MakeBounceLabels("Intersect");
    private static readonly string[] BinningLabels = MakeBounceLabels("Binning");
    private static readonly string[] ShadeOpaqueLabels = MakeBounceLabels("ShadeOpaque");
    private static readonly string[] ShadeGlassLabels = MakeBounceLabels("ShadeGlass");
    private static readonly string[] ShadowLabels = MakeBounceLabels("Shadow");
    private static string[] MakeBounceLabels(string name) => [.. Enumerable.Range(0, 9).Select(i => $"{name} b{i}")];

    // CPU-профиль фаз RenderFrame (Debug.Profile): суммарные тики по фазам, итог пишется в cpu_phases.txt при Dispose
    private readonly bool ProfileCpu;
    private static readonly string[] CpuPhaseNames = ["camera+frame start", "fence wait", "mesh dispose", "acquire", "streamline+reflex", "TLAS build (cpu)", "update descriptors", "record rest (+DLSS cpu)", "submit+present"];
    private readonly long[] _cpuPhaseTicks = new long[CpuPhaseNames.Length];
    private long _cpuMarkLast;
    private long _cpuFrames;
    private long _cpuDrawCalls;

    // GPU-профиль проходов (Debug.Profile): аппаратные таймстемпы на границах меток, результаты читаются при следующем заходе слота
    private const int GpuQueriesPerFrame = 128;
    private QueryPool _gpuQueryPool;
    private readonly List<string>[] _gpuPassNames = [[], [], []];
    private readonly Dictionary<string, List<double>> _gpuPassMs = [];

    private void GpuProfileInit()
    {
        if (!ProfileCpu) return;
        QueryPoolCreateInfo info = new() { SType = StructureType.QueryPoolCreateInfo, QueryType = QueryType.Timestamp, QueryCount = GpuQueriesPerFrame * MaxFramesInFlight };
        _device.Vk.CreateQueryPool(_device.Device, in info, null, out _gpuQueryPool);
    }

    /// <summary>Читает таймстемпы прошлого использования слота (fence слота уже дождались).</summary>
    private void GpuProfileCollect()
    {
        if (!ProfileCpu || _gpuQueryPool.Handle == 0) return;
        var names = _gpuPassNames[_currentFrame];
        if (names.Count == 0) return;

        int queryCount = names.Count * 2;
        ulong* ts = stackalloc ulong[queryCount];
        var res = _device.Vk.GetQueryPoolResults(_device.Device, _gpuQueryPool, (uint)(_currentFrame * GpuQueriesPerFrame), (uint)queryCount, (nuint)(queryCount * sizeof(ulong)), ts, sizeof(ulong), QueryResultFlags.Result64Bit);
        if (res == Result.Success)
        {
            _device.Vk.GetPhysicalDeviceProperties(_device.PhysicalDevice, out var props);
            double periodNs = props.Limits.TimestampPeriod;
            for (int i = 0; i < names.Count; i++)
            {
                double ms = (ts[i * 2 + 1] - ts[i * 2]) * periodNs / 1e6;
                if (!_gpuPassMs.TryGetValue(names[i], out var list)) _gpuPassMs[names[i]] = list = new List<double>(4096);
                list.Add(ms);
            }
        }
        names.Clear();
    }

    private void GpuProfileReset(CommandBuffer cmd)
    {
        if (!ProfileCpu || _gpuQueryPool.Handle == 0) return;
        _gpuPassNames[_currentFrame].Clear();
        _device.Vk.CmdResetQueryPool(cmd, _gpuQueryPool, (uint)(_currentFrame * GpuQueriesPerFrame), GpuQueriesPerFrame);
    }

    private void GpuBegin(CommandBuffer cmd, string name)
    {
        _device.BeginLabel(cmd, name);
        if (!ProfileCpu || _gpuQueryPool.Handle == 0) return;
        var names = _gpuPassNames[_currentFrame];
        if ((names.Count + 1) * 2 > GpuQueriesPerFrame) return;
        names.Add(name);
        _device.Vk.CmdWriteTimestamp2(cmd, PipelineStageFlags2.AllCommandsBit, _gpuQueryPool, (uint)(_currentFrame * GpuQueriesPerFrame + (names.Count - 1) * 2));
    }

    private void GpuEnd(CommandBuffer cmd)
    {
        if (ProfileCpu && _gpuQueryPool.Handle != 0)
        {
            var names = _gpuPassNames[_currentFrame];
            if (names.Count > 0 && names.Count * 2 <= GpuQueriesPerFrame)
                _device.Vk.CmdWriteTimestamp2(cmd, PipelineStageFlags2.AllCommandsBit, _gpuQueryPool, (uint)(_currentFrame * GpuQueriesPerFrame + (names.Count - 1) * 2 + 1));
        }
        _device.EndLabel(cmd);
    }

    private void WriteMeshMemoryProfile()
    {
        if (!ProfileCpu) return;
        var u = _meshPool.GetUsage();
        static double Mb(ulong bytes) => bytes / 1048576.0;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(System.FormattableString.Invariant($"draw_calls={_drawCallCount}"));
        sb.AppendLine(System.FormattableString.Invariant($"vertex_used_MB={Mb(u.Vertex):F1} (chunks={u.VertexChunks})"));
        sb.AppendLine(System.FormattableString.Invariant($"index_used_MB={Mb(u.Index):F1} (chunks={u.IndexChunks})"));
        sb.AppendLine(System.FormattableString.Invariant($"blas_used_MB={Mb(u.Blas):F1} (chunks={u.BlasChunks})"));
        System.IO.File.WriteAllText("mesh_memory.txt", sb.ToString());
    }

    private void WriteGpuProfile()
    {
        if (!ProfileCpu || _gpuPassMs.Count == 0) return;
        var sb = new System.Text.StringBuilder();
        double total = 0;
        foreach (var (name, list) in _gpuPassMs.OrderBy(k => k.Key))
        {
            // Пропускаем первую четверть кадров (прогрев и стриминг чанков на старте)
            var sorted = list.Skip(list.Count / 4).OrderBy(x => x).ToArray();
            if (sorted.Length == 0) continue;
            double median = sorted[sorted.Length / 2], mean = sorted.Average();
            total += median;
            sb.AppendLine(System.FormattableString.Invariant($"{name,-16} median {median * 1000,8:F1} us   mean {mean * 1000,8:F1} us   n={sorted.Length}"));
        }
        sb.AppendLine(System.FormattableString.Invariant($"{"SUM of medians",-16} {total * 1000,8:F1} us"));
        System.IO.File.WriteAllText("gpu_passes.txt", sb.ToString());
    }

    private void CpuMark(int phase)
    {
        if (!ProfileCpu) return;
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        _cpuPhaseTicks[phase] += now - _cpuMarkLast;
        _cpuMarkLast = now;
    }

    private void WriteCpuProfile()
    {
        if (!ProfileCpu || _cpuFrames == 0) return;
        var sb = new System.Text.StringBuilder();
        double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency / _cpuFrames;
        double total = 0;
        for (int i = 0; i < CpuPhaseNames.Length; i++)
        {
            double ms = _cpuPhaseTicks[i] * toMs;
            total += ms;
            sb.AppendLine(System.FormattableString.Invariant($"{CpuPhaseNames[i],-26} {ms,8:F3} ms/frame"));
        }
        sb.AppendLine(System.FormattableString.Invariant($"{"TOTAL RenderFrame",-26} {total,8:F3} ms/frame  ({_cpuFrames} frames, avg draw calls {(double)_cpuDrawCalls / _cpuFrames:F0})"));
        System.IO.File.WriteAllText("cpu_phases.txt", sb.ToString());
    }

    // В бенчмарке Reflex Sleep пропускается, если не задано Benchmark.KeepReflexSleep
    private readonly bool IsBenchmarkMode;
    private readonly EngineSettings _settings;
    private bool _streamlineActive = false;
    private bool _useDLSS_SR = false;
    private bool _useDLSS_RR = false;
    private bool _useReflex = false;
    private bool UseStreamlineInterposer => _streamlineActive && (_useDLSS_RR || _useDLSS_SR || _useReflex);
    private ViewportHandle _slViewport;
    private Vector2Int _renderSize;
    private uint _slFrameIndex = 0;
    private float _currentJitterX = 0f;
    private float _currentJitterY = 0f;

    private FrameToken* _currentFrameToken = null;
    private FrameToken* _prevFrameToken = null;
    private Matrix4x4 _prevWorldToView = Matrix4x4.Identity;
    private Matrix4x4 _prevViewToClip = Matrix4x4.Identity;


    private readonly bool[] _materialsDirty = [true, true, true];
    private readonly bool[] _textureDirty = [true, true, true];
    private Image[] _gBufferImages = [];

    private Image _noisyColorImage;
    private DeviceMemory _noisyColorImageMemory;
    private ImageView _noisyColorImageView;

    private Image _normalImage;
    private DeviceMemory _normalImageMemory;
    private ImageView _normalImageView;

    private Image _albedoImage;
    private DeviceMemory _albedoImageMemory;
    private ImageView _albedoImageView;

    private Image _specularAlbedoImage;
    private DeviceMemory _specularAlbedoImageMemory;
    private ImageView _specularAlbedoImageView;

    private Image _motionVectorsImage;
    private DeviceMemory _motionVectorsImageMemory;
    private ImageView _motionVectorsImageView;

    private Image _depthImage;
    private DeviceMemory _depthImageMemory;
    private ImageView _depthImageView;

    private Image _colorBeforeTransparencyImage;
    private DeviceMemory _colorBeforeTransparencyImageMemory;
    private ImageView _colorBeforeTransparencyImageView;

    private Image _specularMotionVectorsImage;
    private DeviceMemory _specularMotionVectorsImageMemory;
    private ImageView _specularMotionVectorsImageView;

    private Image _exposureImage;
    private DeviceMemory _exposureImageMemory;
    private ImageView _exposureImageView;

    private Image _biasColorImage;
    private DeviceMemory _biasColorImageMemory;
    private ImageView _biasColorImageView;

    private Image _specularHitDistanceImage;
    private DeviceMemory _specularHitDistanceImageMemory;
    private ImageView _specularHitDistanceImageView;


    private DescriptorPool _postProcessDescriptorPool;
    private readonly DescriptorSet[] _eyeAdaptationDescriptorSets = new DescriptorSet[MaxFramesInFlight];
    private readonly DescriptorSet[] _tonemapDescriptorSets = new DescriptorSet[MaxFramesInFlight];
    private float _lastTime = -1f;
    private bool _firstFrame = true;


    private VulkanBuffer? _materialBuffer;
    private Matrix4x4 _lastViewProj;
    private Matrix4x4 _effectivePrevViewProj;
    private Vector3 _lastLocalPos;
    private Vector3Int _lastChunkPos;
    private float _lastCameraTime = -1f;
    private Vector3Int _worldAnchorChunk;
    private bool _hasWorldAnchor;
    private uint _frameCount = 1;
    private uint _seed = 0;
    private bool _resetHistoryRequested = true;
    private bool _frameResetHistory;
    private bool _isDisposed;

    private DrawCall[] _drawCalls = new DrawCall[32768];
    private int _drawCallCount = 0;

    // Версия списка отрисовки: растёт при ClearDraws. TLAS каждого кадра в полёте хранит версию, с которой был собран,
    // и пересобирается (заполнение инстансов + build на GPU) только если список изменился.
    private long _drawListVersion = 1;
    private readonly long[] _tlasBuiltVersion = new long[MaxFramesInFlight];
    private ITextureArray? _currentTextureArray;
    private ITextureArray? _currentNormalTextureArray;
    private ITextureArray? _currentSpecularTextureArray;
    private Image _stbnImage;
    private DeviceMemory _stbnImageMemory;
    private ImageView _stbnImageView;
    private Sampler _stbnSampler;
    private byte[][]? _cachedPixels;
    private int _cachedTexWidth;
    private int _cachedTexHeight;
    private MaterialData[]? _cachedMaterials;
    private OpacityMicromapManager? _ommManager;

    private DynamicMeshPool _meshPool = null!;
    private readonly ConcurrentQueue<IMesh> _pendingMeshesToDispose = new();
    private readonly List<IMesh>[] _meshesToDispose = new List<IMesh>[MaxFramesInFlight];

    private readonly VulkanBuffer[] _tlasBuffers = new VulkanBuffer[MaxFramesInFlight];
    private readonly AccelerationStructureKHR[] _tlasHandles = new AccelerationStructureKHR[MaxFramesInFlight];
    private readonly VulkanBuffer[] _instancesBuffers = new VulkanBuffer[MaxFramesInFlight];
    private readonly VulkanBuffer[] _instanceDataBuffers = new VulkanBuffer[MaxFramesInFlight];
    private readonly VulkanBuffer[] _tlasScratchBuffers = new VulkanBuffer[MaxFramesInFlight];

    private readonly int[] _tlasCapacities = new int[MaxFramesInFlight];
    private readonly int[] _tlasInstanceCounts = new int[MaxFramesInFlight];
    private readonly ulong[] _tlasScratchCapacities = new ulong[MaxFramesInFlight];
    private readonly bool[] _tlasNeedsRebuild = new bool[MaxFramesInFlight];
    private readonly bool[] _tlasDescriptorDirty = [true, true, true];

    [LoggerMessage(EventId = 10, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "[Streamline] DLSS SR is not supported: {Result}")]
    private partial void LogDlssSrNotSupported(SlResult result);

    [LoggerMessage(EventId = 11, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "[Streamline] DLSS RR is not supported: {Result}")]
    private partial void LogDlssRrNotSupported(SlResult result);

    [LoggerMessage(EventId = 12, Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[Streamline] DLSS SR ({Mode}, Preset: {Preset}) initialized successfully. Output: {OutX}x{OutY}, Render size: {RenderX}x{RenderY}")]
    private partial void LogDlssSrSuccess(DLSSMode mode, DLSSPreset preset, int outX, int outY, int renderX, int renderY);

    [LoggerMessage(EventId = 13, Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[Streamline] DLSS RR ({Mode}, Preset: {Preset}) initialized successfully. Output: {OutX}x{OutY}, Render size: {RenderX}x{RenderY}")]
    private partial void LogDlssRrSuccess(DLSSMode mode, DLSSDPreset preset, int outX, int outY, int renderX, int renderY);

    [LoggerMessage(EventId = 14, Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[Streamline] Reflex 2 initialized. Mode: LowLatencyWithBoost, status: {Result}")]
    private partial void LogReflexSuccess(SlResult result);

    [LoggerMessage(EventId = 15, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "[Streamline] Reflex is not supported: {Result}")]
    private partial void LogReflexNotSupported(SlResult result);

    [LoggerMessage(EventId = 16, Level = Microsoft.Extensions.Logging.LogLevel.Information, Message = "[Streamline] PCL Stats initialized successfully.")]
    private partial void LogPclSuccess();

    [LoggerMessage(EventId = 17, Level = Microsoft.Extensions.Logging.LogLevel.Warning, Message = "[Streamline] PCL Stats is not supported: {Result}")]
    private partial void LogPclNotSupported(SlResult result);

    [LoggerMessage(EventId = 18, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "[Streamline] Failed to set Vulkan info: {Result}")]
    private partial void LogFailedSetVulkanInfo(SlResult result);

    [LoggerMessage(EventId = 19, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "[Streamline] Error during Vulkan setup: {Error}")]
    private partial void LogVulkanSetupError(string error);

    [LoggerMessage(EventId = 20, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "[Streamline] slReflexSetCameraData failed: {Result}")]
    private partial void LogReflexCameraDataError(SlResult result);

    [LoggerMessage(EventId = 21, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "[Streamline] DLSS RR Evaluate failed: {Result}")]
    private partial void LogDlssRrEvalError(int result);

    [LoggerMessage(EventId = 22, Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "[Streamline] DLSS SR Evaluate failed: {Result}")]
    private partial void LogDlssSrEvalError(int result);

    public VulkanRenderPipeline(IWindow window, EngineSettings? settings = null, ILoggerFactory? loggerFactory = null)
    {
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger<VulkanRenderPipeline>();
        _settings = settings ?? new EngineSettings();
        ProfileCpu = _settings.Debug.Profile;
        IsBenchmarkMode = _settings.Benchmark.Enabled && !_settings.Benchmark.KeepReflexSleep;
        DlssConfiguration.Apply(_settings.Render.Dlss);

        // 2. Create Vulkan device, initialize Streamline (slSetVulkanInfo) so sl.interposer populates s_ddt
        // and sl.reflex hooks vkCreateSwapchainKHR (VK_NV_low_latency2), then create swapchain.
        _framebufferSize = window.FramebufferSize;
        _device = new VulkanDevice(window.Handle, _loggerFactory.CreateLogger<VulkanDevice>(), _settings.Debug.Profile);

        InitializeStreamline();

        _swapchain = new VulkanSwapchain(
            _device,
            _framebufferSize,
            _loggerFactory.CreateLogger<VulkanSwapchain>(),
            _settings.Display,
            useStreamlineInterposer: UseStreamlineInterposer);

        // Apply Reflex sleep mode after swapchain creation so VkNvLowLatency2 has the swapchain handle.
        ConfigureReflexOptions();

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            _meshesToDispose[i] = [];
            _tlasInstanceCounts[i] = -1;
            _tlasNeedsRebuild[i] = true;
            _tlasDescriptorDirty[i] = true;
        }

        CreateCommandPool();
        CreateCommandBuffers();
        CreateSyncObjects();
    }

    private DLSSOptions CreateDlssOptions()
    {
        var dlssOptions = DLSSOptions.Create();
        dlssOptions.Mode = DlssConfiguration.SrMode;
        dlssOptions.DlaaPreset = DlssConfiguration.SrPreset;
        dlssOptions.QualityPreset = DlssConfiguration.SrPreset;
        dlssOptions.PerformancePreset = DlssConfiguration.SrPreset;
        dlssOptions.BalancedPreset = DlssConfiguration.SrPreset;
        dlssOptions.UltraPerformancePreset = DlssConfiguration.SrPreset;
        dlssOptions.UltraQualityPreset = DlssConfiguration.SrPreset;
        dlssOptions.OutputWidth = (uint)_framebufferSize.X;
        dlssOptions.OutputHeight = (uint)_framebufferSize.Y;
        dlssOptions.ColorBuffersHDR = SlBoolean.eTrue;
        dlssOptions.UseAutoExposure = SlBoolean.eFalse;
        return dlssOptions;
    }

    private DLSSDOptions CreateDlssdOptions(Matrix4x4? view = null, Matrix4x4? viewInverse = null)
    {
        var dlssdOptions = DLSSDOptions.Create();
        dlssdOptions.Mode = DlssConfiguration.RrMode;
        dlssdOptions.DlaaPreset = DlssConfiguration.RrPreset;
        dlssdOptions.QualityPreset = DlssConfiguration.RrPreset;
        dlssdOptions.BalancedPreset = DlssConfiguration.RrPreset;
        dlssdOptions.PerformancePreset = DlssConfiguration.RrPreset;
        dlssdOptions.UltraPerformancePreset = DlssConfiguration.RrPreset;
        dlssdOptions.UltraQualityPreset = DlssConfiguration.RrPreset;
        dlssdOptions.OutputWidth = (uint)_framebufferSize.X;
        dlssdOptions.OutputHeight = (uint)_framebufferSize.Y;
        dlssdOptions.ColorBuffersHDR = SlBoolean.eTrue;
        dlssdOptions.NormalRoughnessMode = DlssConfiguration.RrNormalRoughnessMode;
        if (view.HasValue) dlssdOptions.WorldToCameraView = view.Value;
        if (viewInverse.HasValue) dlssdOptions.CameraViewToWorld = viewInverse.Value;
        return dlssdOptions;
    }

    private void InitializeStreamline()
    {
        if (!StreamlineAPI.IsInitialized)
        {
            _logger.LogWarning("Streamline is not initialized (missing binaries or slInit failed); running with fallback blit");
            return;
        }

        // 3. Set Vulkan Info and query feature support (since Device is now created)
        try
        {
            var vkInfo = VulkanInfo.Create();
            vkInfo.Device = (void*)_device.Device.Handle;
            vkInfo.Instance = (void*)_device.Instance.Handle;
            vkInfo.PhysicalDevice = (void*)_device.PhysicalDevice.Handle;
            vkInfo.ComputeQueueIndex = 0;
            vkInfo.ComputeQueueFamily = _device.GraphicsFamilyIndex;
            vkInfo.GraphicsQueueIndex = 0;
            vkInfo.GraphicsQueueFamily = _device.GraphicsFamilyIndex;
            vkInfo.OpticalFlowQueueIndex = 0;
            vkInfo.OpticalFlowQueueFamily = _device.GraphicsFamilyIndex;
            vkInfo.UseNativeOpticalFlowMode = 0;

            int setVkRes = StreamlineAPI.slSetVulkanInfo(&vkInfo);
            if (setVkRes == (int)SlResult.eOk)
            {
                _streamlineActive = true;
                var adapterInfo = new AdapterInfo((void*)_device.PhysicalDevice.Handle);

                // Check DLSS SR
                int supDlss = StreamlineAPI.slIsFeatureSupported((uint)Feature.kFeatureDLSS, &adapterInfo);
                if (!_settings.Render.Dlss.SuperResolution)
                {
                    _logger.LogInformation("DLSS Super Resolution disabled in settings");
                }
                else if (supDlss == (int)SlResult.eOk)
                {
                    _useDLSS_SR = true;
                    DlssAPI.LoadFunctions();
                }
                else
                {
                    LogDlssSrNotSupported((SlResult)supDlss);
                }

                // Check DLSS RR
                int supRes = StreamlineAPI.slIsFeatureSupported((uint)Feature.kFeatureDLSS_RR, &adapterInfo);
                if (!_settings.Render.Dlss.RayReconstruction)
                {
                    _logger.LogInformation("DLSS Ray Reconstruction disabled in settings");
                }
                else if (supRes == (int)SlResult.eOk)
                {
                    _useDLSS_RR = true;
                    DlssdAPI.LoadFunctions();
                }
                else
                {
                    LogDlssRrNotSupported((SlResult)supRes);
                }

                if (_useDLSS_SR || _useDLSS_RR)
                {
                    _slViewport = new ViewportHandle(1);
                }

                // Initialize DLSS SR options/settings if supported
                if (_useDLSS_SR)
                {
                    if (DlssAPI.IsLoaded)
                    {
                        var dlssOptions = CreateDlssOptions();
                        var vp = _slViewport;
                        DlssAPI.SetOptions(in vp, in dlssOptions);

                        if (DlssAPI.GetOptimalSettings(in dlssOptions, out var dlssSettings) == SlResult.eOk)
                        {
                            if (!_useDLSS_RR)
                            {
                                _renderSize = new Vector2Int((int)dlssSettings.OptimalRenderWidth, (int)dlssSettings.OptimalRenderHeight);
                                LogDlssSrSuccess(dlssOptions.Mode, DlssConfiguration.SrPreset, _framebufferSize.X, _framebufferSize.Y, _renderSize.X, _renderSize.Y);
                            }
                        }
                    }
                }

                // Initialize DLSS RR options/settings if supported
                if (_useDLSS_RR)
                {
                    var dlssdOptions = CreateDlssdOptions();

                    if (DlssdAPI.GetOptimalSettings(in dlssdOptions, out var dlssdSettings) == SlResult.eOk)
                    {
                        _renderSize = new Vector2Int((int)dlssdSettings.OptimalRenderWidth, (int)dlssdSettings.OptimalRenderHeight);
                        LogDlssRrSuccess(dlssdOptions.Mode, DlssConfiguration.RrPreset, _framebufferSize.X, _framebufferSize.Y, _renderSize.X, _renderSize.Y);
                    }
                }

                // Check Reflex (requires VK_NV_low_latency2 because legacy NvLowLatencyVk.dll is not shipped)
                int supReflex = StreamlineAPI.slIsFeatureSupported((uint)Feature.kFeatureReflex, &adapterInfo);
                if (!_settings.Render.Dlss.Reflex)
                {
                    _logger.LogInformation("Reflex disabled in settings");
                }
                else if (!_device.IsLowLatency2Supported)
                {
                    _logger.LogWarning("[Streamline] Reflex disabled: VK_NV_low_latency2 device extension is not supported");
                }
                else if (supReflex == (int)SlResult.eOk)
                {
                    if (ReflexAPI.LoadFunctions() == SlResult.eOk && ReflexAPI.IsLoaded)
                    {
                        _useReflex = true;
                    }
                    else
                    {
                        _logger.LogWarning("[Streamline] Reflex functions failed to load; disabling Reflex");
                    }
                }
                else
                {
                    LogReflexNotSupported((SlResult)supReflex);
                }

                // Check PCL
                int supPCL = StreamlineAPI.slIsFeatureSupported((uint)Feature.kFeaturePCL, &adapterInfo);
                if (supPCL == (int)SlResult.eOk)
                {
                    PclAPI.LoadFunctions();
                    LogPclSuccess();
                }
                else
                {
                    LogPclNotSupported((SlResult)supPCL);
                }
            }
            else
            {
                LogFailedSetVulkanInfo((SlResult)setVkRes);
            }
        }
        catch (Exception ex)
        {
            LogVulkanSetupError(ex.Message);
        }

        if (!_useDLSS_RR && !_useDLSS_SR)
        {
            _renderSize = _framebufferSize;
        }
    }

    private void ConfigureReflexOptions()
    {
        if (!_useReflex || ReflexAPI.SetOptionsPtr == null) return;

        var reflexOpt = ReflexOptions.Create();
        reflexOpt.Mode = (uint)ReflexMode.eLowLatencyWithBoost;
        reflexOpt.UseMarkersToOptimize = 0;
        var setReflexRes = ReflexAPI.SetOptions(in reflexOpt);
        LogReflexSuccess(setReflexRes);
    }

    public void Initialize(ReadOnlySpan<VertexElement> layout, uint stride)
    {
        _pipeline = new VulkanWavefrontPipeline(_device);
        _postProcessPipeline = new VulkanPostProcessPipeline(_device);
        _atmospherePipeline = new VulkanAtmospherePipeline(_device, MaxFramesInFlight);
        if (ProfileCpu)
        {
            _gpuBeginAction = GpuBegin;
            _gpuEndAction = GpuEnd;
        }
        BakeAtmosphereStaticLuts();
        GpuProfileInit();
        CreateStorageImage();
        CreateStbnTextureArray();
        CreateDescriptorPoolAndSets();
        CreateWavefrontBuffers();
        CreateWavefrontDescriptorPoolAndSets();
        CreatePostProcessDescriptorPoolAndSets();
        InitStaticDescriptors();
        _meshPool = new DynamicMeshPool(_device, _loggerFactory.CreateLogger<DynamicMeshPool>());
        if (_ommManager != null)
        {
            _meshPool.SetOpacityMicromapManager(_ommManager);
        }
    }

    private void BakeAtmosphereStaticLuts()
    {
        // Allocate from _commandPool (GraphicsFamilyIndex, compute-capable) so LUT bakes stay on the same queue family as rendering.
        CommandBufferAllocateInfo allocInfo = new()
        {
            SType = StructureType.CommandBufferAllocateInfo,
            Level = CommandBufferLevel.Primary,
            CommandPool = _commandPool,
            CommandBufferCount = 1
        };
        _device.Vk.AllocateCommandBuffers(_device.Device, in allocInfo, out CommandBuffer cmd).Check("vkAllocateCommandBuffers (Atmosphere bake)");
        _device.NameObject(ObjectType.CommandBuffer, (ulong)cmd.Handle, "Atmosphere static LUT bake");

        CommandBufferBeginInfo beginInfo = new()
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        _device.Vk.BeginCommandBuffer(cmd, in beginInfo).Check("vkBeginCommandBuffer (Atmosphere bake)");
        _atmospherePipeline!.BakeStaticLuts(cmd);
        _device.Vk.EndCommandBuffer(cmd).Check("vkEndCommandBuffer (Atmosphere bake)");

        CommandBufferSubmitInfo cmdInfo = new() { SType = StructureType.CommandBufferSubmitInfo, CommandBuffer = cmd };
        SubmitInfo2 submitInfo = new() { SType = StructureType.SubmitInfo2, CommandBufferInfoCount = 1, PCommandBufferInfos = &cmdInfo };

        lock (_device.QueueLock)
        {
            _device.Vk.QueueSubmit2(_device.GraphicsQueue, 1, in submitInfo, default).Check("vkQueueSubmit2 (Atmosphere bake)");
            _device.Vk.QueueWaitIdle(_device.GraphicsQueue);
        }

        _device.Vk.FreeCommandBuffers(_device.Device, _commandPool, 1, in cmd);
    }

    private void CreateImageHelper(uint width, uint height, Format format, ImageUsageFlags usage, out Image image, out DeviceMemory memory, out ImageView imageView)
    {
        ImageCreateInfo imageInfo = new()
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            InitialLayout = ImageLayout.Undefined
        };

        if (_device.Vk.CreateImage(_device.Device, in imageInfo, null, out image) != Result.Success)
            throw new Exception($"Failed to create image with format {format}!");

        _device.Vk.GetImageMemoryRequirements(_device.Device, image, out var memReqs);

        MemoryAllocateInfo allocInfo = new()
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReqs.Size,
            MemoryTypeIndex = _device.FindMemoryType(memReqs.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };

        if (_device.Vk.AllocateMemory(_device.Device, in allocInfo, null, out memory) != Result.Success)
            throw new Exception("Failed to allocate image memory!");

        _device.Vk.BindImageMemory(_device.Device, image, memory, 0);

        ImageViewCreateInfo viewInfo = new()
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1)
        };
        if (_device.Vk.CreateImageView(_device.Device, in viewInfo, null, out imageView) != Result.Success)
            throw new Exception("Failed to create image view!");
    }

    private void DestroyImageHelper(Image image, DeviceMemory memory, ImageView view)
    {
        if (view.Handle != 0) _device.Vk.DestroyImageView(_device.Device, view, null);
        if (image.Handle != 0) _device.Vk.DestroyImage(_device.Device, image, null);
        if (memory.Handle != 0) _device.Vk.FreeMemory(_device.Device, memory, null);
    }

    private void CreateStorageImage()
    {
        // 1. Create main output target image (high-res HDR)
        CreateImageHelper((uint)_framebufferSize.X, (uint)_framebufferSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _storageImage, out _storageImageMemory, out _storageImageView);

        // 2. Create G-buffers at render resolution
        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _noisyColorImage, out _noisyColorImageMemory, out _noisyColorImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _normalImage, out _normalImageMemory, out _normalImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _albedoImage, out _albedoImageMemory, out _albedoImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _specularAlbedoImage, out _specularAlbedoImageMemory, out _specularAlbedoImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _motionVectorsImage, out _motionVectorsImageMemory, out _motionVectorsImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R32Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _depthImage, out _depthImageMemory, out _depthImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16B16A16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _colorBeforeTransparencyImage, out _colorBeforeTransparencyImageMemory, out _colorBeforeTransparencyImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16G16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _specularMotionVectorsImage, out _specularMotionVectorsImageMemory, out _specularMotionVectorsImageView);

        CreateImageHelper(1, 1, Format.R32Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _exposureImage, out _exposureImageMemory, out _exposureImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _biasColorImage, out _biasColorImageMemory, out _biasColorImageView);

        CreateImageHelper((uint)_renderSize.X, (uint)_renderSize.Y, Format.R16Sfloat,
            ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit,
            out _specularHitDistanceImage, out _specularHitDistanceImageMemory, out _specularHitDistanceImageView);

        _gBufferImages = [
            _noisyColorImage, _normalImage, _albedoImage, _specularAlbedoImage,
            _motionVectorsImage, _depthImage, _specularMotionVectorsImage,
            _specularHitDistanceImage, _biasColorImage, _colorBeforeTransparencyImage
        ];
    }

    public IMesh CreateMesh<T>(List<T> vertices, List<uint> indices, uint opaqueIndexCount = 0, List<ushort>? ommIndices = null) where T : unmanaged
        => _meshPool.Allocate(vertices, indices, opaqueIndexCount, ommIndices);

    public void DeleteMesh(IMesh mesh) => _pendingMeshesToDispose.Enqueue(mesh);

    public ITextureArray CreateTextureArray(int width, int height, byte[][] pixels)
    {
        if (_cachedPixels == null)
        {
            _cachedPixels = pixels;
            _cachedTexWidth = width;
            _cachedTexHeight = height;
            TryInitOpacityMicromap();
        }
        return new VulkanTextureArray(_device, width, height, pixels);
    }

    public void BindTextureArray(ITextureArray textureArray)
    {
        _currentTextureArray = textureArray;
        Array.Fill(_textureDirty, true);
    }

    public void BindPbrTextures(ITextureArray albedo, ITextureArray normal, ITextureArray specular)
    {
        _currentTextureArray = albedo;
        _currentNormalTextureArray = normal;
        _currentSpecularTextureArray = specular;
        Array.Fill(_textureDirty, true);
    }

    public void BindMaterials(ReadOnlySpan<MaterialData> materials)
    {
        _cachedMaterials = materials.ToArray();
        TryInitOpacityMicromap();

        ulong size = (ulong)(materials.Length * sizeof(MaterialData));

        // Буфер host-visible и пишется на месте: дожидаемся всех кадров в полёте, которые могут его читать
        if (_materialBuffer != null)
            WaitAllFramesInFlight();

        if (_materialBuffer == null || _materialBuffer.Size < size)
        {
            _materialBuffer?.Dispose();
            _materialBuffer = new VulkanBuffer(_device, size, BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        }
        var span = new Span<MaterialData>(_materialBuffer.MappedMemory, materials.Length);
        materials.CopyTo(span);
        Array.Fill(_materialsDirty, true);
    }

    private void TryInitOpacityMicromap()
    {
        if (_device.ExtOpacityMicromap == null || _ommManager != null)
            return;

        if (_cachedPixels != null && _cachedMaterials != null && _cachedPixels.Length > 0 && _cachedMaterials.Length > 0)
        {
            try
            {
                var mgr = new OpacityMicromapManager(_device, _cachedTexWidth, _cachedTexHeight, _cachedPixels, _cachedMaterials, _loggerFactory.CreateLogger<OpacityMicromapManager>());
                if (mgr.IsValid)
                {
                    _ommManager = mgr;
                    if (_meshPool != null)
                    {
                        _meshPool.SetOpacityMicromapManager(_ommManager);
                    }
                    _logger.LogInformation("[OMM] Opacity Micromaps successfully built and bound to mesh pool.");
                }
                else
                {
                    mgr.Dispose();
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[OMM] Failed to initialize Opacity Micromap");
                _ommManager?.Dispose();
                _ommManager = null;
            }
        }
    }

    public void SubmitDraw(IMesh mesh, Vector3 position)
    {
        if (_drawCallCount >= _drawCalls.Length)
            Array.Resize(ref _drawCalls, _drawCalls.Length * 2);
        _drawCalls[_drawCallCount++] = new DrawCall { Mesh = mesh, Position = position };
    }

    public void ClearDraws()
    {
        _drawCallCount = 0;
        _drawListVersion++;
    }

    private void CreateCommandPool()
    {
        CommandPoolCreateInfo poolInfo = new() { SType = StructureType.CommandPoolCreateInfo, Flags = CommandPoolCreateFlags.ResetCommandBufferBit, QueueFamilyIndex = _device.GraphicsFamilyIndex };
        _device.Vk.CreateCommandPool(_device.Device, in poolInfo, null, out _commandPool);
    }

    private void CreateCommandBuffers()
    {
        CommandBufferAllocateInfo allocInfo = new() { SType = StructureType.CommandBufferAllocateInfo, CommandPool = _commandPool, Level = CommandBufferLevel.Primary, CommandBufferCount = MaxFramesInFlight };
        fixed (CommandBuffer* pCmds = _commandBuffers) _device.Vk.AllocateCommandBuffers(_device.Device, in allocInfo, pCmds);
        for (int i = 0; i < MaxFramesInFlight; i++) _device.NameObject(ObjectType.CommandBuffer, (ulong)_commandBuffers[i].Handle, $"Render cmd {i}");
    }

    private void CreateSyncObjects()
    {
        SemaphoreCreateInfo semaphoreInfo = new() { SType = StructureType.SemaphoreCreateInfo };
        FenceCreateInfo fenceInfo = new() { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            _device.Vk.CreateSemaphore(_device.Device, in semaphoreInfo, null, out _imageAvailableSemaphores[i]);
            _device.Vk.CreateFence(_device.Device, in fenceInfo, null, out _inFlightFences[i]);
        }

        _renderFinishedSemaphores = new Semaphore[_swapchain.Images.Length];
        for (int i = 0; i < _renderFinishedSemaphores.Length; i++)
        {
            _device.Vk.CreateSemaphore(_device.Device, in semaphoreInfo, null, out _renderFinishedSemaphores[i]);
        }
    }

    private void CreateWavefrontBuffers()
    {
        uint pixelCount = (uint)Math.Max(1, _renderSize.X * _renderSize.Y);

        _wavefrontCountersBuffer = new VulkanBuffer(_device, (ulong)sizeof(WavefrontCounters),
            BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferDstBit | BufferUsageFlags.IndirectBufferBit,
            MemoryPropertyFlags.DeviceLocalBit);

        _rayQueuePingBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(CompactRay)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _rayQueuePongBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(CompactRay)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _hitRecordsBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(HitRecord)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _opaqueQueueBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(uint)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _glassQueueBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(uint)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _shadowQueueBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(ShadowRay)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);

        _primaryPathStateBuffer = new VulkanBuffer(_device, (ulong)(pixelCount * sizeof(PrimaryPathState)),
            BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.DeviceLocalBit);
    }

    private void DestroyWavefrontBuffers()
    {
        _wavefrontCountersBuffer?.Dispose();
        _wavefrontCountersBuffer = null;
        _rayQueuePingBuffer?.Dispose();
        _rayQueuePingBuffer = null;
        _rayQueuePongBuffer?.Dispose();
        _rayQueuePongBuffer = null;
        _hitRecordsBuffer?.Dispose();
        _hitRecordsBuffer = null;
        _opaqueQueueBuffer?.Dispose();
        _opaqueQueueBuffer = null;
        _glassQueueBuffer?.Dispose();
        _glassQueueBuffer = null;
        _shadowQueueBuffer?.Dispose();
        _shadowQueueBuffer = null;
        _primaryPathStateBuffer?.Dispose();
        _primaryPathStateBuffer = null;

        if (_wavefrontDescriptorPool.Handle != 0)
        {
            _device.Vk.DestroyDescriptorPool(_device.Device, _wavefrontDescriptorPool, null);
            _wavefrontDescriptorPool = default;
        }
    }

    private void CreateWavefrontDescriptorPoolAndSets()
    {
        DescriptorPoolSize[] poolSizes = [
            new() { Type = DescriptorType.StorageBuffer, DescriptorCount = MaxFramesInFlight * 2 * WavefrontBindingCount }
        ];

        fixed (DescriptorPoolSize* pPoolSizes = poolSizes)
        {
            DescriptorPoolCreateInfo poolInfo = new()
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                PoolSizeCount = 1,
                PPoolSizes = pPoolSizes,
                MaxSets = MaxFramesInFlight * 2
            };
            _device.Vk.CreateDescriptorPool(_device.Device, in poolInfo, null, out _wavefrontDescriptorPool);
        }

        var layouts = stackalloc DescriptorSetLayout[MaxFramesInFlight];
        for (int i = 0; i < MaxFramesInFlight; i++) layouts[i] = _pipeline!.WavefrontDescriptorSetLayout;

        DescriptorSetAllocateInfo pingAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _wavefrontDescriptorPool,
            DescriptorSetCount = MaxFramesInFlight,
            PSetLayouts = layouts
        };
        fixed (DescriptorSet* pSets = _wavefrontDescriptorSetsPing)
            _device.Vk.AllocateDescriptorSets(_device.Device, in pingAlloc, pSets);

        DescriptorSetAllocateInfo pongAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _wavefrontDescriptorPool,
            DescriptorSetCount = MaxFramesInFlight,
            PSetLayouts = layouts
        };
        fixed (DescriptorSet* pSets = _wavefrontDescriptorSetsPong)
            _device.Vk.AllocateDescriptorSets(_device.Device, in pongAlloc, pSets);

        UpdateWavefrontDescriptors();
    }

    private void UpdateWavefrontDescriptors()
    {
        var allWrites = stackalloc WriteDescriptorSet[2 * WavefrontBindingCount * MaxFramesInFlight];

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            var writesPing = &allWrites[i * 2 * WavefrontBindingCount];
            var writesPong = &allWrites[i * 2 * WavefrontBindingCount + WavefrontBindingCount];

            DescriptorBufferInfo countersInfo = new() { Buffer = _wavefrontCountersBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo pingInfo = new() { Buffer = _rayQueuePingBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo pongInfo = new() { Buffer = _rayQueuePongBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo hitInfo = new() { Buffer = _hitRecordsBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo opaqueInfo = new() { Buffer = _opaqueQueueBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo glassInfo = new() { Buffer = _glassQueueBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo shadowInfo = new() { Buffer = _shadowQueueBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };
            DescriptorBufferInfo pathStateInfo = new() { Buffer = _primaryPathStateBuffer!.Buffer, Offset = 0, Range = Vk.WholeSize };

            // Ping Set: In = Ping, Out = Pong
            writesPing[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &countersInfo };
            writesPing[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pingInfo };
            writesPing[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pongInfo };
            writesPing[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &hitInfo };
            writesPing[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &opaqueInfo };
            writesPing[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 5, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &glassInfo };
            writesPing[6] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 6, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &shadowInfo };
            writesPing[7] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPing[i], DstBinding = 7, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pathStateInfo };

            // Pong Set: In = Pong, Out = Ping
            writesPong[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &countersInfo };
            writesPong[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pongInfo };
            writesPong[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pingInfo };
            writesPong[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &hitInfo };
            writesPong[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &opaqueInfo };
            writesPong[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 5, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &glassInfo };
            writesPong[6] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 6, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &shadowInfo };
            writesPong[7] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _wavefrontDescriptorSetsPong[i], DstBinding = 7, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &pathStateInfo };

            _device.Vk.UpdateDescriptorSets(_device.Device, 2 * WavefrontBindingCount, writesPing, 0, null);
        }
    }

    private void DestroyPostProcessDescriptorPool()
    {
        if (_postProcessDescriptorPool.Handle != 0)
        {
            _device.Vk.DestroyDescriptorPool(_device.Device, _postProcessDescriptorPool, null);
            _postProcessDescriptorPool = default;
        }
    }

    private void CreatePostProcessDescriptorPoolAndSets()
    {
        if (_postProcessPipeline == null) return;

        DescriptorPoolSize[] poolSizes = [
            new() { Type = DescriptorType.StorageImage, DescriptorCount = MaxFramesInFlight * 6 }
        ];

        fixed (DescriptorPoolSize* pPoolSizes = poolSizes)
        {
            DescriptorPoolCreateInfo poolInfo = new()
            {
                SType = StructureType.DescriptorPoolCreateInfo,
                PoolSizeCount = 1,
                PPoolSizes = pPoolSizes,
                MaxSets = MaxFramesInFlight * 2
            };
            _device.Vk.CreateDescriptorPool(_device.Device, in poolInfo, null, out _postProcessDescriptorPool);
        }

        var eyeLayouts = stackalloc DescriptorSetLayout[MaxFramesInFlight];
        for (int i = 0; i < MaxFramesInFlight; i++) eyeLayouts[i] = _postProcessPipeline.EyeAdaptationDescriptorSetLayout;

        DescriptorSetAllocateInfo eyeAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _postProcessDescriptorPool,
            DescriptorSetCount = MaxFramesInFlight,
            PSetLayouts = eyeLayouts
        };
        fixed (DescriptorSet* pSets = _eyeAdaptationDescriptorSets)
            _device.Vk.AllocateDescriptorSets(_device.Device, in eyeAlloc, pSets);

        var tonemapLayouts = stackalloc DescriptorSetLayout[MaxFramesInFlight];
        for (int i = 0; i < MaxFramesInFlight; i++) tonemapLayouts[i] = _postProcessPipeline.TonemapDescriptorSetLayout;

        DescriptorSetAllocateInfo tonemapAlloc = new()
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _postProcessDescriptorPool,
            DescriptorSetCount = MaxFramesInFlight,
            PSetLayouts = tonemapLayouts
        };
        fixed (DescriptorSet* pSets = _tonemapDescriptorSets)
            _device.Vk.AllocateDescriptorSets(_device.Device, in tonemapAlloc, pSets);

        UpdatePostProcessDescriptors();
    }

    private void UpdatePostProcessDescriptors()
    {
        if (_postProcessPipeline == null || _postProcessDescriptorPool.Handle == 0) return;

        var writes = stackalloc WriteDescriptorSet[5 * MaxFramesInFlight];

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            var eyeWrites = &writes[i * 5];
            var tonemapWrites = &writes[i * 5 + 2];

            DescriptorImageInfo noisyInfo = new() { ImageLayout = ImageLayout.General, ImageView = _noisyColorImageView };
            DescriptorImageInfo exposureInfo = new() { ImageLayout = ImageLayout.General, ImageView = _exposureImageView };

            eyeWrites[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _eyeAdaptationDescriptorSets[i], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &noisyInfo };
            eyeWrites[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _eyeAdaptationDescriptorSets[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &exposureInfo };

            DescriptorImageInfo storageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _storageImageView };

            tonemapWrites[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _tonemapDescriptorSets[i], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &storageInfo };
            tonemapWrites[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _tonemapDescriptorSets[i], DstBinding = 1, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &exposureInfo };

            // Binding 2 (выход tonemap = swapchain-изображение) обновляется каждый кадр под текущий imageIndex.
            _device.Vk.UpdateDescriptorSets(_device.Device, 4, eyeWrites, 0, null);
        }
    }

    private void CreateDescriptorPoolAndSets()
    {
        DescriptorPoolSize[] poolSizes = [
            new() { Type = DescriptorType.AccelerationStructureKhr, DescriptorCount = MaxFramesInFlight },
            new() { Type = DescriptorType.StorageImage, DescriptorCount = MaxFramesInFlight * 10 },
            new() { Type = DescriptorType.UniformBuffer, DescriptorCount = MaxFramesInFlight * 2 },
            new() { Type = DescriptorType.CombinedImageSampler, DescriptorCount = MaxFramesInFlight * 7 },
            new() { Type = DescriptorType.StorageBuffer, DescriptorCount = MaxFramesInFlight * 2 }
        ];

        fixed (DescriptorPoolSize* pPoolSizes = poolSizes)
        {
            DescriptorPoolCreateInfo poolInfo = new() { SType = StructureType.DescriptorPoolCreateInfo, PoolSizeCount = 5, PPoolSizes = pPoolSizes, MaxSets = MaxFramesInFlight };
            _device.Vk.CreateDescriptorPool(_device.Device, in poolInfo, null, out _descriptorPool);
        }

        var layouts = stackalloc DescriptorSetLayout[MaxFramesInFlight];
        for (int i = 0; i < MaxFramesInFlight; i++) layouts[i] = _pipeline!.SceneDescriptorSetLayout;

        DescriptorSetAllocateInfo allocInfo = new() { SType = StructureType.DescriptorSetAllocateInfo, DescriptorPool = _descriptorPool, DescriptorSetCount = MaxFramesInFlight, PSetLayouts = layouts };
        fixed (DescriptorSet* pSets = _descriptorSets) _device.Vk.AllocateDescriptorSets(_device.Device, in allocInfo, pSets);

        var writes = stackalloc WriteDescriptorSet[6];
        DescriptorImageInfo transInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = _atmospherePipeline!.TransmittanceImageView, Sampler = _atmospherePipeline.TransmittanceSampler };
        DescriptorImageInfo skyViewInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = _atmospherePipeline.SkyViewImageView, Sampler = _atmospherePipeline.SkyViewSampler };
        DescriptorImageInfo aerialInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = _atmospherePipeline.AerialPerspectiveImageView, Sampler = _atmospherePipeline.AerialPerspectiveSampler };
        DescriptorImageInfo stbnInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = _stbnImageView, Sampler = _stbnSampler };
        DescriptorBufferInfo cameraInfo = default;
        DescriptorBufferInfo atmoInfo = default;

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            _cameraBuffers[i] = new VulkanBuffer(_device, (ulong)sizeof(CameraData), BufferUsageFlags.UniformBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

            cameraInfo = new() { Buffer = _cameraBuffers[i].Buffer, Offset = 0, Range = (ulong)sizeof(CameraData) };
            atmoInfo = new() { Buffer = _atmospherePipeline.GetAtmosphereBuffer(i).Buffer, Offset = 0, Range = (ulong)sizeof(AtmosphereParams) };

            writes[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 1, DstArrayElement = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, PBufferInfo = &atmoInfo };
            writes[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 2, DstArrayElement = 0, DescriptorType = DescriptorType.UniformBuffer, DescriptorCount = 1, PBufferInfo = &cameraInfo };
            writes[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 8, DstArrayElement = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, PImageInfo = &transInfo };
            writes[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 19, DstArrayElement = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, PImageInfo = &skyViewInfo };
            writes[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 22, DstArrayElement = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, PImageInfo = &stbnInfo };
            writes[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 23, DstArrayElement = 0, DescriptorType = DescriptorType.CombinedImageSampler, DescriptorCount = 1, PImageInfo = &aerialInfo };

            _device.Vk.UpdateDescriptorSets(_device.Device, 6, writes, 0, null);
        }

        _atmospherePipeline.BindCameraBuffers(_cameraBuffers);
    }

    private void CreateStbnTextureArray()
    {
        const uint width = 128;
        const uint height = 128;
        const uint layers = 128;
        const ulong expectedBytes = width * height * layers * 4;

        using var stream = System.Reflection.Assembly.GetEntryAssembly()!.GetManifestResourceStream("MinecraftPT.Assets.Textures.stbn_rgba_128x128x128.bin")
            ?? throw new FileNotFoundException("Embedded resource MinecraftPT.Assets.Textures.stbn_rgba_128x128x128.bin not found.");
        using var ms = new MemoryStream((int)expectedBytes);
        stream.CopyTo(ms);
        byte[] raw = ms.ToArray();
        if ((ulong)raw.Length != expectedBytes)
            throw new InvalidDataException($"STBN binary size mismatch: expected {expectedBytes} bytes, got {raw.Length}.");

        using VulkanBuffer stagingBuffer = new(_device, expectedBytes, BufferUsageFlags.TransferSrcBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
        fixed (byte* pRaw = raw)
        {
            System.Buffer.MemoryCopy(pRaw, stagingBuffer.MappedMemory, expectedBytes, expectedBytes);
        }

        var families = _device.SharedQueueFamilies;
        bool concurrent = families.Length > 1;
        fixed (uint* pFamilies = families)
        {
            ImageCreateInfo imageInfo = new()
            {
                SType = StructureType.ImageCreateInfo,
                ImageType = ImageType.Type2D,
                Extent = new Extent3D(width, height, 1),
                MipLevels = 1,
                ArrayLayers = layers,
                Format = Format.R8G8B8A8Unorm,
                Tiling = ImageTiling.Optimal,
                InitialLayout = ImageLayout.Undefined,
                Usage = ImageUsageFlags.TransferDstBit | ImageUsageFlags.SampledBit,
                SharingMode = concurrent ? SharingMode.Concurrent : SharingMode.Exclusive,
                QueueFamilyIndexCount = concurrent ? (uint)families.Length : 0u,
                PQueueFamilyIndices = concurrent ? pFamilies : null,
                Samples = SampleCountFlags.Count1Bit
            };
            _device.Vk.CreateImage(_device.Device, in imageInfo, null, out _stbnImage).Check("vkCreateImage (STBN)");
        }

        _device.Vk.GetImageMemoryRequirements(_device.Device, _stbnImage, out var memReq);
        MemoryAllocateInfo memAlloc = new()
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = memReq.Size,
            MemoryTypeIndex = _device.FindMemoryType(memReq.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit)
        };
        _device.Vk.AllocateMemory(_device.Device, in memAlloc, null, out _stbnImageMemory).Check("vkAllocateMemory (STBN)");
        _device.Vk.BindImageMemory(_device.Device, _stbnImage, _stbnImageMemory, 0).Check("vkBindImageMemory (STBN)");

        // Upload on single-time command buffer matching VulkanTextureArray conventions
        CommandBuffer cmd = _device.BeginSingleTimeCommands();
        ImageMemoryBarrier2 toDst = new()
        {
            SType = StructureType.ImageMemoryBarrier2,
            OldLayout = ImageLayout.Undefined,
            NewLayout = ImageLayout.TransferDstOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            SrcStageMask = PipelineStageFlags2.TopOfPipeBit,
            SrcAccessMask = AccessFlags2.None,
            DstStageMask = PipelineStageFlags2.TransferBit,
            DstAccessMask = AccessFlags2.TransferWriteBit,
            Image = _stbnImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, layers)
        };
        DependencyInfo dep1 = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 1, PImageMemoryBarriers = &toDst };
        _device.Vk.CmdPipelineBarrier2(cmd, in dep1);

        BufferImageCopy2 region = new()
        {
            SType = StructureType.BufferImageCopy2,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, layers),
            ImageExtent = new Extent3D(width, height, 1)
        };
        CopyBufferToImageInfo2 copyInfo = new()
        {
            SType = StructureType.CopyBufferToImageInfo2,
            SrcBuffer = stagingBuffer.Buffer,
            DstImage = _stbnImage,
            DstImageLayout = ImageLayout.TransferDstOptimal,
            RegionCount = 1,
            PRegions = &region
        };
        _device.Vk.CmdCopyBufferToImage2(cmd, in copyInfo);

        ImageMemoryBarrier2 toRead = new()
        {
            SType = StructureType.ImageMemoryBarrier2,
            OldLayout = ImageLayout.TransferDstOptimal,
            NewLayout = ImageLayout.ShaderReadOnlyOptimal,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            SrcStageMask = PipelineStageFlags2.TransferBit,
            SrcAccessMask = AccessFlags2.TransferWriteBit,
            DstStageMask = PipelineStageFlags2.BottomOfPipeBit,
            DstAccessMask = AccessFlags2.None,
            Image = _stbnImage,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, layers)
        };
        DependencyInfo dep2 = new() { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 1, PImageMemoryBarriers = &toRead };
        _device.Vk.CmdPipelineBarrier2(cmd, in dep2);
        _device.EndSingleTimeCommands(cmd);

        ImageViewCreateInfo viewInfo = new()
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = _stbnImage,
            ViewType = ImageViewType.Type2DArray,
            Format = Format.R8G8B8A8Unorm,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, layers)
        };
        _device.Vk.CreateImageView(_device.Device, in viewInfo, null, out _stbnImageView).Check("vkCreateImageView (STBN)");

        SamplerCreateInfo samplerInfo = new()
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Nearest,
            MinFilter = Filter.Nearest,
            AddressModeU = SamplerAddressMode.Repeat,
            AddressModeV = SamplerAddressMode.Repeat,
            AddressModeW = SamplerAddressMode.Repeat,
            MipmapMode = SamplerMipmapMode.Nearest
        };
        _device.Vk.CreateSampler(_device.Device, in samplerInfo, null, out _stbnSampler).Check("vkCreateSampler (STBN)");
    }

    private void WaitAllFramesInFlight()
    {
        if (_inFlightFences[0].Handle == 0) return;
        fixed (Fence* pFences = _inFlightFences)
            _device.Vk.WaitForFences(_device.Device, MaxFramesInFlight, pFences, Vk.True, ulong.MaxValue).Check("vkWaitForFences");
    }

    private void RecreateSwapchain()
    {
        _device.Vk.DeviceWaitIdle(_device.Device);

        foreach (var sem in _renderFinishedSemaphores)
        {
            if (sem.Handle != 0) _device.Vk.DestroySemaphore(_device.Device, sem, null);
        }

        DestroyWavefrontBuffers();
        DestroyPostProcessDescriptorPool();
        DestroyImageHelper(_storageImage, _storageImageMemory, _storageImageView);

        DestroyImageHelper(_noisyColorImage, _noisyColorImageMemory, _noisyColorImageView);
        DestroyImageHelper(_normalImage, _normalImageMemory, _normalImageView);
        DestroyImageHelper(_albedoImage, _albedoImageMemory, _albedoImageView);
        DestroyImageHelper(_specularAlbedoImage, _specularAlbedoImageMemory, _specularAlbedoImageView);
        DestroyImageHelper(_motionVectorsImage, _motionVectorsImageMemory, _motionVectorsImageView);
        DestroyImageHelper(_depthImage, _depthImageMemory, _depthImageView);
        DestroyImageHelper(_colorBeforeTransparencyImage, _colorBeforeTransparencyImageMemory, _colorBeforeTransparencyImageView);
        DestroyImageHelper(_specularMotionVectorsImage, _specularMotionVectorsImageMemory, _specularMotionVectorsImageView);
        DestroyImageHelper(_exposureImage, _exposureImageMemory, _exposureImageView);
        DestroyImageHelper(_biasColorImage, _biasColorImageMemory, _biasColorImageView);
        DestroyImageHelper(_specularHitDistanceImage, _specularHitDistanceImageMemory, _specularHitDistanceImageView);

        _swapchain.Dispose();
        _swapchain = new VulkanSwapchain(
            _device,
            _framebufferSize,
            _loggerFactory.CreateLogger<VulkanSwapchain>(),
            _settings.Display,
            useStreamlineInterposer: UseStreamlineInterposer);
        ConfigureReflexOptions();
        _resetHistoryRequested = true;

        if (_useDLSS_RR)
        {
            var dlssdOptions = CreateDlssdOptions();

            if (DlssdAPI.GetOptimalSettings(in dlssdOptions, out var dlssdSettings) == SlResult.eOk)
            {
                _renderSize = new Vector2Int((int)dlssdSettings.OptimalRenderWidth, (int)dlssdSettings.OptimalRenderHeight);
            }
        }
        else if (_useDLSS_SR)
        {
            if (DlssAPI.IsLoaded)
            {
                var dlssOptions = CreateDlssOptions();
                var vp = _slViewport;
                DlssAPI.SetOptions(in vp, in dlssOptions);

                if (DlssAPI.GetOptimalSettings(in dlssOptions, out var dlssSettings) == SlResult.eOk)
                {
                    _renderSize = new Vector2Int((int)dlssSettings.OptimalRenderWidth, (int)dlssSettings.OptimalRenderHeight);
                }
            }
        }
        else
        {
            _renderSize = _framebufferSize;
        }

        SemaphoreCreateInfo semaphoreInfo = new() { SType = StructureType.SemaphoreCreateInfo };
        _renderFinishedSemaphores = new Semaphore[_swapchain.Images.Length];
        for (int i = 0; i < _renderFinishedSemaphores.Length; i++)
        {
            _device.Vk.CreateSemaphore(_device.Device, in semaphoreInfo, null, out _renderFinishedSemaphores[i]);
        }

        CreateStorageImage();
        CreateWavefrontBuffers();
        CreateWavefrontDescriptorPoolAndSets();
        CreatePostProcessDescriptorPoolAndSets();
        InitStaticDescriptors();
        Array.Fill(_materialsDirty, true);
        Array.Fill(_textureDirty, true);
    }

    public void RenderFrame(in CameraData cameraData)
    {
        if (_pipeline == null) throw new Exception("Pipeline is not initialized.");

        if (ProfileCpu) { _cpuMarkLast = System.Diagnostics.Stopwatch.GetTimestamp(); _cpuFrames++; }
        StartFrame();
        SetSimulationStart();
        CpuMark(0);

        // WaitForFences and mesh disposal (UBO слота пишем только после того, как GPU закончил с ним)
        _device.Vk.WaitForFences(_device.Device, 1, ref _inFlightFences[_currentFrame], Vk.True, ulong.MaxValue).Check("vkWaitForFences");
        UpdateCameraBuffer(in cameraData);
        GpuProfileCollect();
        CpuMark(1);

        foreach (var mesh in _meshesToDispose[_currentFrame])
        {
            var alloc = (MeshAllocation)mesh;
            if (alloc.Blas.Handle != 0)
            {
                _device.KhrAccelerationStructure.DestroyAccelerationStructure(_device.Device, alloc.Blas, null);
                alloc.Blas = default;
            }
            _meshPool.Free(alloc);
            mesh.Dispose();
        }
        _meshesToDispose[_currentFrame].Clear();

        int pendingDisposeCount = _pendingMeshesToDispose.Count;
        for (int i = 0; i < pendingDisposeCount; i++)
        {
            if (_pendingMeshesToDispose.TryDequeue(out var mesh))
            {
                if (mesh.IsReady) _meshesToDispose[_currentFrame].Add(mesh);
                else _pendingMeshesToDispose.Enqueue(mesh);
            }
        }

        CpuMark(2);

        if (_framebufferSize.X == 0 || _framebufferSize.Y == 0)
        {
            if (_frameResetHistory) _resetHistoryRequested = true;
            _currentFrameToken = null;
            _prevFrameToken = null;
            return;
        }

        if (_framebufferResized)
        {
            if (_frameResetHistory) _resetHistoryRequested = true;
            _framebufferResized = false;
            RecreateSwapchain();
            return;
        }

        SetSimulationEnd();

        uint imageIndex;
        var result = _device.KhrSwapchain.AcquireNextImage(_device.Device, _swapchain.Swapchain, ulong.MaxValue, _imageAvailableSemaphores[_currentFrame], default, &imageIndex);

        if (result == Result.ErrorOutOfDateKhr)
        {
            if (_frameResetHistory) _resetHistoryRequested = true;
            RecreateSwapchain();
            return;
        }
        result.Check("vkAcquireNextImageKHR");

        CpuMark(3);
        UpdateStreamlineFrameTokenAndReflex(in cameraData);
        CpuMark(4);

        _device.Vk.ResetFences(_device.Device, 1, ref _inFlightFences[_currentFrame]);

        CommandBuffer cmd = _commandBuffers[_currentFrame];
        _device.Vk.ResetCommandBuffer(cmd, 0);

        CommandBufferBeginInfo beginInfo = new() { SType = StructureType.CommandBufferBeginInfo };
        _device.Vk.BeginCommandBuffer(cmd, in beginInfo);

        GpuProfileReset(cmd);
        RecordCommandBuffer(cmd, imageIndex, in cameraData);
        CpuMark(7);

        SubmitAndPresent(cmd, imageIndex);
        CpuMark(8);
    }

    private Vector3 ComputeContinuousCameraPos(in CameraData cameraData)
    {
        double dx = (cameraData.ChunkPosition.X - _worldAnchorChunk.X) * 16.0 + cameraData.LocalPosition.X;
        double dy = (cameraData.ChunkPosition.Y - _worldAnchorChunk.Y) * 16.0 + cameraData.LocalPosition.Y;
        double dz = (cameraData.ChunkPosition.Z - _worldAnchorChunk.Z) * 16.0 + cameraData.LocalPosition.Z;
        return new Vector3((float)dx, (float)dy, (float)dz);
    }

    private void UpdateCameraBuffer(in CameraData cameraData)
    {
        _frameCount++;

        bool anchorTooFar = _hasWorldAnchor && (
            Math.Abs((long)cameraData.ChunkPosition.X - _worldAnchorChunk.X) > 4096 ||
            Math.Abs((long)cameraData.ChunkPosition.Y - _worldAnchorChunk.Y) > 4096 ||
            Math.Abs((long)cameraData.ChunkPosition.Z - _worldAnchorChunk.Z) > 4096);

        _frameResetHistory = _resetHistoryRequested || !_hasWorldAnchor || anchorTooFar;
        _resetHistoryRequested = false;

        if (_frameResetHistory)
        {
            _worldAnchorChunk = cameraData.ChunkPosition;
            _hasWorldAnchor = true;
            _prevWorldToView = Matrix4x4.Identity;
            _prevViewToClip = Matrix4x4.Identity;
        }

        if (_lastViewProj != default && !_frameResetHistory)
        {
            if (cameraData.ChunkPosition != _lastChunkPos)
            {
                var deltaChunk = cameraData.ChunkPosition - _lastChunkPos;
                var offset = new Vector3(deltaChunk.X * 16.0f, deltaChunk.Y * 16.0f, deltaChunk.Z * 16.0f);
                _effectivePrevViewProj = Matrix4x4.CreateTranslation(offset) * _lastViewProj;
            }
            else
            {
                _effectivePrevViewProj = _lastViewProj;
            }
        }
        else
        {
            _effectivePrevViewProj = cameraData.ViewProjection;
        }

        float prevTime = (_lastCameraTime >= 0f && !_frameResetHistory) ? _lastCameraTime : cameraData.Time;
        _lastCameraTime = cameraData.Time;

        var pMapped = (CameraData*)_cameraBuffers[_currentFrame].MappedMemory;
        if (pMapped != null)
        {
            *pMapped = cameraData;
            pMapped->PrevViewProjection = _effectivePrevViewProj;
            pMapped->PrevTime = prevTime;

            _lastViewProj = cameraData.ViewProjection;
            _lastLocalPos = cameraData.LocalPosition;
            _lastChunkPos = cameraData.ChunkPosition;

            _seed = unchecked(_seed + 1664525 * _frameCount + 1013904223);
            pMapped->FrameCount = _frameCount;
            pMapped->Seed = _seed;

            UpdateJitter();
            pMapped->JitterX = _currentJitterX;
            pMapped->JitterY = _currentJitterY;
        }
    }

    private void UpdateStreamlineFrameTokenAndReflex(in CameraData cameraData)
    {
        if (_currentFrameToken == null)
        {
            StartFrame();
        }

        if (_useReflex && _currentFrameToken != null && ReflexAPI.SetCameraDataPtr != null)
        {
            Vector3 continuousPos = ComputeContinuousCameraPos(in cameraData);
            var originalView = Matrix4x4.CreateLookAt(continuousPos, continuousPos + cameraData.CameraFwd, cameraData.CameraUp);

            float aspect = _framebufferSize.X / (float)Math.Max(1, _framebufferSize.Y);
            var originalProj = Matrix4x4.CreatePerspectiveFieldOfView(_settings.Render.FieldOfViewRadians, aspect, _settings.Render.NearPlane, _settings.Render.FarPlane);
            originalProj.M33 = -originalProj.M33 - 1.0f;
            originalProj.M43 = -originalProj.M43;
            originalProj.M22 *= -1;

            if (_frameResetHistory)
            {
                _prevWorldToView = originalView;
                _prevViewToClip = originalProj;
            }

            var viewport = _slViewport;
            var reflexCam = ReflexCameraData.Create();
            reflexCam.WorldToViewMatrix = originalView;
            reflexCam.ViewToClipMatrix = originalProj;
            reflexCam.PrevRenderedWorldToViewMatrix = _prevWorldToView;
            reflexCam.PrevRenderedViewToClipMatrix = _prevViewToClip;

            // Save for next frame
            _prevWorldToView = originalView;
            _prevViewToClip = originalProj;

            var setCamRes = ReflexAPI.SetCameraData(in viewport, _currentFrameToken, in reflexCam);
            if (setCamRes != SlResult.eOk)
            {
                LogReflexCameraDataError(setCamRes);
            }
        }
    }

    private const int InitialTlasCapacity = 256;

    private static void FillTlasInstances(DrawCall[] drawCalls, AccelerationStructureInstanceKHR* pInst, InstanceData* pData, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            var alloc = (MeshAllocation)drawCalls[i].Mesh;
            var pos = drawCalls[i].Position;

            var tf = new TransformMatrixKHR();
            tf.Matrix[0] = 1; tf.Matrix[1] = 0; tf.Matrix[2] = 0; tf.Matrix[3] = pos.X;
            tf.Matrix[4] = 0; tf.Matrix[5] = 1; tf.Matrix[6] = 0; tf.Matrix[7] = pos.Y;
            tf.Matrix[8] = 0; tf.Matrix[9] = 0; tf.Matrix[10] = 1; tf.Matrix[11] = pos.Z;

            pInst[i] = new AccelerationStructureInstanceKHR
            {
                Transform = tf,
                InstanceCustomIndex = (uint)i,
                Mask = 0xFF,
                InstanceShaderBindingTableRecordOffset = 0,
                Flags = GeometryInstanceFlagsKHR.None,
                AccelerationStructureReference = alloc.BlasDeviceAddress
            };

            pData[i] = new InstanceData
            {
                VertexOffset = (uint)alloc.VertexOffset,
                IndexOffset = alloc.FirstIndex,
                OpaqueIndexCount = alloc.OpaqueIndexCount,
                VertexAddress = alloc.VertexAddress,
                IndexAddress = alloc.IndexAddress
            };
        }
    }

    private void BuildTLAS(CommandBuffer cmd)
    {
        int requiredCapacity = Math.Max(InitialTlasCapacity, _drawCallCount);
        bool capacityExceeded = _tlasCapacities[_currentFrame] < requiredCapacity;
        bool needsRebuild = _tlasNeedsRebuild[_currentFrame] || capacityExceeded || _tlasHandles[_currentFrame].Handle == 0;

        // Список отрисовки не менялся с момента последней сборки TLAS в этом слоте — TLAS актуален (fence слота уже дождались).
        if (!needsRebuild && _tlasBuiltVersion[_currentFrame] == _drawListVersion)
            return;

        if (capacityExceeded)
        {
            int newCapacity = Math.Max(requiredCapacity, Math.Max(_tlasCapacities[_currentFrame] + 128, (int)(_tlasCapacities[_currentFrame] * 1.5f)));

            _instancesBuffers[_currentFrame]?.Dispose();
            _instanceDataBuffers[_currentFrame]?.Dispose();

            _instancesBuffers[_currentFrame] = new VulkanBuffer(_device, (ulong)(newCapacity * sizeof(AccelerationStructureInstanceKHR)), BufferUsageFlags.ShaderDeviceAddressBit | BufferUsageFlags.AccelerationStructureBuildInputReadOnlyBitKhr, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);
            _instanceDataBuffers[_currentFrame] = new VulkanBuffer(_device, (ulong)(newCapacity * sizeof(InstanceData)), BufferUsageFlags.StorageBufferBit, MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit);

            _tlasCapacities[_currentFrame] = newCapacity;
        }

        // Заполнение инстансов TLAS и InstanceData: тысячи объектов MeshAllocation в куче (промахи кэша) и запись в host-visible память,
        // поэтому делим диапазон между потоками (каждый пишет свой непрерывный участок).
        var pInst = (AccelerationStructureInstanceKHR*)_instancesBuffers[_currentFrame].MappedMemory;
        var pData = (InstanceData*)_instanceDataBuffers[_currentFrame].MappedMemory;
        var drawCalls = _drawCalls;
        int drawCount = _drawCallCount;

        const int FillBlock = 4096;
        if (drawCount <= FillBlock)
        {
            FillTlasInstances(drawCalls, pInst, pData, 0, drawCount);
        }
        else
        {
            nint instPtr = (nint)pInst, dataPtr = (nint)pData;
            Parallel.For(0, (drawCount + FillBlock - 1) / FillBlock, block =>
            {
                int start = block * FillBlock;
                int end = Math.Min(start + FillBlock, drawCount);
                FillTlasInstances(drawCalls, (AccelerationStructureInstanceKHR*)instPtr, (InstanceData*)dataPtr, start, end);
            });
        }

        var instancesData = new AccelerationStructureGeometryInstancesDataKHR { SType = StructureType.AccelerationStructureGeometryInstancesDataKhr, ArrayOfPointers = Vk.False, Data = new DeviceOrHostAddressConstKHR { DeviceAddress = _instancesBuffers[_currentFrame].DeviceAddress } };
        var geometry = new AccelerationStructureGeometryKHR { SType = StructureType.AccelerationStructureGeometryKhr, GeometryType = GeometryTypeKHR.InstancesKhr, Geometry = new AccelerationStructureGeometryDataKHR { Instances = instancesData } };

        var buildFlags = BuildAccelerationStructureFlagsKHR.PreferFastTraceBitKhr | BuildAccelerationStructureFlagsKHR.AllowUpdateBitKhr;

        if (needsRebuild)
        {
            var buildInfoSize = new AccelerationStructureBuildGeometryInfoKHR
            {
                SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
                Type = AccelerationStructureTypeKHR.TopLevelKhr,
                Flags = buildFlags,
                GeometryCount = 1,
                PGeometries = &geometry
            };

            uint maxInstanceCount = (uint)_tlasCapacities[_currentFrame];
            _device.KhrAccelerationStructure.GetAccelerationStructureBuildSizes(_device.Device, AccelerationStructureBuildTypeKHR.DeviceKhr, in buildInfoSize, &maxInstanceCount, out var buildSizes);

            ulong requiredScratchSize = Math.Max(buildSizes.BuildScratchSize, buildSizes.UpdateScratchSize);

            if (_tlasScratchCapacities[_currentFrame] < requiredScratchSize)
            {
                _tlasScratchBuffers[_currentFrame]?.Dispose();
                ulong newCap = Math.Max(requiredScratchSize, _tlasScratchCapacities[_currentFrame] * 2);
                newCap = Math.Max(newCap, 1024 * 1024);
                _tlasScratchBuffers[_currentFrame] = new VulkanBuffer(_device, newCap, BufferUsageFlags.StorageBufferBit | BufferUsageFlags.ShaderDeviceAddressBit, MemoryPropertyFlags.DeviceLocalBit);
                _tlasScratchCapacities[_currentFrame] = newCap;
            }

            if (_tlasHandles[_currentFrame].Handle != 0)
                _device.KhrAccelerationStructure.DestroyAccelerationStructure(_device.Device, _tlasHandles[_currentFrame], null);

            _tlasBuffers[_currentFrame]?.Dispose();
            _tlasBuffers[_currentFrame] = new VulkanBuffer(_device, buildSizes.AccelerationStructureSize, BufferUsageFlags.AccelerationStructureStorageBitKhr, MemoryPropertyFlags.DeviceLocalBit);

            var createInfo = new AccelerationStructureCreateInfoKHR { SType = StructureType.AccelerationStructureCreateInfoKhr, Buffer = _tlasBuffers[_currentFrame].Buffer, Size = buildSizes.AccelerationStructureSize, Type = AccelerationStructureTypeKHR.TopLevelKhr };
            _device.KhrAccelerationStructure.CreateAccelerationStructure(_device.Device, in createInfo, null, out _tlasHandles[_currentFrame]);

            _tlasDescriptorDirty[_currentFrame] = true;
            _tlasNeedsRebuild[_currentFrame] = false;
        }

        var buildInfo = new AccelerationStructureBuildGeometryInfoKHR
        {
            SType = StructureType.AccelerationStructureBuildGeometryInfoKhr,
            Type = AccelerationStructureTypeKHR.TopLevelKhr,
            Flags = buildFlags,
            GeometryCount = 1,
            PGeometries = &geometry,
            Mode = BuildAccelerationStructureModeKHR.BuildKhr,
            SrcAccelerationStructure = default,
            DstAccelerationStructure = _tlasHandles[_currentFrame],
            ScratchData = new DeviceOrHostAddressKHR { DeviceAddress = _tlasScratchBuffers[_currentFrame].DeviceAddress }
        };

        var buildRange = new AccelerationStructureBuildRangeInfoKHR { PrimitiveCount = (uint)_drawCallCount, PrimitiveOffset = 0, FirstVertex = 0, TransformOffset = 0 };
        var pBuildRange = &buildRange;

        _device.KhrAccelerationStructure.CmdBuildAccelerationStructures(cmd, 1, in buildInfo, &pBuildRange);

        _tlasInstanceCounts[_currentFrame] = _drawCallCount;
        _tlasBuiltVersion[_currentFrame] = _drawListVersion;

        var buildBarrier = new MemoryBarrier2 { SType = StructureType.MemoryBarrier2, SrcStageMask = PipelineStageFlags2.AccelerationStructureBuildBitKhr, SrcAccessMask = AccessFlags2.AccelerationStructureWriteBitKhr, DstStageMask = PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.RayTracingShaderBitKhr, DstAccessMask = AccessFlags2.AccelerationStructureReadBitKhr };
        var depInfo1 = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &buildBarrier };
        _device.Vk.CmdPipelineBarrier2(cmd, in depInfo1);
    }

    private void InitStaticDescriptors()
    {
        var writes = stackalloc WriteDescriptorSet[10];
        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            DescriptorImageInfo noisyImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _noisyColorImageView };
            writes[0] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 6, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &noisyImageInfo };

            DescriptorImageInfo normalImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _normalImageView };
            writes[1] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 7, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &normalImageInfo };

            DescriptorImageInfo albedoImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _albedoImageView };
            writes[2] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 9, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &albedoImageInfo };

            DescriptorImageInfo specAlbedoImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _specularAlbedoImageView };
            writes[3] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 10, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &specAlbedoImageInfo };

            DescriptorImageInfo mvecImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _motionVectorsImageView };
            writes[4] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 11, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &mvecImageInfo };

            DescriptorImageInfo depthImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _depthImageView };
            writes[5] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 12, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &depthImageInfo };

            DescriptorImageInfo specularMotionVectorsImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _specularMotionVectorsImageView };
            writes[6] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 13, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &specularMotionVectorsImageInfo };

            DescriptorImageInfo specHitDistanceImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _specularHitDistanceImageView };
            writes[7] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 14, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &specHitDistanceImageInfo };

            DescriptorImageInfo biasColorImageInfo = new() { ImageLayout = ImageLayout.General, ImageView = _biasColorImageView };
            writes[8] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 15, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &biasColorImageInfo };

            DescriptorImageInfo colorBeforeTransInfo = new() { ImageLayout = ImageLayout.General, ImageView = _colorBeforeTransparencyImageView };
            writes[9] = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[i], DstBinding = 16, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &colorBeforeTransInfo };

            _device.Vk.UpdateDescriptorSets(_device.Device, 10, writes, 0, null);
        }

        UpdatePostProcessDescriptors();
    }

    private void UpdateDescriptors()
    {
        if (_tlasDescriptorDirty[_currentFrame])
        {
            AccelerationStructureKHR tlasHandleForWrite = _tlasHandles[_currentFrame];

            WriteDescriptorSetAccelerationStructureKHR descriptorAS = new() { SType = StructureType.WriteDescriptorSetAccelerationStructureKhr, AccelerationStructureCount = 1, PAccelerationStructures = &tlasHandleForWrite };
            WriteDescriptorSet writeAS = new() { SType = StructureType.WriteDescriptorSet, PNext = &descriptorAS, DstSet = _descriptorSets[_currentFrame], DstBinding = 0, DescriptorCount = 1, DescriptorType = DescriptorType.AccelerationStructureKhr };

            DescriptorBufferInfo instanceDataInfo = new() { Buffer = _instanceDataBuffers[_currentFrame].Buffer, Offset = 0, Range = Vk.WholeSize };
            WriteDescriptorSet writeInstanceData = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[_currentFrame], DstBinding = 4, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &instanceDataInfo };

            var writes = stackalloc WriteDescriptorSet[2] { writeAS, writeInstanceData };
            _device.Vk.UpdateDescriptorSets(_device.Device, 2, writes, 0, null);
            _tlasDescriptorDirty[_currentFrame] = false;
        }

        if (_materialBuffer != null && _materialsDirty[_currentFrame])
        {
            DescriptorBufferInfo matBufferInfo = new() { Buffer = _materialBuffer.Buffer, Offset = 0, Range = Vk.WholeSize };
            WriteDescriptorSet writeMatData = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[_currentFrame], DstBinding = 5, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &matBufferInfo };
            _device.Vk.UpdateDescriptorSets(_device.Device, 1, &writeMatData, 0, null);
            _materialsDirty[_currentFrame] = false;
        }

        if (_currentTextureArray is VulkanTextureArray vkTexArray && _textureDirty[_currentFrame])
        {
            DescriptorImageInfo texArrayInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = vkTexArray.ImageView, Sampler = vkTexArray.Sampler };
            WriteDescriptorSet writeTex = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[_currentFrame], DstBinding = 3, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &texArrayInfo };
            _device.Vk.UpdateDescriptorSets(_device.Device, 1, &writeTex, 0, null);

            if (_currentNormalTextureArray is VulkanTextureArray vkNormArray)
            {
                DescriptorImageInfo normArrayInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = vkNormArray.ImageView, Sampler = vkNormArray.Sampler };
                WriteDescriptorSet writeNorm = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[_currentFrame], DstBinding = 20, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &normArrayInfo };
                _device.Vk.UpdateDescriptorSets(_device.Device, 1, &writeNorm, 0, null);
            }

            if (_currentSpecularTextureArray is VulkanTextureArray vkSpecArray)
            {
                DescriptorImageInfo specArrayInfo = new() { ImageLayout = ImageLayout.ShaderReadOnlyOptimal, ImageView = vkSpecArray.ImageView, Sampler = vkSpecArray.Sampler };
                WriteDescriptorSet writeSpec = new() { SType = StructureType.WriteDescriptorSet, DstSet = _descriptorSets[_currentFrame], DstBinding = 21, DescriptorCount = 1, DescriptorType = DescriptorType.CombinedImageSampler, PImageInfo = &specArrayInfo };
                _device.Vk.UpdateDescriptorSets(_device.Device, 1, &writeSpec, 0, null);
            }

            _textureDirty[_currentFrame] = false;
        }
    }

    private void RecordCommandBuffer(CommandBuffer cmd, uint imageIndex, in CameraData cameraData)
    {
        if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
        {
            PclAPI.SetMarker(PCLMarker.eRenderSubmitStart, _currentFrameToken);
        }

        if (_drawCallCount == 0)
        {
            if (_frameResetHistory) _resetHistoryRequested = true;
            TransitionImageLayout(cmd, _swapchain.Images[imageIndex], ImageLayout.Undefined, ImageLayout.PresentSrcKhr, AccessFlags2.None, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.BottomOfPipeBit);
            return;
        }

        // G-буферы, очереди wavefront, счётчики и TLAS общие для всех кадров в полёте:
        // упорядочиваем работу с ними относительно предыдущих сабмитов (WAR/WAW между кадрами)
        var frameBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.AllCommandsBit,
            SrcAccessMask = AccessFlags2.MemoryWriteBit,
            DstStageMask = PipelineStageFlags2.AllCommandsBit,
            DstAccessMask = AccessFlags2.MemoryReadBit | AccessFlags2.MemoryWriteBit
        };
        var frameDep = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &frameBarrier };
        _device.Vk.CmdPipelineBarrier2(cmd, in frameDep);

        GpuBegin(cmd, "BuildTLAS");
        BuildTLAS(cmd);
        GpuEnd(cmd);
        if (ProfileCpu) _cpuDrawCalls += _drawCallCount;
        CpuMark(5);
        UpdateDescriptors();
        CpuMark(6);

        _atmospherePipeline!.UpdateFrame(
            cmd, _currentFrame, _cameraBuffers[_currentFrame], in cameraData,
            _settings.Atmosphere, _settings.Clouds, _settings.Water,
            _gpuBeginAction, _gpuEndAction);

        // Батчинг барьеров: переводим все G-буферы из Undefined в General для записи Ray Tracing
        int gBufferCount = _gBufferImages.Length;
        var preTraceBarriers = stackalloc ImageMemoryBarrier2[gBufferCount];
        for (int i = 0; i < gBufferCount; i++)
        {
            preTraceBarriers[i] = new ImageMemoryBarrier2
            {
                SType = StructureType.ImageMemoryBarrier2,
                OldLayout = ImageLayout.Undefined,
                NewLayout = ImageLayout.General,
                SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                Image = _gBufferImages[i],
                SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                SrcAccessMask = AccessFlags2.None,
                DstAccessMask = AccessFlags2.ShaderWriteBit,
                SrcStageMask = PipelineStageFlags2.AllCommandsBit,
                DstStageMask = PipelineStageFlags2.ComputeShaderBit
            };
        }
        var preTraceDepInfo = new DependencyInfo { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = (uint)gBufferCount, PImageMemoryBarriers = preTraceBarriers };
        _device.Vk.CmdPipelineBarrier2(cmd, in preTraceDepInfo);

        if (_firstFrame || _frameResetHistory)
        {
            TransitionImageLayout(cmd, _exposureImage, ImageLayout.Undefined, ImageLayout.General, AccessFlags2.None, AccessFlags2.TransferWriteBit, PipelineStageFlags2.AllCommandsBit, PipelineStageFlags2.TransferBit);
            ClearColorImage(cmd, _exposureImage, 1.0f, 1.0f, 1.0f, 1.0f);
            TransitionImageLayout(cmd, _exposureImage, ImageLayout.General, ImageLayout.General, AccessFlags2.TransferWriteBit, AccessFlags2.ShaderReadBit, PipelineStageFlags2.TransferBit, PipelineStageFlags2.ComputeShaderBit);
            _firstFrame = false;
        }

        // --- Wavefront Path Tracing Execution ---
        // Привязка дескрипторов Set 0 (сцена/текстуры) и Set 1 (очереди Wavefront Ping)
        var descSets = stackalloc DescriptorSet[2] { _descriptorSets[_currentFrame], _wavefrontDescriptorSetsPing[_currentFrame] };
        _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipeline!.PipelineLayout, 0, 2, descSets, 0, null);

        // 2. Первичный проход (Primary RayGen -> G-Buffers + Начальная очередь лучей)
        GpuBegin(cmd, "Primary");
        _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.PrimaryPipeline);
        uint groupsX = ((uint)_renderSize.X + 7) / 8;
        uint groupsY = ((uint)_renderSize.Y + 7) / 8;
        _device.Vk.CmdDispatch(cmd, groupsX, groupsY, 1);
        GpuEnd(cmd);

        var compBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
            SrcAccessMask = AccessFlags2.ShaderStorageWriteBit | AccessFlags2.ShaderWriteBit,
            DstStageMask = PipelineStageFlags2.ComputeShaderBit,
            DstAccessMask = AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit | AccessFlags2.ShaderReadBit | AccessFlags2.ShaderWriteBit
        };
        var compDep = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &compBarrier };

        var indirectBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
            SrcAccessMask = AccessFlags2.ShaderStorageWriteBit,
            DstStageMask = PipelineStageFlags2.DrawIndirectBit | PipelineStageFlags2.ComputeShaderBit,
            DstAccessMask = AccessFlags2.IndirectCommandReadBit | AccessFlags2.ShaderStorageReadBit
        };
        var indirectDep = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &indirectBarrier };

        // Сброс счётчиков перед проходом SPP: предыдущий проход читал и писал их в compute и indirect
        var resetBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.DrawIndirectBit,
            SrcAccessMask = AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit | AccessFlags2.IndirectCommandReadBit,
            DstStageMask = PipelineStageFlags2.TransferBit,
            DstAccessMask = AccessFlags2.TransferWriteBit
        };
        var resetDep = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &resetBarrier };

        var fillBarrier = new MemoryBarrier2
        {
            SType = StructureType.MemoryBarrier2,
            SrcStageMask = PipelineStageFlags2.TransferBit,
            SrcAccessMask = AccessFlags2.TransferWriteBit,
            DstStageMask = PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.DrawIndirectBit,
            DstAccessMask = AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit | AccessFlags2.IndirectCommandReadBit
        };
        var fillDep = new DependencyInfo { SType = StructureType.DependencyInfo, MemoryBarrierCount = 1, PMemoryBarriers = &fillBarrier };

        // 3. Проходы SPP: каждый порождает из состояния primary свой непрямой путь (вес 1/SPP) и трассирует его отскоки.
        // Внутри прохода на пиксель приходится один луч, поэтому неатомарное накопление в G-буферы безопасно.
        uint samplesPerPixel = Math.Clamp(cameraData.SamplesPerPixel, 1u, MaxSamplesPerPixel);
        int maxBounces = _settings.Render.MaxBounces;
        var loopDescSets = stackalloc DescriptorSet[2];
        for (uint sampleIndex = 0; sampleIndex < samplesPerPixel; sampleIndex++)
        {
            _device.Vk.CmdPipelineBarrier2(cmd, in resetDep);
            _device.Vk.CmdFillBuffer(cmd, _wavefrontCountersBuffer!.Buffer, 0, (ulong)sizeof(WavefrontCounters), 0);
            _device.Vk.CmdUpdateBuffer(cmd, _wavefrontCountersBuffer.Buffer, (ulong)Marshal.OffsetOf<WavefrontCounters>(nameof(WavefrontCounters.SampleIndex)), sizeof(uint), &sampleIndex);
            _device.Vk.CmdPipelineBarrier2(cmd, in fillDep);

            loopDescSets[0] = _descriptorSets[_currentFrame];
            loopDescSets[1] = _wavefrontDescriptorSetsPing[_currentFrame];
            _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipeline!.PipelineLayout, 0, 2, loopDescSets, 0, null);

            // Состояние первичных попаданий записано primary-проходом
            _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

            GpuBegin(cmd, "Spawn");
            _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.SpawnPipeline);
            _device.Vk.CmdDispatch(cmd, groupsX, groupsY, 1);
            GpuEnd(cmd);

            for (int bounce = 1; bounce <= maxBounces; bounce++)
            {
                var currentWfSet = (bounce % 2 == 1)
                    ? _wavefrontDescriptorSetsPing[_currentFrame]
                    : _wavefrontDescriptorSetsPong[_currentFrame];

                loopDescSets[0] = _descriptorSets[_currentFrame];
                loopDescSets[1] = currentWfSet;
                _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _pipeline!.PipelineLayout, 0, 2, loopDescSets, 0, null);

                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.1 Подготовка аргументов для Intersect
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.PrepareIndirectPipeline);
                _device.Vk.CmdDispatch(cmd, 1, 1, 1);
                _device.Vk.CmdPipelineBarrier2(cmd, in indirectDep);

                // 3.2 Трассировка RayQuery (Intersect)
                GpuBegin(cmd, IntersectLabels[bounce]);
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.IntersectPipeline);
                _device.Vk.CmdDispatchIndirect(cmd, _wavefrontCountersBuffer.Buffer, 0);
                GpuEnd(cmd);
                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.3 Классификация материалов (Binning)
                GpuBegin(cmd, BinningLabels[bounce]);
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.BinningPipeline);
                _device.Vk.CmdDispatchIndirect(cmd, _wavefrontCountersBuffer.Buffer, 0);
                GpuEnd(cmd);
                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.4 Подготовка аргументов для Shading
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.PrepareIndirectPipeline);
                _device.Vk.CmdDispatch(cmd, 1, 1, 1);
                _device.Vk.CmdPipelineBarrier2(cmd, in indirectDep);

                // 3.5 Затенение непрозрачных вокселей
                GpuBegin(cmd, ShadeOpaqueLabels[bounce]);
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.ShadeOpaquePipeline);
                _device.Vk.CmdDispatchIndirect(cmd, _wavefrontCountersBuffer.Buffer, 16);
                GpuEnd(cmd);
                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.6 Затенение стекла и воды
                GpuBegin(cmd, ShadeGlassLabels[bounce]);
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.ShadeGlassPipeline);
                _device.Vk.CmdDispatchIndirect(cmd, _wavefrontCountersBuffer.Buffer, 32);
                GpuEnd(cmd);
                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.7 Подготовка аргументов для Shadow
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.PrepareIndirectPipeline);
                _device.Vk.CmdDispatch(cmd, 1, 1, 1);
                _device.Vk.CmdPipelineBarrier2(cmd, in indirectDep);

                // 3.8 Теневые лучи прямого солнца
                GpuBegin(cmd, ShadowLabels[bounce]);
                _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.ShadowPipeline);
                _device.Vk.CmdDispatchIndirect(cmd, _wavefrontCountersBuffer.Buffer, 48);
                GpuEnd(cmd);
                _device.Vk.CmdPipelineBarrier2(cmd, in compDep);

                // 3.9 Переход к следующему отскоку
                if (bounce < maxBounces)
                {
                    _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _pipeline.PrepareNextBouncePipeline);
                    _device.Vk.CmdDispatch(cmd, 1, 1, 1);
                    _device.Vk.CmdPipelineBarrier2(cmd, in indirectDep);
                }
            }
        }

        float deltaTime = 0.016f;
        if (_lastTime >= 0f && cameraData.Time > _lastTime)
        {
            deltaTime = Math.Clamp(cameraData.Time - _lastTime, 0.001f, 0.1f);
        }
        _lastTime = cameraData.Time;

        if (_postProcessPipeline != null)
        {
            TransitionImageLayout(cmd, _exposureImage, ImageLayout.General, ImageLayout.General, AccessFlags2.ShaderReadBit, AccessFlags2.ShaderStorageReadBit | AccessFlags2.ShaderStorageWriteBit, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.ComputeShaderBit);

            GpuBegin(cmd, "EyeAdaptation");
            _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, _postProcessPipeline.EyeAdaptationPipeline);
            var eyeSet = _eyeAdaptationDescriptorSets[_currentFrame];
            _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, _postProcessPipeline.EyeAdaptationLayout, 0, 1, &eyeSet, 0, null);

            bool isHdr = _swapchain.IsHdrActive;
            var exposure = isHdr ? _settings.Exposure.Hdr : _settings.Exposure.Sdr;
            EyeAdaptationPushConstants eyeConstants = new()
            {
                DeltaTime = deltaTime,
                MinExposure = exposure.MinExposure,
                MaxExposure = exposure.MaxExposure,
                TargetLuminance = exposure.TargetLuminance,
                AdaptSpeedUp = _settings.Exposure.AdaptSpeedUp,
                AdaptSpeedDown = _settings.Exposure.AdaptSpeedDown
            };
            _device.Vk.CmdPushConstants(cmd, _postProcessPipeline.EyeAdaptationLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(EyeAdaptationPushConstants), &eyeConstants);

            _device.Vk.CmdDispatch(cmd, 1, 1, 1);
            GpuEnd(cmd);

            TransitionImageLayout(cmd, _exposureImage, ImageLayout.General, ImageLayout.General, AccessFlags2.ShaderStorageWriteBit, AccessFlags2.ShaderReadBit, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.ComputeShaderBit);
        }

        if (_useDLSS_RR || _useDLSS_SR)
        {
            // Батчинг барьеров: синхронизация записи G-буферов из Compute для чтения в Compute (DLSS)
            int postGBufferCount = _gBufferImages.Length;
            var postTraceBarriers = stackalloc ImageMemoryBarrier2[postGBufferCount];
            for (int i = 0; i < postGBufferCount; i++)
            {
                postTraceBarriers[i] = new ImageMemoryBarrier2
                {
                    SType = StructureType.ImageMemoryBarrier2,
                    OldLayout = ImageLayout.General,
                    NewLayout = ImageLayout.General,
                    SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
                    Image = _gBufferImages[i],
                    SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
                    SrcAccessMask = AccessFlags2.ShaderWriteBit,
                    DstAccessMask = AccessFlags2.ShaderReadBit,
                    SrcStageMask = PipelineStageFlags2.ComputeShaderBit,
                    DstStageMask = PipelineStageFlags2.ComputeShaderBit
                };
            }
            var postTraceDepInfo = new DependencyInfo { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = (uint)postGBufferCount, PImageMemoryBarriers = postTraceBarriers };
            _device.Vk.CmdPipelineBarrier2(cmd, in postTraceDepInfo);

            GpuBegin(cmd, "DLSS");
            EvaluateStreamlineFeatures(cmd, in cameraData);
            GpuEnd(cmd);
        }
        else
        {
            // Fallback blit: scale _noisyColorImage (_renderSize) up to _storageImage (_framebufferSize)
            TransitionImageLayout(cmd, _noisyColorImage, ImageLayout.General, ImageLayout.TransferSrcOptimal, AccessFlags2.ShaderWriteBit, AccessFlags2.TransferReadBit, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.TransferBit);
            TransitionImageLayout(cmd, _storageImage, ImageLayout.Undefined, ImageLayout.TransferDstOptimal, AccessFlags2.None, AccessFlags2.TransferWriteBit, PipelineStageFlags2.AllCommandsBit, PipelineStageFlags2.TransferBit);

            ImageBlit fallbackBlit = new()
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1)
            };
            fallbackBlit.SrcOffsets[0] = new Offset3D(0, 0, 0);
            fallbackBlit.SrcOffsets[1] = new Offset3D((int)_renderSize.X, (int)_renderSize.Y, 1);
            fallbackBlit.DstOffsets[0] = new Offset3D(0, 0, 0);
            fallbackBlit.DstOffsets[1] = new Offset3D((int)_framebufferSize.X, (int)_framebufferSize.Y, 1);

            _device.Vk.CmdBlitImage(cmd, _noisyColorImage, ImageLayout.TransferSrcOptimal, _storageImage, ImageLayout.TransferDstOptimal, 1, &fallbackBlit, Filter.Linear);

            TransitionImageLayout(cmd, _storageImage, ImageLayout.TransferDstOptimal, ImageLayout.General, AccessFlags2.TransferWriteBit, AccessFlags2.ShaderStorageReadBit, PipelineStageFlags2.TransferBit, PipelineStageFlags2.ComputeShaderBit);
        }

        // --- Tone-Mapping & HDR Resolve: результат пишется прямо в swapchain-изображение (storage image), без промежуточной картинки и blit ---
        var postProcess = _postProcessPipeline!;
        var swapchainImage = _swapchain.Images[imageIndex];

        TransitionImageLayout(cmd, _storageImage, ImageLayout.General, ImageLayout.General, AccessFlags2.ShaderWriteBit | AccessFlags2.TransferWriteBit, AccessFlags2.ShaderStorageReadBit, PipelineStageFlags2.ComputeShaderBit | PipelineStageFlags2.TransferBit, PipelineStageFlags2.ComputeShaderBit);
        TransitionImageLayout(cmd, swapchainImage, ImageLayout.Undefined, ImageLayout.General, AccessFlags2.None, AccessFlags2.ShaderStorageWriteBit, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.ComputeShaderBit);

        // Выход tonemap — swapchain-изображение текущего кадра (слот уже дождался fence, дескриптор не используется GPU)
        var tonemapSet = _tonemapDescriptorSets[_currentFrame];
        DescriptorImageInfo swapchainInfo = new() { ImageLayout = ImageLayout.General, ImageView = _swapchain.ImageViews[imageIndex] };
        WriteDescriptorSet swapchainWrite = new() { SType = StructureType.WriteDescriptorSet, DstSet = tonemapSet, DstBinding = 2, DescriptorCount = 1, DescriptorType = DescriptorType.StorageImage, PImageInfo = &swapchainInfo };
        _device.Vk.UpdateDescriptorSets(_device.Device, 1, &swapchainWrite, 0, null);

        GpuBegin(cmd, "Tonemap");
        _device.Vk.CmdBindPipeline(cmd, PipelineBindPoint.Compute, postProcess.TonemapPipeline);
        _device.Vk.CmdBindDescriptorSets(cmd, PipelineBindPoint.Compute, postProcess.TonemapLayout, 0, 1, &tonemapSet, 0, null);

        TonemapPushConstants tonemapConstants = new()
        {
            IsHDR = _swapchain.IsHdrActive ? 1u : 0u,
            MaxLuminance = _swapchain.HdrCapabilities.MaxLuminance > 0 ? _swapchain.HdrCapabilities.MaxLuminance : 1000.0f,
            PaperWhiteLuminance = _settings.Display.PaperWhiteNits,
            Pad = 0.0f
        };
        _device.Vk.CmdPushConstants(cmd, postProcess.TonemapLayout, ShaderStageFlags.ComputeBit, 0, (uint)sizeof(TonemapPushConstants), &tonemapConstants);

        uint tonemapGroupsX = ((uint)_framebufferSize.X + 7) / 8;
        uint tonemapGroupsY = ((uint)_framebufferSize.Y + 7) / 8;
        _device.Vk.CmdDispatch(cmd, tonemapGroupsX, tonemapGroupsY, 1);
        GpuEnd(cmd);

        TransitionImageLayout(cmd, swapchainImage, ImageLayout.General, ImageLayout.PresentSrcKhr, AccessFlags2.ShaderStorageWriteBit, AccessFlags2.None, PipelineStageFlags2.ComputeShaderBit, PipelineStageFlags2.BottomOfPipeBit);
    }

    private void EvaluateStreamlineFeatures(CommandBuffer cmd, in CameraData cameraData)
    {
        // Streamline layout transitions are handled by Streamline, but output image _storageImage needs to be in General
        TransitionImageLayout(cmd, _storageImage, ImageLayout.Undefined, ImageLayout.General, AccessFlags2.None, AccessFlags2.ShaderWriteBit, PipelineStageFlags2.AllCommandsBit, PipelineStageFlags2.ComputeShaderBit);

        FrameToken* frameToken = _currentFrameToken;
        var viewport = _slViewport;

        Vector3 continuousPos = ComputeContinuousCameraPos(in cameraData);
        var originalView = Matrix4x4.CreateLookAt(continuousPos, continuousPos + cameraData.CameraFwd, cameraData.CameraUp);
        float aspect = _framebufferSize.X / (float)Math.Max(1, _framebufferSize.Y);
        var originalProj = Matrix4x4.CreatePerspectiveFieldOfView(_settings.Render.FieldOfViewRadians, aspect, _settings.Render.NearPlane, _settings.Render.FarPlane);
        originalProj.M33 = -originalProj.M33 - 1.0f;
        originalProj.M43 = -originalProj.M43;
        originalProj.M22 *= -1;

        var view = originalView;
        var proj = originalProj;
        Matrix4x4.Invert(view, out var viewInverse);

        // Set Constants (kept here so slSetConstants + tags + Evaluate stay strictly paired when DLSS is active)
        var consts = Constants.Create();
        consts.CameraViewToClip = proj;
        Matrix4x4.Invert(proj, out consts.ClipToCameraView);
        consts.ClipToPrevClip = cameraData.InverseViewProjection * _effectivePrevViewProj;
        Matrix4x4.Invert(consts.ClipToPrevClip, out consts.PrevClipToClip);

        consts.CameraPos = continuousPos;
        consts.CameraUp = cameraData.CameraUp;
        consts.CameraRight = cameraData.CameraRight;
        consts.CameraFwd = cameraData.CameraFwd;
        consts.CameraNear = _settings.Render.NearPlane;
        consts.CameraFar = _settings.Render.FarPlane;
        consts.CameraFOV = _settings.Render.FieldOfViewRadians;
        consts.CameraAspectRatio = aspect;
        consts.JitterOffset = new Vector2(-_currentJitterX, -_currentJitterY);
        consts.MvecScale = new Vector2(1.0f, 1.0f);
        consts.DepthInverted = SlBoolean.eTrue;
        consts.CameraMotionIncluded = SlBoolean.eTrue;
        consts.MotionVectors3D = SlBoolean.eFalse;
        consts.MotionVectorsJittered = SlBoolean.eFalse;
        consts.Reset = _frameResetHistory ? SlBoolean.eTrue : SlBoolean.eFalse;
        consts.MinRelativeLinearDepthObjectSeparation = 40.0f;

        StreamlineAPI.slSetConstants(&consts, frameToken, &viewport);

        // Setup resource tags
        var extentIn = new Extent((uint)_renderSize.X, (uint)_renderSize.Y);
        var extentOut = new Extent((uint)_framebufferSize.X, (uint)_framebufferSize.Y);
        var extentExposure = new Extent(1, 1);

        uint gBufferUsage = (uint)(ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit);
        uint outUsage = (uint)(ImageUsageFlags.StorageBit | ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit);

        var resNoisy = new Resource(ResourceType.eTex2d, (void*)_noisyColorImage.Handle, (void*)_noisyColorImageMemory.Handle, (void*)_noisyColorImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16B16A16Sfloat, gBufferUsage);
        var tagNoisy = new ResourceTag(&resNoisy, BufferType.kBufferTypeScalingInputColor, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resAlbedo = new Resource(ResourceType.eTex2d, (void*)_albedoImage.Handle, (void*)_albedoImageMemory.Handle, (void*)_albedoImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16B16A16Sfloat, gBufferUsage);
        var tagAlbedo = new ResourceTag(&resAlbedo, BufferType.kBufferTypeAlbedo, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resSpecAlbedo = new Resource(ResourceType.eTex2d, (void*)_specularAlbedoImage.Handle, (void*)_specularAlbedoImageMemory.Handle, (void*)_specularAlbedoImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16B16A16Sfloat, gBufferUsage);
        var tagSpecAlbedo = new ResourceTag(&resSpecAlbedo, BufferType.kBufferTypeSpecularAlbedo, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resNormal = new Resource(ResourceType.eTex2d, (void*)_normalImage.Handle, (void*)_normalImageMemory.Handle, (void*)_normalImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16B16A16Sfloat, gBufferUsage);
        var tagNormalRoughness = new ResourceTag(&resNormal, BufferType.kBufferTypeNormalRoughness, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resMvec = new Resource(ResourceType.eTex2d, (void*)_motionVectorsImage.Handle, (void*)_motionVectorsImageMemory.Handle, (void*)_motionVectorsImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16Sfloat, gBufferUsage);
        var tagMvec = new ResourceTag(&resMvec, BufferType.kBufferTypeMotionVectors, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resDepth = new Resource(ResourceType.eTex2d, (void*)_depthImage.Handle, (void*)_depthImageMemory.Handle, (void*)_depthImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R32Sfloat, gBufferUsage);
        var tagDepthStandard = new ResourceTag(&resDepth, BufferType.kBufferTypeDepth, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resColorBeforeTrans = new Resource(ResourceType.eTex2d, (void*)_colorBeforeTransparencyImage.Handle, (void*)_colorBeforeTransparencyImageMemory.Handle, (void*)_colorBeforeTransparencyImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16B16A16Sfloat, gBufferUsage);
        var tagColorBeforeTrans = new ResourceTag(&resColorBeforeTrans, BufferType.kBufferTypeColorBeforeTransparency, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resOut = new Resource(ResourceType.eTex2d, (void*)_storageImage.Handle, (void*)_storageImageMemory.Handle, (void*)_storageImageView.Handle, (uint)ImageLayout.General, (uint)_framebufferSize.X, (uint)_framebufferSize.Y, (uint)Format.R16G16B16A16Sfloat, outUsage);
        var tagOut = new ResourceTag(&resOut, BufferType.kBufferTypeScalingOutputColor, ResourceLifecycle.eValidUntilPresent, extentOut);

        var resSpecularMvec = new Resource(ResourceType.eTex2d, (void*)_specularMotionVectorsImage.Handle, (void*)_specularMotionVectorsImageMemory.Handle, (void*)_specularMotionVectorsImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16G16Sfloat, gBufferUsage);
        var tagSpecularMvec = new ResourceTag(&resSpecularMvec, BufferType.kBufferTypeSpecularMotionVectors, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resExposure = new Resource(ResourceType.eTex2d, (void*)_exposureImage.Handle, (void*)_exposureImageMemory.Handle, (void*)_exposureImageView.Handle, (uint)ImageLayout.General, 1, 1, (uint)Format.R32Sfloat, gBufferUsage);
        var tagExposure = new ResourceTag(&resExposure, BufferType.kBufferTypeExposure, ResourceLifecycle.eValidUntilPresent, extentExposure);

        var resBiasColor = new Resource(ResourceType.eTex2d, (void*)_biasColorImage.Handle, (void*)_biasColorImageMemory.Handle, (void*)_biasColorImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16Sfloat, gBufferUsage);
        var tagBiasColor = new ResourceTag(&resBiasColor, BufferType.kBufferTypeBiasCurrentColorHint, ResourceLifecycle.eValidUntilPresent, extentIn);

        var resSpecularHitDistance = new Resource(ResourceType.eTex2d, (void*)_specularHitDistanceImage.Handle, (void*)_specularHitDistanceImageMemory.Handle, (void*)_specularHitDistanceImageView.Handle, (uint)ImageLayout.General, (uint)_renderSize.X, (uint)_renderSize.Y, (uint)Format.R16Sfloat, gBufferUsage);
        var tagSpecularHitDistance = new ResourceTag(&resSpecularHitDistance, BufferType.kBufferTypeSpecularHitDistance, ResourceLifecycle.eValidUntilPresent, extentIn);

        if (_useDLSS_RR)
        {
            // Update options for RR
            var opt = CreateDlssdOptions(view, viewInverse);
            DlssdAPI.SetOptions(in viewport, in opt);

            ResourceTag* pTags = stackalloc ResourceTag[11];
            pTags[0] = tagNoisy;
            pTags[1] = tagAlbedo;
            pTags[2] = tagSpecAlbedo;
            pTags[3] = tagNormalRoughness;
            pTags[4] = tagMvec;
            pTags[5] = tagDepthStandard;
            pTags[6] = tagOut;
            pTags[7] = tagSpecularHitDistance;
            pTags[8] = tagSpecularMvec;
            pTags[9] = tagColorBeforeTrans;
            pTags[10] = tagBiasColor;

            StreamlineAPI.slSetTagForFrame(frameToken, &viewport, pTags, 11, (void*)cmd.Handle);

            var evalRes = DlssdAPI.Evaluate(frameToken, in viewport, (void*)cmd.Handle);
            if (evalRes != SlResult.eOk)
            {
                LogDlssRrEvalError((int)evalRes);
            }
        }
        else if (_useDLSS_SR)
        {
            // Update options for SR
            var dlssOpt = CreateDlssOptions();
            DlssAPI.SetOptions(in viewport, in dlssOpt);

            ResourceTag* pTags = stackalloc ResourceTag[6];
            pTags[0] = tagNoisy;
            pTags[1] = tagMvec;
            pTags[2] = tagDepthStandard;
            pTags[3] = tagOut;
            pTags[4] = tagExposure;
            pTags[5] = tagBiasColor;

            StreamlineAPI.slSetTagForFrame(frameToken, &viewport, pTags, 6, (void*)cmd.Handle);

            var evalRes = DlssAPI.Evaluate(frameToken, in viewport, (void*)cmd.Handle);
            if (evalRes != SlResult.eOk)
            {
                LogDlssSrEvalError((int)evalRes);
            }
        }
    }

    private void SubmitAndPresent(CommandBuffer cmd, uint imageIndex)
    {
        _device.Vk.EndCommandBuffer(cmd);

        var waitInfo = new SemaphoreSubmitInfo { SType = StructureType.SemaphoreSubmitInfo, Semaphore = _imageAvailableSemaphores[_currentFrame], StageMask = PipelineStageFlags2.ComputeShaderBit };
        var signalInfo = new SemaphoreSubmitInfo { SType = StructureType.SemaphoreSubmitInfo, Semaphore = _renderFinishedSemaphores[imageIndex], StageMask = PipelineStageFlags2.AllCommandsBit };
        var cmdInfo = new CommandBufferSubmitInfo { SType = StructureType.CommandBufferSubmitInfo, CommandBuffer = cmd };

        var submitInfo = new SubmitInfo2 { SType = StructureType.SubmitInfo2, WaitSemaphoreInfoCount = 1, PWaitSemaphoreInfos = &waitInfo, CommandBufferInfoCount = 1, PCommandBufferInfos = &cmdInfo, SignalSemaphoreInfoCount = 1, PSignalSemaphoreInfos = &signalInfo };

        if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
        {
            PclAPI.SetMarker(PCLMarker.eRenderSubmitEnd, _currentFrameToken);
        }

        Result result;
        lock (_device.QueueLock)
        {
            // При ошибке fence не будет просигнален и следующий WaitForFences повиснет навсегда
            _device.Vk.QueueSubmit2(_device.GraphicsQueue, 1, in submitInfo, _inFlightFences[_currentFrame]).Check("vkQueueSubmit2");

            var swapchains = stackalloc[] { _swapchain.Swapchain };
            PresentInfoKHR presentInfo = new() { SType = StructureType.PresentInfoKhr, WaitSemaphoreCount = 1, PWaitSemaphores = (Semaphore*)Unsafe.AsPointer(ref _renderFinishedSemaphores[imageIndex]), SwapchainCount = 1, PSwapchains = swapchains, PImageIndices = &imageIndex };

            if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
            {
                PclAPI.SetMarker(PCLMarker.ePresentStart, _currentFrameToken);
            }

            if (UseStreamlineInterposer)
            {
                result = (Result)StreamlineAPI.vkQueuePresentKHR((void*)_device.PresentQueue.Handle, &presentInfo);
            }
            else
            {
                result = _device.KhrSwapchain.QueuePresent(_device.PresentQueue, in presentInfo);
            }
        }

        if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
        {
            PclAPI.SetMarker(PCLMarker.ePresentEnd, _currentFrameToken);
        }

        if (result == Result.ErrorDeviceLost) throw new Exception("Критическая ошибка: Vulkan Device Lost (видеокарта перестала отвечать)!");
        if (result is Result.ErrorOutOfDateKhr or Result.SuboptimalKhr) _framebufferResized = true;
        else result.Check("vkQueuePresentKHR");

        _currentFrame = (_currentFrame + 1) % MaxFramesInFlight;
        _prevFrameToken = _currentFrameToken;
        _currentFrameToken = null;
    }

    private void ClearColorImage(CommandBuffer cmd, Image image, float r, float g, float b, float a)
    {
        var clearColor = new ClearColorValue();
        unsafe
        {
            float* pFloat = (float*)&clearColor;
            pFloat[0] = r;
            pFloat[1] = g;
            pFloat[2] = b;
            pFloat[3] = a;
        }
        var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
        _device.Vk.CmdClearColorImage(cmd, image, ImageLayout.General, in clearColor, 1, in range);
    }

    private void TransitionImageLayout(CommandBuffer cmd, Image image, ImageLayout oldLayout, ImageLayout newLayout, AccessFlags2 srcAccess, AccessFlags2 dstAccess, PipelineStageFlags2 srcStage, PipelineStageFlags2 dstStage)
    {
        var barrier = new ImageMemoryBarrier2 { SType = StructureType.ImageMemoryBarrier2, OldLayout = oldLayout, NewLayout = newLayout, SrcQueueFamilyIndex = Vk.QueueFamilyIgnored, DstQueueFamilyIndex = Vk.QueueFamilyIgnored, Image = image, SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1), SrcAccessMask = srcAccess, DstAccessMask = dstAccess, SrcStageMask = srcStage, DstStageMask = dstStage };
        var depInfo = new DependencyInfo { SType = StructureType.DependencyInfo, ImageMemoryBarrierCount = 1, PImageMemoryBarriers = &barrier };
        _device.Vk.CmdPipelineBarrier2(cmd, in depInfo);
    }

    public void OnFramebufferResize(Vector2Int newSize)
    {
        _framebufferSize = newSize;
        _framebufferResized = true;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _device.Vk.DeviceWaitIdle(_device.Device);
        WriteCpuProfile();
        WriteGpuProfile();
        WriteMeshMemoryProfile();

        // Swapchain must be destroyed before slShutdown so sl.interposer/sl.reflex can process
        // vkDestroySwapchainKHR (notifyDestroySwapchain) while Streamline is still active.
        DestroyPostProcessDescriptorPool();
        _swapchain?.Dispose();
        _swapchain = null!;

        if (StreamlineAPI.IsInitialized)
        {
            try
            {
                StreamlineAPI.slShutdown();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[Streamline] Error during slShutdown");
            }
        }
        _streamlineActive = false;
        _useDLSS_SR = false;
        _useDLSS_RR = false;
        _useReflex = false;

        _materialBuffer?.Dispose();
        _materialBuffer = null;

        if (_stbnSampler.Handle != 0)
        {
            _device.Vk.DestroySampler(_device.Device, _stbnSampler, null);
            _stbnSampler = default;
        }
        DestroyImageHelper(_stbnImage, _stbnImageMemory, _stbnImageView);
        _stbnImage = default;
        _stbnImageMemory = default;
        _stbnImageView = default;

        if (_gpuQueryPool.Handle != 0)
        {
            _device.Vk.DestroyQueryPool(_device.Device, _gpuQueryPool, null);
            _gpuQueryPool = default;
        }

        foreach (var list in _meshesToDispose)
        {
            foreach (var mesh in list)
            {
                var a = (MeshAllocation)mesh;
                if (a.Blas.Handle != 0)
                {
                    _device.KhrAccelerationStructure.DestroyAccelerationStructure(_device.Device, a.Blas, null);
                    a.Blas = default;
                }
                mesh.Dispose();
            }
            list.Clear();
        }

        while (_pendingMeshesToDispose.TryDequeue(out var mesh))
        {
            var a = (MeshAllocation)mesh;
            if (a.Blas.Handle != 0)
            {
                _device.KhrAccelerationStructure.DestroyAccelerationStructure(_device.Device, a.Blas, null);
                a.Blas = default;
            }
            mesh.Dispose();
        }

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            if (_tlasHandles[i].Handle != 0)
            {
                _device.KhrAccelerationStructure.DestroyAccelerationStructure(_device.Device, _tlasHandles[i], null);
                _tlasHandles[i] = default;
            }

            _tlasBuffers[i]?.Dispose();
            _tlasBuffers[i] = null!;

            _tlasScratchBuffers[i]?.Dispose();
            _tlasScratchBuffers[i] = null!;

            _instancesBuffers[i]?.Dispose();
            _instancesBuffers[i] = null!;

            _instanceDataBuffers[i]?.Dispose();
            _instanceDataBuffers[i] = null!;
        }

        if (_descriptorPool.Handle != 0)
        {
            _device.Vk.DestroyDescriptorPool(_device.Device, _descriptorPool, null);
            _descriptorPool = default;
        }

        for (int i = 0; i < _cameraBuffers.Length; i++)
        {
            _cameraBuffers[i]?.Dispose();
            _cameraBuffers[i] = null!;
        }

        _atmospherePipeline?.Dispose();
        _atmospherePipeline = null;

        _meshPool?.Dispose();
        _meshPool = null!;

        _ommManager?.Dispose();
        _ommManager = null;

        DestroyImageHelper(_storageImage, _storageImageMemory, _storageImageView);

        DestroyImageHelper(_noisyColorImage, _noisyColorImageMemory, _noisyColorImageView);
        DestroyImageHelper(_normalImage, _normalImageMemory, _normalImageView);
        DestroyImageHelper(_albedoImage, _albedoImageMemory, _albedoImageView);
        DestroyImageHelper(_specularAlbedoImage, _specularAlbedoImageMemory, _specularAlbedoImageView);
        DestroyImageHelper(_motionVectorsImage, _motionVectorsImageMemory, _motionVectorsImageView);
        DestroyImageHelper(_depthImage, _depthImageMemory, _depthImageView);
        DestroyImageHelper(_colorBeforeTransparencyImage, _colorBeforeTransparencyImageMemory, _colorBeforeTransparencyImageView);
        DestroyImageHelper(_specularMotionVectorsImage, _specularMotionVectorsImageMemory, _specularMotionVectorsImageView);
        DestroyImageHelper(_exposureImage, _exposureImageMemory, _exposureImageView);
        DestroyImageHelper(_biasColorImage, _biasColorImageMemory, _biasColorImageView);
        DestroyImageHelper(_specularHitDistanceImage, _specularHitDistanceImageMemory, _specularHitDistanceImageView);

        for (int i = 0; i < MaxFramesInFlight; i++)
        {
            if (_imageAvailableSemaphores[i].Handle != 0)
            {
                _device.Vk.DestroySemaphore(_device.Device, _imageAvailableSemaphores[i], null);
                _imageAvailableSemaphores[i] = default;
            }
            if (_inFlightFences[i].Handle != 0)
            {
                _device.Vk.DestroyFence(_device.Device, _inFlightFences[i], null);
                _inFlightFences[i] = default;
            }
        }

        foreach (var sem in _renderFinishedSemaphores)
        {
            if (sem.Handle != 0) _device.Vk.DestroySemaphore(_device.Device, sem, null);
        }
        Array.Clear(_renderFinishedSemaphores);

        if (_commandPool.Handle != 0)
        {
            _device.Vk.DestroyCommandPool(_device.Device, _commandPool, null);
            _commandPool = default;
        }

        DestroyWavefrontBuffers();
        _pipeline?.Dispose();
        _pipeline = null;
        _postProcessPipeline?.Dispose();
        _postProcessPipeline = null;

        _device.Dispose();
    }

    private void UpdateJitter()
    {
        if (_useDLSS_RR || _useDLSS_SR)
        {
            var jitter = LowDiscrepancy.HaltonJitter(_slFrameIndex, (uint)_settings.Render.JitterPhases);
            _currentJitterX = jitter.X;
            _currentJitterY = jitter.Y;
        }
        else
        {
            _currentJitterX = 0f;
            _currentJitterY = 0f;
        }
    }

    public void StartFrame()
    {
        if (_currentFrameToken != null) return;

        if (_useDLSS_RR || _useDLSS_SR || _useReflex)
        {
            FrameToken* frameToken = null;
            _slFrameIndex++;
            uint localFrameIndex = _slFrameIndex;
            StreamlineAPI.slGetNewFrameToken(&frameToken, &localFrameIndex);
            _slFrameIndex = localFrameIndex;
            _currentFrameToken = frameToken;
        }

        // В режиме бенчмарка Reflex Sleep пропускается: паузы выравнивания задержки (до ~16 мс) искажают измерение пропускной способности.
        if (_useReflex && _currentFrameToken != null && ReflexAPI.SleepPtr != null && !IsBenchmarkMode)
        {
            ReflexAPI.Sleep(_currentFrameToken);
        }
    }

    /// <inheritdoc/>
    public void RequestHistoryReset()
    {
        _resetHistoryRequested = true;
    }

    public bool GetPredictedCamera(out Matrix4x4 view, out Matrix4x4 proj)
    {
        view = Matrix4x4.Identity;
        proj = Matrix4x4.Identity;
        return false;
    }

    public void SetSimulationStart()
    {
        if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
        {
            PclAPI.SetMarker(PCLMarker.eSimulationStart, _currentFrameToken);
        }
    }

    public void SetSimulationEnd()
    {
        if (_currentFrameToken != null && PclAPI.SetMarkerPtr != null)
        {
            PclAPI.SetMarker(PCLMarker.eSimulationEnd, _currentFrameToken);
        }
    }

}