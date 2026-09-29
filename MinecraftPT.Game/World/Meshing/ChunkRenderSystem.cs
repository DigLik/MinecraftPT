using System.Collections.Concurrent;
using System.Numerics;

using HighPerformanceBus;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Engine.Core;
using MinecraftPT.Engine.ECS;
using MinecraftPT.Game.Entities;
using MinecraftPT.Game.Events;
using MinecraftPT.Game.World.Blocks.Services;
using MinecraftPT.Game.World.Environment;
using MinecraftPT.Utils.Math;

using GameWorld = MinecraftPT.Game.World.Environment.World;

namespace MinecraftPT.Game.World.Meshing;

public class ChunkRenderSystem : ISystem, IDisposable, IEventHandler<BlockChangedEvent>
{
    private readonly EngineApp _engineApp;
    private readonly IRenderPipeline _pipeline;
    private readonly GameWorld _world;
    private readonly ChunkMesher _mesher;

    private readonly PriorityColumnQueue _columnQueue;
    private readonly PriorityChunkQueue _meshQueue;
    private readonly ChunkDependencyTracker _dependencyTracker;
    private readonly ZeroAllocQueue<(Vector3Int Pos, IMesh? Mesh, long Version)> _builtMeshes;

    // Версия запроса мешинга на чанк (глобально монотонная): результат применяется только если он построен
    // для последней запрошенной версии, иначе более старый меш мог бы перезаписать более новый.
    private readonly ConcurrentDictionary<Vector3Int, long> _meshVersions = new();
    private long _meshVersionCounter;
    private readonly Action<Vector3Int> _enqueueMesh;

    private readonly Dictionary<Vector3Int, IMesh> _meshes;
    private readonly Dictionary<Vector3Int, IMesh> _pendingReadyMeshes;
    private readonly HashSet<PriorityColumnQueue.ColumnPos> _activeColumns;
    private readonly HashSet<Vector3Int> _activeChunks;

    private readonly Lock _worldGenLock = new();

    private readonly List<PriorityColumnQueue.ColumnPos> _columnsToRemove = new(512);
    private readonly List<Vector3Int> _readyList = new(1024);

    private Vector3Int _lastPlayerChunk = new(int.MaxValue);

    // Список отрисовки хранится в пайплайне между кадрами и пересобирается только при изменении набора мешей
    // или чанка игрока (позиции инстансов заданы относительно него).
    private bool _drawListDirty = true;
    private ITextureArray? _textureArray;
    private ITextureArray? _normalTextureArray;
    private ITextureArray? _specularTextureArray;
    private readonly Thread[] _genWorkers;
    private readonly Thread[] _meshWorkers;

    private readonly IResourceService _resourceService;
    private readonly IBlockService _blockService;
    private readonly ILogger<ChunkRenderSystem> _logger;
    private readonly int _renderDistance;
    private volatile bool _isDisposed;
    private volatile bool _stopRequested;
    private bool _workersStopped;

