namespace MinecraftPT.Streamline;

/// <summary>
/// Уровни детализации системного логирования Streamline SDK.
/// Соответствует перечислению <c>sl::LogLevel</c> из заголовочного файла <c>sl_core_types.h</c> NVIDIA Streamline SDK.
/// </summary>
public enum StreamlineLogLevel : uint
{
    /// <summary>
    /// Стандартный уровень логирования (ошибки, критические предупреждения и ключевые события).
    /// </summary>
    eDefault = 1
}
