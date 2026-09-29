using Microsoft.Extensions.Logging;

namespace MinecraftPT.Engine.Configuration;

/// <summary>
/// Настройки игры из <c>settings.json</c>. Читаются один раз при запуске; значения по умолчанию
/// совпадают с тем, что раньше было зашито в код.
/// </summary>
public sealed class EngineSettings
{
    public WindowSettings Window { get; set; } = new();
    public DisplaySettings Display { get; set; } = new();
    public RenderSettings Render { get; set; } = new();
    public ExposureSettings Exposure { get; set; } = new();
    public AtmosphereSettings Atmosphere { get; set; } = new();
    public CloudSettings Clouds { get; set; } = new();
    public WaterSettings Water { get; set; } = new();
    public WorldSettings World { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();
    public DebugSettings Debug { get; set; } = new();
    public BenchmarkSettings Benchmark { get; set; } = new();
}

public sealed class WindowSettings
{
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 720;
    /// <summary>Полноэкранный режим на основном мониторе в его текущем разрешении.</summary>
    public bool Fullscreen { get; set; }
}

public enum VSyncMode
{
    /// <summary>Без синхронизации (Immediate, иначе Mailbox, иначе FIFO).</summary>
    Off,
    /// <summary>Тройная буферизация без разрывов (Mailbox, иначе FIFO).</summary>
    Mailbox,
    /// <summary>Классический VSync (FIFO).</summary>
    On
}

public enum HdrMode
{
    /// <summary>HDR, если он включён в Windows и поддерживается поверхностью.</summary>
    Auto,
    Off
}

public sealed class DisplaySettings
{
    public VSyncMode VSync { get; set; } = VSyncMode.Off;
    public HdrMode Hdr { get; set; } = HdrMode.Auto;
    /// <summary>Яркость диффузного белого в HDR, нит.</summary>
    public float PaperWhiteNits { get; set; } = 240.0f;
    /// <summary>Пиковая яркость дисплея в HDR, нит; 0 — взять из EDID/DXGI.</summary>
    public float MaxLuminanceNits { get; set; }
}

public enum DlssQuality
{
    UltraPerformance,
    Performance,
    Balanced,
    Quality,
    UltraQuality,
    Dlaa
}

public sealed class DlssSettings
{
    /// <summary>DLSS Ray Reconstruction (шумоподавление + апскейл). Имеет приоритет над Super Resolution.</summary>
    public bool RayReconstruction { get; set; } = true;
    public DlssQuality RayReconstructionQuality { get; set; } = DlssQuality.Balanced;
    /// <summary>Буква пресета модели (например, "F") или "Default".</summary>
    public string RayReconstructionPreset { get; set; } = "F";

    /// <summary>DLSS Super Resolution — используется, если Ray Reconstruction выключен или не поддерживается.</summary>
    public bool SuperResolution { get; set; } = true;
    public DlssQuality SuperResolutionQuality { get; set; } = DlssQuality.Performance;
    public string SuperResolutionPreset { get; set; } = "M";

    public bool Reflex { get; set; } = true;
}

public sealed class RenderSettings
{
    public const int MaxSamplesPerPixel = 16;
    public const int MaxBouncesLimit = 8;

    /// <summary>Число непрямых путей на пиксель за кадр (первичный луч общий).</summary>
    public int SamplesPerPixel { get; set; } = 4;
    /// <summary>Число отскоков непрямого освещения.</summary>
    public int MaxBounces { get; set; } = 2;
    /// <summary>Вертикальный угол обзора, градусы.</summary>
    public float FieldOfViewDegrees { get; set; } = 72.0f;
    public float NearPlane { get; set; } = 0.1f;
    public float FarPlane { get; set; } = 3000.0f;
    /// <summary>Число фаз последовательности Halton для субпиксельного джиттера DLSS.</summary>
    public int JitterPhases { get; set; } = 32;
    public DlssSettings Dlss { get; set; } = new();

