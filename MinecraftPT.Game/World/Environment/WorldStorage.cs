using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Game.World.Serialization;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Environment;

public class WorldStorage : IAsyncDisposable
{
    // Окно прорисовки (2 * RenderDistance + 1 колонок) плюс запас на невыровненность по границам бакетов (16 чанков).
    private readonly int MaxCachedBuckets;

    private readonly string _worldDirectory;
    private readonly ILogger<Bucket> _bucketLogger;
    private readonly Dictionary<Vector3Int, Bucket> _buckets = [];
    private readonly Dictionary<Vector3Int, Bucket> _evictingBuckets = [];
    private readonly Lock _bucketsLock = new();

    public WorldStorage(string worldName, int renderDistance = DefaultRenderDistance, ILoggerFactory? loggerFactory = null)
    {
        MaxCachedBuckets = ComputeBucketCacheLimit(renderDistance);
        _bucketLogger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<Bucket>();
        _worldDirectory = Path.Combine(AppContext.BaseDirectory, "saves", worldName, "buckets");
        Directory.CreateDirectory(_worldDirectory);
    }

    private static int ComputeBucketCacheLimit(int renderDistance)
    {
        int bucketsPerAxis = ((renderDistance * 2) + 1 + 15) / 16 + 2;
        int bucketsZ = (WorldHeightInChunks + 15) / 16;
        return Math.Max(16, bucketsPerAxis * bucketsPerAxis * bucketsZ);
    }

    public bool TryLoadChunk(ref ChunkSection chunk)
    {
        var bucketPos = GetBucketPosition(chunk.Position);
        var localChunkPos = GetLocalChunkPosition(chunk.Position);

        while (true)
        {
            var result = AcquireBucket(bucketPos).TryReadChunk(localChunkPos, ref chunk);
            if (result != BucketAccessResult.Evicted) return result == BucketAccessResult.Ok;
        }
    }

    public void SaveChunk(ref ChunkSection chunk)
    {
        if (!chunk.IsModified) return;

        var bucketPos = GetBucketPosition(chunk.Position);
        var localChunkPos = GetLocalChunkPosition(chunk.Position);
        PooledChunkData data = ChunkSerializer.Serialize(ref chunk);

        while (AcquireBucket(bucketPos).SetChunkData(localChunkPos, data) == BucketAccessResult.Evicted) { }
        chunk.IsModified = false;
    }

    // Под глобальной блокировкой выполняется только работа со словарём; загрузка и сохранение файлов — вне её.
    // Новый экземпляр бакета дожидается завершения сохранения вытесняемого экземпляра той же позиции перед чтением файла.
    private Bucket AcquireBucket(Vector3Int bucketPos)
    {
        Bucket bucket;
        Bucket? victim = null;
        Vector3Int victimKey = default;

        lock (_bucketsLock)
        {
            if (!_buckets.TryGetValue(bucketPos, out bucket!))
            {
                if (_buckets.Count >= MaxCachedBuckets)
                {
                    long oldestTick = long.MaxValue;
                    foreach (var kvp in _buckets)
                    {
                        if (kvp.Value.LastAccessTick < oldestTick)
                        {
                            oldestTick = kvp.Value.LastAccessTick;
                            victimKey = kvp.Key;
                            victim = kvp.Value;
                        }
                    }

                    if (victim != null)
                    {
                        _buckets.Remove(victimKey);
                        _evictingBuckets[victimKey] = victim;
                    }
                }

                _evictingBuckets.TryGetValue(bucketPos, out var predecessor);
                bucket = new Bucket(_worldDirectory, bucketPos, predecessor, _bucketLogger);
                _buckets[bucketPos] = bucket;
            }

            bucket.LastAccessTick = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        if (victim != null)
        {
            victim.Evict();
            lock (_bucketsLock)
            {
                if (_evictingBuckets.TryGetValue(victimKey, out var current) && current == victim)
                    _evictingBuckets.Remove(victimKey);
            }
        }

        bucket.EnsureLoaded();
        return bucket;
    }

    public async Task SaveAllAsync()
    {
        List<Bucket> bucketsToSave;
        lock (_bucketsLock)
        {
            bucketsToSave = [.. _buckets.Values];
        }

        await Task.Factory.StartNew(static state =>
        {
            var buckets = (List<Bucket>)state!;
            foreach (var bucket in buckets)
                if (bucket.IsDirty)
                    bucket.Save();
        }, bucketsToSave, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
    }

    private static Vector3Int GetBucketPosition(Vector3Int chunkPos) => new(
        chunkPos.X >> 4,
        chunkPos.Y >> 4,
        chunkPos.Z >> 4
    );

    private static Vector3Int GetLocalChunkPosition(Vector3Int chunkPos) => new(
        chunkPos.X & 15,
        chunkPos.Y & 15,
        chunkPos.Z & 15
    );

    public async ValueTask DisposeAsync()
    {
        await SaveAllAsync().ConfigureAwait(false);

        List<Bucket> buckets;
        lock (_bucketsLock)
        {
            buckets = [.. _buckets.Values, .. _evictingBuckets.Values];
            _buckets.Clear();
        }

        foreach (var bucket in buckets)
            bucket.Evict();
    }
}