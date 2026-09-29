using System.Text.Json.Serialization;

namespace MinecraftPT.Game.World.Serialization;

public class BlockDefinitionJsonModel
{
    public required string Id { get; set; }
    public required string Transparency { get; set; }
}

public class MaterialDefinitionJsonModel
{
    public required string Name { get; set; }
    public required string TexturePath { get; set; }
    public float? Roughness { get; set; }
    public float? Metallic { get; set; }
    public float? Emission { get; set; }
    public string? Type { get; set; }
    public float? Opacity { get; set; }
    public float? Ior { get; set; }
    public float[]? AbsorptionRGB { get; set; }
    public float? Absorption { get; set; }
    public required List<MaterialBindingJsonModel> Bindings { get; set; }
}

public class MaterialBindingJsonModel
{
    public required string Block { get; set; }
    public required Blocks.BlockFace Face { get; set; }
}

[JsonSerializable(typeof(List<BlockDefinitionJsonModel>))]
[JsonSerializable(typeof(List<MaterialDefinitionJsonModel>))]
public partial class GameJsonSerializerContext : JsonSerializerContext
{
}