using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

using MinecraftPT.Engine.Abstractions;
using MinecraftPT.Engine.Configuration;
using MinecraftPT.Engine.Core;
using MinecraftPT.Engine.ECS;
using MinecraftPT.Utils.Math;

namespace MinecraftPT.Game.Entities;

/// <summary>
/// Параметры режима бенчмарка (секция Benchmark в settings.json).
/// </summary>
public sealed class BenchmarkOptions
{
    /// <summary>Секунды реального времени ожидания подгрузки чанков на старте (камера неподвижна).</summary>
    public double WarmupSeconds { get; init; } = 15.0;

    /// <summary>Число кадров полёта, по которым собирается статистика.</summary>
    public int FlightFrames { get; init; } = 1800;

    /// <summary>Скорость камеры, блоков в секунду (по фиксированному шагу 1/60 с на кадр).</summary>
    public float Speed { get; init; } = 30.0f;

    /// <summary>Высота полёта в блоках мира.</summary>
    public float Altitude { get; init; } = 130.0f;

    /// <summary>Путь к файлу с результатами.</summary>
    public string OutputPath { get; init; } = "bench_result.txt";

    public static BenchmarkOptions FromSettings(BenchmarkSettings settings) => new()
    {
        WarmupSeconds = settings.WarmupSeconds,
        FlightFrames = settings.Frames,
        Speed = settings.Speed,
        Altitude = settings.Altitude,
        OutputPath = settings.OutputPath,
    };
}

/// <summary>
/// Детерминированный бенчмарк: камера летит по диагонали (+X, +Y) с постоянной высотой и наклоном вниз.
/// Позиция зависит только от номера кадра (фиксированный шаг 1/60 с), поэтому траектория одинакова между запусками
/// независимо от FPS. Фаза прогрева (реальное время) даёт чанкам подгрузиться, затем идёт полёт и сбор статистики.
/// По завершении пишет результаты в файл и закрывает окно.
/// </summary>
public sealed class BenchmarkSystem(IWindow window, BenchmarkOptions options) : ISystem
{
    private const float FixedStep = 1.0f / 60.0f;
    private const float Yaw = MathF.PI / 4.0f;   // направление (+X, +Y)
    private const float Pitch = -0.25f;          // небольшой наклон вниз

    private readonly Stopwatch _wall = Stopwatch.StartNew();
    private readonly List<double> _frameMs = new(4096);
    private readonly List<int> _frameGcGen = new(4096); // высшее поколение GC, случившееся за кадр (-1 = не было)
    private int _lastGc0, _lastGc1, _lastGc2;
    private TimeSpan _gcPauseStart;
    private long _lastTimestamp;
    private int _flightFrame;
    private bool _finished;
    private Vector3? _startWorld;

    public void Update(Registry registry, in Time time)
    {
        if (_finished) return;

        foreach (var item in registry.GetView<TransformComponent, VelocityComponent, PlayerControlledComponent>())
        {
            ref var transform = ref item.Comp1;
            ref var velocity = ref item.Comp2;
            ref var playerCtrl = ref item.Comp3;

            playerCtrl.IsSpectatorMode = true;
            velocity.Velocity = Vector3.Zero;

            _startWorld ??= new Vector3(
                transform.ChunkPosition.X * 16.0f + transform.LocalPosition.X,
                transform.ChunkPosition.Y * 16.0f + transform.LocalPosition.Y,
                options.Altitude);
            var start = _startWorld.Value;

            bool flying = _wall.Elapsed.TotalSeconds >= options.WarmupSeconds;
            float distance = flying ? _flightFrame * FixedStep * options.Speed : 0.0f;
            var dir = new Vector3(MathF.Sin(Yaw), MathF.Cos(Yaw), 0.0f);
            var world = start + dir * distance;

            int cx = (int)MathF.Floor(world.X / 16.0f);
            int cy = (int)MathF.Floor(world.Y / 16.0f);
            int cz = (int)MathF.Floor(world.Z / 16.0f);
            transform.ChunkPosition = new Vector3Int(cx, cy, cz);
            transform.LocalPosition = new Vector3(world.X - cx * 16.0f, world.Y - cy * 16.0f, world.Z - cz * 16.0f);
            transform.Rotation = new Vector3(Pitch, Yaw, 0.0f);

            if (flying)
            {
                long now = Stopwatch.GetTimestamp();
                int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
                if (_flightFrame == 0) { _gcPauseStart = GC.GetTotalPauseDuration(); }
                else
                {
                    _frameMs.Add((now - _lastTimestamp) * 1000.0 / Stopwatch.Frequency);
                    _frameGcGen.Add(g2 != _lastGc2 ? 2 : g1 != _lastGc1 ? 1 : g0 != _lastGc0 ? 0 : -1);
                }
                _lastGc0 = g0; _lastGc1 = g1; _lastGc2 = g2;
                _lastTimestamp = now;

                if (++_flightFrame >= options.FlightFrames)
                {
                    Finish();
                }
            }
        }
    }

    private void Finish()
    {
        _finished = true;
        var sorted = _frameMs.OrderBy(x => x).ToArray();
        double Percentile(double p) => sorted.Length == 0 ? 0 : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        double avg = sorted.Length == 0 ? 0 : sorted.Average();

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"frames={sorted.Length} speed={options.Speed} altitude={options.Altitude} warmup_sec={options.WarmupSeconds}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"avg_ms={avg:F3} avg_fps={(avg > 0 ? 1000.0 / avg : 0):F1}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"min_ms={Percentile(0):F3} p50_ms={Percentile(0.50):F3} p95_ms={Percentile(0.95):F3} p99_ms={Percentile(0.99):F3} max_ms={(sorted.Length > 0 ? sorted[^1] : 0):F3}");
        // Связь долгих кадров (> 8 мс) со сборкой мусора
        int slow = 0, slowWithGc = 0, gcFrames = 0;
        for (int i = 0; i < _frameMs.Count; i++)
        {
            bool gc = _frameGcGen[i] >= 0;
            if (gc) gcFrames++;
            if (_frameMs[i] > 8.0) { slow++; if (gc) slowWithGc++; }
        }
        sb.AppendLine(CultureInfo.InvariantCulture, $"slow_frames(>8ms)={slow} of which_with_gc={slowWithGc}; frames_with_gc={gcFrames}; gc_pause_total_ms={(GC.GetTotalPauseDuration() - _gcPauseStart).TotalMilliseconds:F1}; gc0={GC.CollectionCount(0)} gc1={GC.CollectionCount(1)} gc2={GC.CollectionCount(2)}");
        File.WriteAllText(options.OutputPath, sb.ToString());
        File.WriteAllLines(Path.ChangeExtension(options.OutputPath, ".csv"),
            _frameMs.Select((ms, i) => string.Create(CultureInfo.InvariantCulture, $"{i},{ms:F4}")));

        window.Close();
    }
}
