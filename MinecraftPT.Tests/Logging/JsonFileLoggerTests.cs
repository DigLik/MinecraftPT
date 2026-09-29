using System.IO.Compression;
using System.Text.Json;

using Microsoft.Extensions.Logging;

using MinecraftPT.Logging;

using Xunit;

namespace MinecraftPT.Tests.Logging;

public sealed class JsonFileLoggerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mpt-log-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private JsonFileLoggerProvider CreateProvider(int maxArchives = 5) => new(new JsonFileLoggerOptions { Directory = _dir, MaxArchives = maxArchives });

    private static string ReadAllShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Decompress(string zstPath)
    {
        using var input = File.OpenRead(zstPath);
        using var zstd = new ZstandardStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(zstd);
        return reader.ReadToEnd();
    }

    [Fact]
    public void WritesOneJsonObjectPerLine_WithStructuredProperties()
    {
        using (var provider = CreateProvider())
        {
            var logger = provider.CreateLogger("Test.Category");
            logger.LogWarning("Chunk {X} failed: {Reason}", 42, "битые данные");
            logger.LogInformation("Value {Pi}", 3.5);
            Assert.True(provider.Flush(TimeSpan.FromSeconds(5)));
        }

        var lines = File.ReadAllLines(Path.Combine(_dir, LogFileRotator.LatestFileName));
        Assert.Equal(2, lines.Length);

        using var first = JsonDocument.Parse(lines[0]);
        var root = first.RootElement;
        Assert.Equal("Warning", root.GetProperty("level").GetString());
        Assert.Equal("Test.Category", root.GetProperty("category").GetString());
        Assert.Equal("Chunk 42 failed: битые данные", root.GetProperty("message").GetString());
        Assert.Equal("Chunk {X} failed: {Reason}", root.GetProperty("template").GetString());
        Assert.Equal(42, root.GetProperty("properties").GetProperty("X").GetInt32());
        Assert.Equal("битые данные", root.GetProperty("properties").GetProperty("Reason").GetString());
        // Кириллица пишется как есть, а не \uXXXX
        Assert.Contains("битые данные", lines[0]);

        using var second = JsonDocument.Parse(lines[1]);
        Assert.Equal(3.5, second.RootElement.GetProperty("properties").GetProperty("Pi").GetDouble());
    }

    [Fact]
    public void ErrorIsOnDisk_ImmediatelyAfterLogCall()
    {
        using var provider = CreateProvider();
        var logger = provider.CreateLogger("Test");

        logger.LogError(new InvalidOperationException("boom"), "Something broke");

        // Без Flush: Error-записи синхронно дожидаются записи
        string content = ReadAllShared(provider.FilePath);
        using var doc = JsonDocument.Parse(content.Trim());
        Assert.Contains("InvalidOperationException: boom", doc.RootElement.GetProperty("exception").GetString());
    }

    [Fact]
    public void ConcurrentWriters_ProduceValidLines()
    {
        using (var provider = CreateProvider())
        {
            var logger = provider.CreateLogger("Test");
            Parallel.For(0, 8, t =>
            {
                for (int i = 0; i < 500; i++)
                    logger.LogInformation("Thread {T} message {I}", t, i);
            });
            Assert.True(provider.Flush(TimeSpan.FromSeconds(10)));
        }

        var lines = File.ReadAllLines(Path.Combine(_dir, LogFileRotator.LatestFileName));
        Assert.Equal(8 * 500, lines.Length);
        foreach (var line in lines)
            using (JsonDocument.Parse(line)) { }
    }

    [Fact]
    public void PreviousLatest_IsArchivedAndCompressed()
    {
        using (var provider = CreateProvider())
            provider.CreateLogger("Run1").LogInformation("first run");

        using (var provider = CreateProvider())
            provider.CreateLogger("Run2").LogInformation("second run");

        Assert.Contains("second run", File.ReadAllText(Path.Combine(_dir, LogFileRotator.LatestFileName)));

        var archives = Directory.GetFiles(_dir, "*" + LogFileRotator.ArchiveExtension);
        Assert.Single(archives);
        Assert.Contains("first run", Decompress(archives[0]));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(Directory.GetFiles(_dir, "*" + LogFileRotator.LogExtension));
    }

    [Fact]
    public void KeepsOnlyNewestArchives()
    {
        Directory.CreateDirectory(_dir);
        for (int i = 0; i < 8; i++)
            File.WriteAllText(Path.Combine(_dir, $"2026-01-0{i + 1}_00-00-00.log"), $"run {i}");

        LogFileRotator.CompressAndPrune(_dir, maxArchives: 5);

        var names = Directory.GetFiles(_dir).Select(p => Path.GetFileName(p)!).Order().ToArray();
        Assert.Equal(
        [
            "2026-01-04_00-00-00.log.zst",
            "2026-01-05_00-00-00.log.zst",
            "2026-01-06_00-00-00.log.zst",
            "2026-01-07_00-00-00.log.zst",
            "2026-01-08_00-00-00.log.zst"
        ], names);
        Assert.Equal("run 7", Decompress(Path.Combine(_dir, "2026-01-08_00-00-00.log.zst")));
    }

    [Fact]
    public void LockedLatest_FallsBackToSeparateFile()
    {
        Directory.CreateDirectory(_dir);
        string latest = Path.Combine(_dir, LogFileRotator.LatestFileName);

        // Другой экземпляр игры держит latest.log открытым
        using var otherInstance = new FileStream(latest, FileMode.Create, FileAccess.Write, FileShare.Read);

        using var provider = CreateProvider();
        Assert.NotEqual(Path.GetFullPath(latest), Path.GetFullPath(provider.FilePath));
        provider.CreateLogger("Test").LogError("written to fallback file");
        Assert.Contains("written to fallback file", ReadAllShared(provider.FilePath));
    }
}
