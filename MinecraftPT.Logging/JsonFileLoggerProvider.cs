using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using System.Text.Json;

using Microsoft.Extensions.Logging;

namespace MinecraftPT.Logging;

/// <summary>
/// Пишет логи в формате JSON Lines (один объект на строку) в <c>latest.log</c> с ротацией по запускам.
/// Вызывающий поток только снимает данные записи и ставит их в очередь; на диск пишет отдельный поток.
/// Записи уровня <see cref="JsonFileLoggerOptions.FlushLevel"/> и выше дожидаются записи, чтобы не потеряться при падении.
/// </summary>
[ProviderAlias("JsonFile")]
public sealed class JsonFileLoggerProvider : ILoggerProvider
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        // Кириллица и спецсимволы в сообщениях остаются читаемыми
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false
    };

    private readonly JsonFileLoggerOptions _options;
    private readonly ConcurrentDictionary<string, JsonFileLogger> _loggers = new();
    private readonly BlockingCollection<LogEntry> _queue = new(new ConcurrentQueue<LogEntry>());
    private readonly FileStream _stream;
    private readonly Thread _writerThread;
    private readonly Task _archiveTask;

    // object, а не Lock: нужен Monitor.Wait/PulseAll
    private readonly object _flushLock = new();
    private long _enqueuedSeq;
    private long _writtenSeq;
    private volatile bool _isDisposed;
    private volatile bool _writerFailed;

    public string FilePath { get; }

    public JsonFileLoggerProvider(JsonFileLoggerOptions? options = null)
    {
        _options = options ?? new JsonFileLoggerOptions();

        FilePath = LogFileRotator.PrepareLatest(_options.Directory, DateTime.Now);
        _stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete, bufferSize: 64 * 1024);

        // Сжатие прошлых логов не должно задерживать запуск
        string directory = _options.Directory;
        int maxArchives = _options.MaxArchives;
        string activePath = FilePath;
        _archiveTask = Task.Run(() =>
        {
            try { LogFileRotator.CompressAndPrune(directory, maxArchives, activePath); }
            catch { /* Ротация не должна ронять игру */ }
        });

        _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "LogWriter" };
        _writerThread.Start();
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, static (name, p) => new JsonFileLogger(name, p), this);

    internal void Enqueue(LogEntry entry)
    {
        if (_isDisposed || _writerFailed) return;

        long seq;
        lock (_flushLock)
        {
            seq = ++_enqueuedSeq;
            entry.Sequence = seq;
            try { _queue.Add(entry); }
            catch (InvalidOperationException) { return; } // провайдер уже закрывается
        }

        if (entry.Level >= _options.FlushLevel)
            WaitWritten(seq, _options.FlushTimeout);
    }

    /// <summary>Дожидается записи на диск всего, что было поставлено в очередь до вызова.</summary>
    public bool Flush(TimeSpan timeout)
    {
        long target;
        lock (_flushLock) target = _enqueuedSeq;
        return WaitWritten(target, timeout);
    }

    private bool WaitWritten(long seq, TimeSpan timeout)
    {
        if (Thread.CurrentThread == _writerThread) return false;

        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        lock (_flushLock)
        {
            while (Interlocked.Read(ref _writtenSeq) < seq)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0 || !_writerThread.IsAlive) return false;
                Monitor.Wait(_flushLock, (int)Math.Min(remaining, int.MaxValue));
            }
        }
        return true;
    }

    private void WriterLoop()
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        using var json = new Utf8JsonWriter(buffer, WriterOptions);

        try
        {
            foreach (var first in _queue.GetConsumingEnumerable())
            {
                long lastSeq = WriteEntry(first, json, buffer);

                // Дописываем всё, что накопилось, одной пачкой
                while (_queue.TryTake(out var next))
                    lastSeq = WriteEntry(next, json, buffer);

                _stream.Flush();
                MarkWritten(lastSeq);
            }
        }
        catch (Exception)
        {
            // Диск недоступен: дальше логировать в файл некуда, но ждущие потоки нужно отпустить
            _writerFailed = true;
        }
        finally
        {
            MarkWritten(long.MaxValue);
        }
    }

    private long WriteEntry(LogEntry entry, Utf8JsonWriter json, ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        json.Reset(buffer);
        LogEntryJson.Write(json, entry);
        json.Flush();

        _stream.Write(buffer.WrittenSpan);
        _stream.WriteByte((byte)'\n');
        return entry.Sequence;
    }

    private void MarkWritten(long seq)
    {
        lock (_flushLock)
        {
            Interlocked.Exchange(ref _writtenSeq, seq);
            Monitor.PulseAll(_flushLock);
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        lock (_flushLock) _queue.CompleteAdding();
        _writerThread.Join(TimeSpan.FromSeconds(5));

        try { _stream.Dispose(); }
        catch (IOException) { }

        _archiveTask.Wait(TimeSpan.FromSeconds(5));
    }
}
