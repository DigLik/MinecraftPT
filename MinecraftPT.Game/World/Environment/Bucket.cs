using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Game.World.Serialization;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Environment;

public readonly record struct PooledChunkData(byte[] Buffer, int Length);

public enum BucketAccessResult
{
    Ok,
    NotFound,
    Evicted
}

/// <summary>
/// Потокобезопасность: все данные защищены _dataLock, файловые операции — _ioLock (порядок захвата: _ioLock → _dataLock).
/// Бакет создаётся незагруженным; загрузка выполняется лениво в EnsureLoaded вне глобальной блокировки WorldStorage.
/// После Evict бакет больше не принимает запросы (возвращает Evicted), вызывающий должен повторно получить бакет.
/// </summary>
public class Bucket
{
    private const uint ZstdMagicNumber = 0xFD2FB528;

    private readonly string _filePath;
    private readonly ILogger<Bucket> _logger;
    private readonly string _legacyFilePath;
    private readonly Lock _ioLock = new();
    private readonly Lock _dataLock = new();
    private readonly ManualResetEventSlim _evictionCompleted = new(false);

    private readonly Dictionary<Vector3Int, PooledChunkData> _chunkData = [];

    // Предыдущий экземпляр бакета той же позиции, который ещё сохраняется при вытеснении.
    private Bucket? _predecessor;
    private volatile bool _isLoaded;
    private volatile bool _isEvicted;
    private bool _saveBlocked;
    private long _version;
    private long _savedVersion;

    public bool IsDirty
    {
        get
        {
            lock (_dataLock) return _version != _savedVersion;
        }
    }

    public long LastAccessTick;

    public Bucket(string directory, Vector3Int bucketPos, Bucket? predecessor = null, ILogger<Bucket>? logger = null)
    {
        _logger = logger ?? NullLogger<Bucket>.Instance;
        _filePath = Path.Combine(directory, $"bucket.{bucketPos.X}.{bucketPos.Y}.{bucketPos.Z}.zbin");
        _legacyFilePath = Path.Combine(directory, $"bucket.{bucketPos.X}.{bucketPos.Y}.{bucketPos.Z}.bin");
        _predecessor = predecessor;
    }

    public void EnsureLoaded()
    {
        if (_isLoaded) return;
        lock (_ioLock)
        {
            if (_isLoaded) return;

            _predecessor?._evictionCompleted.Wait();
            _predecessor = null;

            Load();
            _isLoaded = true;
        }
    }

