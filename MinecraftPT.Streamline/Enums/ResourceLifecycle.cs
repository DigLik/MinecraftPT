namespace MinecraftPT.Streamline;

/// <summary>
/// Жизненный цикл тегированного ресурса в Streamline SDK.
/// Соответствует перечислению <c>sl::ResourceLifecycle</c> из заголовочного файла <c>sl_core_types.h</c>.
/// </summary>
/// <remarks>
/// Для интеграции DLSS Super Resolution и Ray Reconstruction используется режим <see cref="eValidUntilPresent"/>,
/// что минимизирует расход VRAM на внутренние копии Streamline.
/// </remarks>
public enum ResourceLifecycle : int
{
    /// <summary>
    /// Ресурс гарантированно неизменен, не уничтожается и не перезаписывается с момента предоставления до завершения вызова Present кадра на экране.
    /// Рекомендуемый режим для оптимальной производительности и минимизации копий в VRAM.
    /// </summary>
    eValidUntilPresent = 1
}
