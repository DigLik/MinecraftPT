using System.Runtime.InteropServices;

namespace MinecraftPT.Game.World.Meshing;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public record struct ChunkVertex(
    Half X, Half Y, Half Z,
    ushort PackedData
);

public record struct ChunkMesh(
    List<ChunkVertex>? Vertices = default,
    List<uint>? Indices = default,
    uint OpaqueIndexCount = 0,
    List<ushort>? OmmIndices = default)
{
    public readonly bool IsEmpty => Vertices == null || Indices == null || Vertices.Count == 0 || Indices.Count == 0;
}