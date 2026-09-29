using MinecraftPT.Engine.Abstractions.Graphics;

namespace MinecraftPT.Game.World.Blocks.Services;

public enum TextureMapType
{
    Albedo,
    Normal,
    Specular
}

public interface IResourceService
{
    int GetSpecialMaterialIndex(SpecialMaterialId specialMaterialId);
    ReadOnlySpan<MaterialData> GetMaterialConfigs();
    byte[][] LoadTexturePixels(int sizeMap);
    byte[][] LoadTexturePixels(int sizeMap, TextureMapType mapType);
    bool IsMaterialOpaque(int materialIndex);
    ushort GetOmmIndex(int materialIndex, int triangleType);
}