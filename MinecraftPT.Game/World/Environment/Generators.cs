using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Environment;

public interface IWorldGenerator
{
    void Generate(ref ChunkSection section);
    void GenerateColumn(int chunkX, int chunkY, Span<ChunkSection> columnSections);
}

public class FlatWorldGenerator : IWorldGenerator
{
    private const int ChunkSize = 16;

    public void Generate(ref ChunkSection section)
    {
        if (section.Position.Z > 0)
        {
            section.Reset();
            section.UniformId = BlockId.Air;
            return;
        }

        for (int x = 0; x < ChunkSize; x++)
            for (int y = 0; y < ChunkSize; y++)
                for (int z = 0; z < ChunkSize; z++)
                    section.SetBlock(new(x, y, z), z switch
                    {
                        0 => BlockId.Stone,
                        1 or 2 => BlockId.Dirt,
                        3 => BlockId.Grass,
                        _ => BlockId.Air
                    });
    }

    public void GenerateColumn(int chunkX, int chunkY, Span<ChunkSection> columnSections)
    {
        for (int z = 0; z < columnSections.Length; z++)
        {
            ref var section = ref columnSections[z];
            section.Position = new Vector3Int(chunkX, chunkY, z);
            Generate(ref section);
        }
    }
}

public class TerrainWorldGenerator : IWorldGenerator
{
    private readonly FastNoise _continentalNoise = new(12345);
    private readonly FastNoise _mountainNoise = new(54321);
    private readonly FastNoise _detailNoise = new(98765);

    public const int SeaLevel = 64;
    private const int ChunkSize = 16;
    private const int WorldHeightInBlocks = 256;

    public unsafe void Generate(ref ChunkSection section)
    {
        ChunkSection[] column = new ChunkSection[16];
        for (int z = 0; z < 16; z++)
        {
            column[z] = new ChunkSection { Position = new Vector3Int(section.Position.X, section.Position.Y, z) };
        }
        GenerateColumn(section.Position.X, section.Position.Y, column);
        section = column[section.Position.Z];
    }

