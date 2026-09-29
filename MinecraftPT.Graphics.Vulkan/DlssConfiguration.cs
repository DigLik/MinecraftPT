using MinecraftPT.Engine.Configuration;
using MinecraftPT.Streamline;

namespace MinecraftPT.Graphics.Vulkan;

/// <summary>
/// Единая точка конфигурации для технологий NVIDIA DLSS Super Resolution (SR) и DLSS Ray Reconstruction (RR).
/// Изменение параметров в этом классе централизованно управляет поведением DLSS на всех этапах графического пайплайна
/// (инициализация Streamline, пересоздание swapchain при изменении размера окна, покадровый рендеринг).
/// </summary>
public static class DlssConfiguration
{
    /// <summary>
    /// Режим работы масштабирования DLSS Super Resolution (SR).
    /// <para>
    /// По умолчанию: <see cref="DLSSMode.eMaxPerformance"/> — режим производительности (баланс скорости и детализации с пресетом M).
    /// </para>
    /// </summary>
    public static DLSSMode SrMode { get; set; } = DLSSMode.eMaxPerformance;

    /// <summary>
    /// Пресет нейросетевой модели для DLSS Super Resolution (SR).
    /// <para>
    /// По умолчанию: <see cref="DLSSPreset.ePresetM"/> — модель Transformer 2-го поколения (DLSS 4.5),
    /// оптимизированная NVIDIA специально для режима Performance.
    /// </para>
    /// Для режимов DLAA, Quality и Balanced рекомендуется <see cref="DLSSPreset.ePresetK"/>; для UltraPerformance — <see cref="DLSSPreset.ePresetL"/>.
    /// </summary>
    public static DLSSPreset SrPreset { get; set; } = DLSSPreset.ePresetM;

    /// <summary>
    /// Режим работы реконструктора лучей DLSS Ray Reconstruction (RR).
    /// <para>
    /// По умолчанию: <see cref="DLSSMode.eBalanced"/> — компромисс между качеством и скоростью; RR сохраняет чёткость
    /// (при белом шуме сэмплирования). Задаётся в settings.json (Render.Dlss.RayReconstructionQuality).
    /// </para>
    /// </summary>
    public static DLSSMode RrMode { get; set; } = DLSSMode.eBalanced;

    /// <summary>
    /// Пресет нейросетевой модели для DLSS Ray Reconstruction (RR).
    /// <para>
    /// По умолчанию: <see cref="DLSSDPreset.ePresetF"/> — модель Transformer 2-го поколения (по умолчанию в DLSS 4.5 / SL 2.14+).
    /// </para>
    /// </summary>
    public static DLSSDPreset RrPreset { get; set; } = DLSSDPreset.ePresetF;

    /// <summary>
    /// Режим упаковки буферов нормалей и шероховатости для DLSS Ray Reconstruction.
    /// <para>
    /// По умолчанию: <see cref="DLSSDNormalRoughnessMode.ePacked"/> (упакованный формат normal.xyz + roughness в alpha).
    /// </para>
    /// </summary>
    public static DLSSDNormalRoughnessMode RrNormalRoughnessMode { get; set; } = DLSSDNormalRoughnessMode.ePacked;

    /// <summary>Переносит настройки DLSS из settings.json; неизвестный пресет заменяется пресетом по умолчанию.</summary>
    public static void Apply(DlssSettings settings)
    {
        SrMode = ToMode(settings.SuperResolutionQuality);
        SrPreset = ParsePreset(settings.SuperResolutionPreset, DLSSPreset.eDefault);
        RrMode = ToMode(settings.RayReconstructionQuality);
        RrPreset = ParsePreset(settings.RayReconstructionPreset, DLSSDPreset.eDefault);
    }

    public static DLSSMode ToMode(DlssQuality quality) => quality switch
    {
        DlssQuality.UltraPerformance => DLSSMode.eUltraPerformance,
        DlssQuality.Performance => DLSSMode.eMaxPerformance,
        DlssQuality.Balanced => DLSSMode.eBalanced,
        DlssQuality.Quality => DLSSMode.eMaxQuality,
        DlssQuality.UltraQuality => DLSSMode.eUltraQuality,
        _ => DLSSMode.eDLAA
    };

    private static T ParsePreset<T>(string letter, T fallback) where T : struct, Enum
    {
        if (letter.Equals("Default", StringComparison.OrdinalIgnoreCase)) return fallback;
        return Enum.TryParse<T>("ePreset" + letter, ignoreCase: false, out var preset) ? preset : fallback;
    }
}
