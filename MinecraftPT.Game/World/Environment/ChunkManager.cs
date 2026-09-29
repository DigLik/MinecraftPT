using HighPerformanceBus;

using MinecraftPT.Game.Events;
using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Environment;

public class ChunkManager(WorldStorage storage, IWorldGenerator generator, int renderDistance = DefaultRenderDistance) : IDisposable
{
    private readonly ToroidalChunkVolume _volume = new(renderDistance, WorldHeightInChunks);

    public BlockId GetBlock(Vector3Int globalPos)
    {
        var chunkPos = GetChunkPosition(globalPos);

        if (_volume.TryGetChunk(chunkPos, out var chunk))
        {
            var localPos = GetLocalPosition(globalPos);
            return chunk.GetBlock(localPos);
        }

        return BlockId.Air;
    }

    public void SetBlock(Vector3Int globalPos, BlockId id)
    {
        var chunkPos = GetChunkPosition(globalPos);

        _volume.UpdateChunk(chunkPos, (ref chunk) =>
        {
            var localPos = GetLocalPosition(globalPos);
            BlockId oldId = chunk.GetBlock(localPos);

            if (oldId == id) return;

            chunk.SetBlock(localPos, id);

            storage.SaveChunk(ref chunk);
            EventBus.Publish(new BlockChangedEvent(globalPos, oldId, id));
        });
    }

    public bool TryGetChunk(Vector3Int chunkPos, out ChunkSection chunk)
        => _volume.TryGetChunk(chunkPos, out chunk);

    public void LoadColumn(int chunkX, int chunkY)
    {
        bool allLoaded = true;
        for (int z = 0; z < WorldHeightInChunks; z++)
        {
            if (!_volume.TryGetChunk(new Vector3Int(chunkX, chunkY, z), out _))
            {
                allLoaded = false;
                break;
            }
        }
        if (allLoaded) return;

        ChunkSection[] column = new ChunkSection[WorldHeightInChunks];

        // 1. Всегда процедурно генерируем базовую геометрию всей вертикальной колонки
        generator.GenerateColumn(chunkX, chunkY, column);

        // 2. Если на диске сохранены модифицированные игроком секции, накладываем их поверх
        for (int z = 0; z < WorldHeightInChunks; z++)
        {
            storage.TryLoadChunk(ref column[z]);
        }

        for (int z = 0; z < WorldHeightInChunks; z++)
        {
            var pos = new Vector3Int(chunkX, chunkY, z);
            var evictedChunk = _volume.SetChunk(pos, column[z]);

            if (evictedChunk.HasValue)
            {
                var oldChunk = evictedChunk.Value;
                storage.SaveChunk(ref oldChunk);
                oldChunk.Free();
            }
        }
    }

    public void LoadChunk(Vector3Int chunkPos)
    {
        if (_volume.TryGetChunk(chunkPos, out _)) return;
        LoadColumn(chunkPos.X, chunkPos.Y);
    }

    public void UnloadChunk(Vector3Int chunkPos)
    {
        _volume.RemoveChunk(chunkPos, out var chunk);

        if (chunk.IsAllocated || chunk.UniformId != BlockId.Air)
        {
            storage.SaveChunk(ref chunk);
            chunk.Free();
        }
    }

    public void UnloadColumn(int chunkX, int chunkY)
    {
        for (int z = 0; z < WorldHeightInChunks; z++)
        {
            UnloadChunk(new Vector3Int(chunkX, chunkY, z));
        }
    }

    private static Vector3Int GetChunkPosition(Vector3Int globalPos) => new(
        globalPos.X >> 4,
        globalPos.Y >> 4,
        globalPos.Z >> 4
    );

    private static Vector3Int GetLocalPosition(Vector3Int globalPos) => new(
        globalPos.X & 15,
        globalPos.Y & 15,
        globalPos.Z & 15
    );

    // Вызывать после остановки потоков генерации (ChunkRenderSystem.StopWorkers): иначе LoadColumn может
    // вернуть в объём новые чанки после их сохранения. Каждая ячейка обрабатывается под своей блокировкой.
    public void Dispose()
    {
        _volume.RemoveAll((ref chunk) =>
        {
            storage.SaveChunk(ref chunk);
            chunk.Free();
        });
    }
}