    public ChunkRenderSystem(EngineApp engineApp, IRenderPipeline pipeline, GameWorld world, IResourceService resourceService, IBlockService blockService, WorldSettings? worldSettings = null, ILogger<ChunkRenderSystem>? logger = null)
    {
        var settings = worldSettings ?? new WorldSettings();
        _renderDistance = settings.RenderDistance;
        _logger = logger ?? NullLogger<ChunkRenderSystem>.Instance;
        _enqueueMesh = EnqueueMesh;
        _engineApp = engineApp;
        _pipeline = pipeline;
        _world = world;
        _resourceService = resourceService;
        _blockService = blockService;
        _mesher = new ChunkMesher(world.Chunks, _blockService, _resourceService);

        int volumeX = (_renderDistance * 2) + 4;
        int maxChunks = volumeX * volumeX * WorldHeightInChunks;
        int queueCapacity = maxChunks * 2;

        _columnQueue = new PriorityColumnQueue();
        _meshQueue = new PriorityChunkQueue();
        _dependencyTracker = new ChunkDependencyTracker(WorldHeightInChunks);
        _builtMeshes = new ZeroAllocQueue<(Vector3Int Pos, IMesh? Mesh, long Version)>(queueCapacity);

        _meshes = new(maxChunks);
        _pendingReadyMeshes = new(maxChunks / 4);
        _activeColumns = new(volumeX * volumeX);
        _activeChunks = new(maxChunks);

        EventBus.Subscribe(this);
        LoadTextures();
        _pipeline.BindMaterials([.. _resourceService.GetMaterialConfigs()]);

        int cores = System.Environment.ProcessorCount;
        int genThreads = settings.GenerationThreads > 0 ? settings.GenerationThreads : Math.Max(1, (int)(cores * 0.15f));
        int meshThreads = settings.MeshingThreads > 0 ? settings.MeshingThreads : Math.Max(1, (int)(cores * 0.35f));

        _genWorkers = new Thread[genThreads];
        for (int i = 0; i < genThreads; i++)
        {
            _genWorkers[i] = new Thread(GenLoop) { IsBackground = true, Name = $"ChunkGen_{i}" };
            _genWorkers[i].Start();
        }

        _meshWorkers = new Thread[meshThreads];
        for (int i = 0; i < meshThreads; i++)
        {
            _meshWorkers[i] = new Thread(MeshLoop) { IsBackground = true, Name = $"ChunkMesh_{i}" };
            _meshWorkers[i].Start();
        }
    }

    private void LoadTextures()
    {
        int size = 128;
        byte[][] albedoPixels = _resourceService.LoadTexturePixels(size, TextureMapType.Albedo);
        byte[][] normalPixels = _resourceService.LoadTexturePixels(size, TextureMapType.Normal);
        byte[][] specularPixels = _resourceService.LoadTexturePixels(size, TextureMapType.Specular);

        if (albedoPixels.Length > 0)
        {
            _textureArray = _pipeline.CreateTextureArray(size, size, albedoPixels);
            _normalTextureArray = _pipeline.CreateTextureArray(size, size, normalPixels);
            _specularTextureArray = _pipeline.CreateTextureArray(size, size, specularPixels);
            _pipeline.BindPbrTextures(_textureArray, _normalTextureArray, _specularTextureArray);
        }
    }

    private void EnqueueMesh(Vector3Int pos)
    {
        _meshVersions[pos] = Interlocked.Increment(ref _meshVersionCounter);
        _meshQueue.Add(pos);
    }

    private void GenLoop()
    {
        while (!_stopRequested && _columnQueue.TryTake(out var col, block: true))
        {
            if (_stopRequested) break;

            bool isColActive;
            lock (_worldGenLock)
            {
                isColActive = _activeColumns.Contains(col);
            }
            if (!isColActive) continue;

            try
            {
                // 1. Колоночная генерация шума и вокселей (1 раз на все 16 секций по Z)
                _world.Chunks.LoadColumn(col.X, col.Y);
            }
            catch (Exception ex)
            {
                // Колонка всё равно помечается как Generated, чтобы соседи не зависли в ожидании зависимостей
                LogWorkerError(ex, "Column generation failed at ({X}, {Y})", col.X, col.Y);
            }
            if (_stopRequested) break;

            // 2. Уведомление трекера зависимостей о переходе секций колонки в Generated
            for (int z = 0; z < WorldHeightInChunks; z++)
            {
                var chunkPos = new Vector3Int(col.X, col.Y, z);
                try
                {
                    bool isActive;
                    lock (_worldGenLock) isActive = _activeChunks.Contains(chunkPos);
                    if (!isActive) continue;

                    _dependencyTracker.MarkGenerated(chunkPos, readyPos =>
                    {
                        bool isReadyActive;
                        lock (_worldGenLock) isReadyActive = _activeChunks.Contains(readyPos);
                        if (isReadyActive)
                        {
                            EnqueueMesh(readyPos);
                        }
                    });
                }
                catch (Exception ex)
                {
                    LogWorkerError(ex, "Dependency update failed at ({X}, {Y})", chunkPos.X, chunkPos.Y);
                }
            }
        }
    }

