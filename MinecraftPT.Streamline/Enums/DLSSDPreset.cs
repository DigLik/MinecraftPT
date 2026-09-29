namespace MinecraftPT.Streamline;

/// <summary>
/// Пресеты нейросетевых моделей для технологии NVIDIA DLSS-D (Ray Reconstruction / Реконструкция лучей).
/// Соответствует перечислению <c>sl::DLSSDPreset</c> из заголовочного файла <c>sl_dlss_d.h</c> NVIDIA Streamline SDK.
/// </summary>
/// <remarks>
/// <b>Важно:</b> Не путать с <see cref="DLSSPreset"/> для DLSS Super Resolution (SR).
/// В технологии Ray Reconstruction (SL v2.14.16) актуальны три модели Transformer:
/// <list type="bullet">
///   <item><description><see cref="ePresetD"/> — 1-е поколение модели Transformer (дебют в DLSS 3.5).</description></item>
///   <item><description><see cref="ePresetE"/> — промежуточная модель Transformer 1-го поколения с поддержкой направляющей DoF.</description></item>
///   <item><description><see cref="ePresetF"/> — новейшая модель Transformer 2-го поколения, устанавливаемая по умолчанию в DLSS 4.5 / SL 2.14+.</description></item>
/// </list>
/// Остальные пресеты (<see cref="ePresetG"/>–<see cref="ePresetO"/>, включая <see cref="ePresetM"/>) в DLSS-D являются зарезервированными
/// слотами, которые откатываются к дефолтной модели (<c>Reverts to default</c>). Популярный в комьюнити
/// «Preset M» относится исключительно к апскейлеру DLSS SR (<see cref="DLSSPreset.ePresetM"/>) для режима Performance.
/// </remarks>
public enum DLSSDPreset : uint
{
    /// <summary>
    /// Дефолтное поведение модели (может обновляться через драйвер или профиль OTA).
    /// </summary>
    eDefault = 0,

    /// <summary>
    /// Первое поколение Ray Reconstruction (Gen 1). Базовая модель Transformer, дебютировавшая в DLSS 3.5.
    /// </summary>
    ePresetD = 4,

    /// <summary>
    /// Промежуточная модель Transformer 1-го поколения с поддержкой направляющей глубины резкости (DoF guide).
    /// </summary>
    ePresetE = 5,

    /// <summary>
    /// Новейшее поколение Ray Reconstruction (Gen 2 Transformer). Модель по умолчанию в DLSS 4.5 / Streamline 2.14+
    /// (<c>Latest and default transformer model</c>).
    /// </summary>
    ePresetF = 6,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetG = 7,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetH = 8,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetI = 9,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetJ = 10,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetK = 11,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>).
    /// </summary>
    ePresetL = 12,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>). Не рекомендуется к использованию.
    /// В отличие от DLSS SR, в Ray Reconstruction пресет M не является моделью второго поколения.
    /// </summary>
    ePresetM = 13,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>). Не рекомендуется к использованию.
    /// </summary>
    ePresetN = 14,

    /// <summary>
    /// Зарезервировано. Откатывается к дефолтной модели (<see cref="eDefault"/>). Не рекомендуется к использованию.
    /// </summary>
    ePresetO = 15
}
