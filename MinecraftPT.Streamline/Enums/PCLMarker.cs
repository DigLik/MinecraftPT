namespace MinecraftPT.Streamline;

/// <summary>
/// Маркёры стадий конвейера рендеринга и игрового цикла для сбора метрик задержки NVIDIA Reflex и PC Latency (PCL).
/// Соответствует перечислению <c>sl::PCLMarker</c> из заголовочного файла <c>sl_pcl.h</c> NVIDIA Streamline SDK v2.14.16.
/// </summary>
public enum PCLMarker : uint
{
    /// <summary>
    /// Начало этапа симуляции кадра (обработка игровой логики, физики и анимаций).
    /// </summary>
    eSimulationStart = 0,

    /// <summary>
    /// Окончание этапа симуляции кадра.
    /// </summary>
    eSimulationEnd = 1,

    /// <summary>
    /// Начало записи и отправки команд рендеринга текущего кадра на исполнение в командную очередь GPU.
    /// </summary>
    eRenderSubmitStart = 2,

    /// <summary>
    /// Окончание записи и отправки команд рендеринга кадра (вызов очереди завершён).
    /// </summary>
    eRenderSubmitEnd = 3,

    /// <summary>
    /// Начало вызова вывода кадра на экран (Present).
    /// </summary>
    ePresentStart = 4,

    /// <summary>
    /// Окончание вызова вывода кадра на экран (Present завершён).
    /// </summary>
    ePresentEnd = 5
}
