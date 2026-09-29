using System.Buffers;
using System.Runtime.InteropServices;

using MinecraftPT.Game.World.Blocks;
using MinecraftPT.Game.World.Chunks;
using MinecraftPT.Game.World.Environment;

namespace MinecraftPT.Game.World.Serialization;

public static unsafe class ChunkSerializer
{
    public static PooledChunkData Serialize(ref ChunkSection chunk)
    {
        int maxLen = 2 + (chunk.IsAllocated ? BlocksInChunk : 0);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxLen);

        buffer[0] = (byte)chunk.UniformId;
        buffer[1] = chunk.IsAllocated ? (byte)1 : (byte)0;

        if (chunk.IsAllocated && chunk.Blocks != null)
        {
            var sourceSpan = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(chunk.Blocks));
            var destSpan = new Span<byte>(buffer, 2, BlocksInChunk);
            sourceSpan.CopyTo(destSpan);
        }

        return new PooledChunkData(buffer, maxLen);
    }

    private const int HeaderSize = 2;

    public static void Deserialize(ReadOnlySpan<byte> data, ref ChunkSection chunk)
    {
        if (!TryDeserialize(data, ref chunk, out string? error))
            throw new InvalidDataException($"Corrupt chunk data at {chunk.Position}: {error}");
    }

    public static bool TryDeserialize(ReadOnlySpan<byte> data, ref ChunkSection chunk, out string? error)
    {
        if (data.Length < HeaderSize)
        {
            error = $"length {data.Length} < header size {HeaderSize}";
            return false;
        }

        byte allocatedFlag = data[1];
        if (allocatedFlag > 1)
        {
            error = $"invalid allocation flag {allocatedFlag}";
            return false;
        }

        bool isAllocated = allocatedFlag == 1;
        int expectedLength = HeaderSize + (isAllocated ? BlocksInChunk : 0);
        if (data.Length < expectedLength)
        {
            error = $"length {data.Length} < expected {expectedLength}";
            return false;
        }

        error = null;
        chunk.UniformId = (BlockId)data[0];

        if (isAllocated)
        {
            chunk.Allocate();
            var destSpan = MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(chunk.Blocks));
            data.Slice(HeaderSize, BlocksInChunk).CopyTo(destSpan);

            int nonAir = 0;
            for (int i = 0; i < BlocksInChunk; i++)
                if (chunk.Blocks![i] != BlockId.Air) nonAir++;

            chunk.NonAirBlockCount = nonAir;
        }
        else
        {
            if (chunk.IsAllocated)
            {
                chunk.Blocks = null;
            }
            chunk.NonAirBlockCount = chunk.UniformId == BlockId.Air ? 0 : BlocksInChunk;
        }

        chunk.IsModified = false;
        return true;
    }
}