    public unsafe void GenerateColumn(int chunkX, int chunkY, Span<ChunkSection> sections)
    {
        Random random = new(chunkX * 73856093 ^ chunkY * 1920164449 ^ 12345);

        float* continentalMap = stackalloc float[ChunkSize * ChunkSize];
        float* mountainMap = stackalloc float[ChunkSize * ChunkSize];
        float* detailMap = stackalloc float[ChunkSize * ChunkSize];

        int worldX = chunkX * ChunkSize;
        int worldY = chunkY * ChunkSize;

        // 1. SIMD вычисление карт шума один раз на всю вертикальную колонку 16x16x256
        _continentalNoise.FillHeightMapSIMD(continentalMap, worldX, worldY, 0.0025f, 4, 2.0f, 0.45f);
        _mountainNoise.FillHeightMapSIMD(mountainMap, worldX, worldY, 0.006f, 5, 2.0f, 0.45f);
        _detailNoise.FillHeightMapSIMD(detailMap, worldX, worldY, 0.02f, 3, 2.0f, 0.5f);

        int* heightMap = stackalloc int[ChunkSize * ChunkSize];
        int minH = WorldHeightInBlocks;
        int maxH = 0;

        for (int y = 0; y < ChunkSize; y++)
        {
            for (int x = 0; x < ChunkSize; x++)
            {
                int mapIdx = x + y * ChunkSize;
                float cont = Math.Clamp((continentalMap[mapIdx] + 1.2f) / 2.4f, 0.0f, 1.0f);
                float mnt = mountainMap[mapIdx];
                float detail = detailMap[mapIdx];

                float baseHeight;
                if (cont < 0.38f)
                {
                    float t = cont / 0.38f;
                    baseHeight = MathF.FusedMultiplyAdd(t, 20.0f, 35.0f);
                }
                else if (cont < 0.50f)
                {
                    float t = (cont - 0.38f) / 0.12f;
                    baseHeight = MathF.FusedMultiplyAdd(t, 8.0f, 55.0f);
                }
                else if (cont < 0.62f)
                {
                    float t = (cont - 0.50f) / 0.12f;
                    baseHeight = MathF.FusedMultiplyAdd(t, 12.0f, 64.0f);
                }
                else
                {
                    float t = (cont - 0.62f) / 0.38f;
                    baseHeight = MathF.FusedMultiplyAdd(t, 19.0f, 76.0f);
                }

                float mountainHeight = 0.0f;
                if (cont > 0.52f)
                {
                    float mountainMask = Math.Clamp((cont - 0.52f) / 0.40f, 0.0f, 1.0f);
                    float ridge = 1.0f - MathF.Abs(mnt);
                    ridge = ridge * ridge;
                    mountainHeight = ridge * mountainMask * 85.0f;
                }

                float totalHeightF = baseHeight + mountainHeight + detail * 5.0f;
                int height = Math.Clamp((int)MathF.Round(totalHeightF), 1, WorldHeightInBlocks - 1);
                heightMap[mapIdx] = height;

                if (height < minH) minH = height;
                if (height > maxH) maxH = height;
            }
        }

        // 2. Быстрое заполнение 16 секций по Z
        for (int secZ = 0; secZ < sections.Length; secZ++)
        {
            ref var section = ref sections[secZ];
            section.Position = new Vector3Int(chunkX, chunkY, secZ);
            int sectionBaseZ = secZ * ChunkSize;
            int sectionMaxZ = sectionBaseZ + ChunkSize - 1;

            // Секции выше рельефа и воды — чистый воздух (zero-alloc)
            if (sectionBaseZ > maxH && sectionBaseZ > SeaLevel + 8)
            {
                section.Reset();
                section.UniformId = BlockId.Air;
                section.IsModified = false;
                continue;
            }

            // Секции глубоко под землей — сплошной камень (zero-alloc)
            if (sectionMaxZ <= minH - 5)
            {
                section.Fill(BlockId.Stone);
                section.IsModified = false;
                continue;
            }

            // Граничные секции поверхности и водоемов — детальное заполнение вокселей
            for (int y = 0; y < ChunkSize; y++)
            {
                for (int x = 0; x < ChunkSize; x++)
                {
                    int mapIdx = x + y * ChunkSize;
                    int height = heightMap[mapIdx];

                    for (int z = 0; z < ChunkSize; z++)
                    {
                        int globalZ = sectionBaseZ + z;

                        if (globalZ <= height)
                        {
                            BlockId block;
                            if (height <= SeaLevel + 1)
                            {
                                block = (globalZ > height - 4) ? BlockId.Sand : BlockId.Stone;
                            }
                            else if (height <= SeaLevel + 3)
                            {
                                block = (globalZ > height - 4) ? BlockId.Sand : BlockId.Stone;
                            }
                            else if (height > 135)
                            {
                                block = BlockId.Stone;
                            }
                            else if (height > 120)
                            {
                                block = (globalZ == height && (x + y + z) % 3 == 0) ? BlockId.Grass :
                                        (globalZ > height - 3) ? BlockId.Dirt : BlockId.Stone;
                            }
                            else
                            {
                                block = (globalZ == height) ? BlockId.Grass :
                                        (globalZ > height - 4) ? BlockId.Dirt : BlockId.Stone;
                            }
                            section.SetBlock(new(x, y, z), block);
                        }
                        else if (globalZ <= SeaLevel)
                        {
                            section.SetBlock(new(x, y, z), BlockId.Water);
                        }
                    }
                }
            }
            section.IsModified = false;
        }

        // 3. Генерация деревьев по всей вертикальной колонке
        for (int y = 2; y <= 13; y++)
        {
            for (int x = 2; x <= 13; x++)
            {
                int mapIdx = x + y * ChunkSize;
                int height = heightMap[mapIdx];
                float detail = detailMap[mapIdx];

                if (height >= SeaLevel + 3 && height < 120)
                {
                    float forestFactor = (detail + 1.0f) * 0.5f;
                    if ((forestFactor > 0.6f && random.NextDouble() < 0.035) || random.NextDouble() < 0.005)
                    {
                        GenerateTreeInColumn(sections, x, y, height + 1, random);
                    }
                }
            }
        }

        // Процедурная генерация колонки не должна помечать секции как измененные игроком
        for (int secZ = 0; secZ < sections.Length; secZ++)
        {
            sections[secZ].IsModified = false;
            sections[secZ].Optimize();
        }
    }

    private static void GenerateTreeInColumn(Span<ChunkSection> sections, int x, int y, int surfaceGlobalZ, Random random)
    {
        int trunkHeight = random.Next(4, 7);

        for (int lz = surfaceGlobalZ + trunkHeight - 3; lz <= surfaceGlobalZ + trunkHeight + 1; lz++)
        {
            int radius = (lz >= surfaceGlobalZ + trunkHeight) ? 1 : 2;

            for (int lx = x - radius; lx <= x + radius; lx++)
            {
                for (int ly = y - radius; ly <= y + radius; ly++)
                {
                    if (lx >= 0 && lx < ChunkSize && ly >= 0 && ly < ChunkSize && lz < WorldHeightInBlocks)
                    {
                        if (Math.Abs(lx - x) == radius && Math.Abs(ly - y) == radius && (lz >= surfaceGlobalZ + trunkHeight || random.Next(2) == 0))
                            continue;

                        int secIdx = lz >> 4;
                        if (secIdx >= 0 && secIdx < sections.Length)
                        {
                            int localZ = lz & 15;
                            if (sections[secIdx].GetBlock(lx, ly, localZ) == BlockId.Air)
                                sections[secIdx].SetBlock(new(lx, ly, localZ), BlockId.OakLeaves);
                        }
                    }
                }
            }
        }

        for (int tz = 0; tz < trunkHeight; tz++)
        {
            int currentGlobalZ = surfaceGlobalZ + tz;
            if (currentGlobalZ < WorldHeightInBlocks)
            {
                int secIdx = currentGlobalZ >> 4;
                if (secIdx >= 0 && secIdx < sections.Length)
                {
                    int localZ = currentGlobalZ & 15;
                    sections[secIdx].SetBlock(new(x, y, localZ), BlockId.OakLog);
                }
            }
        }
    }
}