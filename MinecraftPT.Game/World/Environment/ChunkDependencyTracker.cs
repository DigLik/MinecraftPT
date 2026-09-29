using System.Collections.Concurrent;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Environment;

/// <summary>
/// DAG-координатор зависимостей между соседними чанками.
/// Гарантирует, что чанк попадает на стадию мешинга ТОЛЬКО тогда,
/// когда все 6 его соседей (X±1, Y±1, Z±1) полностью перешли в статус Generated.
/// </summary>
public sealed class ChunkDependencyTracker
{
    private const byte NeighborPosX = 1 << 0; // +X
    private const byte NeighborNegX = 1 << 1; // -X
    private const byte NeighborPosY = 1 << 2; // +Y
    private const byte NeighborNegY = 1 << 3; // -Y
    private const byte NeighborPosZ = 1 << 4; // +Z
    private const byte NeighborNegZ = 1 << 5; // -Z
    public const byte AllNeighborsReadyMask = 0x3F;

    private readonly struct ChunkEntry
    {
        public readonly ChunkState State;
        public readonly byte NeighborReadyMask;

        public ChunkEntry(ChunkState state, byte neighborReadyMask)
        {
            State = state;
            NeighborReadyMask = neighborReadyMask;
        }
    }

    private readonly ConcurrentDictionary<Vector3Int, ChunkEntry> _entries = new(System.Environment.ProcessorCount * 2, 8192);
    private readonly int _worldHeightInChunks;

    public ChunkDependencyTracker(int worldHeightInChunks)
    {
        _worldHeightInChunks = worldHeightInChunks;
    }

    public void RegisterActive(Vector3Int pos)
    {
        byte initialMask = 0;
        if (pos.Z + 1 >= _worldHeightInChunks) initialMask |= NeighborPosZ;
        if (pos.Z - 1 < 0) initialMask |= NeighborNegZ;

        _entries.TryAdd(pos, new ChunkEntry(ChunkState.Unloaded, initialMask));
    }

    public void Unregister(Vector3Int pos)
    {
        _entries.TryRemove(pos, out _);
    }

    public ChunkState GetState(Vector3Int pos)
    {
        return _entries.TryGetValue(pos, out var entry) ? entry.State : ChunkState.Unloaded;
    }

    public bool IsGeneratedOrOOB(Vector3Int pos)
    {
        if (pos.Z < 0 || pos.Z >= _worldHeightInChunks) return true;
        return _entries.TryGetValue(pos, out var entry) && entry.State >= ChunkState.Generated;
    }

