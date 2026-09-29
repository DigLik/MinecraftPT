namespace MinecraftPT.Streamline;

/// <summary>
/// Уникальные идентификаторы технологий и плагинов, поддерживаемых фреймворком NVIDIA Streamline SDK.
/// Соответствует константам <c>sl::Feature</c> (<c>kFeature*</c>) из заголовочного файла <c>sl_core_types.h</c>.
/// </summary>
public enum Feature : uint
{
    /// <summary>
    /// Технология масштабирования изображения Deep Learning Super Sampling (DLSS Super Resolution).
    /// </summary>
    kFeatureDLSS = 0,

    /// <summary>
    /// Технология минимизации системных задержек ввода NVIDIA Reflex (Low Latency).
    /// </summary>
    kFeatureReflex = 3,

    /// <summary>
    /// Инструментарий мониторинга и профилирования задержек ПК (PC Latency / PCL).
    /// </summary>
    kFeaturePCL = 4,

    /// <summary>
    /// Нейросетевая реконструкция лучей для трассировки пути/лучей DLSS Ray Reconstruction (DLSS-RR / DLSS 3.5+).
    /// </summary>
    kFeatureDLSS_RR = 1001
}
