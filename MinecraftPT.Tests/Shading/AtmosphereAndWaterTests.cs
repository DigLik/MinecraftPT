using System.Numerics;

using Microsoft.Extensions.Logging.Abstractions;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Abstractions.Graphics;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Engine.Core;
using MinecraftPT.Engine.Input;
using MinecraftPT.Game.Entities;
using MinecraftPT.Utils.Math;

using Xunit;

namespace MinecraftPT.Tests.Shading;

public sealed class AtmosphereAndWaterTests
{
    private const float SunAzimuthDeg = 32.0f;
    private const float SunMaxElevationDeg = 70.0f;

    [Fact]
    public void SettingsDefaults_MatchContract()
    {
        var settings = new EngineSettings();
        var warnings = new List<string>();
        SettingsLoader.Validate(settings, warnings);

        Assert.Empty(warnings);

        Assert.Equal(0.12f, settings.Exposure.Sdr.MinExposure);
        Assert.Equal(3.0f, settings.Exposure.Sdr.MaxExposure);
        Assert.Equal(0.16f, settings.Exposure.Sdr.TargetLuminance);
        Assert.Equal(0.45f, settings.Exposure.Hdr.MinExposure);
        Assert.Equal(4.5f, settings.Exposure.Hdr.MaxExposure);
        Assert.Equal(0.65f, settings.Exposure.Hdr.TargetLuminance);

        Assert.True(settings.Atmosphere.DayCycleEnabled);
        Assert.Equal(1200.0f, settings.Atmosphere.DayLengthSeconds);
        Assert.Equal(0.25f, settings.Atmosphere.InitialTimeOfDay);
        Assert.False(settings.Atmosphere.Paused);
        Assert.Equal(32.0f, settings.Atmosphere.SunAzimuthDegrees);
        Assert.Equal(70.0f, settings.Atmosphere.SunMaxElevationDegrees);
        Assert.True(settings.Atmosphere.AerialPerspectiveEnabled);
        Assert.Equal(2048.0f, settings.Atmosphere.AerialPerspectiveMaxDistance);
        Assert.Equal(10.0f, settings.Atmosphere.AltitudeScale);

        Assert.True(settings.Clouds.Enabled);
        Assert.Equal(192.0f, settings.Clouds.BaseAltitude);
        Assert.Equal(4.0f, settings.Clouds.Thickness);
        Assert.Equal(12.0f, settings.Clouds.CellSize);
        Assert.Equal(1.5f, settings.Clouds.Speed);
        Assert.Equal(0.56f, settings.Clouds.Coverage);
        Assert.Equal(1600.0f, settings.Clouds.MaxDistance);
        Assert.True(settings.Clouds.CastShadows);
        Assert.True(settings.Clouds.SecondaryRays);

        Assert.True(settings.Water.RippleEnabled);
        Assert.Equal(0.08f, settings.Water.RippleStrength);
        Assert.Equal(1.0f, settings.Water.RippleSpeed);
        Assert.Equal(40.0f, settings.Water.FadeStart);
        Assert.Equal(180.0f, settings.Water.FadeEnd);
    }

    [Fact]
    public void SettingsValidate_NullSectionsAndOutOfRangeValues_AreClamped()
    {
        var settings = new EngineSettings
        {
            Atmosphere = null!,
            Clouds = null!,
            Water = null!
        };
        var warnings = new List<string>();
        SettingsLoader.Validate(settings, warnings);

        Assert.Empty(warnings);
        Assert.NotNull(settings.Atmosphere);
        Assert.NotNull(settings.Clouds);
        Assert.NotNull(settings.Water);

        settings.Atmosphere.DayLengthSeconds = 1.0f;
        settings.Atmosphere.InitialTimeOfDay = 2.0f;
        settings.Atmosphere.SunAzimuthDegrees = -400.0f;
        settings.Atmosphere.SunMaxElevationDegrees = 95.0f;
        settings.Atmosphere.AerialPerspectiveMaxDistance = 10.0f;
        settings.Atmosphere.AltitudeScale = 500.0f;

        settings.Clouds.BaseAltitude = -10.0f;
        settings.Clouds.Thickness = 100.0f;
        settings.Clouds.CellSize = 0.5f;
        settings.Clouds.Speed = 99.0f;
        settings.Clouds.Coverage = -0.2f;
        settings.Clouds.MaxDistance = 20000.0f;

        settings.Water.RippleStrength = 2.0f;
        settings.Water.RippleSpeed = -1.0f;
        settings.Water.FadeStart = 2500.0f;
        settings.Water.FadeEnd = 100.0f;

        SettingsLoader.Validate(settings, warnings);

        Assert.Equal(10.0f, settings.Atmosphere.DayLengthSeconds);
        Assert.Equal(1.0f, settings.Atmosphere.InitialTimeOfDay);
        Assert.Equal(-360.0f, settings.Atmosphere.SunAzimuthDegrees);
        Assert.Equal(89.0f, settings.Atmosphere.SunMaxElevationDegrees);
        Assert.Equal(64.0f, settings.Atmosphere.AerialPerspectiveMaxDistance);
        Assert.Equal(200.0f, settings.Atmosphere.AltitudeScale);

        Assert.Equal(0.0f, settings.Clouds.BaseAltitude);
        Assert.Equal(64.0f, settings.Clouds.Thickness);
        Assert.Equal(2.0f, settings.Clouds.CellSize);
        Assert.Equal(50.0f, settings.Clouds.Speed);
        Assert.Equal(0.0f, settings.Clouds.Coverage);
        Assert.Equal(16384.0f, settings.Clouds.MaxDistance);

        Assert.Equal(1.0f, settings.Water.RippleStrength);
        Assert.Equal(0.0f, settings.Water.RippleSpeed);
        Assert.Equal(2000.0f, settings.Water.FadeStart);
        Assert.Equal(2001.0f, settings.Water.FadeEnd);
        Assert.Equal(16, warnings.Count);
    }

