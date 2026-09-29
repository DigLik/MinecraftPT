using System.Text.Json;
using System.Text.Json.Serialization;

namespace MinecraftPT.Engine.Configuration;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    UseStringEnumConverter = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(EngineSettings))]
internal partial class SettingsJsonContext : JsonSerializerContext;

public static class SettingsLoader
{
    public const string DefaultFileName = "settings.json";

    /// <summary>
    /// Читает настройки. Отсутствующий файл создаётся со значениями по умолчанию; повреждённый файл
    /// не перезаписывается — используются значения по умолчанию. Недопустимые значения приводятся к допустимым.
    /// Логгер к этому моменту ещё не создан (его уровни задаются настройками), поэтому проблемы возвращаются списком.
    /// </summary>
    public static EngineSettings Load(string path, List<string> warnings)
    {
        EngineSettings settings;

        if (!File.Exists(path))
        {
            settings = new EngineSettings();
            try
            {
                Save(settings, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not create default settings file {path}: {ex.Message}");
            }
        }
        else
        {
            try
            {
                using var stream = File.OpenRead(path);
                settings = JsonSerializer.Deserialize(stream, SettingsJsonContext.Default.EngineSettings) ?? new EngineSettings();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not read settings file {path}, using defaults: {ex.Message}");
                settings = new EngineSettings();
            }
        }

        Validate(settings, warnings);
        return settings;
    }

    public static void Save(EngineSettings settings, string path)
    {
        string? directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, SettingsJsonContext.Default.EngineSettings));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Заменяет пропущенные секции значениями по умолчанию и ограничивает числа допустимыми диапазонами.</summary>
    public static void Validate(EngineSettings s, List<string> warnings)
    {
        // "Section": null в JSON даёт null вместо значения по умолчанию
        s.Window ??= new();
        s.Display ??= new();
        s.Render ??= new();
        s.Render.Dlss ??= new();
        s.Exposure ??= new();
        s.Exposure.Sdr ??= new EngineSettings().Exposure.Sdr;
        s.Exposure.Hdr ??= new EngineSettings().Exposure.Hdr;
        s.Atmosphere ??= new();
        s.Clouds ??= new();
        s.Water ??= new();
        s.World ??= new();
        s.Logging ??= new();
        s.Debug ??= new();
        s.Benchmark ??= new();

        s.Window.Width = Clamp(warnings, "Window.Width", s.Window.Width, 320, 16384);
        s.Window.Height = Clamp(warnings, "Window.Height", s.Window.Height, 200, 16384);

        s.Display.PaperWhiteNits = Clamp(warnings, "Display.PaperWhiteNits", s.Display.PaperWhiteNits, 80f, 1000f);
        s.Display.MaxLuminanceNits = Clamp(warnings, "Display.MaxLuminanceNits", s.Display.MaxLuminanceNits, 0f, 10000f);

        var r = s.Render;
        r.SamplesPerPixel = Clamp(warnings, "Render.SamplesPerPixel", r.SamplesPerPixel, 1, RenderSettings.MaxSamplesPerPixel);
        r.MaxBounces = Clamp(warnings, "Render.MaxBounces", r.MaxBounces, 1, RenderSettings.MaxBouncesLimit);
        r.FieldOfViewDegrees = Clamp(warnings, "Render.FieldOfViewDegrees", r.FieldOfViewDegrees, 30f, 120f);
        r.NearPlane = Clamp(warnings, "Render.NearPlane", r.NearPlane, 0.01f, 10f);
        r.FarPlane = Clamp(warnings, "Render.FarPlane", r.FarPlane, r.NearPlane * 10f, 100000f);
        r.JitterPhases = Clamp(warnings, "Render.JitterPhases", r.JitterPhases, 1, 256);
        r.Dlss.RayReconstructionPreset = ValidatePreset(warnings, "Render.Dlss.RayReconstructionPreset", r.Dlss.RayReconstructionPreset, "F");
        r.Dlss.SuperResolutionPreset = ValidatePreset(warnings, "Render.Dlss.SuperResolutionPreset", r.Dlss.SuperResolutionPreset, "K");

        foreach (var (name, range) in new[] { ("Sdr", s.Exposure.Sdr), ("Hdr", s.Exposure.Hdr) })
        {
            range.MinExposure = Clamp(warnings, $"Exposure.{name}.MinExposure", range.MinExposure, 0.001f, 100f);
            range.MaxExposure = Clamp(warnings, $"Exposure.{name}.MaxExposure", range.MaxExposure, range.MinExposure, 1000f);
            range.TargetLuminance = Clamp(warnings, $"Exposure.{name}.TargetLuminance", range.TargetLuminance, 0.001f, 10f);
        }
        s.Exposure.AdaptSpeedUp = Clamp(warnings, "Exposure.AdaptSpeedUp", s.Exposure.AdaptSpeedUp, 0.01f, 100f);
        s.Exposure.AdaptSpeedDown = Clamp(warnings, "Exposure.AdaptSpeedDown", s.Exposure.AdaptSpeedDown, 0.01f, 100f);

        s.Atmosphere.DayLengthSeconds = Clamp(warnings, "Atmosphere.DayLengthSeconds", s.Atmosphere.DayLengthSeconds, 10f, 86400f);
        s.Atmosphere.InitialTimeOfDay = Clamp(warnings, "Atmosphere.InitialTimeOfDay", s.Atmosphere.InitialTimeOfDay, 0f, 1f);
        s.Atmosphere.SunAzimuthDegrees = Clamp(warnings, "Atmosphere.SunAzimuthDegrees", s.Atmosphere.SunAzimuthDegrees, -360f, 360f);
        s.Atmosphere.SunMaxElevationDegrees = Clamp(warnings, "Atmosphere.SunMaxElevationDegrees", s.Atmosphere.SunMaxElevationDegrees, 5f, 89f);
        s.Atmosphere.AerialPerspectiveMaxDistance = Clamp(warnings, "Atmosphere.AerialPerspectiveMaxDistance", s.Atmosphere.AerialPerspectiveMaxDistance, 64f, 16384f);
        s.Atmosphere.AltitudeScale = Clamp(warnings, "Atmosphere.AltitudeScale", s.Atmosphere.AltitudeScale, 0.1f, 200f);

        s.Clouds.BaseAltitude = Clamp(warnings, "Clouds.BaseAltitude", s.Clouds.BaseAltitude, 0f, 1024f);
        s.Clouds.Thickness = Clamp(warnings, "Clouds.Thickness", s.Clouds.Thickness, 1f, 64f);
        s.Clouds.CellSize = Clamp(warnings, "Clouds.CellSize", s.Clouds.CellSize, 2f, 64f);
        s.Clouds.Speed = Clamp(warnings, "Clouds.Speed", s.Clouds.Speed, -50f, 50f);
        s.Clouds.Coverage = Clamp(warnings, "Clouds.Coverage", s.Clouds.Coverage, 0f, 1f);
        s.Clouds.MaxDistance = Clamp(warnings, "Clouds.MaxDistance", s.Clouds.MaxDistance, 64f, 16384f);

        s.Water.RippleStrength = Clamp(warnings, "Water.RippleStrength", s.Water.RippleStrength, 0f, 1f);
        s.Water.RippleSpeed = Clamp(warnings, "Water.RippleSpeed", s.Water.RippleSpeed, 0f, 20f);
        s.Water.FadeStart = Clamp(warnings, "Water.FadeStart", s.Water.FadeStart, 0f, 2000f);
        s.Water.FadeEnd = Clamp(warnings, "Water.FadeEnd", s.Water.FadeEnd, s.Water.FadeStart + 1f, 4000f);

        if (string.IsNullOrWhiteSpace(s.World.Name) || s.World.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            warnings.Add($"World.Name '{s.World.Name}' is not a valid folder name, using 'World1'");
            s.World.Name = "World1";
        }
        s.World.RenderDistance = Clamp(warnings, "World.RenderDistance", s.World.RenderDistance, 2, 256);
        s.World.GenerationThreads = Clamp(warnings, "World.GenerationThreads", s.World.GenerationThreads, 0, 256);
        s.World.MeshingThreads = Clamp(warnings, "World.MeshingThreads", s.World.MeshingThreads, 0, 256);

        s.Benchmark.Width = Clamp(warnings, "Benchmark.Width", s.Benchmark.Width, 320, 16384);
        s.Benchmark.Height = Clamp(warnings, "Benchmark.Height", s.Benchmark.Height, 200, 16384);
        s.Benchmark.Frames = Clamp(warnings, "Benchmark.Frames", s.Benchmark.Frames, 1, 1_000_000);
        s.Benchmark.WarmupSeconds = Clamp(warnings, "Benchmark.WarmupSeconds", s.Benchmark.WarmupSeconds, 0.0, 3600.0);
        if (string.IsNullOrWhiteSpace(s.Benchmark.OutputPath)) s.Benchmark.OutputPath = "bench_result.txt";
    }

    private static T Clamp<T>(List<string> warnings, string name, T value, T min, T max) where T : struct, IComparable<T>
    {
        if (value.CompareTo(min) >= 0 && value.CompareTo(max) <= 0) return value;
        T clamped = value.CompareTo(min) < 0 ? min : max;
        warnings.Add($"{name} = {value} is out of range [{min}; {max}], using {clamped}");
        return clamped;
    }

    private static string ValidatePreset(List<string> warnings, string name, string? value, string fallback)
    {
        if (value != null && (value.Equals("Default", StringComparison.OrdinalIgnoreCase) || (value.Length == 1 && char.IsAsciiLetter(value[0]))))
            return value.Length == 1 ? value.ToUpperInvariant() : "Default";

        warnings.Add($"{name} = '{value}' is not a preset letter or 'Default', using '{fallback}'");
        return fallback;
    }
}
