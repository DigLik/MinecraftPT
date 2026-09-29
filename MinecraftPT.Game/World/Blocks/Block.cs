using System.Text.Json.Serialization;

namespace MinecraftPT.Game.World.Blocks;

public enum BlockId : byte
{
    Air = 0,
    Stone = 1,
    Dirt = 2,
    Grass = 3,
    Water = 4,
    OakLog = 5,
    OakLeaves = 6,
    Glass = 7,
    CopperBlock = 8,
    IronBlock = 9,
    GoldBlock = 10,
    DiamondBlock = 11,
    EmeraldBlock = 12,
    WhiteConcrete = 13,
    OrangeConcrete = 14,
    MagentaConcrete = 15,
    LightBlueConcrete = 16,
    YellowConcrete = 17,
    LimeConcrete = 18,
    PinkConcrete = 19,
    GrayConcrete = 20,
    LightGrayConcrete = 21,
    PurpleConcrete = 22,
    BlueConcrete = 23,
    RedConcrete = 24,
    BlackConcrete = 25,
    Sand = 26,
    Glowstone = 27,
    SeaLantern = 28,
    Shroomlight = 29,
    RedstoneLamp = 30,
    OchreFroglight = 31,
    VerdantFroglight = 32,
    PearlescentFroglight = 33
}

public enum SpecialMaterialId : byte
{
    GrassSideOverlay,
    Water
}

public enum BlockTransparency : byte
{
    Opaque,
    Transparent,
    Foliage
}

[JsonConverter(typeof(JsonStringEnumConverter<BlockFace>))]
public enum BlockFace : byte
{
    Top, Bottom, Side, All
}

public readonly record struct BlockFaceTextures(int Top, int Bottom, int Side);

public readonly record struct BlockDefinition(BlockId Id, BlockFaceTextures Textures,
                                              BlockTransparency Transparency = BlockTransparency.Opaque);