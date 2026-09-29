using Microsoft.Extensions.Logging;

namespace MinecraftPT.Logging;

public sealed class JsonFileLoggerOptions
{
    /// <summary>Каталог логов. Текущий запуск пишется в <c>latest.log</c>, прошлые — в сжатые архивы рядом.</summary>
    public string Directory { get; set; } = Path.Combine(AppContext.BaseDirectory, "logs");

    /// <summary>Сколько архивов прошлых запусков хранить помимо <c>latest.log</c>.</summary>
    public int MaxArchives { get; set; } = 5;

    /// <summary>Записи этого уровня и выше синхронно дожидаются записи на диск.</summary>
    public LogLevel FlushLevel { get; set; } = LogLevel.Error;

    /// <summary>Сколько ждать записи на диск для <see cref="FlushLevel"/>, чтобы зависший диск не подвесил игру.</summary>
    public TimeSpan FlushTimeout { get; set; } = TimeSpan.FromSeconds(2);
}