    /// <summary>
    /// Фиксирует завершение генерации блоков чанка.
    /// Атомарно обновляет маски соседей и запускает мешинг для всех готовых чанков.
    /// </summary>
    public void MarkGenerated(Vector3Int pos, Action<Vector3Int> onReadyForMesh)
    {
        // 1. Помечаем сам чанк как Generated и вычисляем начальную маску его соседей
        byte selfMask = 0;
        if (pos.Z + 1 >= _worldHeightInChunks) selfMask |= NeighborPosZ;
        if (pos.Z - 1 < 0) selfMask |= NeighborNegZ;

        if (IsGeneratedOrOOB(pos + new Vector3Int(1, 0, 0))) selfMask |= NeighborPosX;
        if (IsGeneratedOrOOB(pos + new Vector3Int(-1, 0, 0))) selfMask |= NeighborNegX;
        if (IsGeneratedOrOOB(pos + new Vector3Int(0, 1, 0))) selfMask |= NeighborPosY;
        if (IsGeneratedOrOOB(pos + new Vector3Int(0, -1, 0))) selfMask |= NeighborNegY;
        if (IsGeneratedOrOOB(pos + new Vector3Int(0, 0, 1))) selfMask |= NeighborPosZ;
        if (IsGeneratedOrOOB(pos + new Vector3Int(0, 0, -1))) selfMask |= NeighborNegZ;

        bool selfReady = false;
        _entries.AddOrUpdate(pos,
            _ => {
                if (selfMask == AllNeighborsReadyMask)
                {
                    selfReady = true;
                    return new ChunkEntry(ChunkState.ReadyForMesh, selfMask);
                }
                return new ChunkEntry(ChunkState.Generated, selfMask);
            },
            (_, old) => {
                byte mergedMask = (byte)(old.NeighborReadyMask | selfMask);
                if (mergedMask == AllNeighborsReadyMask)
                {
                    selfReady = true;
                    return new ChunkEntry(ChunkState.ReadyForMesh, mergedMask);
                }
                return new ChunkEntry(ChunkState.Generated, mergedMask);
            });

        if (selfReady)
        {
            onReadyForMesh(pos);
        }

        // 2. Уведомляем 6 соседей о том, что чанк pos стал готов
        NotifyNeighbor(pos + new Vector3Int(1, 0, 0), NeighborNegX, onReadyForMesh);
        NotifyNeighbor(pos + new Vector3Int(-1, 0, 0), NeighborPosX, onReadyForMesh);
        NotifyNeighbor(pos + new Vector3Int(0, 1, 0), NeighborNegY, onReadyForMesh);
        NotifyNeighbor(pos + new Vector3Int(0, -1, 0), NeighborPosY, onReadyForMesh);
        if (pos.Z + 1 < _worldHeightInChunks) NotifyNeighbor(pos + new Vector3Int(0, 0, 1), NeighborNegZ, onReadyForMesh);
        if (pos.Z - 1 >= 0) NotifyNeighbor(pos + new Vector3Int(0, 0, -1), NeighborPosZ, onReadyForMesh);
    }

    private void NotifyNeighbor(Vector3Int neighborPos, byte maskBit, Action<Vector3Int> onReadyForMesh)
    {
        bool neighborReady = false;
        _entries.AddOrUpdate(neighborPos,
            _ => new ChunkEntry(ChunkState.Unloaded, maskBit),
            (_, old) => {
                byte newMask = (byte)(old.NeighborReadyMask | maskBit);
                if (old.State == ChunkState.Generated && newMask == AllNeighborsReadyMask)
                {
                    neighborReady = true;
                    return new ChunkEntry(ChunkState.ReadyForMesh, newMask);
                }
                return new ChunkEntry(old.State, newMask);
            });

        if (neighborReady)
        {
            onReadyForMesh(neighborPos);
        }
    }

    /// <summary>
    /// Помечает чанк для повторного мешинга (например, при разрушении/установке блока)
    /// </summary>
    public void RequestRemesh(Vector3Int pos, Action<Vector3Int> onReadyForMesh)
    {
        if (!_entries.TryGetValue(pos, out var entry) || entry.State < ChunkState.Generated)
            return;

        // Проверяем, что все 6 соседей по-прежнему готовы
        if (entry.NeighborReadyMask == AllNeighborsReadyMask)
        {
            _entries[pos] = new ChunkEntry(ChunkState.ReadyForMesh, AllNeighborsReadyMask);
            onReadyForMesh(pos);
        }
    }

    public void MarkMeshing(Vector3Int pos)
    {
        _entries.AddOrUpdate(pos,
            _ => new ChunkEntry(ChunkState.Meshing, AllNeighborsReadyMask),
            (_, old) => new ChunkEntry(ChunkState.Meshing, old.NeighborReadyMask));
    }

    public void MarkMeshed(Vector3Int pos)
    {
        _entries.AddOrUpdate(pos,
            _ => new ChunkEntry(ChunkState.Meshed, AllNeighborsReadyMask),
            (_, old) => new ChunkEntry(ChunkState.Meshed, old.NeighborReadyMask));
    }

    public void MarkActive(Vector3Int pos)
    {
        _entries.AddOrUpdate(pos,
            _ => new ChunkEntry(ChunkState.Active, AllNeighborsReadyMask),
            (_, old) => new ChunkEntry(ChunkState.Active, old.NeighborReadyMask));
    }
}
