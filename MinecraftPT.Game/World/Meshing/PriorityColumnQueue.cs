using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Meshing;

/// <summary>
/// Приоритетная очередь генерации вертикальных колонок чанков (X, Y).
/// Сортирует колонки по удаленности от игрока с динамической реприоритизацией.
/// </summary>
public sealed class PriorityColumnQueue
{
    public readonly record struct ColumnPos(int X, int Y);

    private readonly HashSet<ColumnPos>[] _buckets;
    private readonly HashSet<ColumnPos> _hashed = [];
    private readonly List<ColumnPos> _rebuildBuffer = new(4096);
    private int _count = 0;
    private readonly object _sync = new();
    private bool _completed;

    private int _playerChunkX;
    private int _playerChunkY;

    public PriorityColumnQueue(int maxDistanceBucket = 128)
    {
        _buckets = new HashSet<ColumnPos>[maxDistanceBucket];
        for (int i = 0; i < _buckets.Length; i++)
            _buckets[i] = [];
    }

    public void UpdateCamera(in CameraData camera)
    {
        lock (_sync)
        {
            if (camera.ChunkPosition.X != _playerChunkX || camera.ChunkPosition.Y != _playerChunkY)
            {
                _playerChunkX = camera.ChunkPosition.X;
                _playerChunkY = camera.ChunkPosition.Y;
                RebuildBucketsLocked();
            }
        }
    }

    private void RebuildBucketsLocked()
    {
        if (_count == 0) return;
        _rebuildBuffer.Clear();

        for (int i = 0; i < _buckets.Length; i++)
        {
            if (_buckets[i].Count > 0)
            {
                _rebuildBuffer.AddRange(_buckets[i]);
                _buckets[i].Clear();
            }
        }

        foreach (var pos in _rebuildBuffer)
        {
            int dist = Math.Max(Math.Abs(pos.X - _playerChunkX), Math.Abs(pos.Y - _playerChunkY));
            if (dist >= _buckets.Length) dist = _buckets.Length - 1;
            _buckets[dist].Add(pos);
        }
    }

    public void Add(int x, int y)
    {
        var pos = new ColumnPos(x, y);
        lock (_sync)
        {
            if (_completed) return;

            if (_hashed.Add(pos))
            {
                int dist = Math.Max(Math.Abs(pos.X - _playerChunkX), Math.Abs(pos.Y - _playerChunkY));
                if (dist >= _buckets.Length) dist = _buckets.Length - 1;

                _buckets[dist].Add(pos);
                _count++;
                Monitor.Pulse(_sync);
            }
        }
    }

    public bool Remove(int x, int y)
    {
        var pos = new ColumnPos(x, y);
        lock (_sync)
        {
            if (_hashed.Remove(pos))
            {
                for (int i = 0; i < _buckets.Length; i++)
                {
                    if (_buckets[i].Remove(pos))
                    {
                        _count--;
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public bool TryTake(out ColumnPos item, bool block)
    {
        lock (_sync)
        {
            while (_count == 0)
            {
                if (_completed || !block)
                {
                    item = default;
                    return false;
                }
                Monitor.Wait(_sync);
            }

            for (int i = 0; i < _buckets.Length; i++)
            {
                var bucket = _buckets[i];
                if (bucket.Count > 0)
                {
                    using var e = bucket.GetEnumerator();
                    if (e.MoveNext())
                    {
                        var fb = e.Current;
                        bucket.Remove(fb);
                        _hashed.Remove(fb);
                        _count--;
                        item = fb;
                        return true;
                    }
                }
            }

            item = default;
            return false;
        }
    }

    public void CompleteAdding()
    {
        lock (_sync)
        {
            _completed = true;
            _count = 0;
            for (int i = 0; i < _buckets.Length; i++)
                _buckets[i].Clear();
            _hashed.Clear();
            Monitor.PulseAll(_sync);
        }
    }
}