    private void Load()
    {
        string? targetPath = null;
        if (File.Exists(_filePath)) targetPath = _filePath;
        else if (File.Exists(_legacyFilePath)) targetPath = _legacyFilePath;

        if (targetPath == null) return;

        try
        {
            byte[] fileBytes = File.ReadAllBytes(targetPath);
            if (fileBytes.Length < 4)
                throw new InvalidDataException($"File too short ({fileBytes.Length} bytes)");

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes.AsSpan(0, 4));
            byte[] payload = fileBytes;
            if (magic == ZstdMagicNumber)
            {
                using var compressedStream = new MemoryStream(fileBytes, writable: false);
                using var zstd = new ZstandardStream(compressedStream, CompressionMode.Decompress);
                using var decompressedStream = new MemoryStream();
                zstd.CopyTo(decompressedStream);
                payload = decompressedStream.ToArray();
            }

            using var reader = new BinaryReader(new MemoryStream(payload));
            int chunkCount = reader.ReadInt32();
            if (chunkCount < 0)
                throw new InvalidDataException($"Negative chunk count {chunkCount}");

            lock (_dataLock)
            {
                for (int i = 0; i < chunkCount; i++)
                {
                    int x = reader.ReadInt32();
                    int y = reader.ReadInt32();
                    int z = reader.ReadInt32();

                    int dataLength = reader.ReadInt32();
                    if (dataLength < 0 || dataLength > payload.Length - reader.BaseStream.Position)
                        throw new InvalidDataException($"Invalid chunk data length {dataLength} at entry {i}");

                    byte[] buffer = ArrayPool<byte>.Shared.Rent(dataLength);
                    reader.BaseStream.ReadExactly(buffer, 0, dataLength);

                    var key = new Vector3Int(x, y, z);
                    if (_chunkData.Remove(key, out var duplicate))
                        ArrayPool<byte>.Shared.Return(duplicate.Buffer);
                    _chunkData[key] = new PooledChunkData(buffer, dataLength);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading bucket {Path}", targetPath);

            // Частично прочитанные данные отбрасываются, а повреждённый файл переносится в .corrupt,
            // чтобы последующий Save не затёр его без возможности восстановления.
            lock (_dataLock) FreeData();
            try
            {
                File.Move(targetPath, targetPath + ".corrupt", overwrite: true);
            }
            catch (Exception moveEx)
            {
                _logger.LogError(moveEx, "Failed to back up corrupted bucket {Path}, saving disabled", targetPath);
                _saveBlocked = true;
            }
        }
    }

    public void Save()
    {
        if (!_isLoaded || _isEvicted) return;
        lock (_ioLock)
        {
            if (!_isEvicted) SaveLocked();
        }
    }

    private bool SaveLocked()
    {
        if (_saveBlocked) return false;

        string tempPath = _filePath + ".tmp";
        try
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            long version;

            lock (_dataLock)
            {
                if (_version == _savedVersion) return true;
                version = _version;

                writer.Write(_chunkData.Count);
                foreach (var kvp in _chunkData)
                {
                    writer.Write(kvp.Key.X);
                    writer.Write(kvp.Key.Y);
                    writer.Write(kvp.Key.Z);

                    writer.Write(kvp.Value.Length);
                    writer.Write(kvp.Value.Buffer, 0, kvp.Value.Length);
                }
            }

            ReadOnlySpan<byte> uncompressedSpan = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            int maxCompressedLen = checked((int)ZstandardEncoder.GetMaxCompressedLength(uncompressedSpan.Length));
            byte[] compressedBuffer = ArrayPool<byte>.Shared.Rent(maxCompressedLen);
            try
            {
                if (!ZstandardEncoder.TryCompress(uncompressedSpan, compressedBuffer, out int compressedLen, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2))
                    throw new InvalidDataException($"Failed to compress bucket {_filePath}");

                using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
                fs.Write(compressedBuffer, 0, compressedLen);
                fs.Flush(flushToDisk: true);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(compressedBuffer);
            }
            File.Move(tempPath, _filePath, overwrite: true);

            lock (_dataLock)
            {
                if (version > _savedVersion) _savedVersion = version;
            }

            if (File.Exists(_legacyFilePath))
            {
                try
                {
                    File.Delete(_legacyFilePath);
                }
                catch
                {
                    // Игнорируем ошибку удаления устаревшего файла при блокировке
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving bucket {Path}", _filePath);
            try { File.Delete(tempPath); } catch { }
            return false;
        }
    }

    /// <summary>
    /// Десериализует чанк под блокировкой данных, чтобы буфер из пула не мог быть возвращён во время чтения.
    /// </summary>
    public BucketAccessResult TryReadChunk(Vector3Int localChunkPos, ref ChunkSection chunk)
    {
        lock (_dataLock)
        {
            if (_isEvicted) return BucketAccessResult.Evicted;
            if (!_chunkData.TryGetValue(localChunkPos, out var data) || data.Length == 0)
                return BucketAccessResult.NotFound;

            if (!ChunkSerializer.TryDeserialize(new ReadOnlySpan<byte>(data.Buffer, 0, data.Length), ref chunk, out string? error))
            {
                _logger.LogWarning("Corrupt chunk {Chunk} in bucket {Path}: {Error}", localChunkPos, _filePath, error);
                return BucketAccessResult.NotFound;
            }
            return BucketAccessResult.Ok;
        }
    }

    public BucketAccessResult SetChunkData(Vector3Int localChunkPos, PooledChunkData data)
    {
        lock (_dataLock)
        {
            if (_isEvicted) return BucketAccessResult.Evicted;

            if (_chunkData.TryGetValue(localChunkPos, out var oldData))
                ArrayPool<byte>.Shared.Return(oldData.Buffer);

            _chunkData[localChunkPos] = data;
            _version++;
            return BucketAccessResult.Ok;
        }
    }

    /// <summary>
    /// Сохраняет бакет (если он изменён) и освобождает память. После вызова бакет недоступен для чтения/записи.
    /// </summary>
    public void Evict()
    {
        try
        {
            lock (_ioLock)
            {
                if (_isEvicted) return;

                _predecessor?._evictionCompleted.Wait();
                _predecessor = null;

                // Флаг выставляется до сохранения: новые записи уйдут в следующий экземпляр бакета,
                // который дождётся завершения этого сохранения перед загрузкой файла.
                lock (_dataLock) _isEvicted = true;

                if (_isLoaded && !SaveLocked())
                    _logger.LogError("Bucket {Path} evicted with unsaved changes", _filePath);

                lock (_dataLock) FreeData();
            }
        }
        finally
        {
            _evictionCompleted.Set();
        }
    }

    private void FreeData()
    {
        foreach (var kvp in _chunkData)
            ArrayPool<byte>.Shared.Return(kvp.Value.Buffer);
        _chunkData.Clear();
    }
}