    private void MeshLoop()
    {
        while (!_stopRequested && _meshQueue.TryTake(out var meshPos, block: true))
        {
            if (_stopRequested) break;

            bool isActive;
            lock (_worldGenLock) isActive = _activeChunks.Contains(meshPos);
            if (!isActive) continue;
            if (!_meshVersions.TryGetValue(meshPos, out long version)) continue;

            IMesh? gpuMesh = null;
            try
            {
                _dependencyTracker.MarkMeshing(meshPos);
                var meshData = _mesher.GenerateMesh(meshPos);
                if (_stopRequested) break;

                if (!meshData.IsEmpty)
                {
                    gpuMesh = _pipeline.CreateMesh(meshData.Vertices!, meshData.Indices!, meshData.OpaqueIndexCount, meshData.OmmIndices);
                    if (_stopRequested)
                    {
                        _pipeline.DeleteMesh(gpuMesh);
                        break;
                    }
                }

                _dependencyTracker.MarkMeshed(meshPos);
                _builtMeshes.Add((meshPos, gpuMesh, version));
            }
            catch (Exception ex)
            {
                LogWorkerError(ex, "Meshing failed at ({X}, {Y})", meshPos.X, meshPos.Y);
                if (gpuMesh != null)
                {
                    try { _pipeline.DeleteMesh(gpuMesh); } catch { }
                }
                // Чанк остаётся со старым мешем, но не застревает в Meshing и может быть перемешен повторно
                _dependencyTracker.MarkMeshed(meshPos);
            }
        }
    }

    private void LogWorkerError(Exception ex, string message, int x, int y)
    {
        _logger.LogError(ex, message, x, y);
    }

