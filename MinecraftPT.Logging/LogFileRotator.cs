using System.Globalization;
using System.IO.Compression;

namespace MinecraftPT.Logging;

/// <summary>
/// Ротация логов по запускам, как в Minecraft: текущий запуск пишет в <c>latest.log</c>,
/// предыдущий <c>latest.log</c> переименовывается по времени последней записи и сжимается в <c>*.log.zst</c>,
/// хранятся только <see cref="JsonFileLoggerOptions.MaxArchives"/> самых новых архивов.
/// </summary>
public static class LogFileRotator
{
    public const string LatestFileName = "latest.log";
    public const string LogExtension = ".log";
    public const string ArchiveExtension = ".log.zst";
    private const string TempExtension = ".tmp";
    private const string TimestampFormat = "yyyy-MM-dd_HH-mm-ss";

    /// <summary>
    /// Убирает прошлый <c>latest.log</c> в архив и возвращает путь, куда писать текущий запуск.
    /// Если <c>latest.log</c> занят другим запущенным экземпляром, текущий запуск пишет в отдельный файл с меткой времени.
    /// </summary>
    public static string PrepareLatest(string directory, DateTime now)
    {
        Directory.CreateDirectory(directory);
        string latestPath = Path.Combine(directory, LatestFileName);

        if (!File.Exists(latestPath))
            return latestPath;

        try
        {
            string archivePath = GetUniquePath(directory, File.GetLastWriteTime(latestPath).ToString(TimestampFormat, CultureInfo.InvariantCulture), LogExtension);
            File.Move(latestPath, archivePath);
            return latestPath;
        }
        catch (IOException)
        {
            // latest.log открыт другим экземпляром игры — не мешаем ему
            return GetUniquePath(directory, now.ToString(TimestampFormat, CultureInfo.InvariantCulture), LogExtension);
        }
        catch (UnauthorizedAccessException)
        {
            return GetUniquePath(directory, now.ToString(TimestampFormat, CultureInfo.InvariantCulture), LogExtension);
        }
    }

    /// <summary>
    /// Сжимает несжатые архивы, удаляет брошенные временные файлы и оставляет <paramref name="maxArchives"/> самых новых архивов.
    /// Файлы, занятые другим процессом (включая <paramref name="activeLogPath"/>), пропускаются.
    /// </summary>
    public static void CompressAndPrune(string directory, int maxArchives, string? activeLogPath = null)
    {
        if (!Directory.Exists(directory))
            return;

        string latestPath = Path.GetFullPath(Path.Combine(directory, LatestFileName));
        string? activePath = activeLogPath != null ? Path.GetFullPath(activeLogPath) : null;

        foreach (var tmp in Directory.EnumerateFiles(directory, "*" + ArchiveExtension + TempExtension))
            TryDelete(tmp);

        foreach (var log in Directory.EnumerateFiles(directory, "*" + LogExtension).ToArray())
        {
            string full = Path.GetFullPath(log);
            if (PathEquals(full, latestPath) || (activePath != null && PathEquals(full, activePath)))
                continue;

            TryCompress(full);
        }

        // Имена — метки времени фиксированного формата, поэтому порядок имён совпадает с хронологическим
        var archives = Directory.EnumerateFiles(directory, "*" + ArchiveExtension)
            .OrderByDescending(p => GetStem(p), StringComparer.Ordinal)
            .ToArray();

        for (int i = Math.Max(0, maxArchives); i < archives.Length; i++)
            TryDelete(archives[i]);
    }

    private static void TryCompress(string logPath)
    {
        string directory = Path.GetDirectoryName(logPath)!;
        string stem = GetStem(logPath);
        string archivePath = Path.Combine(directory, stem + ArchiveExtension);
        for (int i = 1; File.Exists(archivePath); i++)
            archivePath = Path.Combine(directory, $"{stem}-{i}{ArchiveExtension}");

        string tmpPath = archivePath + TempExtension;
        try
        {
            using (var input = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zstd = new ZstandardStream(output, new ZstandardCompressionOptions { Quality = 9 }, leaveOpen: false))
            {
                input.CopyTo(zstd);
            }

            File.SetLastWriteTimeUtc(tmpPath, File.GetLastWriteTimeUtc(logPath));
            File.Move(tmpPath, archivePath);
            File.Delete(logPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл занят (например, другим экземпляром игры) — попробуем при следующем запуске
            TryDelete(tmpPath);
        }
    }

    private static string GetStem(string path)
    {
        string name = Path.GetFileName(path);
        if (name.EndsWith(ArchiveExtension, StringComparison.OrdinalIgnoreCase)) return name[..^ArchiveExtension.Length];
        if (name.EndsWith(LogExtension, StringComparison.OrdinalIgnoreCase)) return name[..^LogExtension.Length];
        return name;
    }

    private static string GetUniquePath(string directory, string stem, string extension)
    {
        // Коллизия имён возможна при нескольких запусках в одну секунду: и с .log, и с .log.zst
        for (int i = 0; ; i++)
        {
            string candidate = i == 0 ? stem : $"{stem}-{i}";
            if (!File.Exists(Path.Combine(directory, candidate + LogExtension)) &&
                !File.Exists(Path.Combine(directory, candidate + ArchiveExtension)))
                return Path.Combine(directory, candidate + extension);
        }
    }

    private static bool PathEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