    public float FieldOfViewRadians => FieldOfViewDegrees * (MathF.PI / 180.0f);
}

public sealed class ExposureRange
{
    public float MinExposure { get; set; }
    public float MaxExposure { get; set; }
    public float TargetLuminance { get; set; }
}

public sealed class ExposureSettings
{
    public ExposureRange Sdr { get; set; } = new() { MinExposure = 0.12f, MaxExposure = 3.0f, TargetLuminance = 0.16f };
    public ExposureRange Hdr { get; set; } = new() { MinExposure = 0.45f, MaxExposure = 4.5f, TargetLuminance = 0.65f };
    /// <summary>Скорость адаптации к более яркой сцене.</summary>
    public float AdaptSpeedUp { get; set; } = 2.5f;
    /// <summary>Скорость адаптации к более тёмной сцене.</summary>
    public float AdaptSpeedDown { get; set; } = 1.0f;
}

public sealed class AtmosphereSettings
{
    public bool DayCycleEnabled { get; set; } = true;
    public float DayLengthSeconds { get; set; } = 1200.0f;
    /// <summary>Начальное время суток: 0.0 — рассвет, 0.25 — полдень, 0.5 — закат, 0.75 — полночь.</summary>
    public float InitialTimeOfDay { get; set; } = 0.25f;
    public bool Paused { get; set; } = false;
    public float SunAzimuthDegrees { get; set; } = 32.0f;
    public float SunMaxElevationDegrees { get; set; } = 70.0f;
    public bool AerialPerspectiveEnabled { get; set; } = true;
    public float AerialPerspectiveMaxDistance { get; set; } = 2048.0f;
    public float AltitudeScale { get; set; } = 10.0f;
}

public sealed class CloudSettings
{
    public bool Enabled { get; set; } = true;
    public float BaseAltitude { get; set; } = 192.0f;
    public float Thickness { get; set; } = 4.0f;
    public float CellSize { get; set; } = 12.0f;
    public float Speed { get; set; } = 1.5f;
    public float Coverage { get; set; } = 0.56f;
    public float MaxDistance { get; set; } = 1600.0f;
    public bool CastShadows { get; set; } = true;
    public bool SecondaryRays { get; set; } = true;
}

public sealed class WaterSettings
{
    public bool RippleEnabled { get; set; } = true;
    public float RippleStrength { get; set; } = 0.08f;
    public float RippleSpeed { get; set; } = 1.0f;
    public float FadeStart { get; set; } = 40.0f;
    public float FadeEnd { get; set; } = 180.0f;
}

public sealed class WorldSettings
{
    public string Name { get; set; } = "World1";
    /// <summary>Радиус прорисовки в чанках.</summary>
    public int RenderDistance { get; set; } = 128;
    /// <summary>Потоки генерации чанков; 0 — 15% ядер.</summary>
    public int GenerationThreads { get; set; }
    /// <summary>Потоки построения мешей; 0 — 35% ядер.</summary>
    public int MeshingThreads { get; set; }
}

public sealed class LoggingSettings
{
    /// <summary>Минимальный уровень для latest.log; null — Debug в Debug-сборке, Information в Release.</summary>
    public LogLevel? FileLevel { get; set; }
    /// <summary>Минимальный уровень для консоли; null — Debug в Debug-сборке, Warning в Release.</summary>
    public LogLevel? ConsoleLevel { get; set; }
}

public sealed class DebugSettings
{
    /// <summary>Метки проходов для Nsight и CPU/GPU-профиль кадра (cpu_phases.txt, gpu_passes.txt).</summary>
    public bool Profile { get; set; }
}

public sealed class BenchmarkSettings
{
    /// <summary>Скрытое окно, детерминированная траектория полёта и автоматический выход.</summary>
    public bool Enabled { get; set; }
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public double WarmupSeconds { get; set; } = 15.0;
    public int Frames { get; set; } = 1800;
    public float Speed { get; set; } = 30.0f;
    public float Altitude { get; set; } = 130.0f;
    public string OutputPath { get; set; } = "bench_result.txt";
    /// <summary>Оставить Reflex Sleep: по умолчанию в бенчмарке он выключен, чтобы паузы не искажали замер.</summary>
    public bool KeepReflexSleep { get; set; }
}