    [Fact]
    public void SunOrbit_ZUpCircularPath_CardinalTimesAndUnitLength()
    {
        float sinMaxEl = MathF.Sin(SunMaxElevationDeg * (MathF.PI / 180.0f));

        Vector3 sunrise = ComputeSunDirectionFromCamera(0.0f);
        Vector3 noon = ComputeSunDirectionFromCamera(0.25f);
        Vector3 sunset = ComputeSunDirectionFromCamera(0.5f);
        Vector3 midnight = ComputeSunDirectionFromCamera(0.75f);

        Assert.InRange(sunrise.Z, -1e-5f, 1e-5f);
        Assert.InRange(noon.Z, sinMaxEl - 1e-5f, sinMaxEl + 1e-5f);
        Assert.InRange(sunset.Z, -1e-5f, 1e-5f);
        Assert.InRange(midnight.Z, -sinMaxEl - 1e-5f, -sinMaxEl + 1e-5f);

        for (int i = 0; i < 128; i++)
        {
            float t = i / 128.0f;
            Vector3 d = ComputeSunDirectionFromCamera(t);
            Assert.InRange(d.Length(), 1.0f - 1e-5f, 1.0f + 1e-5f);
        }
    }

    [Fact]
    public void ChunkMod8_Times16_WrapsExactlyModulo128ForPositiveAndNegativeCoords()
    {
        int[] samples = [-1025, -17, -9, -8, -7, -1, 0, 1, 7, 8, 9, 16, 1023, 1024];
        foreach (int chunkPos in samples)
        {
            int chunkMod = chunkPos & 7;
            int wrappedBlocks = chunkMod * 16;

            Assert.InRange(wrappedBlocks, 0, 112);
            int expected = ((chunkPos * 16) % 128 + 128) % 128;
            Assert.Equal(expected, wrappedBlocks);

            // Crossing a chunk boundary stays continuous modulo 128
            int nextChunkWrapped = ((chunkPos + 1) & 7) * 16;
            int stepDelta = (nextChunkWrapped - wrappedBlocks + 128) % 128;
            Assert.Equal(16, stepDelta);
        }
    }

