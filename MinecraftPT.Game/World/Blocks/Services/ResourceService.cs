using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Game.World.Serialization;

namespace MinecraftPT.Game.World.Blocks.Services;

public class ResourceService : IResourceService
{
    private readonly List<string> _textureFiles = [];
    private readonly List<MaterialData> _materialConfigs = [];
    private readonly List<bool> _materialIsOpaque = [];
    private readonly Dictionary<string, int> _textureCache = [];
    private readonly Dictionary<SpecialMaterialId, int> _specialMaterials = [];

    public ResourceService(IBlockService blockService)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Configs", "Materials.json");
        using var fs = File.OpenRead(path);
        var materials = JsonSerializer.Deserialize(fs, GameJsonSerializerContext.Default.ListMaterialDefinitionJsonModel) ?? [];

        foreach (var mat in materials)
        {
            bool isOpaque = mat.Type == null || mat.Type.Equals("Opaque", StringComparison.OrdinalIgnoreCase);

            float typeVal = 0.0f;
            if (mat.Type != null)
            {
                if (mat.Type.Equals("Transparent", StringComparison.OrdinalIgnoreCase)) typeVal = 1.0f;
                else if (mat.Type.Equals("Translucent", StringComparison.OrdinalIgnoreCase)) typeVal = 2.0f;
            }

            float absR = 0f, absG = 0f, absB = 0f;
            if (mat.AbsorptionRGB != null && mat.AbsorptionRGB.Length >= 3)
            {
                absR = mat.AbsorptionRGB[0];
                absG = mat.AbsorptionRGB[1];
                absB = mat.AbsorptionRGB[2];
            }
            else if (mat.Absorption.HasValue)
            {
                absR = absG = absB = mat.Absorption.Value;
            }

            int index = RegisterTexture(mat.TexturePath, new MaterialData
            {
                AbsorptionR = (Half)absR,
                AbsorptionG = (Half)absG,
                AbsorptionB = (Half)absB,
                Type = typeVal,
                Ior = (Half)(mat.Ior ?? 1.0f),
                Pad = mat.Name == "water" ? 1u : 0u
            }, isOpaque);

            if (mat.Name == "grass_side_overlay")
                _specialMaterials[SpecialMaterialId.GrassSideOverlay] = index;
            else if (mat.Name == "water")
                _specialMaterials[SpecialMaterialId.Water] = index;

            foreach (var bind in mat.Bindings)
                if (Enum.TryParse<BlockId>(bind.Block, out var blockId))
                    blockService.SetBlockFaceTexture(blockId, bind.Face, index);
        }
    }

    private int RegisterTexture(string path, MaterialData material, bool isOpaque)
    {
        if (_textureCache.TryGetValue(path, out int index)) return index;
        index = _textureFiles.Count;
        _textureFiles.Add(path);
        _materialConfigs.Add(material);
        _materialIsOpaque.Add(isOpaque);
        _textureCache[path] = index;
        return index;
    }

    public int GetSpecialMaterialIndex(SpecialMaterialId specialMaterialId)
        => _specialMaterials.TryGetValue(specialMaterialId, out int index) ? index : 0;

    public ReadOnlySpan<MaterialData> GetMaterialConfigs() => CollectionsMarshal.AsSpan(_materialConfigs);

    public bool IsMaterialOpaque(int materialIndex)
    {
        if (materialIndex < 0 || materialIndex >= _materialIsOpaque.Count) return true;
        return _materialIsOpaque[materialIndex];
    }

    public byte[][] LoadTexturePixels(int sizeMap) => LoadTexturePixels(sizeMap, TextureMapType.Albedo);

    public byte[][] LoadTexturePixels(int sizeMap, TextureMapType mapType)
    {
        byte[][] pixels = new byte[_textureFiles.Count][];

        for (int i = 0; i < _textureFiles.Count; i++)
        {
            string basePath = _textureFiles[i];
            string suffix = mapType switch
            {
                TextureMapType.Normal => "_n",
                TextureMapType.Specular => "_s",
                _ => ""
            };

            string pathWithSuffix;
            if (string.IsNullOrEmpty(suffix))
            {
                pathWithSuffix = basePath;
            }
            else
            {
                string dir = Path.GetDirectoryName(basePath) ?? "";
                string nameWithoutExt = Path.GetFileNameWithoutExtension(basePath);
                string ext = Path.GetExtension(basePath);
                pathWithSuffix = Path.Combine(dir, nameWithoutExt + suffix + ext).Replace('\\', '/');
            }

            string logicalName = "MinecraftPT." + pathWithSuffix.Replace('/', '.').Replace('\\', '.');
            pixels[i] = new byte[sizeMap * sizeMap * 4];

            using var stream = System.Reflection.Assembly.GetEntryAssembly()?.GetManifestResourceStream(logicalName);
            if (stream != null)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                byte[] compressed = ms.ToArray();
                if (!ZstandardDecoder.TryDecompress(compressed, pixels[i], out int bytesWritten) || bytesWritten != pixels[i].Length)
                    throw new InvalidDataException($"Failed to decompress texture resource '{logicalName}' (got {bytesWritten}, expected {pixels[i].Length} bytes).");
            }
            else
            {
                if (mapType == TextureMapType.Normal)
                {
                    for (int p = 0; p < pixels[i].Length; p += 4)
                    {
                        pixels[i][p] = 128;
                        pixels[i][p + 1] = 128;
                        pixels[i][p + 2] = 255;
                        pixels[i][p + 3] = 255;
                    }
                }
                else if (mapType == TextureMapType.Specular)
                {
                    for (int p = 0; p < pixels[i].Length; p += 4)
                    {
                        pixels[i][p] = 0;
                        pixels[i][p + 1] = 0;
                        pixels[i][p + 2] = 0;
                        pixels[i][p + 3] = 255;
                    }
                }
                else
                {
                    for (int p = 0; p < pixels[i].Length; p += 4)
                    {
                        pixels[i][p] = 255;
                        pixels[i][p + 1] = 0;
                        pixels[i][p + 2] = 255;
                        pixels[i][p + 3] = 255;
                    }
                }
            }
        }
        return pixels;
    }

    public ushort GetOmmIndex(int materialIndex, int triangleType)
    {
        if (materialIndex < 0 || materialIndex >= _materialConfigs.Count)
            return 0xFFFE; // FullyOpaque

        float type = _materialConfigs[materialIndex].Type;
        if (type == 1.0f) // Cutout foliage (oak leaves, grass, etc.)
        {
            return (ushort)((materialIndex * 4) + (triangleType & 3));
        }
        if (type == 2.0f) // Translucent (glass, water)
        {
            return 0xFFFC; // FullyUnknownOpaque -> invokes Any-Hit shader
        }
        return 0xFFFE; // FullyOpaque
    }
}
