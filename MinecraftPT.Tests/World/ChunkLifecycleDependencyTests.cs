using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Game.World.Environment;
using MinecraftPT.Utils.Math;
using static MinecraftPT.Game.GameConstants;
using Xunit;

namespace MinecraftPT.Tests.World;

public class ChunkLifecycleDependencyTests
{
    private const int WorldHeight = 16;

    [Fact]
    public void ChunkDependencyTracker_BlocksMesh_UntilAllSixNeighborsGenerated()
    {
        var tracker = new ChunkDependencyTracker(WorldHeight);
        var centerPos = new Vector3Int(10, 10, 5);

        tracker.RegisterActive(centerPos);
        var readyForMesh = new List<Vector3Int>();

        // 1. Помечаем центральный чанк как Generated
        tracker.MarkGenerated(centerPos, p => readyForMesh.Add(p));

        // Пока нет ни одного соседа, центральный чанк не должен быть готов к мешингу
        Assert.DoesNotContain(centerPos, readyForMesh);
        Assert.Equal(ChunkState.Generated, tracker.GetState(centerPos));

        // 2. Добавляем 5 соседей из 6
        Vector3Int[] fiveNeighbors = [
            centerPos + new Vector3Int(1, 0, 0),
            centerPos + new Vector3Int(-1, 0, 0),
            centerPos + new Vector3Int(0, 1, 0),
            centerPos + new Vector3Int(0, -1, 0),
            centerPos + new Vector3Int(0, 0, 1)
        ];

        foreach (var n in fiveNeighbors)
        {
            tracker.RegisterActive(n);
            tracker.MarkGenerated(n, p => readyForMesh.Add(p));
        }

        // Центр всё еще не должен быть готов (не хватает соседа по -Z)
        Assert.DoesNotContain(centerPos, readyForMesh);
        Assert.Equal(ChunkState.Generated, tracker.GetState(centerPos));

        // 3. Добавляем 6-го соседа (по -Z)
        var lastNeighbor = centerPos + new Vector3Int(0, 0, -1);
        tracker.RegisterActive(lastNeighbor);
        tracker.MarkGenerated(lastNeighbor, p => readyForMesh.Add(p));

        // Теперь центральный чанк ОБЯЗАН быть в списке готовых к мешингу
        Assert.Contains(centerPos, readyForMesh);
        Assert.Equal(ChunkState.ReadyForMesh, tracker.GetState(centerPos));
    }

    [Fact]
    public void ChunkDependencyTracker_BoundaryChunks_AutomaticallyConsiderOOBReady()
    {
        var tracker = new ChunkDependencyTracker(WorldHeight);

        // Чанк на самом верху мира: Z = 15 (WorldHeight - 1). Сосед по +Z находится вне мира (небо)
        var topPos = new Vector3Int(0, 0, 15);
        tracker.RegisterActive(topPos);

        // Чанк на самом дне мира: Z = 0. Сосед по -Z находится вне мира
        var bottomPos = new Vector3Int(0, 0, 0);
        tracker.RegisterActive(bottomPos);

        Assert.True(tracker.IsGeneratedOrOOB(new Vector3Int(0, 0, 16)));
        Assert.True(tracker.IsGeneratedOrOOB(new Vector3Int(0, 0, -1)));
    }

    [Fact]
    public void WorldGenerator_ColumnGeneration_FillsUniformAirAndStoneCorrectly()
    {
        var generator = new TerrainWorldGenerator();
        var column = new ChunkSection[WorldHeight];

        for (int z = 0; z < WorldHeight; z++)
        {
            column[z] = new ChunkSection { Position = new Vector3Int(5, 5, z) };
        }

        generator.GenerateColumn(5, 5, column);

        // Верхний чанк (Z=15, высота от 240 до 255) гарантированно должен быть чистым воздухом (UniformId = Air)
        Assert.True(column[15].IsEmpty);
        Assert.Equal(BlockId.Air, column[15].UniformId);
        Assert.Null(column[15].Blocks);

        // Самый нижний чанк (Z=0, высота от 0 до 15) глубоко под землей гарантированно должен быть сплошным камнем
        Assert.True(column[0].IsFull);
        Assert.Equal(BlockId.Stone, column[0].UniformId);
        Assert.Null(column[0].Blocks);
    }

    [Fact]
    public void ColumnGeneration_DoesNotLeaveSectionsMarkedModified()
    {
        var generator = new TerrainWorldGenerator();
        var column = new ChunkSection[WorldHeight];

        // Проверяем несколько колонок (включая лесистые с деревьями)
        for (int cx = 0; cx < 4; cx++)
        {
            for (int cy = 0; cy < 4; cy++)
            {
                for (int z = 0; z < WorldHeight; z++)
                {
                    column[z] = new ChunkSection { Position = new Vector3Int(cx, cy, z) };
                }

                generator.GenerateColumn(cx, cy, column);

                for (int z = 0; z < WorldHeight; z++)
                {
                    Assert.False(column[z].IsModified, $"Section at Z={z} in column ({cx}, {cy}) must not have IsModified=true after generation");
                }
            }
        }
    }

    [Fact]
    public async Task LoadColumn_WithSingleSectionInStorage_DoesNotWipeUndergroundSections()
    {
        string testWorld = $"TestWorld_{Guid.NewGuid():N}";
        var storage = new WorldStorage(testWorld);
        var generator = new TerrainWorldGenerator();

        try
        {
            // 1. Имитируем сохранение только одного чанка на поверхности (Z=4)
            var savedSurfaceChunk = new ChunkSection
            {
                Position = new Vector3Int(2, 2, 4),
                UniformId = BlockId.Glass,
                NonAirBlockCount = BlocksInChunk,
                IsModified = true
            };
            storage.SaveChunk(ref savedSurfaceChunk);

            // 2. Загружаем колонку через ChunkManager
            using var chunkManager = new ChunkManager(storage, generator);
            chunkManager.LoadColumn(2, 2);

            // 3. Проверяем, что чанк поверхности загружен из хранилища
            Assert.True(chunkManager.TryGetChunk(new Vector3Int(2, 2, 4), out var loadedSurface));
            Assert.Equal(BlockId.Glass, loadedSurface.UniformId);

            // 4. КРИТИЧЕСКАЯ ПРОВЕРКА: подземный чанк Z=0 не должен быть воздухом!
            // Он обязан быть сгенерирован процедурно как сплошной камень
            Assert.True(chunkManager.TryGetChunk(new Vector3Int(2, 2, 0), out var loadedUnderground));
            Assert.False(loadedUnderground.IsEmpty, "Underground section Z=0 must NOT be empty air!");
            Assert.Equal(BlockId.Stone, loadedUnderground.UniformId);
        }
        finally
        {
            await storage.DisposeAsync();
            string path = Path.Combine(AppContext.BaseDirectory, "saves", testWorld);
            if (Directory.Exists(path))
            {
                try { Directory.Delete(path, true); } catch { }
            }
        }
    }
}

