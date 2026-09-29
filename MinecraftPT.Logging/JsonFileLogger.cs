using System.Globalization;

using Microsoft.Extensions.Logging;

namespace MinecraftPT.Logging;

internal sealed class JsonFileLogger(string category, JsonFileLoggerProvider provider) : ILogger
{
    private const string OriginalFormatKey = "{OriginalFormat}";

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    // Фильтрация по уровню и категориям выполняется правилами LoggerFactory
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;

        var entry = new LogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Level = logLevel,
            Category = category,
            EventId = eventId,
            Thread = System.Threading.Thread.CurrentThread.Name ?? System.Threading.Thread.CurrentThread.ManagedThreadId.ToString(CultureInfo.InvariantCulture),
            Message = formatter(state, exception),
            Exception = exception?.ToString()
        };

        // Свойства снимаются в вызывающем потоке: объекты могут измениться до того, как их запишет фоновый поток
        if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
        {
            int count = values.Count;
            for (int i = 0; i < count; i++)
            {
                var (key, value) = values[i];
                if (key == OriginalFormatKey)
                {
                    entry.Template = value as string;
                    continue;
                }

                entry.Properties ??= new List<KeyValuePair<string, object?>>(count);
                entry.Properties.Add(new(key, SnapshotValue(value)));
            }
        }

        provider.Enqueue(entry);
    }

    private static object? SnapshotValue(object? value) => value switch
    {
        null => null,
        string or bool or char => value,
        byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
        Enum e => e.ToString(),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };
}
