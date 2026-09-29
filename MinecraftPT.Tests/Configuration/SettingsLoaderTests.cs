using Microsoft.Extensions.Logging;

using MinecraftPT.Engine.Configuration;

using Xunit;

namespace MinecraftPT.Tests.Configuration;

public sealed class SettingsLoaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mpt-settings-tests-" + Guid.NewGuid().ToString("N"));
    private string SettingsPath => Path.Combine(_dir, SettingsLoader.DefaultFileName);

    public SettingsLoaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void MissingFile_IsCreatedWithDefaults()
    {
        var warnings = new List<string>();
        var settings = SettingsLoader.Load(SettingsPath, warnings);

        Assert.Empty(warnings);
        Assert.True(File.Exists(SettingsPath));
        Assert.Equal(4, settings.Render.SamplesPerPixel);
        Assert.Equal(128, settings.World.RenderDistance);

        // Перечисления пишутся строками, чтобы файл было удобно править руками
        string json = File.ReadAllText(SettingsPath);
        Assert.Contains("\"VSync\": \"Off\"", json);
        Assert.Contains("\"RayReconstructionQuality\": \"Balanced\"", json);

        // Созданный файл читается обратно без предупреждений
        var reloaded = SettingsLoader.Load(SettingsPath, warnings);
        Assert.Empty(warnings);
        Assert.Equal(settings.Render.FieldOfViewDegrees, reloaded.Render.FieldOfViewDegrees);
    }

    [Fact]
    public void PartialFile_WithCommentsAndTrailingCommas_KeepsDefaultsForMissingKeys()
    {
        File.WriteAllText(SettingsPath, """
            {
              // Ручная правка
              "render": { "samplesPerPixel": 8, "dlss": { "rayReconstructionQuality": "dlaa", }, },
              "Logging": { "FileLevel": "Trace" },
            }
            """);

        var warnings = new List<string>();
        var settings = SettingsLoader.Load(SettingsPath, warnings);

        Assert.Empty(warnings);
        Assert.Equal(8, settings.Render.SamplesPerPixel);
        Assert.Equal(DlssQuality.Dlaa, settings.Render.Dlss.RayReconstructionQuality);
        Assert.Equal(LogLevel.Trace, settings.Logging.FileLevel);
        Assert.Null(settings.Logging.ConsoleLevel);
        Assert.Equal(2, settings.Render.MaxBounces);
        Assert.Equal(1280, settings.Window.Width);
    }

    [Fact]
    public void OutOfRangeValues_AreClampedWithWarnings()
    {
        File.WriteAllText(SettingsPath, """
            { "Render": { "SamplesPerPixel": 64, "MaxBounces": 0, "Dlss": { "SuperResolutionPreset": "XYZ" } },
              "World": { "RenderDistance": 1, "Name": "a/b" }, "Exposure": null }
            """);

        var warnings = new List<string>();
        var settings = SettingsLoader.Load(SettingsPath, warnings);

        Assert.Equal(RenderSettings.MaxSamplesPerPixel, settings.Render.SamplesPerPixel);
        Assert.Equal(1, settings.Render.MaxBounces);
        Assert.Equal("K", settings.Render.Dlss.SuperResolutionPreset);
        Assert.Equal(2, settings.World.RenderDistance);
        Assert.Equal("World1", settings.World.Name);
        Assert.NotNull(settings.Exposure.Sdr);
        Assert.Equal(5, warnings.Count);
    }

    [Fact]
    public void BrokenFile_FallsBackToDefaults_AndIsNotOverwritten()
    {
        const string broken = "{ \"Render\": { \"SamplesPerPixel\": ";
        File.WriteAllText(SettingsPath, broken);

        var warnings = new List<string>();
        var settings = SettingsLoader.Load(SettingsPath, warnings);

        Assert.Single(warnings);
        Assert.Equal(4, settings.Render.SamplesPerPixel);
        Assert.Equal(broken, File.ReadAllText(SettingsPath));
    }
}