    public void Handle(in BlockChangedEvent @event)
    {
        Vector3Int chunkPos = new(
            @event.GlobalPosition.X >> 4,
            @event.GlobalPosition.Y >> 4,
            @event.GlobalPosition.Z >> 4
        );
        _dependencyTracker.RequestRemesh(chunkPos, _enqueueMesh);

        int lx = @event.GlobalPosition.X & 15;
        int ly = @event.GlobalPosition.Y & 15;
        int lz = @event.GlobalPosition.Z & 15;

        if (lx == 0) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(-1, 0, 0), _enqueueMesh);
        if (lx == 15) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(1, 0, 0), _enqueueMesh);
        if (ly == 0) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(0, -1, 0), _enqueueMesh);
        if (ly == 15) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(0, 1, 0), _enqueueMesh);
        if (lz == 0) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(0, 0, -1), _enqueueMesh);
        if (lz == 15) _dependencyTracker.RequestRemesh(chunkPos + new Vector3Int(0, 0, 1), _enqueueMesh);
    }

    public void Update(Registry registry, in Time time)
    {
        if (_textureArray != null)
            _pipeline.BindTextureArray(_textureArray);

        ref readonly var cam = ref _engineApp.Camera;
        _columnQueue.UpdateCamera(in cam);
        _meshQueue.UpdateCamera(in cam);

        Vector3Int playerChunkPos = default;
        bool hasPlayer = false;

        foreach (var item in registry.GetView<TransformComponent>())
        {
            playerChunkPos = item.Comp1.ChunkPosition;
            hasPlayer = true;
            break;
        }

        if (hasPlayer && playerChunkPos != _lastPlayerChunk)
        {
            _lastPlayerChunk = playerChunkPos;
            _drawListDirty = true;
            UpdateRenderDistance(playerChunkPos);
        }

        // 1. Прием готовых мешей из фонового потока мешинга
        while (_builtMeshes.TryTake(out var result, block: false))
        {
            bool isActive;
            lock (_worldGenLock) isActive = _activeChunks.Contains(result.Pos);

            // Устаревший результат: после начала этого мешинга был запрошен новый
            if (isActive && (!_meshVersions.TryGetValue(result.Pos, out long latestVersion) || latestVersion != result.Version))
                isActive = false;

            if (!isActive)
            {
                if (result.Mesh != null) _pipeline.DeleteMesh(result.Mesh);
                continue;
            }

            if (result.Mesh == null)
            {
                // Пустой чанк (воздух) — удаляем старую геометрию
                if (_meshes.Remove(result.Pos, out var oldMesh))
                {
                    _pipeline.DeleteMesh(oldMesh);
                    _drawListDirty = true;
                }
                if (_pendingReadyMeshes.Remove(result.Pos, out var pendingOld)) _pipeline.DeleteMesh(pendingOld);
            }
            else
            {
                // Новый меш регистрируется в ожидающие готовности BLAS на GPU.
                // ВНИМАНИЕ: старый меш в _meshes продолжает непрерывно рендериться (Double-Buffering)!
                if (_pendingReadyMeshes.Remove(result.Pos, out var oldPending)) _pipeline.DeleteMesh(oldPending);
                _pendingReadyMeshes[result.Pos] = result.Mesh;
            }
        }

        // 2. Бесшовная двухфазная замена BLAS при подтверждении готовности от Vulkan
        _readyList.Clear();

        foreach (var kvp in _pendingReadyMeshes)
        {
            if (kvp.Value.IsReady)
            {
                if (_meshes.Remove(kvp.Key, out var oldMesh)) _pipeline.DeleteMesh(oldMesh);
                _meshes[kvp.Key] = kvp.Value;
                _drawListDirty = true;
                _dependencyTracker.MarkActive(kvp.Key);
                _readyList.Add(kvp.Key);
            }
        }
        for (int i = 0; i < _readyList.Count; i++)
        {
            _pendingReadyMeshes.Remove(_readyList[i]);
        }

        // 3. Отправка набора активных мешей в TLAS (только если он изменился с прошлого кадра)
        if (_drawListDirty)
        {
            _drawListDirty = false;
            _pipeline.ClearDraws();

            foreach (var kvp in _meshes)
            {
                Vector3 position = new(
                    (kvp.Key.X - _lastPlayerChunk.X) * ChunkSize,
                    (kvp.Key.Y - _lastPlayerChunk.Y) * ChunkSize,
                    (kvp.Key.Z - _lastPlayerChunk.Z) * ChunkSize
                );

                _pipeline.SubmitDraw(kvp.Value, position);
            }
        }
    }

    private void UpdateRenderDistance(Vector3Int center)
    {
        lock (_worldGenLock)
        {
            for (int x = center.X - _renderDistance; x <= center.X + _renderDistance; x++)
            {
                for (int y = center.Y - _renderDistance; y <= center.Y + _renderDistance; y++)
                {
                    var col = new PriorityColumnQueue.ColumnPos(x, y);
                    if (_activeColumns.Add(col))
                    {
                        _columnQueue.Add(x, y);

                        for (int z = 0; z < WorldHeightInChunks; z++)
                        {
                            var pos = new Vector3Int(x, y, z);
                            _activeChunks.Add(pos);
                            _dependencyTracker.RegisterActive(pos);
                        }
                    }
                }
            }

            _columnsToRemove.Clear();

            foreach (var col in _activeColumns)
            {
                if (Math.Abs(col.X - center.X) > _renderDistance || Math.Abs(col.Y - center.Y) > _renderDistance)
                {
                    _columnsToRemove.Add(col);
                }
            }

            for (int i = 0; i < _columnsToRemove.Count; i++)
            {
                var col = _columnsToRemove[i];
                _activeColumns.Remove(col);
                _columnQueue.Remove(col.X, col.Y);

                for (int z = 0; z < WorldHeightInChunks; z++)
                {
                    var pos = new Vector3Int(col.X, col.Y, z);
                    _activeChunks.Remove(pos);
                    _meshQueue.Remove(pos);
                    _meshVersions.TryRemove(pos, out _);
                    _dependencyTracker.Unregister(pos);

                    if (_meshes.Remove(pos, out var mesh))
                    {
                        _pipeline.DeleteMesh(mesh);
                        _drawListDirty = true;
                    }
                    if (_pendingReadyMeshes.Remove(pos, out var pMesh)) _pipeline.DeleteMesh(pMesh);
                }

                _world.Chunks.UnloadColumn(col.X, col.Y);
            }
        }
    }

    /// <summary>
    /// Останавливает фоновые потоки генерации и мешинга. Должен вызываться до сохранения мира и до
    /// освобождения рендер-пайплайна. Возвращает false, если какой-то поток не завершился за отведённое время.
    /// </summary>
    public bool StopWorkers(TimeSpan timeout)
    {
        if (_workersStopped) return true;
        _stopRequested = true;

        _columnQueue.CompleteAdding();
        _meshQueue.CompleteAdding();
        _builtMeshes.CompleteAdding();

        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        bool genStopped = JoinAll(_genWorkers, deadline);
        bool meshStopped = JoinAll(_meshWorkers, deadline);

        _workersStopped = genStopped && meshStopped;
        return _workersStopped;
    }

    private bool JoinAll(Thread[] workers, long deadline)
    {
        bool allStopped = true;
        foreach (var worker in workers)
        {
            long remainingTicks = Math.Max(0, deadline - System.Diagnostics.Stopwatch.GetTimestamp());
            if (!worker.Join(TimeSpan.FromSeconds((double)remainingTicks / System.Diagnostics.Stopwatch.Frequency)))
            {
                allStopped = false;
                _logger.LogError("Worker thread {Name} did not stop in time", worker.Name);
            }
        }
        return allStopped;
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        EventBus.Unsubscribe(this);

        // Пока потоки живы, освобождать GPU-ресурсы небезопасно: они могут продолжать вызывать CreateMesh
        if (!StopWorkers(TimeSpan.FromSeconds(30)))
            return;

        _isDisposed = true;

        while (_builtMeshes.TryTake(out var result, block: false))
        {
            if (result.Mesh != null) _pipeline.DeleteMesh(result.Mesh);
        }

        foreach (var mesh in _meshes.Values) _pipeline.DeleteMesh(mesh);
        foreach (var mesh in _pendingReadyMeshes.Values) _pipeline.DeleteMesh(mesh);
        _meshes.Clear();
        _pendingReadyMeshes.Clear();

        _textureArray?.Dispose();
        _normalTextureArray?.Dispose();
        _specularTextureArray?.Dispose();
    }

    private class ZeroAllocQueue<T>(int capacity)
    {
        private readonly T[] _items = new T[capacity];
        private int _head;
        private int _tail;
        private int _count;
        private readonly object _sync = new();
        private bool _completed;

        public void Add(T item)
        {
            lock (_sync)
            {
                while (_count == _items.Length && !_completed)
                {
                    Monitor.Wait(_sync);
                }
                if (_completed) return;

                _items[_tail] = item;
                _tail = (_tail + 1) % _items.Length;
                _count++;
                Monitor.Pulse(_sync);
            }
        }

        public bool TryTake(out T item, bool block)
        {
            lock (_sync)
            {
                while (_count == 0)
                {
                    if (_completed || !block)
                    {
                        item = default!;
                        return false;
                    }
                    Monitor.Wait(_sync);
                }
                item = _items[_head];
                _head = (_head + 1) % _items.Length;
                _count--;
                Monitor.Pulse(_sync);
                return true;
            }
        }

        public void CompleteAdding()
        {
            lock (_sync)
            {
                _completed = true;
                Monitor.PulseAll(_sync);
            }
        }
    }
}