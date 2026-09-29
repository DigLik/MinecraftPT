using System.Globalization;
using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace MinecraftPT.Logging;

internal sealed class LogEntry
{
    public DateTimeOffset Timestamp;
    public LogLevel Level;
    public required string Category;
    public EventId EventId;
    public required string Thread;
    public required string Message;
    public string? Template;
    public List<KeyValuePair<string, object?>>? Properties;
    public string? Exception;
    public long Sequence;
}

internal static class LogEntryJson
{
    public static void Write(Utf8JsonWriter json, LogEntry entry)
    {
        json.WriteStartObject();
        json.WriteString("time", entry.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
        json.WriteString("level", LevelName(entry.Level));
        json.WriteString("thread", entry.Thread);
        json.WriteString("category", entry.Category);
        if (entry.EventId.Id != 0) json.WriteNumber("eventId", entry.EventId.Id);
        if (!string.IsNullOrEmpty(entry.EventId.Name)) json.WriteString("event", entry.EventId.Name);
        json.WriteString("message", entry.Message);
        if (entry.Template != null) json.WriteString("template", entry.Template);

        if (entry.Properties is { Count: > 0 } props)
        {
            json.WriteStartObject("properties");
            foreach (var (key, value) in props)
            {
                json.WritePropertyName(key);
                WriteValue(json, value);
            }
            json.WriteEndObject();
        }

        if (entry.Exception != null) json.WriteString("exception", entry.Exception);
        json.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null: json.WriteNullValue(); break;
            case string s: json.WriteStringValue(s); break;
            case bool b: json.WriteBooleanValue(b); break;
            case char c: json.WriteStringValue(c.ToString()); break;
            case byte v: json.WriteNumberValue(v); break;
            case sbyte v: json.WriteNumberValue(v); break;
            case short v: json.WriteNumberValue(v); break;
            case ushort v: json.WriteNumberValue(v); break;
            case int v: json.WriteNumberValue(v); break;
            case uint v: json.WriteNumberValue(v); break;
            case long v: json.WriteNumberValue(v); break;
            case ulong v: json.WriteNumberValue(v); break;
            case decimal v: json.WriteNumberValue(v); break;
            // NaN/Infinity в JSON недопустимы — пишем строкой
            case float v when float.IsFinite(v): json.WriteNumberValue(v); break;
            case double v when double.IsFinite(v): json.WriteNumberValue(v); break;
            case IFormattable f: json.WriteStringValue(f.ToString(null, CultureInfo.InvariantCulture)); break;
            default: json.WriteStringValue(value.ToString()); break;
        }
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Information",
        LogLevel.Warning => "Warning",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Critical",
        _ => "None"
    };
}
