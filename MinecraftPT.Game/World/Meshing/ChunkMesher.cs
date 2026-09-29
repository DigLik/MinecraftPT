using System.Numerics;
using System.Runtime.CompilerServices;

using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Blocks.Services;
using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Game.World.Environment;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.World.Meshing;

public unsafe class ChunkMesher(ChunkManager chunkManager, IBlockService blockService, IResourceService resourceService)
{
    private static readonly float[] FaceShades = [1.0f, 0.5f, 0.8f, 0.8f, 0.6f, 0.6f];

    private static readonly Half[] HalfCoords = [
        (Half)0, (Half)1, (Half)2, (Half)3, (Half)4, (Half)5, (Half)6, (Half)7,
        (Half)8, (Half)9, (Half)10, (Half)11, (Half)12, (Half)13, (Half)14, (Half)15, (Half)16
    ];

    private static readonly Vector3[][] FaceVertices = [
        [new(0, 1, 1), new(0, 0, 1), new(1, 0, 1), new(1, 1, 1)],
        [new(1, 1, 0), new(1, 0, 0), new(0, 0, 0), new(0, 1, 0)],
        [new(0, 1, 1), new(0, 1, 0), new(0, 0, 0), new(0, 0, 1)],
        [new(1, 0, 1), new(1, 0, 0), new(1, 1, 0), new(1, 1, 1)],
        [new(1, 1, 1), new(1, 1, 0), new(0, 1, 0), new(0, 1, 1)],
        [new(0, 0, 1), new(0, 0, 0), new(1, 0, 0), new(1, 0, 1)]
    ];

    private static readonly Vector2[] FaceUVs = [
        new(0, 0), new(0, 1), new(1, 1), new(1, 0)
    ];

