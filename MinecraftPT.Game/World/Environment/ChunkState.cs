namespace MinecraftPT.Game.World.Environment;

/// <summary>
/// Стадии жизненного цикла чанка в конвейере ресурсов
/// </summary>
public enum ChunkState : byte
{
    Unloaded = 0,
    Generating = 1,
    Generated = 2,     // Воксели гарантированно сгенерированы в памяти
    ReadyForMesh = 3,  // Все 6 соседей сгенерированы (DAG готов к мешингу)
    Meshing = 4,       // Поток мешера строит вершины и индексы
    Meshed = 5,        // Сетка готова на CPU
    Uploading = 6,     // Загрузка в VRAM и построение BLAS
    Active = 7         // BLAS готов на GPU и активен в TLAS
}