    [Fact]
    public void CameraSystem_FreezeTimeOfDay_KeepsSunAtInitialTime()
    {
        var atmo = new AtmosphereSettings
        {
            DayCycleEnabled = true,
            Paused = false,
            DayLengthSeconds = 10.0f,
            InitialTimeOfDay = 0.25f,
            SunAzimuthDegrees = SunAzimuthDeg,
            SunMaxElevationDegrees = SunMaxElevationDeg
        };
        var input = new FakeInputManager();
        var (engine, system) = CreateCameraHarness(input, atmo, freezeTimeOfDay: true);

        input.SetHeld(Key.BracketRight, true);
        double total = 0.0;
        for (int i = 0; i < 20; i++)
        {
            total += 0.25;
            system.Update(engine.Registry, new Time(0.25, total));
        }

        float t = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);
        Assert.InRange(MathF.Abs(SignedDelta01(0.25f, t)), 0.0f, 1e-4f);
    }

    [Fact]
    public void CameraSystem_DayCycleAdvancesWhenEnabledAndNotPaused()
    {
        var atmo = new AtmosphereSettings
        {
            DayCycleEnabled = true,
            Paused = false,
            DayLengthSeconds = 100.0f,
            InitialTimeOfDay = 0.20f,
            SunAzimuthDegrees = SunAzimuthDeg,
            SunMaxElevationDegrees = SunMaxElevationDeg
        };
        var (engine, system) = CreateCameraHarness(new FakeInputManager(), atmo, freezeTimeOfDay: false);

        system.Update(engine.Registry, new Time(10.0, 10.0));
        float t = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);
        Assert.InRange(MathF.Abs(SignedDelta01(0.30f, t)), 0.0f, 1e-4f);
    }

    [Fact]
    public void CameraSystem_BracketScrubbing_MovesBackwardAndForwardWithDecreasingAcceleration()
    {
        var atmo = new AtmosphereSettings
        {
            DayCycleEnabled = false,
            Paused = true,
            InitialTimeOfDay = 0.25f,
            SunAzimuthDegrees = SunAzimuthDeg,
            SunMaxElevationDegrees = SunMaxElevationDeg
        };
        var input = new FakeInputManager();
        var (engine, system) = CreateCameraHarness(input, atmo, freezeTimeOfDay: false);

        const float dt = 0.1f;
        double total = 0.0;

        // Prime initial SunDirection
        system.Update(engine.Registry, new Time(0.0, 0.0));
        float prevT = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);

        // Hold ']' to scrub forward
        input.SetHeld(Key.BracketRight, true);
        var fwdSpeeds = new List<float>();
        for (int i = 0; i < 6; i++)
        {
            total += dt;
            system.Update(engine.Registry, new Time(dt, total));
            float currT = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);
            float delta = SignedDelta01(prevT, currT);
            Assert.True(delta > 0.0f, $"Expected forward scrub at step {i}, got delta={delta}");
            fwdSpeeds.Add(delta / dt);
            prevT = currT;
        }

        // Speed strictly increases toward max while step-to-step acceleration strictly decreases
        for (int i = 0; i < fwdSpeeds.Count - 1; i++)
            Assert.True(fwdSpeeds[i + 1] > fwdSpeeds[i], $"Forward speed must increase: {fwdSpeeds[i]} -> {fwdSpeeds[i + 1]}");

        for (int i = 0; i < fwdSpeeds.Count - 2; i++)
        {
            float accel0 = fwdSpeeds[i + 1] - fwdSpeeds[i];
            float accel1 = fwdSpeeds[i + 2] - fwdSpeeds[i + 1];
            Assert.True(accel1 < accel0, $"Forward acceleration must decrease: {accel0} -> {accel1}");
        }

        // Release both keys: speed resets so holding '[' starts slow again
        input.SetHeld(Key.BracketRight, false);
        total += dt;
        system.Update(engine.Registry, new Time(dt, total));
        prevT = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);

        input.SetHeld(Key.BracketLeft, true);
        var backSpeeds = new List<float>();
        for (int i = 0; i < 6; i++)
        {
            total += dt;
            system.Update(engine.Registry, new Time(dt, total));
            float currT = ExtractTimeOfDay(engine.Camera.SunDirection, atmo);
            float delta = SignedDelta01(prevT, currT);
            Assert.True(delta < 0.0f, $"Expected backward scrub at step {i}, got delta={delta}");
            backSpeeds.Add(-delta / dt);
            prevT = currT;
        }

        Assert.True(backSpeeds[0] < fwdSpeeds[^1] * 0.5f, "Scrub speed should reset after release/reversal");
        for (int i = 0; i < backSpeeds.Count - 1; i++)
            Assert.True(backSpeeds[i + 1] > backSpeeds[i]);
        for (int i = 0; i < backSpeeds.Count - 2; i++)
        {
            float accel0 = backSpeeds[i + 1] - backSpeeds[i];
            float accel1 = backSpeeds[i + 2] - backSpeeds[i + 1];
            Assert.True(accel1 < accel0);
        }
    }

    private static Vector3 ComputeSunDirectionFromCamera(float timeOfDay)
    {
        var atmo = new AtmosphereSettings
        {
            DayCycleEnabled = false,
            Paused = true,
            InitialTimeOfDay = timeOfDay,
            SunAzimuthDegrees = SunAzimuthDeg,
            SunMaxElevationDegrees = SunMaxElevationDeg
        };
        var (engine, system) = CreateCameraHarness(new FakeInputManager(), atmo, freezeTimeOfDay: true);
        system.Update(engine.Registry, new Time(0.0, 0.0));
        Vector4 sun = engine.Camera.SunDirection;
        return new Vector3(sun.X, sun.Y, sun.Z);
    }

    private static float ExtractTimeOfDay(Vector4 sunDir4, AtmosphereSettings atmo)
    {
        var sunDir = new Vector3(sunDir4.X, sunDir4.Y, sunDir4.Z);
        float az = atmo.SunAzimuthDegrees * (MathF.PI / 180.0f);
        float elMax = atmo.SunMaxElevationDegrees * (MathF.PI / 180.0f);
        var horiz = new Vector3(MathF.Cos(az), MathF.Sin(az), 0.0f);
        var right = new Vector3(-MathF.Sin(az), MathF.Cos(az), 0.0f);
        var tiltAxis = MathF.Sin(elMax) * Vector3.UnitZ + MathF.Cos(elMax) * right;

        float angle = MathF.Atan2(Vector3.Dot(sunDir, tiltAxis), Vector3.Dot(sunDir, horiz));
        if (angle < 0.0f) angle += MathF.Tau;
        return angle / MathF.Tau;
    }

    private static float SignedDelta01(float from, float to)
    {
        float d = (to - from) % 1.0f;
        if (d > 0.5f) d -= 1.0f;
        if (d < -0.5f) d += 1.0f;
        return d;
    }

    private static (EngineApp Engine, CameraSystem System) CreateCameraHarness(
        IInputManager input,
        AtmosphereSettings atmo,
        bool freezeTimeOfDay)
    {
        var window = new FakeWindow();
        var pipeline = new FakeRenderPipeline();
        var engine = new EngineApp(window, input, pipeline, NullLogger<EngineApp>.Instance);
        engine.Registry.Create()
            .With(new TransformComponent { ChunkPosition = Vector3Int.Zero, LocalPosition = Vector3.Zero })
            .With(new PlayerControlledComponent());

        var system = new CameraSystem(
            engine,
            window,
            world: null,
            resourceService: null,
            renderSettings: new RenderSettings(),
            inputManager: input,
            atmosphereSettings: atmo,
            freezeTimeOfDay: freezeTimeOfDay);

        return (engine, system);
    }

    private sealed class FakeInputManager : IInputManager
    {
        private readonly HashSet<Key> _held = [];

        public Vector2 MousePosition => Vector2.Zero;
        public float MouseScrollDelta => 0.0f;
        public bool IsMouseCaptured => false;

        public void SetHeld(Key key, bool held)
        {
            if (held) _held.Add(key);
            else _held.Remove(key);
        }

        public void OnUpdate(double deltaTime) { }
        public bool IsKeyDown(Key key) => false;
        public bool IsKey(Key key) => _held.Contains(key);
        public bool IsKeyUp(Key key) => false;
        public bool IsMouseButtonDown(MouseButton button) => false;
        public bool IsMouseButton(MouseButton button) => false;
        public bool IsMouseButtonUp(MouseButton button) => false;
        public void ToggleMouseCapture() { }
        public void CloseWindow() { }
    }

    private sealed class FakeWindow : IWindow
    {
        public Vector2Int Size => new(1280, 720);
        public Vector2Int FramebufferSize => new(1280, 720);
        public string Title { get; set; } = "Test";
        public bool IsClosing => false;
        public unsafe void* Handle => null;
        public nint Win32Handle => nint.Zero;

        public event Action? Load { add { } remove { } }
        public event Action<double>? Update { add { } remove { } }
        public event Action<double>? Render { add { } remove { } }
        public event Action<Vector2Int>? FramebufferResize { add { } remove { } }
        public event Action? Closing { add { } remove { } }

        public void Run() { }
        public void Close() { }
        public void Dispose() { }
    }

    private sealed class FakeRenderPipeline : IRenderPipeline
    {
        public void Initialize(ReadOnlySpan<VertexElement> layout, uint stride) { }
        public IMesh CreateMesh<T>(List<T> vertices, List<uint> indices, uint opaqueIndexCount = 0, List<ushort>? ommIndices = null) where T : unmanaged
            => throw new NotSupportedException();
        public void DeleteMesh(IMesh mesh) { }
        public ITextureArray CreateTextureArray(int width, int height, byte[][] pixels)
            => throw new NotSupportedException();
        public void BindTextureArray(ITextureArray textureArray) { }
        public void BindPbrTextures(ITextureArray albedo, ITextureArray normal, ITextureArray specular) { }
        public void BindMaterials(ReadOnlySpan<MaterialData> materials) { }
        public void SubmitDraw(IMesh mesh, Vector3 position) { }
        public void ClearDraws() { }
        public void RenderFrame(in CameraData cameraData) { }
        public void OnFramebufferResize(Vector2Int newSize) { }
        public void StartFrame() { }
        public bool GetPredictedCamera(out Matrix4x4 view, out Matrix4x4 proj)
        {
            view = default;
            proj = default;
            return false;
        }
        public void SetSimulationStart() { }
        public void SetSimulationEnd() { }
        public void RequestHistoryReset() { }
        public void Dispose() { }
    }
}