    public ChunkMesh GenerateMesh(Vector3Int chunkPos)
    {
        if (!chunkManager.TryGetChunk(chunkPos, out ChunkSection centerChunk) || centerChunk.IsEmpty)
            return new ChunkMesh { Vertices = default, Indices = default, OpaqueIndexCount = 0 };

        chunkManager.TryGetChunk(chunkPos + new Vector3Int(0, 0, 1), out ChunkSection nPosZ);
        chunkManager.TryGetChunk(chunkPos + new Vector3Int(0, 0, -1), out ChunkSection nNegZ);
        chunkManager.TryGetChunk(chunkPos + new Vector3Int(-1, 0, 0), out ChunkSection nNegX);
        chunkManager.TryGetChunk(chunkPos + new Vector3Int(1, 0, 0), out ChunkSection nPosX);
        chunkManager.TryGetChunk(chunkPos + new Vector3Int(0, 1, 0), out ChunkSection nPosY);
        chunkManager.TryGetChunk(chunkPos + new Vector3Int(0, -1, 0), out ChunkSection nNegY);

        List<ChunkVertex> vertices = new(8192);
        List<uint> opaqueIndices = new(12288);
        List<uint> transparentIndices = new(2048);
        List<ushort> ommIndices = new(2048 / 3);

        int grassOverlayId = resourceService.GetSpecialMaterialIndex(SpecialMaterialId.GrassSideOverlay);
        ReadOnlySpan<BlockDefinition> defs = blockService.GetDefinitionsFast();

        List<BlockId>? blocks = centerChunk.Blocks;
        BlockId uniformId = centerChunk.UniformId;
        bool isUniform = blocks == null;
        bool isBottomChunk = chunkPos.Z == 0;

        int index = 0;

        for (int y = 0; y < ChunkSize; y++)
        {
            bool yMin = y == 0;
            bool yMax = y == 15;
            for (int z = 0; z < ChunkSize; z++)
            {
                bool zMin = z == 0;
                bool zMax = z == 15;
                for (int x = 0; x < ChunkSize; x++, index++)
                {
                    BlockId currentId = isUniform ? uniformId : blocks![index];
                    if (currentId == BlockId.Air) continue;

                    ref readonly BlockDefinition currentDef = ref defs[(int)currentId];
                    bool isDoubleSided = currentId == BlockId.Water || currentId == BlockId.Glass;
                    bool xMin = x == 0;
                    bool xMax = x == 15;

                    if (zMax)
                    {
                        var neighbor = defs[(int)GetNeighborBlock(ref nPosZ, x | (y << 8))];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(0)))
                        {
                            int textureId = currentDef.Textures.Top;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 0, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 0, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                    else
                    {
                        var neighbor = defs[(int)(isUniform ? uniformId : blocks![index + 16])];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(0)))
                        {
                            int textureId = currentDef.Textures.Top;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 0, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 0, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }

                    // Оптимизация: не рендерим нижнюю грань, если это самый нижний слой мира
                    if (!(isBottomChunk && zMin))
                    {
                        if (zMin)
                        {
                            var neighbor = defs[(int)GetNeighborBlock(ref nNegZ, x | 240 | (y << 8))];
                            if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(1)))
                            {
                                int textureId = currentDef.Textures.Bottom;
                                if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 1, currentId, in currentDef, grassOverlayId, false);
                                else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 1, currentId, in currentDef, grassOverlayId, isDoubleSided);
                            }
                        }
                        else
                        {
                            var neighbor = defs[(int)(isUniform ? uniformId : blocks![index - 16])];
                            if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(1)))
                            {
                                int textureId = currentDef.Textures.Bottom;
                                if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 1, currentId, in currentDef, grassOverlayId, false);
                                else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 1, currentId, in currentDef, grassOverlayId, isDoubleSided);
                            }
                        }
                    }

                    if (xMin)
                    {
                        var neighbor = defs[(int)GetNeighborBlock(ref nNegX, 15 | (z << 4) | (y << 8))];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(2)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 2, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 2, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                    else
                    {
                        var neighbor = defs[(int)(isUniform ? uniformId : blocks![index - 1])];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(2)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 2, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 2, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }

                    if (xMax)
                    {
                        var neighbor = defs[(int)GetNeighborBlock(ref nPosX, (z << 4) | (y << 8))];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(3)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 3, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 3, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                    else
                    {
                        var neighbor = defs[(int)(isUniform ? uniformId : blocks![index + 1])];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(3)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 3, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 3, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }

                    if (yMax)
                    {
                        var neighbor = defs[(int)GetNeighborBlock(ref nPosY, x | (z << 4))];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(4)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 4, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 4, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                    else
                    {
                        var neighbor = defs[(int)(isUniform ? uniformId : blocks![index + 256])];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(4)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 4, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 4, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }

                    if (yMin)
                    {
                        var neighbor = defs[(int)GetNeighborBlock(ref nNegY, x | (z << 4) | 3840)];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(5)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 5, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 5, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                    else
                    {
                        var neighbor = defs[(int)(isUniform ? uniformId : blocks![index - 256])];
                        if (ShouldRenderFace(in currentDef, in neighbor, GetOppositeFace(5)))
                        {
                            int textureId = currentDef.Textures.Side;
                            if (resourceService.IsMaterialOpaque(textureId)) BuildFace(ref vertices, ref opaqueIndices, null, x, y, z, 5, currentId, in currentDef, grassOverlayId, false);
                            else BuildFace(ref vertices, ref transparentIndices, ommIndices, x, y, z, 5, currentId, in currentDef, grassOverlayId, isDoubleSided);
                        }
                    }
                }
            }
        }

        uint opaqueCount = (uint)opaqueIndices.Count;
        if (transparentIndices.Count > 0)
        {
            opaqueIndices.AddRange(transparentIndices);
        }

        if (vertices.Count > 0)
        {
            return new ChunkMesh
            {
                Vertices = vertices,
                Indices = opaqueIndices,
                OpaqueIndexCount = opaqueCount,
                OmmIndices = ommIndices.Count > 0 ? ommIndices : null
            };
        }
        else
        {
            return new ChunkMesh { Vertices = null, Indices = null, OpaqueIndexCount = 0, OmmIndices = null };
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetOppositeFace(int faceIndex) => faceIndex switch
    {
        0 => 1,
        1 => 0,
        2 => 3,
        3 => 2,
        4 => 5,
        5 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(faceIndex))
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static BlockId GetNeighborBlock(ref ChunkSection chunk, int index)
    {
        if (chunk.Blocks != null) return chunk.Blocks[index];
        return chunk.UniformId;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldRenderFace(in BlockDefinition currentDef, in BlockDefinition neighbor, int neighborFaceIndex)
    {
        if (neighbor.Id == BlockId.Air) return true;

        if (neighbor.Transparency == BlockTransparency.Foliage)
        {
            return true;
        }

        if (currentDef.Transparency == BlockTransparency.Transparent &&
            neighbor.Transparency == BlockTransparency.Transparent)
        {
            return currentDef.Id != neighbor.Id;
        }

        int textureId = neighborFaceIndex switch
        {
            0 => neighbor.Textures.Top,
            1 => neighbor.Textures.Bottom,
            _ => neighbor.Textures.Side
        };

        return !resourceService.IsMaterialOpaque(textureId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BuildFace(
        ref List<ChunkVertex> vertices, ref List<uint> indices, List<ushort>? ommIndices,
        int x, int y, int z, int faceIndex,
        BlockId currentId, ref readonly BlockDefinition currentDef, int grassOverlayId,
        bool doubleSided = false)
    {
        int textureId = faceIndex switch
        {
            0 => currentDef.Textures.Top,
            1 => currentDef.Textures.Bottom,
            _ => currentDef.Textures.Side
        };

        uint tintType = 0;
        int overlayTexId = -1;

        if (currentId == BlockId.Grass)
        {
            if (faceIndex == 0) tintType = 1;
            else if (faceIndex >= 2 && grassOverlayId >= 0)
            {
                overlayTexId = grassOverlayId;
                tintType = 2;
            }
        }
        else if (currentId == BlockId.OakLeaves)
        {
            tintType = 3;
        }

        ushort overlayCode = (ushort)(overlayTexId >= 0 && overlayTexId < 15 ? (overlayTexId + 1) : 0);
        ushort basePacked = (ushort)(((uint)textureId & 0xFFu) | (((uint)tintType & 0x3u) << 10) | ((uint)overlayCode << 12));

        uint indexOffset = (uint)vertices.Count;
        var fVerts = FaceVertices[faceIndex];

        vertices.Add(new ChunkVertex(HalfCoords[x + (int)fVerts[0].X], HalfCoords[y + (int)fVerts[0].Y], HalfCoords[z + (int)fVerts[0].Z], (ushort)(basePacked | (0 << 8))));
        vertices.Add(new ChunkVertex(HalfCoords[x + (int)fVerts[1].X], HalfCoords[y + (int)fVerts[1].Y], HalfCoords[z + (int)fVerts[1].Z], (ushort)(basePacked | (1 << 8))));
        vertices.Add(new ChunkVertex(HalfCoords[x + (int)fVerts[2].X], HalfCoords[y + (int)fVerts[2].Y], HalfCoords[z + (int)fVerts[2].Z], (ushort)(basePacked | (2 << 8))));
        vertices.Add(new ChunkVertex(HalfCoords[x + (int)fVerts[3].X], HalfCoords[y + (int)fVerts[3].Y], HalfCoords[z + (int)fVerts[3].Z], (ushort)(basePacked | (3 << 8))));

        // Лицевая сторона (нормаль наружу)
        indices.Add(indexOffset + 0);
        indices.Add(indexOffset + 1);
        indices.Add(indexOffset + 2);
        indices.Add(indexOffset + 2);
        indices.Add(indexOffset + 3);
        indices.Add(indexOffset + 0);

        if (ommIndices != null)
        {
            ommIndices.Add(resourceService.GetOmmIndex(textureId, 0));
            ommIndices.Add(resourceService.GetOmmIndex(textureId, 1));
        }

        if (doubleSided)
        {
            // Обратная сторона (нормаль внутрь, обратная намотка)
            indices.Add(indexOffset + 0);
            indices.Add(indexOffset + 3);
            indices.Add(indexOffset + 2);
            indices.Add(indexOffset + 2);
            indices.Add(indexOffset + 1);
            indices.Add(indexOffset + 0);

            if (ommIndices != null)
            {
                ommIndices.Add(resourceService.GetOmmIndex(textureId, 2));
                ommIndices.Add(resourceService.GetOmmIndex(textureId, 3));
            }
        }
    }
}